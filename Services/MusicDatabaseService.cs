using CommunityToolkit.WinUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SQLite;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.UI;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Model.Stats;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;
using ZLinq;
using static WinUIMusicPlayer.Utils.ToolUtils;

namespace WinUIMusicPlayer.Services
{
    public partial class MusicDatabaseService
    {
        private SQLiteAsyncConnection _dbConnection;
        public WinUIMusicPlayer.Services.Lyrics.LyricsRepository Lyrics { get; private set; } = null!;
        /// <summary>获取歌曲版本存储；在数据库就绪后可用。</summary>
        public SongVersionStore Versions { get; private set; } = null!;
        private string? _settingsPath;
        private string SettingsPath => _settingsPath ??= GetSettingsFilePath();
        private string PlayStatePath => GetPlayStateFilePath();
        private string VersionRecordPath => GetVersionRecordFilePath();
        private readonly AddFolderService addFolderService = new();
        private SaveSettings _currentSettings;
        public SaveSettings CurrentSettings => _currentSettings;
        // 设置文件读写互斥：写不并发（避免 IOException 丢更新），读不撞写（避免读到半截 JSON）
        private readonly SemaphoreSlim _settingsIoGate = new(1, 1);
        private readonly SemaphoreSlim _settingsSaveGate = new(1, 1);
        private SettingsSaveQueue? _settingsSaveQueue;
        private SettingsSnapshotFactory? _settingsCapture;
        public void AttachSettingsCapture(SettingsSnapshotFactory capture) => _settingsCapture = capture;
        // 播放状态文件同一套互斥（同步读写路径用 Wait() 阻塞进入，临界区仅一次小文件 IO）
        private readonly SemaphoreSlim _playStateIoGate = new(1, 1);
        // 桌面歌词窗口状态文件仅同步读写，用 lock 即可
        private readonly object _desktopLyricsStateFileLock = new();
        // 版本记录文件同一套互斥
        private readonly SemaphoreSlim _versionRecordIoGate = new(1, 1);
        private SavePlayState _currentPlayState;
        public SavePlayState CurrentPlayState => _currentPlayState;
        // 优化1: 信号量保持4并发，但 _toDelete/_toUpdate 改为方法局部变量，消除共享状态与线程安全隐患
        private readonly SemaphoreSlim _rescanfolderSemaphore = new(4, 4);
        private AppViewModel AppViewModel { get; set; }
        private ILogger<MusicDatabaseService> _logger;

        private readonly WinUIMusicPlayer.Services.Lyrics.LyricsParser _lyricsParser;

        private readonly ApplicationTasks _applicationTasks;

        public MusicDatabaseService(ILogger<MusicDatabaseService> logger, WinUIMusicPlayer.Services.Lyrics.LyricsParser lyricsParser,
            ApplicationTasks applicationTasks)
        {
            _logger = logger;
            _lyricsParser = lyricsParser;
            _applicationTasks = applicationTasks;
        }

        public async Task<LyricsDocument> GetLyricsDocumentAsync(Music music, CancellationToken token = default)
        {
            if (music.Id > 0) return (await Lyrics.GetAsync(music.Id, token)).Document;
            token.ThrowIfCancellationRequested();
            return OneShotLyricsCache.Load(music.LocalTrackKey)?.Document ?? _lyricsParser.Import(music.EmbeddedLyrics, token: token);
        }

        // 数据库就绪信号：Begin() 在 OnLaunched 早期启动的一次性解析早于 Host/数据库初始化，
        // 入库前须等待此信号；初始化失败转发异常，等待方按回退处理。
        private readonly TaskCompletionSource _initializedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>数据库初始化完成（表结构与连接就绪）；失败时以异常完成。</summary>
        public Task WhenInitialized => _initializedTcs.Task;

        private int _initializationStarted;

        public Task Initialize()
        {
            if (Interlocked.Exchange(ref _initializationStarted, 1) == 0) _ = InitializeCoreAsync();
            return WhenInitialized;
        }

        private async Task InitializeCoreAsync()
        {
            try
            {
                string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string? preferred = string.IsNullOrEmpty(documents) ? null : Path.Combine(documents, "OriginalSoundPlayer", "DataBase");
                _dbConnection = await LibraryDatabaseMigration.OpenAsync(preferred, ApplicationData.Current.LocalFolder.Path,
                    InitializeSchemaAsync, path => _logger.LogInformation("已验证曲库迁移前备份：{BackupPath}", path));
                AppViewModel = App.Services.GetRequiredService<AppViewModel>();
                _initializedTcs.TrySetResult();
            }
            catch (Exception ex)
            {
                _initializedTcs.TrySetException(ex);
            }
        }

        private async Task InitializeSchemaAsync(SQLiteAsyncConnection db, bool upgrading)
        {
            await db.CreateTableAsync<Music>();
            await CueLibrarySchema.InitializeAsync(db);
            await CueMetadataOverrides.EnsureSchemaAsync(db);
            await db.ExecuteAsync("UPDATE Music SET SourceId = 0 WHERE SourceId IS NULL");
            await EnsureRemoteCatalogSchemaAsync(db, upgrading);
            Analysis = new WinUIMusicPlayer.Services.AudioAnalysis.AnalysisRepository(db, () => AppSettings.MusicCoverCache);
            await Analysis.InitializeAsync();
            await db.CreateTableAsync<PendingMetadataWrite>();
            await EnsurePendingMetadataLyricsColumnsAsync(db);
            await MusicMetadataStorage.EnsureSchemaAsync(db);
            await db.ExecuteAsync("CREATE INDEX IF NOT EXISTS IX_Music_Path_NoCase ON Music(Path COLLATE NOCASE)");
            await db.CreateTableAsync<MusicLyrics>();
            await db.CreateTableAsync<Folder>();
            await db.CreateTableAsync<SaveEqualizer>();
            await db.CreateTableAsync<SaveEqualizerPreset>();
            await db.CreateTableAsync<PlayList>();
            await EnsurePlayListSortOrderAsync(db);
            await db.CreateTableAsync<PlayListMusic>();
            await EnsureRemoteSyncPlaylistColumnsAsync(db);
            await RemoteSyncStore.InitializeAsync(db, upgrading);
            Versions = new SongVersionStore(db);
            await Versions.InitializeAsync(MigrateWebDavScopes);
            Lyrics = new WinUIMusicPlayer.Services.Lyrics.LyricsRepository(db, _lyricsParser);
            await Lyrics.InitializeAsync();
            await Versions.ApplyAutomaticLinksAsync(Lyrics);
            await db.CreateTableAsync<LastPlayListState>();
            await db.CreateTableAsync<SubFolder>();
            await db.CreateTableAsync<UsbDeviceMusic>();
            await db.ExecuteAsync("CREATE INDEX IF NOT EXISTS IX_UsbDeviceMusic_DevicePath ON UsbDeviceMusic(UniqueDeviceId, Path COLLATE NOCASE)");
            try
            {
                await db.CreateTableAsync<PlaybackHistory>();
                await db.ExecuteAsync("UPDATE PlaybackHistory SET SongIdAtPlay=COALESCE((SELECT SongId FROM Music WHERE Id=PlaybackHistory.MusicId),0) WHERE SongIdAtPlay IS NULL OR SongIdAtPlay=0");
                await db.ExecuteAsync(
                    "CREATE INDEX IF NOT EXISTS IX_PlaybackHistory_StartedAt ON PlaybackHistory(StartedAt)");
            }
            catch (Exception ex) when (!upgrading)
            {
                _logger.LogError(ex, "初始化播放统计表失败，统计功能降级不可用: {Message}", ex.Message);
            }
        }

        private string GetSettingsFilePath(bool createDirectory = true)
        {
            try
            {
                string userProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string appFolderPath = Path.Combine(userProfilePath, "OriginalSoundPlayer", "Settings");
                if (createDirectory && !Directory.Exists(appFolderPath))
                {
                    Directory.CreateDirectory(appFolderPath);
                }
                return Path.Combine(appFolderPath, "Settings.json");
            }
            catch
            {
                return Path.Combine(ApplicationData.Current.LocalFolder.Path, "Settings.json");
            }
        }

        private string GetPlayStateFilePath()
        {
            try
            {
                string userProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string appFolderPath = Path.Combine(userProfilePath, "OriginalSoundPlayer", "Settings");
                if (!Directory.Exists(appFolderPath))
                {
                    Directory.CreateDirectory(appFolderPath);
                }
                return Path.Combine(appFolderPath, "PlayState.json");
            }
            catch
            {
                return Path.Combine(ApplicationData.Current.LocalFolder.Path, "PlayState.json");
            }
        }

        private string GetDesktopLyricsStateFilePath()
        {
            try
            {
                string userProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string appFolderPath = Path.Combine(userProfilePath, "OriginalSoundPlayer", "Settings");
                if (!Directory.Exists(appFolderPath))
                {
                    Directory.CreateDirectory(appFolderPath);
                }
                return Path.Combine(appFolderPath, "DesktopLyricsState.json");
            }
            catch
            {
                return Path.Combine(ApplicationData.Current.LocalFolder.Path, "DesktopLyricsState.json");
            }
        }

        public SaveDesktopLyricsState LoadDesktopLyricsState()
        {
            lock (_desktopLyricsStateFileLock)
            {
                string path = GetDesktopLyricsStateFilePath();
                if (!File.Exists(path))
                {
                    return new SaveDesktopLyricsState();
                }
                try
                {
                    return JsonSerializer.Deserialize(File.ReadAllText(path), DesktopLyricsStateJsonContext.Default.SaveDesktopLyricsState) ?? new SaveDesktopLyricsState();
                }
                catch (JsonException ex)
                {
                    // 损坏文件留底后按默认值继续，避免之后一次写入把事故固化成永久丢失
                    _logger.LogError(ex, $"DesktopLyricsState.json 解析失败，隔离损坏文件后按默认值继续: {ex.Message}");
                    TryPreserveCorruptFile(path);
                    return new SaveDesktopLyricsState();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"LoadDesktopLyricsState 读取桌面歌词窗口状态失败: {ex.Message}");
                    return new SaveDesktopLyricsState();
                }
            }
        }

        public void SaveDesktopLyricsState(SaveDesktopLyricsState state)
        {
            lock (_desktopLyricsStateFileLock)
            {
                try
                {
                    File.WriteAllText(GetDesktopLyricsStateFilePath(), JsonSerializer.Serialize(state, DesktopLyricsStateJsonContext.Default.SaveDesktopLyricsState));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"SaveDesktopLyricsState 写入桌面歌词窗口状态失败: {ex.Message}");
                }
            }
        }

        private string GetVersionRecordFilePath()
        {
            try
            {
                string userProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string appFolderPath = Path.Combine(userProfilePath, "OriginalSoundPlayer", "Settings");
                if (!Directory.Exists(appFolderPath))
                {
                    Directory.CreateDirectory(appFolderPath);
                }
                return Path.Combine(appFolderPath, "VersionRecord.json");
            }
            catch
            {
                return Path.Combine(ApplicationData.Current.LocalFolder.Path, "VersionRecord.json");
            }
        }

        public SQLiteAsyncConnection GetDbConnection()
        {
            return _dbConnection;
        }

        public async Task SavePlayList(List<Music> currentPlayingList)
        {
            await _dbConnection.DeleteAllAsync<LastPlayListState>();
            // 优化2: 去掉多余的 ToArray()，string.Join 直接接受 IEnumerable<int>
            // 注意: ZLinq.ValueEnumerable 是 struct，未实现 IEnumerable<T>，
            //       .AsEnumerable() 会分配 enumerator，所以保留 .ToArray()。
            var musicIds = string.Join(',', currentPlayingList.AsValueEnumerable().Select(m => m.Id).ToArray());
            var playListState = new LastPlayListState
            {
                PlayListMusicIds = musicIds
            };
            await _dbConnection.InsertAsync(playListState);
        }

        public async Task InsertSubFolders(List<SubFolder> subFolder)
        {
            await _dbConnection.InsertAllAsync(subFolder);
        }

        public async Task AddSubFolder(SubFolder subFolder)
        {
            await _dbConnection.InsertAsync(subFolder);
        }

        public async Task UpdateSubFolder(SubFolder subFolder)
        {
            await _dbConnection.UpdateAsync(subFolder);
        }

        public async Task DeleteSubFolder(SubFolder subFolder)
        {
            await _dbConnection.DeleteAsync(subFolder);
        }

        public async Task DeleteSubFolderByPath(string subFolderPath)
        {
            // The caller already enumerated the complete directory tree; remove this exact directory only.
            await DeletedMusicList(await GetSongsInFolderAsync(subFolderPath, false));
        }

        public async Task DeleteAllSubFolder()
        {
            await _dbConnection.DeleteAllAsync<SubFolder>();
        }

        public async Task<List<SubFolder>> GetSubFolders(int folderId)
        {
            return await _dbConnection.Table<SubFolder>().Where(f => f.FolderId == folderId).ToListAsync();
        }


        public async Task<List<Folder>> GetFolders()
        {
            return await _dbConnection.Table<Folder>().ToListAsync();
        }

        public async Task<List<Music>> LoadPlayList(IEnumerable<Music> AllMusicList)
        {
            var playListState = await _dbConnection.Table<LastPlayListState>().FirstOrDefaultAsync();
            if (playListState is null)
            {
                return [];
            }
            var musicIds = ParseCsvIntList(playListState.PlayListMusicIds);
            var musicList = new List<Music>(musicIds.Count);
            var byId = new Dictionary<int, Music>();
            foreach (var music in AllMusicList) byId.TryAdd(music.Id, music);
            foreach (var musicId in musicIds)
                if (byId.TryGetValue(musicId, out var music)) musicList.Add(music);
            return musicList;
        }

        private static List<int> ParseCsvIntList(string csv)
        {
            var result = new List<int>();
            if (string.IsNullOrEmpty(csv)) return result;
            ReadOnlySpan<char> span = csv;
            while (span.Length > 0)
            {
                int comma = span.IndexOf(',');
                ReadOnlySpan<char> segment = comma >= 0 ? span[..comma] : span;
                if (segment.Length > 0 && int.TryParse(segment, out int id))
                    result.Add(id);
                span = comma >= 0 ? span[(comma + 1)..] : [];
            }
            return result;
        }

        public async Task<List<Folder>> GetFoldersAsync()
        {
            try
            {
                return await _dbConnection.Table<Folder>().ToListAsync();
            }
            catch (SQLiteException)
            {
                return new List<Folder>();
            }
        }

        /// <summary>
        /// 为已有数据库补齐歌单排序列。sqlite-net 的 CreateTable 不会为已存在的表追加新列，
        /// 因此这里必须执行幂等迁移，并为旧记录按创建 ID 建立稳定的初始顺序。
        /// </summary>
        private static async Task EnsurePlayListSortOrderAsync(SQLiteAsyncConnection db)
        {
            var columns = await db.QueryAsync<TableColumnInfo>("PRAGMA table_info(PlayList)");
            bool hasSortOrder = columns.Any(column => string.Equals(column.Name, nameof(PlayList.SortOrder), StringComparison.OrdinalIgnoreCase));
            if (!hasSortOrder)
            {
                await db.ExecuteAsync("ALTER TABLE PlayList ADD COLUMN [SortOrder] INTEGER NOT NULL DEFAULT 0");
            }

            var playlists = await db.Table<PlayList>().OrderBy(item => item.Id).ToListAsync();
            if (playlists.Count == 0 || (hasSortOrder && playlists.Any(item => item.SortOrder != 0))) return;

            await db.RunInTransactionAsync(connection =>
            {
                for (int i = 0; i < playlists.Count; i++)
                {
                    connection.Execute(
                        "UPDATE PlayList SET [SortOrder]=? WHERE Id=?",
                        i + 1,
                        playlists[i].Id);
                }
            });
        }

        private static async Task EnsurePendingMetadataLyricsColumnsAsync(SQLiteAsyncConnection db)
        {
            var columns = await db.QueryAsync<TableColumnInfo>("PRAGMA table_info(PendingMetadataWrite)");
            if (!columns.Any(column => string.Equals(column.Name, nameof(PendingMetadataWrite.PronunciationLrc), StringComparison.OrdinalIgnoreCase)))
                await db.ExecuteAsync("ALTER TABLE PendingMetadataWrite ADD COLUMN PronunciationLrc TEXT NULL");
        }

        /// <summary>只提交封面标识；迟到图片读取不能整行写回旧归属。</summary>
        public Task UpdateMusicInfo(Music music)
            => _dbConnection.ExecuteAsync("UPDATE Music SET ImageHash=? WHERE Id=? AND Path=?", music.ImageHash, music.Id, music.Path);

        public Task UpdateLyricsOffsetAsync(int musicId, int offset)
            => _dbConnection.ExecuteAsync("UPDATE Music SET LyricsOffsetMs = ? WHERE Id = ?", offset, musicId);

        // 定义接收 pragma_table_info 结果的类
        private class TableColumnInfo
        {
            public string Name { get; set; }
        }

        /// <summary>
        /// 按路径大小写不敏感匹配库内曲目并返回完整条目（走 IX_Music_Path_NoCase）；
        /// 未匹配或查询失败返回 null。供外部文件打开入口复用库内条目播放。
        /// </summary>
        public async Task<Music?> FindMusicByPathAsync(string path)
        {
            try
            {
                int musicId = await _dbConnection.ExecuteScalarAsync<int>(
                    "SELECT Id FROM Music WHERE Path = ? COLLATE NOCASE AND IsDetached=0 AND COALESCE(CueTrackNo,0)=0 ORDER BY Id LIMIT 1", path);
                if (musicId <= 0) return null;
                return await _dbConnection.FindAsync<Music>(musicId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"FindMusicByPathAsync 按路径查找曲目失败: {path}: {ex.Message}");
                return null;
            }
        }

        public IReadOnlyList<PlayListMusicItem> GetMusicByPlayListIdFromMem(int playListId, string? search = null, int sourceScope = -1) =>
            AppViewModel.GetPlaylistItems(playListId, search, sourceScope);

        public async Task UpdatePlayListMusicOrderBatch(int playListId, IEnumerable<PlayListMusicItem> musicList)
        {
            try
            {
                var items = musicList.AsValueEnumerable().ToArray();
                if (items.Length == 0) return;

                await _dbConnection.RunInTransactionAsync(conn =>
                {
                    int changed = 0;
                    for (int i = 0; i < items.Length; i++)
                    {
                        var m = items[i];
                        changed += conn.Execute(
                            "UPDATE PlayListMusic SET [Order]=? WHERE PlayListId=? AND Id=? AND [Order]<>?",
                            m.PlayListOrder, playListId, m.EntryId, m.PlayListOrder);
                    }
                    if (changed != 0) RemoteSyncStore.AdvanceRevision(conn);
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"UpdatePlayListMusicOrderBatch 批量更新播放列表音乐排序时出错: {ex.Message}");
            }
        }

        public IEnumerable<Music> FindMusicListByAlbum(string album)
        {
            return AppViewModel.SongsSource.AsValueEnumerable()
                   .Where(m => m.Album is not null && m.Album.ToLower().Equals(album.ToLower())).OrderBy(m => m.TrackNumber).ToImmutableList();
        }

        public async Task AddMusicListToFavour(IEnumerable<Music> musics)
        {
            var maxOrder = await GetMaxOrder();
            foreach (var music in musics)
            {
                var existingMusic = await _dbConnection.Table<Music>().Where(m => m.Id == music.Id && m.IsFavorite == true).FirstOrDefaultAsync();
                if (existingMusic is not null)
                {
                    continue;
                }
                music.IsFavorite = true;
                music.Order = maxOrder + 1;
                await AddToFavourite(music);
            }
        }

        public async Task AddMusicListToPlayList(IEnumerable<Music> musics, int playListId, bool pinCueTracks = false)
        {
            var ids = musics.Select(static music => music.Id).ToArray();
            await _dbConnection.RunInTransactionAsync(db =>
            {
                int order = db.ExecuteScalar<int>("SELECT COALESCE(MAX([Order]),0) FROM PlayListMusic WHERE PlayListId=?", playListId);
                foreach (int id in ids)
                {
                    var music = db.Find<Music>(id);
                    if (music is null || music.IsDetached) continue;
                    bool pin = pinCueTracks && music.IsCueTrack;
                    int exists = pin
                        ? db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=? AND RequestedMusicId=?", playListId, id)
                        : db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=? AND SongId=?", playListId, music.SongId);
                    if (exists > 0) continue;
                    db.Insert(new PlayListMusic { PlayListId = playListId, MusicId = id, SongId = music.SongId, RequestedMusicId = pin ? id : null, Order = ++order });
                }
                RemoteSyncStore.AdvanceRevision(db);
            });
            RemoteSyncDataChanged?.Invoke();
            await GetPlayListMusic();
        }

        public async Task AddMusicToPlayList(int playListId, int musicId)
        {
            var music = await _dbConnection.FindAsync<Music>(musicId);
            if (music is not null) await AddMusicListToPlayList([music], playListId);
        }

        private async Task<int> GetMaxOrder()
        {
            Music lastFavouriteMusic = await _dbConnection.Table<Music>()
                                          .Where(m => m.IsFavorite)
                                          .OrderByDescending(m => m.Order)
                                          .FirstOrDefaultAsync();
            // 优化5: 用 null 合并简化，减少分支
            return lastFavouriteMusic?.Order ?? 1;
        }

        public async Task DeleteAllMusicFromPlayList(int playListId, IEnumerable<int> musicIds)
        {
            // 优化6: 用 !musicIds.Any() 代替 AsValueEnumerable().Count() == 0，避免全枚举
            if (musicIds is null || !musicIds.Any())
            {
                return;
            }

            var musicIdsString = string.Join(",", musicIds);
            await _dbConnection.RunInTransactionAsync(db =>
            {
                var entries = db.Query<PlayListMusic>($"SELECT Id FROM PlayListMusic WHERE PlayListId=? AND MusicId IN ({musicIdsString})", playListId);
                foreach (var entry in entries) RemoteSyncStore.RecordPlaylistRemoval(db, playListId, entry.Id);
                db.Execute($"DELETE FROM PlayListMusic WHERE PlayListId=? AND MusicId IN ({musicIdsString})", playListId);
                if (entries.Count != 0) RemoteSyncStore.AdvanceRevision(db);
            });
            RemoteSyncDataChanged?.Invoke();
            await GetPlayListMusic();
        }

        public async Task RemoveMusicFromPlayList(int playListId, int musicId)
        {
            var playListMusic = await _dbConnection.Table<PlayListMusic>()
                .Where(plm => plm.PlayListId == playListId && plm.MusicId == musicId)
                .FirstOrDefaultAsync();

            if (playListMusic is not null)
            {
                await _dbConnection.RunInTransactionAsync(db =>
                {
                    RemoteSyncStore.RecordPlaylistRemoval(db, playListId, playListMusic.Id);
                    db.Delete(playListMusic);
                    RemoteSyncStore.AdvanceRevision(db);
                });
                RemoteSyncDataChanged?.Invoke();
            }
            await GetPlayListMusic();
        }

        public async Task<int> InsertPlayList(PlayList playList)
        {
            await _dbConnection.RunInTransactionAsync(db =>
            {
                if (playList.SortOrder <= 0)
                    playList.SortOrder = db.ExecuteScalar<int>("SELECT COALESCE(MAX(SortOrder),0)+1 FROM PlayList");
                db.Insert(playList);
                RemoteSyncStore.RecordPlaylistInsert(db, playList);
            });
            RemoteSyncDataChanged?.Invoke();
            return playList.Id;
        }

        public async Task UpdatePlayListOrderBatch(IEnumerable<PlayList> playlists)
        {
            var snapshot = playlists
                .Where(item => item is not null && item.Id > 0)
                .Select(item => (item.Id, item.SortOrder))
                .ToArray();
            if (snapshot.Length == 0) return;

            await _dbConnection.RunInTransactionAsync(connection =>
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    var item = snapshot[i];
                    connection.Execute(
                        "UPDATE PlayList SET [SortOrder]=? WHERE Id=?",
                        item.SortOrder,
                        item.Id);
                }
            });
        }

        public async Task UpdatePlayList(PlayList playList)
        {
            string name = playList.Name;
            await _dbConnection.RunInTransactionAsync(db =>
            {
                if (db.Execute("UPDATE PlayList SET Name=? WHERE Id=? AND Name<>?", name, playList.Id, name) == 0) return;
                db.Execute("DELETE FROM RemoteSyncPlaylistNameOrigin WHERE PlaylistId=?", playList.Id);
                db.Execute("""
                    UPDATE RemoteSyncPlaylistBinding SET DesiredName=? WHERE LocalId=? AND Detached=0
                    AND BaseName IS NULL AND DesiredName IS NOT NULL
                    """, name, playList.Id);
                RemoteSyncStore.AdvanceRevision(db);
            });
            RemoteSyncDataChanged?.Invoke();
        }

        public async Task<PlayList> GetPlayListByName(string playListName)
        {
            return await _dbConnection.Table<PlayList>()
                .Where(plm => plm.Name == playListName)
                .FirstOrDefaultAsync();
        }

        public async Task RemovePlayList(PlayList playList)
        {
            if (playList is null) return;
            await RemovePlayLists([playList.Id]);
        }

        public async Task RemovePlayLists(IEnumerable<int> playListIds)
        {
            var ids = playListIds
                .Where(id => id > 0)
                .Distinct()
                .ToArray();
            if (ids.Length == 0) return;

            var placeholders = string.Join(",", Enumerable.Repeat("?", ids.Length));
            var parameters = ids.Cast<object>().ToArray();
            await _dbConnection.RunInTransactionAsync(connection =>
            {
                connection.Execute($"UPDATE RemoteSyncPlaylistBinding SET Detached=1,DeleteRequested=0 WHERE LocalId IN ({placeholders})", parameters);
                connection.Execute($"DELETE FROM RemoteSyncPlaylistCreateIntent WHERE LocalId IN ({placeholders})", parameters);
                connection.Execute($"DELETE FROM RemoteSyncPlaylistNameOrigin WHERE PlaylistId IN ({placeholders})", parameters);
                connection.Execute($"DELETE FROM RemoteSyncOperation WHERE Kind NOT IN ('Favorite','TrackChoice') AND LocalId IN ({placeholders})", parameters);
                RemoteSyncStore.AdvanceRevision(connection);
                connection.Execute(
                    $"DELETE FROM PlayListMusic WHERE PlayListId IN ({placeholders})",
                    parameters);
                connection.Execute(
                    $"DELETE FROM PlayList WHERE Id IN ({placeholders})",
                    parameters);
            });
            RemoteSyncDataChanged?.Invoke();
            await GetPlayListMusic();
        }

        public Task SaveFavoriteOrderAsync(IEnumerable<Music> musicList)
        {
            // Snapshot on the UI thread, then join the same sequence as favorite toggles. A delayed
            // older toggle must commit before a later drag, and sorting must only write Order.
            var orders = new List<LastFmFavoriteOrder>();
            foreach (var music in musicList) orders.Add(new(music.Id, music.Order));
            var lastFm = App.Services.GetRequiredService<LastFmService>();
            return App.Services.GetRequiredService<ApplicationTasks>().RunCommittedAsync(() => lastFm.SaveFavoriteOrderAsync(orders));
        }

        private BassPlayerIpc.Shared.AudioCorrectionStore? _audioCorrectionStore;
        private bool _settingsReadFailed;
        private byte[]? _lastSettingsBytes;
        private bool _correctionsMigrated;

        private readonly System.Threading.SemaphoreSlim _correctionSaveGate = new(1, 1);

        public Task SaveDeviceCorrectionsAsync(BassPlayerIpc.Shared.DeviceCorrections candidate)
        {
            AppSettings.DeviceCorrections = candidate.Validate();
            return SaveCurrentDeviceCorrectionsAsync();
        }

        public async Task SaveCurrentDeviceCorrectionsAsync()
        {
            await _correctionSaveGate.WaitAsync();
            try
            {
                var store = _audioCorrectionStore ?? throw new InvalidOperationException("Correction store unavailable.");
                var snapshot = AppSettings.DeviceCorrections;
                await Task.Run(() => store.SaveAsync(snapshot));
                // Saving an older snapshot must never roll back edits made while IO was in flight.
            }
            finally { _correctionSaveGate.Release(); }
        }

        internal readonly record struct PreparedStartupSettings(
            string Path, long Length, DateTime LastWriteUtc, SaveSettings Value, byte[] Serialized);

        internal Task<PreparedStartupSettings?> PrepareStartupSettingsAsync(CancellationToken token)
        {
            // 仅预读已有文件。缺失、损坏或读取失败按原路径在数据库初始化后处理。
            try
            {
                string path = GetSettingsFilePath(createDirectory: false);
                return Task.Run(() => ReadStartupSettingsAsync(path, token));
            }
            catch { return Task.FromResult<PreparedStartupSettings?>(null); }
        }

        private static async Task<PreparedStartupSettings?> ReadStartupSettingsAsync(string path, CancellationToken token)
        {
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists) return null;
                long length = file.Length;
                DateTime lastWriteUtc = file.LastWriteTimeUtc;
                var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                var format = SettingsJsonContext.Default.SaveSettings;
                var settings = JsonSerializer.Deserialize(bytes, format);
                return settings is null ? null : new(path, length, lastWriteUtc, settings,
                    JsonSerializer.SerializeToUtf8Bytes(settings, format));
            }
            catch { return null; }
        }

        public Task<SaveSettings> GetSettings() => GetSettings(prepared: null);

        private async Task<SaveSettings> GetSettings(PreparedStartupSettings? prepared)
        {
            string path = SettingsPath;
            await _settingsIoGate.WaitAsync();
            try
            {
                if (prepared is { } cached && string.Equals(path, cached.Path, StringComparison.OrdinalIgnoreCase))
                {
                    var file = new FileInfo(path);
                    if (file.Exists && file.Length == cached.Length && file.LastWriteTimeUtc == cached.LastWriteUtc)
                    {
                        _settingsReadFailed = false;
                        _lastSettingsBytes = cached.Serialized;
                        return cached.Value;
                    }
                }
                var result = await BassPlayerIpc.Shared.AtomicSettingsFile.LoadAsync(path,
                    SettingsJsonContext.Default.SaveSettings, SaveSettings.CreateForNewUser, SaveSettings.CreateForNewUser,
                    onReset: preserved => _logger.LogWarning("Settings.json 已恢复默认值，损坏文件保留在 {Path}", preserved));
                _settingsReadFailed = false;
                _lastSettingsBytes = JsonSerializer.SerializeToUtf8Bytes(result, SettingsJsonContext.Default.SaveSettings);
                return result;
            }
            catch (Exception ex)
            {
                // 读取失败期间禁止覆盖已有配置。
                _logger.LogError(ex, "读取配置失败：{Path}", path);
                _settingsReadFailed = true;
                return _currentSettings ?? new SaveSettings();
            }
            finally
            {
                _settingsIoGate.Release();
            }
        }

        private bool TryPreserveCorruptFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return true;
                string backupPath = $"{path}.corrupt-{Guid.NewGuid():N}";
                File.Move(path, backupPath);
                _logger.LogInformation($"损坏的 JSON 文件已隔离为: {backupPath}");
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"备份损坏的 JSON 文件失败: {ex.Message}");
                return false;
            }
        }

        public async Task InsertSettings(SaveSettings settings)
        {
            await WriteSettingsToJson(settings);
        }

        public async Task UpdateSettings(SaveSettings settings)
        {
            await WriteSettingsToJson(settings);
        }

        private async Task WriteSettingsToJson(SaveSettings settings)
        {
            await _settingsIoGate.WaitAsync();
            try
            {
                if (_settingsReadFailed) throw new IOException("Settings read failed; refusing to overwrite the file.");
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(settings, SettingsJsonContext.Default.SaveSettings);
                if (_lastSettingsBytes != null && bytes.AsSpan().SequenceEqual(_lastSettingsBytes) && File.Exists(SettingsPath)) return;
                var snapshot = JsonSerializer.Deserialize(bytes, SettingsJsonContext.Default.SaveSettings)!;
                await BassPlayerIpc.Shared.AtomicSettingsFile.WriteAsync(SettingsPath, bytes);
                _currentSettings = snapshot;
                _lastSettingsBytes = bytes;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"WriteSettingsToJson 写入设置文件时出错: {ex.Message}");
            }
            finally
            {
                _settingsIoGate.Release();
            }
        }

        public async Task<SavePlayState> GetPlayState()
        {
            string path = PlayStatePath;
            if (!File.Exists(path))
            {
                return null;
            }
            await _playStateIoGate.WaitAsync();
            try
            {
                string json = await File.ReadAllTextAsync(path);
                return JsonSerializer.Deserialize(json, PlayStateJsonContext.Default.SavePlayState);
            }
            catch (JsonException ex)
            {
                // 损坏文件留底后按无状态继续，避免之后一次写入把事故固化成永久丢失
                _logger.LogError(ex, $"PlayState.json 解析失败，隔离损坏文件后按空状态继续: {ex.Message}");
                TryPreserveCorruptFile(path);
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "读取配置失败：{Path}", path);
                return null;
            }
            finally
            {
                _playStateIoGate.Release();
            }
        }

        private async Task WritePlayStateToJson(SavePlayState state)
        {
            await _playStateIoGate.WaitAsync();
            try
            {
                string json = JsonSerializer.Serialize(state, PlayStateJsonContext.Default.SavePlayState);
                await File.WriteAllTextAsync(PlayStatePath, json);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"WritePlayStateToJson 写入播放状态文件时出错: {ex.Message}");
            }
            finally
            {
                _playStateIoGate.Release();
            }
        }

        public async Task<SaveEqualizer> GetEqualizer()
        {
            return await _dbConnection.Table<SaveEqualizer>().FirstOrDefaultAsync();
        }

        public async Task InsertEqualizer(SaveEqualizer equalizer)
        {
            await _dbConnection.InsertAsync(equalizer);
        }

        public async Task UpdateEqualizer(SaveEqualizer equalizer)
        {
            await _dbConnection.UpdateAsync(equalizer);
        }

        public async Task<List<SaveEqualizerPreset>> GetEqualizerPresets()
        {
            return await _dbConnection.Table<SaveEqualizerPreset>().OrderBy(p => p.Id).ToListAsync();
        }

        /// <summary>插入自定义预设。注意：InsertAsync 返回的是受影响行数而非主键，
        /// sqlite-net 会自动把自增 Id 回填到实体对象上，调用方不要用返回值覆盖 Id。</summary>
        public async Task InsertEqualizerPreset(SaveEqualizerPreset preset)
        {
            await _dbConnection.InsertAsync(preset);
        }

        public async Task UpdateEqualizerPreset(SaveEqualizerPreset preset)
        {
            await _dbConnection.UpdateAsync(preset);
        }

        public async Task DeleteEqualizerPreset(int presetId)
        {
            await _dbConnection.DeleteAsync<SaveEqualizerPreset>(presetId);
        }

        private readonly System.Threading.SemaphoreSlim _libraryPublishGate = new(1, 1);

        public async Task GetPlayListMusic()
        {
            await _libraryPublishGate.WaitAsync();
            try
            {
                var mappings = await _dbConnection.Table<PlayListMusic>().ToListAsync();
                await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                {
                    AppData.AllPlayListMusics = mappings;
                    AppViewModel.RefreshPlayListSummaries();
                    PublishRecommendationPreferencesChanged();
                });
            }
            finally { _libraryPublishGate.Release(); }
        }

        /// <summary>单个版本的可用性或首选变化只回读这一首歌；与全库快照按相同顺序发布。</summary>
        internal async Task PublishVersionStateAsync(int musicId)
        {
            await _libraryPublishGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var members = await Versions.GetVersionsAsync(musicId).ConfigureAwait(false);
                await App.MainWindow.DispatcherQueue.EnqueueAsync(() => AppViewModel.ApplyVersionState(musicId, members)).ConfigureAwait(false);
            }
            finally { _libraryPublishGate.Release(); }
        }

        internal async Task PublishLibrarySnapshotAsync(CancellationToken token, bool preserveRows = false,
            bool refreshAllViews = false)
        {
            await _libraryPublishGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var (songs, entries) = await Versions.ReadLibraryAsync(includePlaylists: true).ConfigureAwait(false);
                LocalizeUnknownTags(songs);
                await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                {
                    if (token.IsCancellationRequested || !AppViewModel.CanPublishState) return;
                    AppData.AllPlayListMusics = entries;
                    AppViewModel.ApplyLibrarySnapshot(songs, preserveRows, refreshAllViews);
                }).ConfigureAwait(false);
            }
            finally { _libraryPublishGate.Release(); }
        }

        internal async Task PublishRemoteScanBatchAsync(Action publish, CancellationToken token)
        {
            // A snapshot reads SQLite before reaching the UI. Keep a newer scan batch behind that publication.
            await _libraryPublishGate.WaitAsync(token).ConfigureAwait(false);
            try { await App.MainWindow.DispatcherQueue.EnqueueAsync(publish).ConfigureAwait(false); }
            finally { _libraryPublishGate.Release(); }
        }

        internal async Task<List<PlayList>> ReadStartupPlaylistsAsync()
        {
            try
            {
                return await _dbConnection.Table<PlayList>().OrderBy(item => item.SortOrder)
                    .ToListAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "初始化播放列表失败");
                return [];
            }
        }

        internal void PublishStartupPlaylists(List<PlayList> playlists)
        {
            try { AppViewModel.AllPlayList.AddRange(playlists); }
            catch (Exception ex) { _logger.LogError(ex, "初始化播放列表失败"); }
        }

        internal async Task LoadStartupLibraryAsync(CancellationToken token)
        {
            await _libraryPublishGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var (songs, mappings) = await Versions.ReadLibraryAsync(includePlaylists: true).ConfigureAwait(false);
                LocalizeUnknownTags(songs);
                token.ThrowIfCancellationRequested();
                var queue = await LoadPlayList(songs).ConfigureAwait(false);
                bool isFirstTime = !File.Exists(PlayStatePath);
                var playState = _currentPlayState ?? await GetPlayState().ConfigureAwait(false) ?? new SavePlayState();

                // 曲库、歌单关系及保存的队列在同一轮 UI 调度中发布，避免等待多次布局。
                await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    AppViewModel.SongsSource.Clear();
                    AppViewModel.SongsSource.AddRange(songs);
                    AppData.AllPlayListMusics = mappings;
                    AppViewModel.RefreshPlayListSummaries();
                    PublishRecommendationPreferencesChanged();
                    AppViewModel.SequentialPlayingList = new(queue);
                    AppViewModel.NotifySongsSourceChanged();
                    RestoreStartupPlayState(playState, isFirstTime);
                }).ConfigureAwait(false);
            }
            finally { _libraryPublishGate.Release(); }
        }

        public async Task<IReadOnlyCollection<Music>> GetMusicListAsync()
        {
            var (songs, _) = await Versions.ReadLibraryAsync(includePlaylists: false);
            LocalizeUnknownTags(songs);
            return songs;
        }

        private static void LocalizeUnknownTags(List<Music> musicList)
        {
            string localizedUnknownAlbum = ToolUtils.GetString("UnknownAlbum");
            string localizedUnknownArtist = ToolUtils.GetString("UnknownArtist");
            foreach (var music in musicList)
            {
                if (AppData.UnknownAlbums.Contains(music.Album) && music.Album != localizedUnknownAlbum)
                {
                    music.Album = localizedUnknownAlbum;
                }

                if (AppData.UnknownArtists.Contains(music.Author) && music.Author != localizedUnknownArtist)
                {
                    music.Author = localizedUnknownArtist;
                }
            }

        }

        public ObservableCollection<Music> GetFavoriteMusicFromMem(string search = null)
        {
            var included = new HashSet<int>();
            return new(AppViewModel.SongsSource.Where(m => m.IsFavorite && (m.SongId <= 0 || included.Add(m.SongId)))
                .Select(m => m.SongId > 0 ? AppViewModel.FindDisplayVersion(m.SongId) ?? m : m)
                .Where(m => string.IsNullOrWhiteSpace(search) || LibraryProjectionService.MusicMatchesSearch(m, search))
                .OrderByDescending(m => m.Order));
        }

        public IEnumerable<Music> GetArtistMusicFromMem(string artist, string search = null)
        {
            var query = AppViewModel.SongsSource.AsValueEnumerable();
            if (artist is not null)
            {
                if (!string.IsNullOrEmpty(search))
                {
                    return query.Where(m => ArtistHelper.IsMusicByArtist(m, artist))
                        .Where(m =>
                        m.Title is not null && m.Title.ToLower().Contains(search.ToLower()) ||
                        m.Album is not null && m.Album.ToLower().Contains(search.ToLower())
                    ).OrderBy(m => m.Album).ToImmutableList();
                }
                else
                {
                    return query.Where(m => ArtistHelper.IsMusicByArtist(m, artist))
                         .OrderBy(m => m.Album).ToImmutableList();
                }
            }
            return query.OrderBy(m => m.Album).ToImmutableList();
        }

        public IEnumerable<Music> GetFolderMusicFromMem(string folder, string search = null)
        {
            var query = AppViewModel.SongsSource.AsValueEnumerable();
            if (folder is not null)
            {
                if (!string.IsNullOrEmpty(search))
                {
                    return query.Where(m =>
                        m.Title is not null && m.Title.ToLower().Contains(search.ToLower()) ||
                        m.Album is not null && m.Album.ToLower().Contains(search.ToLower()) ||
                        m.Author is not null && m.Author.ToLower().Contains(search.ToLower())
                    ).Where(m => m.LastLevelFolderPath is not null && m.LastLevelFolderPath.ToLower().Equals(folder.ToLower()))
                    .OrderBy(m => m.LastLevelFolderPath).ToImmutableList();
                }
                else
                {
                    return query.Where(m => m.LastLevelFolderPath is not null && m.LastLevelFolderPath.ToLower().Equals(folder.ToLower()))
                         .OrderBy(m => m.LastLevelFolderPath).ToImmutableList();
                }
            }
            return query.OrderBy(m => m.LastLevelFolderPath).ToImmutableList();
        }

        private void RestoreStartupPlayState(SavePlayState playState, bool isFirstTime)
        {
            if (playState.LastPlayedMusicId is null && AppViewModel.SongsSource.Count > 0)
            {
                playState.LastPlayedMusicId = AppViewModel.SongsSource[0].Id;
            }
            AppViewModel.State.Queue.RestoreEntries(playState.QueueEntryIds, playState.QueueOrderIds,
                playState.QueueMusicIds, playState.CurrentQueueEntryId, playState.QueueRequestedVersionIds,
                playState.QueueSourceScopes, legacyExact: playState.SchemaVersion == 0, playlistEntries: playState.QueuePlaylistEntryIds,
                restoreRandomOrder: AppViewModel.CurrentPlayMode == playState.PlayMode);
            AppViewModel.CurrentPlayingMusic = LoadCurrentPlayingMusic(playState.LastPlayedMusicId);
            if (isFirstTime)
            {
                _ = WritePlayStateToJson(playState);
            }
        }

        public void LoadWindowAndBrowseState()
        {
            string path = PlayStatePath;
            _playStateIoGate.Wait();
            try
            {
                _currentPlayState = File.Exists(path)
                    ? JsonSerializer.Deserialize(File.ReadAllText(path), PlayStateJsonContext.Default.SavePlayState) ?? new SavePlayState()
                    : new SavePlayState();
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, $"PlayState.json 解析失败，隔离损坏文件后按空状态继续: {ex.Message}");
                TryPreserveCorruptFile(path);
                _currentPlayState = new SavePlayState();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "读取播放状态文件时出错: {Message}", ex.Message);
                _currentPlayState = new SavePlayState();
            }
            finally
            {
                _playStateIoGate.Release();
            }
            // 首窗控件交互前恢复偏好，后续队列恢复保留用户这期间调整的播放模式和音量。
            AppViewModel.CurrentPlayMode = _currentPlayState.PlayMode;
            AppViewModel.Volume = _currentPlayState.Volume;
            AppViewModel.TempVolume = _currentPlayState.Volume;
            // 首次导航和缓存曲库发布都应使用已保存排序，避免显示默认顺序后再重排。
            AppViewModel.SelectedSortOption = AppViewModel.SortOptions.AsValueEnumerable().FirstOrDefault(item => item.Tag == _currentPlayState.SortOrder)
                ?? AppViewModel.SortOptions.AsValueEnumerable().FirstOrDefault() ?? new SortOption("DefaultOrder", "SortOrderDefault");
        }

        public async Task GetEqualizerSettingsAsync()
        {
            var equalizerSettings = await GetEqualizer();
            if (equalizerSettings is null)
            {
                equalizerSettings = new SaveEqualizer();
                await InsertEqualizer(equalizerSettings);
            }
            if (equalizerSettings is not null)
            {
                AppSettings.IsEqualizerEnabled = equalizerSettings.IsEqualizerEnabled;
                AppSettings.EqualizerPreset = equalizerSettings.EqualizerPreset;
                // 只认 EqPreset v1 结构；旧版频段字典数据不迁移，直接重置为默认增益
                var preset = EqualizerHelper.Parse(equalizerSettings.EqualizerStr, equalizerSettings.EqualizerPreset)
                             ?? EqualizerHelper.Normalize(null);
                AppSettings.EqualizerBands = preset.Bands.ToArray();
                AppSettings.EqualizerStr = EqualizerHelper.Serialize(preset);
            }
        }

        internal async Task GetSettingsAsync(Task<PreparedStartupSettings?> preparation, CancellationToken token)
        {
            var prepared = await preparation;
            token.ThrowIfCancellationRequested();
            var settings = await GetSettings(prepared);
            if (settings is null)
            {
                settings = new SaveSettings
                {
                    MusicCoverCache = Path.Combine(ApplicationData.Current.LocalFolder.Path, "MusicCoverCache")
                };
                await InsertSettings(settings);
            }
            _currentSettings = settings;
            if (settings is not null)
            {
                var audio = await LoadAudioPreferencesAsync(settings);
                AppSettings.Dsp = DspQuickPreset.UpgradeRadioPreset(audio.Dsp, audio.SceneEqualizer);
                AppSettings.SceneEqualizer = audio.SceneEqualizer;
                _audioCorrectionStore = new BassPlayerIpc.Shared.AudioCorrectionStore(Path.Combine(Path.GetDirectoryName(SettingsPath)!, "AudioCorrections.json"));
                try
                {
                    if (_settingsReadFailed && !File.Exists(Path.Combine(Path.GetDirectoryName(SettingsPath)!, "AudioCorrections.json")))
                        throw new IOException("Cannot migrate corrections from unreadable settings.");
                    AppSettings.DeviceCorrections = await Task.Run(() => _audioCorrectionStore.LoadAsync(settings.DeviceCorrections));
                    if (_audioCorrectionStore.ResetToDefaults)
                        _logger.LogWarning("AudioCorrections.json 已损坏，已隔离原文件并恢复默认设备校正设置");
                    _correctionsMigrated = true;
                }
                catch (Exception ex) { _logger.LogError(ex, "Audio correction configuration could not be loaded; writes remain disabled."); }
                AppSettings.OutputMode = audio.OutputMode;
                AppSettings.DeviceName = string.IsNullOrEmpty(audio.DeviceFriendlyName) ? ToolUtils.GetString("DefaultDevice") : audio.DeviceFriendlyName;
                AppSettings.BassOutputDeviceId = audio.BassOutputDeviceId;
                AppSettings.WasapiEndpointId = audio.WasapiEndpointId;
                AppSettings.BassASIODeviceId = audio.BassASIODeviceId;
                AppViewModel.DefaultEntryComboBoxTag = settings.DefaultEntry;
                AppViewModel.DefaultPlayListComboBoxTag = settings.DefaultPlayList == "folder" ? "song" : settings.DefaultPlayList;
                if (settings.DefaultEntry == "MusicBrowse" && settings.DefaultPlayList == "folder")
                    AppViewModel.DefaultEntryComboBoxTag = "Folders";
                AppViewModel.Latency = audio.Latency;
                AppViewModel.BackdropType = settings.AppStyle;
                AppViewModel.WindowBackgroundImagePath = settings.WindowBackgroundImagePath;
                AppViewModel.WindowBackgroundBlurAmount = settings.WindowBackgroundBlurAmount;
                AppViewModel.ThemeType = settings.AppTheme;
                AppViewModel.IsRunningBackend = settings.IsRunningBackend;
                // 新版本按宿主模式分别保存自动隐藏；旧版本只有一个总开关，首次读取时同时迁移到两个模式。
                AppSettings.AutoHideDesktopLyricsOnPlayingDetail = settings.AutoHideDesktopLyricsOnPlayingDetail;
                AppSettings.AutoHideDesktopLyricsFloatingOnPlayingDetail =
                    settings.AutoHideDesktopLyricsFloatingOnPlayingDetail ?? settings.AutoHideDesktopLyricsOnPlayingDetail;
                AppSettings.AutoHideDesktopLyricsTaskbarOnPlayingDetail =
                    settings.AutoHideDesktopLyricsTaskbarOnPlayingDetail ?? settings.AutoHideDesktopLyricsOnPlayingDetail;
                AppSettings.IsDesktopLyricsEnabled = settings.IsDesktopLyricsEnabled;
                AppSettings.IsDesktopLyricsLocked = settings.IsDesktopLyricsLocked;
                AppSettings.IsDesktopLyricsKaraokeEnabled = settings.IsDesktopLyricsKaraokeEnabled;
                AppSettings.DesktopLyricsMode = settings.DesktopLyricsMode;
                AppSettings.DesktopLyricsFontSize = settings.DesktopLyricsFontSize;
                AppSettings.DesktopLyricsTaskbarLyricsWidth = settings.DesktopLyricsTaskbarLyricsWidth;
                AppSettings.DesktopLyricsFontFamily = settings.DesktopLyricsFontFamily;
                AppSettings.DesktopLyricsColorRgb = settings.DesktopLyricsColorRgb;
                AppSettings.IsDesktopLyricsCustomColorEnabled = settings.IsDesktopLyricsCustomColorEnabled;
                AppSettings.IsDesktopLyricsTranslationEnabled = settings.IsDesktopLyricsTranslationEnabled;
                AppSettings.IsDesktopLyricsPronunciationEnabled = settings.IsDesktopLyricsPronunciationEnabled;
                AppSettings.DesktopLyricsFontWeight = settings.DesktopLyricsFontWeight;
                AppSettings.LyricsFontWeight = settings.LyricsFontWeight;
                AppViewModel.IsAutoLyricsEnabled = settings.IsAutoLyricsEnabled;
                AppSettings.IsLyricsTranslationEnabled = settings.IsLyricsTranslationEnabled;
                AppSettings.IsLyricsPronunciationEnabled = settings.IsLyricsPronunciationEnabled;
                AppSettings.IsMandarinPronunciationEnabled = settings.IsMandarinPronunciationEnabled;
                AppSettings.IsCantonesePronunciationEnabled = settings.IsCantonesePronunciationEnabled;
                AppSettings.IsJapanesePronunciationEnabled = settings.IsJapanesePronunciationEnabled;
                AppSettings.IsKoreanPronunciationEnabled = settings.IsKoreanPronunciationEnabled;
                AppViewModel.IsLyricsTranslationEnabled = settings.IsLyricsTranslationEnabled;
                AppViewModel.IsLyricsPronunciationEnabled = settings.IsLyricsPronunciationEnabled;
                AppViewModel.IsMandarinPronunciationEnabled = settings.IsMandarinPronunciationEnabled;
                AppViewModel.IsCantonesePronunciationEnabled = settings.IsCantonesePronunciationEnabled;
                AppViewModel.IsJapanesePronunciationEnabled = settings.IsJapanesePronunciationEnabled;
                AppViewModel.IsKoreanPronunciationEnabled = settings.IsKoreanPronunciationEnabled;
                AppViewModel.State.Preferences.LocalLyricsFormatOrder = WinUIMusicPlayer.Services.Lyrics.LyricsFilePolicy.NormalizeOrder(settings.LocalLyricsFormatOrder);
                AppViewModel.State.Preferences.LyricsSourceOrder = LyricsSourcePriority.NormalizeOrder(settings.LyricsSourceOrder, settings.PreferDatabaseLyrics);
                AppViewModel.IsAutoCoverEnabled = settings.IsAutoCoverEnabled;
                AppViewModel.DsdGain = audio.DsdGain;
                AppViewModel.DsdPcmFreq = audio.DsdPcmFreq;
                AppViewModel.CoverSize = settings.CoverSize;
                AppViewModel.IsFluidBackgroundEnabled = settings.IsFluidBackgroundEnabled;
                AppViewModel.PlaybackHdrReferenceWhiteNits = settings.PlaybackHdrReferenceWhiteNits;
                AppViewModel.PlaybackHdrPeakNits = settings.PlaybackHdrPeakNits;
                AppViewModel.PlaybackSpectrum.Options = settings.PlaybackSpectrum;
                AppViewModel.PlaybackHdrEnabled = settings.PlaybackHdrEnabled;
                AppViewModel.BackgroundShader = (AnimatedWin2dControls.BackgroundShaderMode)settings.BackgroundShader;
                AppViewModel.IsFogEffectEnabled = settings.IsFogEffectEnabled;
                AppViewModel.IsSnowEffectEnabled = settings.IsSnowEffectEnabled;
                AppViewModel.IsRaindropEffectEnabled = settings.IsRaindropEffectEnabled;
                AppViewModel.IsFolderWatchEnabled = settings.IsFolderWatchEnabled;
                AppViewModel.IsCustomAppSize = settings.IsCustomAppSize;
                AppViewModel.AppWidth = settings.AppWidth;
                AppViewModel.AppHeight = settings.AppHeight;
                AppViewModel.FontFamilyList = new ObservableCollection<FontInfo>(ToolUtils.GetSystemFontsInternal());
                AppViewModel.ApplicationFontFamily = ToolUtils.ResolveFont(AppViewModel.FontFamilyList, settings.ApplicationFont);
                AppViewModel.FontFamily = ToolUtils.ResolveFont(AppViewModel.FontFamilyList, settings.GlobalFont);
                AppViewModel.UseIndependentLyricsFont = settings.UseIndependentLyricsFont;
                AppViewModel.DesktopLyricsFontSize = settings.DesktopLyricsFontSize;
                AppViewModel.DesktopLyricsTaskbarLyricsWidth = settings.DesktopLyricsTaskbarLyricsWidth;
                AppViewModel.UseIndependentDesktopLyricsFont = settings.UseIndependentDesktopLyricsFont;
                AppViewModel.DesktopLyricsFontFamily = ToolUtils.ResolveFont(AppViewModel.FontFamilyList, settings.DesktopLyricsFontFamily);
                AppViewModel.DesktopLyricsColor = Color.FromArgb(0xFF,
                    (byte)((settings.DesktopLyricsColorRgb >> 16) & 0xFF),
                    (byte)((settings.DesktopLyricsColorRgb >> 8) & 0xFF),
                    (byte)(settings.DesktopLyricsColorRgb & 0xFF));
                AppViewModel.IsDesktopLyricsCustomColorEnabled = settings.IsDesktopLyricsCustomColorEnabled;
                AppViewModel.IsDesktopLyricsKaraokeEnabled = settings.IsDesktopLyricsKaraokeEnabled;
                AppViewModel.IsDesktopLyricsTranslationEnabled = settings.IsDesktopLyricsTranslationEnabled;
                AppViewModel.IsDesktopLyricsPronunciationEnabled = settings.IsDesktopLyricsPronunciationEnabled;
                AppViewModel.IsDesktopLyricsGlowEnabled = settings.IsDesktopLyricsGlowEnabled;
                AppViewModel.IsDesktopLyricsCharFloatEnabled = settings.IsDesktopLyricsCharFloatEnabled;
                AppViewModel.IsDesktopLyricsCharScaleEnabled = settings.IsDesktopLyricsCharScaleEnabled;
                AppViewModel.DesktopLyricsLongSyllableThreshold = settings.DesktopLyricsLongSyllableThreshold;
                AppViewModel.DesktopLyricsGlowAmount = settings.DesktopLyricsGlowAmount;
                AppViewModel.DesktopLyricsCharFloatAmount = settings.DesktopLyricsCharFloatAmount;
                AppViewModel.DesktopLyricsCharScaleAmount = settings.DesktopLyricsCharScaleAmount;
                AppViewModel.DesktopLyricsShadowAmount = settings.DesktopLyricsShadowAmount;
                AppViewModel.DesktopLyricsFontWeight = settings.DesktopLyricsFontWeight;
                AppViewModel.LyricsFontWeight = settings.LyricsFontWeight;
                AppViewModel.CustomOpacity = settings.CustomAcrylicOpacity;
                AppViewModel.CustomColor = Color.FromArgb(
                    (byte)((settings.CustomColorArgb >> 24) & 0xFF),
                    (byte)((settings.CustomColorArgb >> 16) & 0xFF),
                    (byte)((settings.CustomColorArgb >> 8) & 0xFF),
                    (byte)(settings.CustomColorArgb & 0xFF));
                AppViewModel.IsCustomLyricsColorEnabled = settings.IsCustomLyricsColorEnabled;
                AppViewModel.LyricsCustomColor = Color.FromArgb(0xFF,
                    (byte)((settings.LyricsCustomColorRgb >> 16) & 0xFF),
                    (byte)((settings.LyricsCustomColorRgb >> 8) & 0xFF),
                    (byte)(settings.LyricsCustomColorRgb & 0xFF));
                AppViewModel.IsUpdateBackDrop = settings.IsUpdateBackDrop;
                AppViewModel.LyricsAlignment = settings.LyricsAlignment;
                AppViewModel.LyricsMargin = new Thickness(settings.LyricsMargin, 0, settings.LyricsMargin, 0);
                AppViewModel.GlobalFontSize = settings.GlobalFontSize;
                AppViewModel.IsGlobalFontSizeEnabled = settings.IsGlobalFontSizeEnabled;
                AppViewModel.MusicCoverCache = string.IsNullOrEmpty(settings.MusicCoverCache) ? Path.Combine(ApplicationData.Current.LocalFolder.Path, "MusicCoverCache") : settings.MusicCoverCache;
                AppViewModel.SpectralEnhancement = (int)audio.SpectralEnhancement;
                AppViewModel.RestoreOutputPreferences(audio);
                AppViewModel.AtmosEndpointId = audio.AtmosEndpointId ?? "";
                AppViewModel.IsFadeEnabled = audio.IsFadeEnabled;
                AppViewModel.IsLyricsEdgeFeatheringEffectEnabled = settings.IsLyricsEdgeFeatheringEffectEnabled;
                AppViewModel.IsFanLyricsEnabled = settings.IsFanLyricsEnabled;
                AppViewModel.FanLyricsAngle = settings.FanLyricsAngle;
                AppViewModel.Is3DLyricsEnabled = settings.Is3DLyricsEnabled;
                AppViewModel.IsAuto3DLyricsEnabled = settings.IsAuto3DLyricsEnabled;
                AppViewModel.Lyrics3DXAngle = settings.Lyrics3DXAngle;
                AppViewModel.Lyrics3DYAngle = settings.Lyrics3DYAngle;
                AppViewModel.Lyrics3DZAngle = settings.Lyrics3DZAngle;
                AppViewModel.Lyrics3DDepth = settings.Lyrics3DDepth;
                AppViewModel.WordByWordEffectMode = settings.WordByWordEffectMode;
                AppViewModel.LyricsBlurAmount = settings.LyricsBlurAmount;
                AppViewModel.UseImageDominantTheme = settings.UseImageDominantTheme;
                AppViewModel.EnableLightWave = settings.EnableLightWave;
                AppViewModel.PaletteAlgorithm = (AnimatedWin2dControls.Impressionist.PaletteAlgorithm)settings.PaletteAlgorithm;
                AppViewModel.Win2dTextEffectType = AppViewModel.TextEffectItems.AsValueEnumerable().FirstOrDefault(t => t.Value == settings.Win2dTextEffectType) ?? AppViewModel.TextEffectItems[0];
                AppViewModel.CharFloatAmount = settings.CharFloatAmount;
                AppViewModel.CharScaleAmount = settings.CharScaleAmount;
                AppViewModel.GlowAmount = settings.GlowAmount;
                AppViewModel.LongSyllableThreshold = settings.LongSyllableThreshold;
                AppViewModel.PlayingLineTopOffsetPercent = settings.PlayingLineTopOffsetPercent;
                AppViewModel.TranslatedOpacityPercent = settings.TranslatedOpacityPercent;
                AppViewModel.UnplayedOpacityPercent = settings.UnplayedOpacityPercent;
                AppViewModel.TargetFrameRate = settings.TargetFrameRate;
                AppViewModel.ScrollEasingType = settings.ScrollEasingType;
                AppViewModel.ScrollEasingMode = settings.ScrollEasingMode;
                AppViewModel.PlayOrPauseShortcut = settings.PlayOrPauseShortcut;
                AppViewModel.NextSongShortcut = settings.NextSongShortcut;
                AppViewModel.PreviousSongShortcut = settings.PreviousSongShortcut;
                AppViewModel.VolumeUpShortcut = settings.VolumeUpShortcut;
                AppViewModel.VolumeDownShortcut = settings.VolumeDownShortcut;
                AppViewModel.TogglePlayingDetailShortcut = settings.TogglePlayingDetailShortcut;
                AppViewModel.BackShortcut = settings.BackShortcut;
                AppViewModel.ShowWindowShortcut = settings.ShowWindowShortcut;
                AppViewModel.ToggleFullScreenShortcut = settings.ToggleFullScreenShortcut;
                AppViewModel.ToggleDesktopLyricsShortcut = settings.ToggleDesktopLyricsShortcut;
                AppViewModel.ToggleDesktopLyricsLockShortcut = settings.ToggleDesktopLyricsLockShortcut;
                AppViewModel.ToggleDesktopLyricsKaraokeShortcut = settings.ToggleDesktopLyricsKaraokeShortcut;
                AppViewModel.ResetDesktopLyricsShortcut = settings.ResetDesktopLyricsShortcut;
                AppSettings.EnableGlobalHotKey = settings.EnableGlobalHotKey;
                AppViewModel.EnableGlobalHotKey = settings.EnableGlobalHotKey;
                AppViewModel.ArtistSplitSymbols = settings.ArtistSplitSymbols;
                AppViewModel.PlayingDetailAlignment = settings.PlayingDetailAlignment;
                AppViewModel.UsePlayingDetailAlignmentInPortrait = settings.UsePlayingDetailAlignmentInPortrait;
                AppViewModel.IsMusicInfoVisible = settings.IsMusicInfoVisible;
                AppViewModel.ShowAudioQualityBadges = settings.ShowAudioQualityBadges;
                LoadSettingsToAppViewModel();
                if ((_audioSettingsMigrated && settings.HasLegacyAudioPreferences())
                    || (_correctionsMigrated && settings.DeviceCorrections != null))
                {
                    var migrated = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(settings,
                        SettingsJsonContext.Default.SaveSettings), SettingsJsonContext.Default.SaveSettings)!;
                    if (_audioSettingsMigrated) migrated.ClearLegacyAudioPreferences();
                    if (_correctionsMigrated) migrated.DeviceCorrections = null;
                    await WriteSettingsToJson(migrated);
                }
            }
        }

        private void LoadSettingsToAppViewModel()
        {
            if (AppViewModel.BackdropType != "CustomAcrylicStyle")
            {
                AppViewModel.IsColorPickerVisible = false;
            }
            else
            {
                AppViewModel.IsColorPickerVisible = true;
            }
            AppViewModel.Version = $"{Windows.ApplicationModel.Package.Current.Id.Version.Major}.{Windows.ApplicationModel.Package.Current.Id.Version.Minor}.{Windows.ApplicationModel.Package.Current.Id.Version.Build}.{Windows.ApplicationModel.Package.Current.Id.Version.Revision}";
            _ = AppViewModel.GetWasapiDeviceAsync(restoreSavedDevice: true);
        }

        private Task? _lastSettingsWrite;
        private Task _observedSettingsWrite = Task.CompletedTask;
        private Func<Task>? _saveOnUi;
        private Func<Task>? _saveStrictOnUi;
        private Task SaveOnUi() => SaveSettingAsync();
        private Task SaveStrictOnUi() => SaveSettingAsync(throwOnError: true);

        public Task SaveSettingAsync(bool throwOnError = false)
        {
            var dispatcher = App.MainWindow?.DispatcherQueue;
            if (dispatcher is not null && !dispatcher.HasThreadAccess)
                return dispatcher.EnqueueAsync(throwOnError
                    ? _saveStrictOnUi ??= SaveStrictOnUi
                    : _saveOnUi ??= SaveOnUi);
            _settingsSaveQueue ??= new SettingsSaveQueue(WriteCurrentSettingsAsync);
            var pending = _settingsSaveQueue.RequestAsync();
            // 同一写入批次共用异常观察任务，不让每次滑块变化挂起一个 async 状态机。
            if (!ReferenceEquals(pending, _lastSettingsWrite))
            {
                _lastSettingsWrite = pending;
                _observedSettingsWrite = ObserveSettingsWriteAsync(pending);
            }
            return throwOnError ? pending : _observedSettingsWrite;
        }

        private async Task ObserveSettingsWriteAsync(Task pending)
        {
            try { await pending; }
            catch (Exception ex) { _logger.LogError(ex, "保存设置失败"); }
        }

        /// <summary>包含尚未触发的样式防抖值，在释放 UI 状态前等待最终写盘。</summary>
        public Task FlushSettingsAsync() => SaveSettingAsync(throwOnError: true);

        private async Task WriteCurrentSettingsAsync()
        {
            // 以最后一次已知的磁盘状态为基底合并写盘：未被当前快照适配器覆盖的字段
            // 不会被默认值冲掉；快照构建的异常也不再静默吞掉（此前 fire-and-forget 会丢掉整次保存）。
            SaveSettings baseline = _currentSettings ?? await GetSettings();
            var capture = _settingsCapture ?? throw new InvalidOperationException("Settings capture is not attached.");
            SaveSettings merged = capture.CaptureGeneral(baseline, _audioSettingsMigrated, _correctionsMigrated);
            var audio = capture.CaptureAudio();
            // 在 UI 调用顺序上排队，再派发后台任务，防止线程池调度反转保存顺序。
            await _settingsSaveGate.WaitAsync();
            try
            {
                if (_audioSettingsMigrated)
                    await Task.Run(() => _audioSettingsStore!.SaveAsync(audio));
                await WriteSettingsToJson(merged);
            }
            finally { _settingsSaveGate.Release(); }
        }


        public async Task SaveEqualizerSettingAsync()
        {
            SaveEqualizer equalizerSettings = await GetEqualizer();
            // 必须取 AppSettings.EqualizerStr（当前状态），传入旧行值会导致增益永远写不进去
            SaveEqualizer newEqualizer = SaveEqualizeSettings(new SaveEqualizer());
            if (equalizerSettings is null)
            {
                await InsertEqualizer(newEqualizer);
            }
            else
            {
                newEqualizer.Id = equalizerSettings.Id;
                await UpdateEqualizer(newEqualizer);
            }
        }

        private SaveEqualizer SaveEqualizeSettings(SaveEqualizer newEqualizer, string equalizerStr = null)
        {
            newEqualizer.EqualizerStr = equalizerStr ?? AppSettings.EqualizerStr;
            newEqualizer.IsEqualizerEnabled = AppSettings.IsEqualizerEnabled;
            newEqualizer.EqualizerPreset = AppSettings.EqualizerPreset;
            return newEqualizer;
        }

        public async Task RemoveMusic(int musicId)
        {
            try
            {
                // 磁盘删除只改变版本可用性，歌词、收藏、歌单和历史仍可恢复。
                await _dbConnection.ExecuteAsync("UPDATE Music SET IsMissing=1 WHERE Id=?", musicId);
                await PublishVersionStateAsync(musicId);
            }
            catch (Exception e)
            {
                _logger.LogError(e, $"RemoveMusic 删除音乐时出错: {e.Message}");
            }
        }

        public async Task AddToFavourite(Music music)
        {
            // Capture before the first await: the UI may immediately toggle this same model again.
            var change = new LastFmFavoriteChange(music.Id,
                new(music.Title?.Trim() ?? "", music.Author?.Trim() ?? "", "", 0), music.IsFavorite, music.Order);
            try
            {
                // The library connection is ready before Last.fm starts. Resolve only at this legacy
                // command boundary, avoiding a constructor cycle with the borrowed library store.
                await App.Services.GetRequiredService<LastFmService>().SaveFavoriteAsync(change);
                RemoteSyncDataChanged?.Invoke();
                await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                {
                    if (!AppViewModel.CanPublishState || music.IsFavorite != change.Loved || music.Order != change.Order) return;
                    foreach (var version in AppViewModel.FindVersions(music.SongId))
                    { version.IsFavorite = change.Loved; version.Order = change.Order; }
                    AppViewModel.NotifyIdIndexChanged();
                    AppViewModel.NotifySharedFavoriteChanged();
                    AppViewModel.RefreshAllViews();
                });
                PublishRecommendationPreferencesChanged();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "保存本地收藏及 Last.fm 待上报操作失败");
            }
        }

        public Music? LoadCurrentPlayingMusic(int? lastPlayedMusicId)
        {
            var saved = lastPlayedMusicId is int id ? AppViewModel.FindById(id) : null;
            var queue = AppViewModel.State.Queue;
            if (saved is { IsMissing: false } || queue.CurrentEntryId == 0 || queue.RequestedVersion(queue.CurrentEntryId) > 0)
                return saved;
            // 实际播放文件可能在上次退出前被移除；普通出现项已持久化同组的可用版本。
            for (int i = 0; i < queue.Playing.Count; i++)
                if (queue.EntryIdAt(i) == queue.CurrentEntryId) return queue.Playing[i];
            return saved;
        }

        public async Task SavePlayStateAsync(SavePlayState playState, IEnumerable<Music> currentPlayingList)
        {
            try
            {
                await _dbConnection.DeleteAllAsync<LastPlayListState>().ConfigureAwait(false);
                var musicIds = string.Join(',', currentPlayingList.AsValueEnumerable().Select(m => m.Id).ToArray());
                await _dbConnection.InsertAsync(new LastPlayListState { PlayListMusicIds = musicIds }).ConfigureAwait(false);

                await WritePlayStateToJson(playState);
                _currentPlayState = playState;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"SavePlayStateAsync 异步保存播放状态时出错: {ex.Message}");
            }
        }

        public void WritePlayStateJsonSync()
        {
            if (_currentPlayState == null) return;
            _playStateIoGate.Wait();
            try
            {
                string json = JsonSerializer.Serialize(_currentPlayState, PlayStateJsonContext.Default.SavePlayState);
                File.WriteAllText(PlayStatePath, json);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"WritePlayStateJsonSync 写入播放状态 JSON 时出错: {ex.Message}");
            }
            finally
            {
                _playStateIoGate.Release();
            }
        }

        public async Task<List<StorageFile>> GetAllFilesInFolderAndSubfolders(StorageFolder folder)
        {
            var allFiles = new List<StorageFile>();

            try
            {
                var currentFiles = await folder.GetFilesAsync();
                allFiles.AddRange(currentFiles);
                var subFolders = await folder.GetFoldersAsync();
                foreach (var subFolder in subFolders)
                {
                    var subFolderFiles = await GetAllFilesInFolderAndSubfolders(subFolder);
                    allFiles.AddRange(subFolderFiles);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetAllFilesInFolderAndSubfolders 获取文件时出错: {ex.Message}");
            }

            return allFiles;
        }

        public async Task<List<UsbDeviceMusic>> GetUsbDeviceMusics(string uniqueDeviceId)
        {
            return await _dbConnection.Table<UsbDeviceMusic>().Where(m => m.UniqueDeviceId == uniqueDeviceId).ToListAsync();
        }

        public async Task<List<UsbDeviceMusic>> RescanUsbDeviceFolderByPath(List<UsbDeviceMusic> usbDeviceMusics, string uniqueDeviceId, string folderPath, bool isSingleFolder = false)
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(folderPath);
            List<StorageFile> files;
            List<UsbDeviceMusic> musicFilesInFolder;

            if (isSingleFolder)
            {
                var currentFiles = await folder.GetFilesAsync();
                files = [.. currentFiles];
                musicFilesInFolder = usbDeviceMusics.AsValueEnumerable().Where(m => Path.GetDirectoryName(m.Path) == folderPath).ToList();
            }
            else
            {
                files = await GetAllFilesInFolderAndSubfolders(folder);
                musicFilesInFolder = usbDeviceMusics.AsValueEnumerable()
                   .Where(m => m.Path.Contains(folderPath)).ToList();
            }

            // 优化24: 用 HashSet 而非逐步 Add，构造时一次性去重
            var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                try
                {
                    if (ToolUtils.IsMusicFile(file.FileType))
                    {
                        filePaths.Add(file.Path);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"RescanUsbDeviceFolderByPath 添加文件路径时出错: {ex.Message}");
                }
            }

            var toDelete = new List<UsbDeviceMusic>();
            foreach (var newMusic in musicFilesInFolder)
            {
                if (!filePaths.Contains(newMusic.Path))
                {
                    toDelete.Add(newMusic);
                }
                else
                {
                    filePaths.Remove(newMusic.Path);
                }
            }

            foreach (var music in toDelete)
            {
                await _dbConnection.DeleteAsync(music);
                musicFilesInFolder.Remove(music);
            }

            // 优化25: 并行获取文件信息后批量 InsertAllAsync，减少 N 次数据库往返为 1 次
            var usbDeviceMusicIndexByPath = new HashSet<string>(
                usbDeviceMusics.Select(m => m.Path), StringComparer.OrdinalIgnoreCase);

            var newPathList = filePaths
                .Where(p => !usbDeviceMusicIndexByPath.Contains(p))
                .ToList();

            var fetchTasks = newPathList.Select(async path =>
            {
                StorageFile storageFile = await StorageFile.GetFileFromPathAsync(path);
                return addFolderService.GetUsbDeviceMusicInfo(storageFile, folder.Path, uniqueDeviceId);
            });
            var fetchResults = await Task.WhenAll(fetchTasks);
            var usbDeviceMusicsInsertList = fetchResults.Where(r => r is not null).ToList();

            if (usbDeviceMusicsInsertList.Count > 0)
            {
                await _dbConnection.InsertAllAsync(usbDeviceMusicsInsertList);
            }

            return usbDeviceMusicsInsertList;
        }

        public Task ScanUsbDeviceAsync(string drivePath, string uniqueDeviceId)
            => Task.Run(() => ScanUsbDeviceAsync(new UsbStorageDevice { Path = drivePath, UniqueId = uniqueDeviceId }, CancellationToken.None));

        private static List<string> EnumerateMusicFilesInDirectory(string folderPath)
        {
            var paths = new List<string>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folderPath, "*", SearchOption.TopDirectoryOnly))
                {
                    if (HasMusicExtension(file))
                        paths.Add(file);
                }
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException)
            {
            }
            return paths;
        }

        public async Task<string?> GetRecordedVersionAsync()
        {
            string path = VersionRecordPath;
            if (!File.Exists(path))
                return null;
            await _versionRecordIoGate.WaitAsync();
            try
            {
                string json = await File.ReadAllTextAsync(path);
                var record = JsonSerializer.Deserialize(json, VersionJsonContext.Default.VersionRecord);
                return record?.Version;
            }
            catch (JsonException ex)
            {
                // 损坏文件留底后按未记录处理：最坏情况只是更新日志弹窗多弹一次
                _logger.LogError(ex, $"VersionRecord.json 解析失败，隔离损坏文件后按未记录继续: {ex.Message}");
                TryPreserveCorruptFile(path);
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"GetRecordedVersionAsync 读取版本记录时出错: {ex.Message}");
                return null;
            }
            finally
            {
                _versionRecordIoGate.Release();
            }
        }

        public async Task SaveCurrentVersionAsync(string version)
        {
            await _versionRecordIoGate.WaitAsync();
            try
            {
                var record = new VersionRecord { Version = version };
                string json = JsonSerializer.Serialize(record, VersionJsonContext.Default.VersionRecord);
                await File.WriteAllTextAsync(VersionRecordPath, json);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"SaveCurrentVersionAsync 保存版本记录时出错: {ex.Message}");
            }
            finally
            {
                _versionRecordIoGate.Release();
            }
        }

        private static bool HasMusicExtension(string filePath)
            => MusicFileTypes.Contains(Path.GetExtension(filePath.AsSpan()));
    }
}

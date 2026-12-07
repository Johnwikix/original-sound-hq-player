using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    private readonly SemaphoreSlim _metadataGate = new(1, 1);
    private readonly SemaphoreSlim _metadataWriteAvailable = new(0, 1);
    private const int MetadataWriteBatchSize = 16;
    private const string MetadataWriteRetryOrder = "COALESCE(RetryAfterUtcTicks,0),Path COLLATE NOCASE";
    private const string MetadataWriteHeaders = "SELECT Path,MusicId,FileLength,FileLastWriteTicks,MetadataVersion,LyricsSchemaVersion,LastError,RetryCount FROM PendingMetadataWrite";

    internal static Task EnsurePendingMetadataRetryIndexAsync(SQLiteAsyncConnection db) => db.ExecuteAsync(
        "CREATE INDEX IF NOT EXISTS IX_PendingMetadataWrite_Retry ON PendingMetadataWrite(" + MetadataWriteRetryOrder + ")");

    /// <summary>Commit editor fields and lyrics together without overwriting playback-owned columns.</summary>
    public async Task SaveDetailsAsync(Music music, LyricsDocument document, long expectedRevision, CancellationToken token, bool lyricsChanged = true, int expectedOwnerId = 0, byte[]? cover = null)
    {
        int id = music.Id;
        string title = music.Title, author = music.Author, album = music.Album;
        var track = music.TrackNumber;
        var disk = music.DiskNumber;
        var year = music.Year;
        var updated = music.UpdateTime;
        var additional = music.AdditionalMetadataRead ? AdditionalMusicMetadata.From(music) : (AdditionalMusicMetadata?)null;
        long metadataRevision = music.MetadataRevision;
        string? coverPath = cover is null ? null : await SaveVersionCoverAsync(music.Id, cover, token);
        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            if (music.IsCueTrack) CueMetadataOverrides.Capture(db, db.Get<Music>(id), music);
            LyricsRepository.SaveInTransaction(db, id, document, expectedRevision, "User", lyricsChanged, expectedOwnerId);
            if (db.Execute("UPDATE Music SET TitleFromFileName=CASE WHEN Title IS ? THEN TitleFromFileName ELSE 0 END,Title=?,Author=?,Album=?,TrackNumber=?,DiskNumber=?,Year=?,UpdateTime=?,MetadataRevision=MetadataRevision+1 WHERE Id=? AND MetadataRevision=?",
                title, title, author, album, track, disk, year, updated, id, metadataRevision) != 1) throw new InvalidOperationException("MusicMetadataConflict");
            if (additional is { } tags) MusicMetadataStorage.Save(db, id, tags);
            if (coverPath is not null) db.Execute("UPDATE Music SET CoverOverridePath=?,ImageHash=? WHERE Id=?", coverPath, Path.GetFileNameWithoutExtension(coverPath), id);
        });
        music.MetadataRevision = metadataRevision + 1;
        if (coverPath is not null) { music.CoverOverridePath = coverPath; music.ImageHash = Path.GetFileNameWithoutExtension(coverPath); }
        await ApplyAutomaticSongLinksAsync([music]);
        await PublishLibraryChangesAsync();
    }

    /// <summary>持久化编辑快照，供后台在文件释放后写入；重复编辑替换旧任务。</summary>
    public async Task QueueMetadataWriteAsync(Music music, byte[]? cover, LyricsDocument document, long expectedRevision, CancellationToken token = default, bool lyricsChanged = true, int expectedOwnerId = 0)
    {
        if (music.IsRemote) throw new InvalidOperationException(ToolUtils.GetString("WebDavReadOnly"));
        if (!music.CanEditFile) throw new InvalidOperationException(ToolUtils.GetString("CueSharedSource"));
        var request = new PendingMetadataWrite
        {
            MusicId = music.Id,
            Path = Path.GetFullPath(music.Path), Title = music.Title, Album = music.Album,
            Author = music.Author, TrackNumber = music.TrackNumber, DiskNumber = music.DiskNumber,
            AlbumArtist = music.AlbumArtist, Genre = music.Genre, Composer = music.Composer, Lyricist = music.Lyricist, Conductor = music.Conductor, CatalogNumber = music.CatalogNumber,
            MetadataVersion = music.AdditionalMetadataRead ? 1 : 0,
            Year = music.Year, Cover = cover is null ? null : (byte[])cover.Clone(),
            Lyrics = document.Original.Content, LyricsFormat = document.Original.Format, TranslationLrc = document.TranslationLrc,
            PronunciationLrc = document.PronunciationLrc, LyricsSchemaVersion = 2
        };
        int musicId = music.Id;
        long metadataRevision = music.MetadataRevision;
        var updated = music.UpdateTime;
        if (!lyricsChanged && !string.IsNullOrWhiteSpace(document.Original.Content))
            request.PreserveFileLyrics = await Task.Run(() => !new LyricsParser().HasLyrics(document, token), token);
        await _metadataGate.WaitAsync(token);
        try
        {
            // 上一次写回可能在等待门闩期间修改过文件；在同一门闩内读取本次基线。
            (request.FileLength, request.FileLastWriteTicks) = await Task.Run(() =>
            {
                var file = new FileInfo(request.Path);
                if (!file.Exists) throw new FileNotFoundException(ToolUtils.GetString("SongVersionsFileChanged"), request.Path);
                return (file.Length, file.LastWriteTimeUtc.Ticks);
            }, token);
            string? coverPath = request.Cover is null ? null : await SaveVersionCoverAsync(musicId, request.Cover, token);
            await _dbConnection.RunInTransactionAsync(db =>
            {
                token.ThrowIfCancellationRequested();
                LyricsRepository.SaveInTransaction(db, musicId, document, expectedRevision, "User", lyricsChanged, expectedOwnerId);
                if (db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM Music WHERE Path=? COLLATE NOCASE AND (IsCueContainer=1 OR (CueTrackNo>0 AND IsMissing=0 AND IsDetached=0)))", request.Path) != 0)
                    throw new InvalidOperationException(ToolUtils.GetString("CueSharedSource"));
                var previous = request.Cover is null || request.MetadataVersion == 0
                    ? db.FindWithQuery<PendingMetadataWrite>("""
                        SELECT MusicId,FileLength,FileLastWriteTicks,MetadataVersion,AlbumArtist,Genre,Composer,Lyricist,Conductor,CatalogNumber
                        FROM PendingMetadataWrite WHERE Path=?
                        """, request.Path)
                    : null;
                if (request.Cover is null && previous is not null && previous.MusicId == request.MusicId &&
                    previous.FileLength == request.FileLength && previous.FileLastWriteTicks == request.FileLastWriteTicks)
                    request.Cover = db.ExecuteScalar<byte[]?>("SELECT Cover FROM PendingMetadataWrite WHERE Path=?", request.Path);
                // 未补读的窗口不能用空快照替换已经排队的新标签。
                if (request.MetadataVersion == 0 && previous is { MetadataVersion: 1 })
                {
                    request.MetadataVersion = 1;
                    request.AlbumArtist = previous.AlbumArtist;
                    request.Genre = previous.Genre;
                    request.Composer = previous.Composer;
                    request.Lyricist = previous.Lyricist;
                    request.Conductor = previous.Conductor;
                    request.CatalogNumber = previous.CatalogNumber;
                }
                db.InsertOrReplace(request);
                if (db.Execute("UPDATE Music SET TitleFromFileName=CASE WHEN Title IS ? THEN TitleFromFileName ELSE 0 END,Title=?,Author=?,Album=?,TrackNumber=?,DiskNumber=?,Year=?,UpdateTime=?,MetadataRevision=MetadataRevision+1 WHERE Id=? AND MetadataRevision=?",
                    request.Title, request.Title, request.Author, request.Album, request.TrackNumber, request.DiskNumber, request.Year, updated, musicId, metadataRevision) != 1)
                    throw new InvalidOperationException("MusicMetadataConflict");
                if (request.MetadataVersion == 1)
                    MusicMetadataStorage.Save(db, musicId, new(request.AlbumArtist, request.Genre, request.Composer, request.Lyricist, request.Conductor, request.CatalogNumber));
                if (coverPath is not null) db.Execute("UPDATE Music SET CoverOverridePath=?,ImageHash=? WHERE Id=?", coverPath, Path.GetFileNameWithoutExtension(coverPath), musicId);
            });
            WakeMetadataWriter();
            music.MetadataRevision = metadataRevision + 1;
            if (coverPath is not null) { music.CoverOverridePath = coverPath; music.ImageHash = Path.GetFileNameWithoutExtension(coverPath); }
        }
        finally { _metadataGate.Release(); }
        await ApplyAutomaticSongLinksAsync([music]);
        await PublishLibraryChangesAsync();
    }

    private async Task<string> SaveVersionCoverAsync(int musicId, byte[] bytes, CancellationToken token)
    {
        string root = Path.Combine(Path.GetDirectoryName(_dbConnection.DatabasePath)!, "VersionCovers");
        return await Task.Run(async () =>
        {
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, musicId + "-" + Convert.ToHexString(SHA256.HashData(bytes)) + ".bin");
            if (File.Exists(path)) return path;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, token);
                token.ThrowIfCancellationRequested();
                try { File.Move(temporary, path, false); }
                catch (IOException) when (File.Exists(path)) { }
                return path;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }, token);
    }

    // 生产者持有 _metadataGate，单个信号足以唤醒后台并重新读取已提交的队列。
    private void WakeMetadataWriter()
    {
        if (_metadataWriteAvailable.CurrentCount == 0) _metadataWriteAvailable.Release();
    }

    internal Task WaitForMetadataWritesAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        _metadataWriteAvailable.WaitAsync(delay, cancellationToken);

    internal async Task<TimeSpan> FlushDueMetadataWritesAsync(CancellationToken cancellationToken)
    {
        await _metadataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _metadataWriteAvailable.Wait(0);
            cancellationToken.ThrowIfCancellationRequested();
            var requests = await _dbConnection.QueryAsync<PendingMetadataWrite>(MetadataWriteHeaders +
                " WHERE COALESCE(RetryAfterUtcTicks,0)<=? ORDER BY " + MetadataWriteRetryOrder + " LIMIT ?",
                DateTime.UtcNow.Ticks, MetadataWriteBatchSize).ConfigureAwait(false);
            foreach (var request in requests)
                await WritePendingMetadataAsync(request, cancellationToken).ConfigureAwait(false);

            long next = await _dbConnection.ExecuteScalarAsync<long>("SELECT COALESCE((SELECT COALESCE(RetryAfterUtcTicks,0)" +
                " FROM PendingMetadataWrite ORDER BY " + MetadataWriteRetryOrder + " LIMIT 1), -1)").ConfigureAwait(false);
            return next < 0 ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromTicks(Math.Clamp(next - DateTime.UtcNow.Ticks, 0, TimeSpan.FromMinutes(5).Ticks));
        }
        finally { _metadataGate.Release(); }
    }

    /// <summary>立即尝试每项已排队的写入一次，忽略后台的重试间隔。</summary>
    public async Task FlushMetadataWritesAsync(CancellationToken cancellationToken)
    {
        string? after = null;
        while (true)
        {
            await _metadataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var requests = after is null
                    ? await _dbConnection.QueryAsync<PendingMetadataWrite>(MetadataWriteHeaders +
                        " ORDER BY Path COLLATE NOCASE LIMIT ?", MetadataWriteBatchSize).ConfigureAwait(false)
                    : await _dbConnection.QueryAsync<PendingMetadataWrite>(MetadataWriteHeaders +
                        " WHERE Path>? COLLATE NOCASE ORDER BY Path COLLATE NOCASE LIMIT ?", after, MetadataWriteBatchSize).ConfigureAwait(false);
                foreach (var request in requests)
                {
                    await WritePendingMetadataAsync(request, cancellationToken).ConfigureAwait(false);
                    WakeMetadataWriter();
                }
                if (requests.Count < MetadataWriteBatchSize) return;
                after = requests[^1].Path;
            }
            finally { _metadataGate.Release(); }
        }
    }

    private async Task<bool> TryFlushMetadataWriteAsync(string path, CancellationToken cancellationToken)
    {
        await _metadataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = await _dbConnection.FindWithQueryAsync<PendingMetadataWrite>(MetadataWriteHeaders + " WHERE Path=?", path).ConfigureAwait(false);
            if (request is null) return false;
            await WritePendingMetadataAsync(request, cancellationToken).ConfigureAwait(false);
            WakeMetadataWriter();
            return true;
        }
        finally { _metadataGate.Release(); }
    }

    private async Task WritePendingMetadataAsync(PendingMetadataWrite request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (request.MetadataVersion > 1) throw new FormatException("Unsupported queued metadata version.");
            if (request.LyricsSchemaVersion > 2) throw new FormatException("Unsupported queued lyrics schema version.");
            if (request.LyricsSchemaVersion < 2)
            {
                var legacy = await _dbConnection.FindWithQueryAsync<PendingMetadataWrite>(
                    "SELECT Lyrics,Krc FROM PendingMetadataWrite WHERE Path=?", request.Path).ConfigureAwait(false);
                var migrated = LyricsLegacyMigration.Convert(new MusicLyrics { Lyrics = legacy.Lyrics ?? "", Krc = legacy.Krc ?? "" },
                    new LyricsParser(), cancellationToken);
                await _dbConnection.ExecuteAsync("""
                    UPDATE PendingMetadataWrite SET LegacyLyrics=Lyrics,Lyrics=?,LyricsFormat=?,TranslationLrc=?,PronunciationLrc=NULL,LyricsSchemaVersion=2
                    WHERE Path=?
                    """, migrated.Lyrics, migrated.LyricsFormat, migrated.TranslatedLyrics, request.Path).ConfigureAwait(false);
            }

            var version = request.MusicId > 0 ? await _dbConnection.FindWithQueryAsync<Music>("""
                SELECT Path,Title,TitleFromFileName,SourceId,CueTrackNo,IsCueContainer,IsDetached FROM Music WHERE Id=?
                """, request.MusicId).ConfigureAwait(false) : null;
            if (version is null || version.IsDetached || !version.CanEditFile ||
                !string.Equals(Path.GetFullPath(version.Path), request.Path, StringComparison.OrdinalIgnoreCase) || !File.Exists(request.Path))
                throw new InvalidOperationException(ToolUtils.GetString("SongVersionsFileChanged"));

            cancellationToken.ThrowIfCancellationRequested();
            using var write = AudioFileWriteGate.BeginWrite(request.Path);
            // 先取得独占句柄，确保排队的封面不会因播放器仍持有文件而被反复读取。
            using (var stream = new FileStream(request.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 256 * 1024))
            {
                if (stream.Length != request.FileLength || File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks != request.FileLastWriteTicks)
                    throw new InvalidOperationException(ToolUtils.GetString("SongVersionsFileChanged"));
                var tags = await _dbConnection.FindWithQueryAsync<PendingMetadataWrite>("""
                    SELECT Title,Album,Author,AlbumArtist,Genre,Composer,Lyricist,Conductor,CatalogNumber,TrackNumber,DiskNumber,Year,
                           Lyrics,LyricsFormat,TranslationLrc,PronunciationLrc,PreserveFileLyrics
                    FROM PendingMetadataWrite WHERE Path=?
                    """, request.Path).ConfigureAwait(false);
                string? export = null;
                if (!tags.PreserveFileLyrics)
                {
                    export = new LyricsParser().ExportLrc(new(new(tags.Lyrics ?? "", tags.LyricsFormat), tags.TranslationLrc, tags.PronunciationLrc), cancellationToken);
                    if (!string.IsNullOrWhiteSpace(tags.Lyrics) && string.IsNullOrWhiteSpace(export))
                        throw new FormatException("Queued lyrics cannot be converted to timed LRC; the original queue snapshot is retained.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                var cover = await _dbConnection.ExecuteScalarAsync<byte[]?>("SELECT Cover FROM PendingMetadataWrite WHERE Path=?", request.Path).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ToolUtils.SaveMetaData(new Music
                {
                    Title = version.TitleFromFileName == true && version.Title == tags.Title ? "" : tags.Title,
                    Album = tags.Album, Author = tags.Author,
                    AlbumArtist = tags.AlbumArtist, Genre = tags.Genre, Composer = tags.Composer, Lyricist = tags.Lyricist,
                    Conductor = tags.Conductor, CatalogNumber = tags.CatalogNumber, AdditionalMetadataRead = request.MetadataVersion == 1,
                    TrackNumber = tags.TrackNumber, DiskNumber = tags.DiskNumber, Year = tags.Year
                }, stream, cover, export, preserveLyrics: tags.PreserveFileLyrics);
            }
            // 成功写入后，即使此时已请求退出，也先确认数据库任务再释放门闩。
            await AcknowledgeMetadataWriteAsync(request).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not SQLiteException)
        {
            bool sharingViolation = ex is IOException && (ex.HResult & 0xffff) is 32 or 33;
            int attempts = Math.Clamp(request.RetryCount.GetValueOrDefault(), 0, 5) + 1;
            int delaySeconds = Math.Min((sharingViolation ? 3 : 15) << (attempts - 1), sharingViolation ? 30 : 300);
            string? error = sharingViolation ? request.LastError : ex.Message;
            await _dbConnection.ExecuteAsync("UPDATE PendingMetadataWrite SET RetryAfterUtcTicks=?,RetryCount=?,LastError=? WHERE Path=?",
                DateTime.UtcNow.AddSeconds(delaySeconds).Ticks, attempts, error, request.Path).ConfigureAwait(false);
            if (sharingViolation || request.LastError == error) return;
            _logger.LogError(ex, "标签写入待重试: {Path}", request.Path);
            if (!cancellationToken.IsCancellationRequested)
                App.MainWindow.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!cancellationToken.IsCancellationRequested)
                        App.Services.GetRequiredService<NotificationService>().SendNotification(ToolUtils.GetString("Error"), request.Path + Environment.NewLine + error);
                });
        }
    }

    private async Task AcknowledgeMetadataWriteAsync(PendingMetadataWrite request)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await _dbConnection.DeleteAsync(request).ConfigureAwait(false);
                return;
            }
            catch (SQLiteException ex) when (attempt < 3 && ex.Result is (SQLite3.Result.Busy or SQLite3.Result.Locked))
            {
                // 文件已写入。重试删除队列记录，避免用已改变的文件身份再次尝试写标签。
                await Task.Delay(50 << attempt).ConfigureAwait(false);
            }
        }
    }
}

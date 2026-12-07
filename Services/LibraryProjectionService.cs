using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Data;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Linq;
using WinUIMusicPlayer.Extensions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.Utils;
using static WinUIMusicPlayer.Utils.ToolUtils;

namespace WinUIMusicPlayer.Services;

public enum SongViewType
{
    All,
    Album,
    Artist,
    Folder,
    Favorite
}

/// <summary>音乐库展示查询的所有者；UI 线程读取稳定库版本，只发布当前查询结果。</summary>
public sealed class LibraryProjectionService(AppState state, LibraryQueries queries, ILogger<LibraryProjectionService> logger)
{
    public event Action? RefreshRequested;
    public void RequestRefresh() => RefreshRequested?.Invoke();
    private List<Music> SongsSource => state.Library.Songs;
    private string SearchText => state.Browse.SearchText;
    private SortOption SelectedSortOption => state.Browse.SelectedSortOption;
    private int CurrentPlayListId => state.Browse.CurrentPlayListId;
    // 仅缓存固定页面投影的键，结果仍由绑定集合持有，不额外复制全库或保留第二份结果。
    private readonly Dictionary<object, QueryKey> _published = new();
    private readonly record struct QueryKey(long Version, long SnapshotGeneration, string Search, string Sort, string? Group, string ArtistSymbols, int Source);
    private QueryKey Key(string? group = null) => new(state.Library.Version, state.Library.SnapshotGeneration, SearchText,
        SelectedSortOption?.Tag?.ToString() ?? "DefaultOrder", group, AppSettings.ArtistSplitSymbols, state.Browse.SourceFilterId);
    private QueryKey SongKey(SongViewType kind) => Key(kind switch
    {
        SongViewType.Album => state.Browse.CurrentAlbumObj?.Album,
        SongViewType.Artist => state.Browse.CurrentArtistObj?.Author,
        SongViewType.Folder => state.Browse.CurrentFolder?.Identity,
        _ => null
    });
    private readonly Dictionary<BulkObservableCollection<Music>, (SongViewType Kind, Func<Music, bool>? Filter)> _requested = new();
    private readonly Dictionary<BulkObservableCollection<Music>, Task> _inflight = new();
    private readonly SemaphoreSlim _computeGate = new(1, 1);
    private bool _browsePublicationPaused;
    private bool _groupedRefreshDeferred;
    private TaskCompletionSource? _browsePublicationResumed;
    private bool _stopped;
    private Task? _titleSortPreparation;

    internal void PrepareDefaultSongTitleSort()
    {
        if (_stopped || state.Lifecycle.Phase == AppPhase.Stopping || _titleSortPreparation is not null ||
            (SelectedSortOption?.Tag?.ToString() ?? "DefaultOrder") != "DefaultOrder") return;
        var target = state.LibraryViews.ListSongs;
        if (_published.ContainsKey(target) || _inflight.ContainsKey(target)) return;

        int sourceId = state.Browse.SourceFilterId;
        int chineseTitles = 0;
        int japaneseTitles = 0;
        foreach (var music in SongsSource)
        {
            if (!LibraryQueries.MatchesSource(music, sourceId) || !LibraryQueries.IsBrowsable(music) ||
                music.Title is not { Length: > 0 } title || Ascii.IsValid(title)) continue;
            if (CjkStringComparer.UsesJapaneseCollation(title)) japaneseTitles++;
            else chineseTitles++;
            if (chineseTitles >= 2 && japaneseTitles >= 2) break;
        }

        _titleSortPreparation = chineseTitles >= 2 || japaneseTitles >= 2
            ? PrepareTitleSortAsync(chineseTitles >= 2, japaneseTitles >= 2)
            : Task.CompletedTask;
    }

    private async Task PrepareTitleSortAsync(bool chinese, bool japanese)
    {
        try
        {
            await Task.Run(() => CjkStringComparer.PrepareCollation(chinese, japanese)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "准备歌曲标题排序失败");
        }
    }

    /// <summary>清空歌曲投影，并同步使其已发布的查询缓存失效。</summary>
    /// <param name="target">需要清空的歌曲集合。</param>
    /// <remarks>必须在 UI 线程调用；保留在途刷新屏障，由后续请求发布最新目录的结果。</remarks>
    public void ClearSongCollection(BulkObservableCollection<Music> target)
    {
        // 缓存只记录查询键；集合清空后即不再持有该键的结果，不能继续命中缓存。
        _published.Remove(target);
        target.Clear();
    }

    internal void CancelSongCollectionRefresh(BulkObservableCollection<Music> target)
        => _requested.Remove(target);

    internal void PauseBrowsePublication() => _browsePublicationPaused = true;

    internal bool ResumeBrowsePublication()
    {
        _browsePublicationPaused = false;
        var resumed = _browsePublicationResumed;
        _browsePublicationResumed = null;
        resumed?.TrySetResult();
        bool refreshGrouped = _groupedRefreshDeferred;
        _groupedRefreshDeferred = false;
        return refreshGrouped;
    }

    private bool ShouldDeferSongs(SongViewType kind) => _browsePublicationPaused && kind != SongViewType.Favorite;

    private bool DeferGroupedRefresh(CollectionViewSource source)
    {
        if (!_browsePublicationPaused ||
            !(ReferenceEquals(source, state.LibraryViews.AlbumPageSource) || ReferenceEquals(source, state.LibraryViews.ArtistPageSource))) return false;
        _groupedRefreshDeferred = true;
        return true;
    }

    internal void ReleaseSongCollection(BulkObservableCollection<Music> target)
    {
        CancelSongCollectionRefresh(target);
        _published.Remove(target);
        if (target.Count > 0) target.Clear();
    }

    internal void ReleaseInactiveBrowseViews()
    {
        var views = state.LibraryViews;
        if (!views.IsSongListActive) ReleaseSongCollection(views.ListSongs);
        if (!views.IsFolderPageActive) ReleaseSongCollection(views.FolderSongs);
        if (!views.IsAlbumPageActive)
        {
            ReleaseSongCollection(views.AlbumSongs);
            ReleaseGroupedSource(views.AlbumPageSource);
        }
        if (!views.IsArtistPageActive)
        {
            ReleaseSongCollection(views.ArtistSongs);
            ReleaseGroupedSource(views.ArtistPageSource);
        }
    }

    private void ReleaseGroupedSource(CollectionViewSource source)
    {
        _published.Remove(source);
        if (source.Source is not null) source.Source = null;
    }

    internal void DiscardOtherSongGroup(BulkObservableCollection<Music> target, SongViewType kind)
    {
        if (_published.TryGetValue(target, out var published) && published.Group != SongKey(kind).Group)
            ClearSongCollection(target);
    }

    /// <summary>同一列表最多一个在途计算；新请求替换待执行参数，不为每次输入复制音乐库。</summary>
    public Task UpdateSongCollectionsAsync(BulkObservableCollection<Music> target, SongViewType kind, Func<Music, bool>? filterPredicate = null)
    {
        if (_stopped || state.Lifecycle.Phase == AppPhase.Stopping) return Task.CompletedTask;
        var dispatcher = App.MainWindow.DispatcherQueue;
        if (!dispatcher.HasThreadAccess)
            return dispatcher.EnqueueAsync(() => UpdateSongCollectionsAsync(target, kind, filterPredicate));
        _requested[target] = (kind, filterPredicate);
        if (_inflight.TryGetValue(target, out var pending)) return pending;
        if (_published.TryGetValue(target, out var published) && published == SongKey(kind)) return Task.CompletedTask;
        return _inflight[target] = RefreshSongsAsync(target);
    }

    private Task? PendingTitleSortPreparation(BulkObservableCollection<Music> target) =>
        _titleSortPreparation is { IsCompleted: false } preparation &&
        ReferenceEquals(target, state.LibraryViews.ListSongs) &&
        _requested.TryGetValue(target, out var request) && request.Kind == SongViewType.All &&
        (SelectedSortOption?.Tag?.ToString() ?? "DefaultOrder") == "DefaultOrder"
            ? preparation : null;

    private async Task RefreshSongsAsync(BulkObservableCollection<Music> target)
    {
        await Task.Yield(); // 登记任务后才执行，避免同步完成留下已完成任务条目。
        bool isSongList = ReferenceEquals(target, state.LibraryViews.ListSongs);
        try
        {
            if (isSongList && !_stopped && state.Lifecycle.Phase != AppPhase.Stopping)
                state.LibraryViews.IsSongListPreparing = true;
            while (!_stopped && state.Lifecycle.Phase != AppPhase.Stopping && _requested.TryGetValue(target, out var queued))
            {
                if (ShouldDeferSongs(queued.Kind))
                {
                    // 只等待刷新请求，结果数组与计算通道在等待前已归还。
                    await (_browsePublicationResumed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                    continue;
                }
                // 复用在途的比较器初始化，等候期间留出其他库投影的计算通道。
                if (PendingTitleSortPreparation(target) is { } preparation) await preparation;
                await _computeGate.WaitAsync();
                try
                {
                    if (_stopped || state.Lifecycle.Phase == AppPhase.Stopping) return;
                    if (PendingTitleSortPreparation(target) is not null) continue;
                    if (!_requested.TryGetValue(target, out var request)) return;
                    if (ShouldDeferSongs(request.Kind)) continue;
                    var key = SongKey(request.Kind);
                    if (_published.TryGetValue(target, out var published) && published == key) return;

                    var rows = ArrayPool<SongRow>.Shared.Rent(Math.Max(1, SongsSource.Count));
                    var result = ArrayPool<Music>.Shared.Rent(Math.Max(1, SongsSource.Count));
                    int count = 0;
                    try
                    {
                        HashSet<int> includedSongs = [];
                        // 在 UI 线程复制字段；后台比较器绝不读取可变 Music 属性或 UI 集合。
                        bool browse = request.Kind != SongViewType.Favorite;
                        foreach (var music in SongsSource)
                        {
                            if (!LibraryQueries.MatchesSource(music, key.Source) || browse && !LibraryQueries.IsBrowsable(music)) continue;
                            if (request.Kind == SongViewType.Folder || music.SongId <= 0)
                            {
                                if (request.Filter is not null && !request.Filter(music)) continue;
                                rows[count++] = new SongRow(music);
                                continue;
                            }
                            if (!includedSongs.Add(music.SongId)) continue;
                            var display = queries.FindDisplayVersion(music.SongId, key.Source, browse) ?? music;
                            if (request.Filter is not null && !request.Filter(display)) continue;
                            bool matchedOtherVersion = false;
                            if (!string.IsNullOrWhiteSpace(key.Search))
                                foreach (var version in queries.GetVersions(music.SongId))
                                    if ((!browse || LibraryQueries.IsBrowsable(version)) && LibraryQueries.MatchesSource(version, key.Source) && MusicMatchesSearch(version, key.Search))
                                    { matchedOtherVersion = true; break; }
                            rows[count++] = new SongRow(display) { MatchedOtherVersion = matchedOtherVersion };
                        }
                        int written = await Task.Run(() =>
                        {
                            int matches = 0;
                            for (int i = 0; i < count; i++)
                                if (rows[i].Matches(key.Search, request.Kind == SongViewType.Folder)) rows[matches++] = rows[i];
                            Array.Sort(rows, 0, matches, SongRow.Comparer(key.Sort, request.Kind));
                            for (int i = 0; i < matches; i++) result[i] = rows[i].Music;
                            return matches;
                        });
                        if (_stopped || state.Lifecycle.Phase == AppPhase.Stopping) return;
                        if (ShouldDeferSongs(request.Kind)) continue;
                        if (_requested.TryGetValue(target, out var current) && current.Kind == request.Kind && SongKey(request.Kind) == key)
                        {
                            var visible = result.AsSpan(0, written);
                            if (!_published.TryGetValue(target, out var previous) || previous with { Version = key.Version } != key ||
                                !ObservableListUpdates.TryApplyToSongList(target, visible))
                                target.FillFrom(visible);
                            _published[target] = key;
                            return;
                        }
                    }
                    finally
                    {
                        ArrayPool<SongRow>.Shared.Return(rows, clearArray: true);
                        ArrayPool<Music>.Shared.Return(result, clearArray: true);
                    }
                }
                finally { _computeGate.Release(); }
            }
        }
        catch (Exception ex) { logger.LogError(ex, "刷新音乐列表失败"); }
        finally
        {
            _inflight.Remove(target);
            if (isSongList) state.LibraryViews.IsSongListPreparing = false;
        }
    }

    public async Task StopAsync()
    {
        _stopped = true;
        ResumeBrowsePublication();
        await Task.WhenAll(_inflight.Values.ToArray());
        if (_titleSortPreparation is { } preparation) await preparation;
        _requested.Clear();
        _published.Clear();
    }

    private readonly record struct SongRow(Music Music, string? Title, string? Author, string? Album, string? Folder, string? Path,
        int Disk, int Track, int Order, int Year, DateTime Created, DateTime Updated, int Id, AdditionalMusicMetadata Additional)
    {
        public bool MatchedOtherVersion { get; init; }
        public SongRow(Music music) : this(music, music.Title, music.Author, music.Album, music.LastLevelFolderPath, music.Path,
            music.DiskNumber, music.TrackNumber, music.Order, music.Year, music.CreateTime, music.UpdateTime, music.Id, AdditionalMusicMetadata.From(music))
        { }
        public bool Matches(string search, bool folder) => MatchedOtherVersion || string.IsNullOrWhiteSpace(search) ||
            (Title?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (Author?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (Album?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            Additional.Matches(search) ||
            FileNameMatchesSearch(Path, search) ||
            (folder && (Folder?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false));
        public static IComparer<SongRow> Comparer(string sort, SongViewType kind) =>
            System.Collections.Generic.Comparer<SongRow>.Create((a, b) =>
            {
                int comparison = Compare(a, b, sort, kind);
                return comparison != 0 ? comparison : a.Id.CompareTo(b.Id);
            });

        private static int Compare(SongRow a, SongRow b, string sort, SongViewType kind)
        {
            int c;
            switch (sort)
            {
                case "AlbumArtist": return CompareMetadata(a, b, byGenre: false);
                case "Genre": return CompareMetadata(a, b, byGenre: true);
                case "Artist": return CjkStringComparer.Compare(a.Author, b.Author);
                case "Album":
                    c = CjkStringComparer.Compare(a.Album, b.Album);
                    return c != 0 ? c : a.Track.CompareTo(b.Track);
                case "YearASC": return CompareYear(a, b, descending: false);
                case "YearDESC": return CompareYear(a, b, descending: true);
                case "CreateTimeASC": return a.Created.CompareTo(b.Created);
                case "CreateTimeDESC": return b.Created.CompareTo(a.Created);
                case "UpdateTimeASC": return a.Updated.CompareTo(b.Updated);
                case "UpdateTimeDESC": return b.Updated.CompareTo(a.Updated);
                case "DefaultOrder" when kind == SongViewType.Favorite: return b.Order.CompareTo(a.Order);
                case "DefaultOrder" when kind is SongViewType.Album or SongViewType.Artist or SongViewType.Folder:
                    c = kind == SongViewType.Album ? 0 : CjkStringComparer.Compare(a.Album, b.Album);
                    if (c != 0) return c;
                    c = a.Disk.CompareTo(b.Disk);
                    return c != 0 ? c : a.Track.CompareTo(b.Track);
                default: return CjkStringComparer.Compare(a.Title, b.Title);
            }
        }
    }

    private bool CanUpdateGroupedSource(CollectionViewSource source) =>
        !_stopped && state.Lifecycle.Phase != AppPhase.Stopping &&
        (!ReferenceEquals(source, state.LibraryViews.AlbumPageSource) || state.LibraryViews.IsAlbumPageActive) &&
        (!ReferenceEquals(source, state.LibraryViews.ArtistPageSource) || state.LibraryViews.IsArtistPageActive);

    public void UpdateGroupedByFirstLetter(Func<Music, string> distinctSelector, Func<Music, string> groupSelector, CollectionViewSource source)
    {
        if (!CanUpdateGroupedSource(source) || _published.TryGetValue(source, out var existing) && existing == Key()) return;
        if (DeferGroupedRefresh(source)) return;
        try
        {
            var srcSpan = CollectionsMarshal.AsSpan(SongsSource);
            bool hasSearch = !string.IsNullOrWhiteSpace(SearchText);
            var search = SearchText;

            var distinctMap = new Dictionary<string, Music>(srcSpan.Length / 4 + 1);
            for (int i = 0; i < srcSpan.Length; i++)
            {
                var original = srcSpan[i];
                if (!LibraryQueries.IsBrowsable(original) || !LibraryQueries.MatchesSource(original, state.Browse.SourceFilterId)) continue;
                var m = original.SongId > 0 ? queries.FindDisplayVersion(original.SongId, state.Browse.SourceFilterId, browse: true) ?? original : original;
                if (hasSearch && !MatchesSearchShape(m, search))
                    continue;

                var key = distinctSelector(m);
                if (string.IsNullOrWhiteSpace(key)) continue;
                if (ReferenceEquals(source, state.LibraryViews.AlbumPageSource))
                {
                    // 专辑卡片按专辑名展示，不把来源作为卡片身份；详情歌曲按歌曲记录展示，
                    // 因而同一专辑在本地和 WebDAV 的不同来源曲目都会保留。
                    if (!distinctMap.TryGetValue(key, out var existingMusic) || (existingMusic.IsRemote && !m.IsRemote))
                        distinctMap[key] = m;
                }
                else
                {
                    distinctMap.TryAdd(key, m);
                }
            }

            PublishGroupedSource(distinctMap, distinctSelector, groupSelector, source);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, ex.Message);
        }
    }

    public void UpdateArtistGroupedByFirstLetter(CollectionViewSource source)
    {
        if (!CanUpdateGroupedSource(source) || _published.TryGetValue(source, out var existing) && existing == Key()) return;
        if (DeferGroupedRefresh(source)) return;
        try
        {
            var srcSpan = CollectionsMarshal.AsSpan(SongsSource);
            bool hasSearch = !string.IsNullOrWhiteSpace(SearchText);
            var search = SearchText;

            Dictionary<string, Music> existingTiles = new(StringComparer.Ordinal);
            if (source.Source is List<MusicGroup> publishedGroups)
                foreach (var group in publishedGroups)
                    foreach (var tile in group)
                        existingTiles[tile.Author] = tile;

            var distinctMap = new Dictionary<string, Music>(srcSpan.Length / 4 + 1);
            for (int i = 0; i < srcSpan.Length; i++)
            {
                var original = srcSpan[i];
                if (!LibraryQueries.IsBrowsable(original) || !LibraryQueries.MatchesSource(original, state.Browse.SourceFilterId)) continue;
                var m = original.SongId > 0 ? queries.FindDisplayVersion(original.SongId, state.Browse.SourceFilterId, browse: true) ?? original : original;
                if (string.IsNullOrWhiteSpace(m.Author)) continue;
                if (hasSearch && !MatchesSearchShape(m, search))
                    continue;

                var names = ArtistHelper.GetArtistNames(m.Author);
                for (int n = 0; n < names.Length; n++)
                {
                    string name = names[n];
                    if (!distinctMap.ContainsKey(name))
                        distinctMap[name] = existingTiles.TryGetValue(name, out var tile) && ReferenceEquals(tile.ArtistTileSource, m) &&
                            tile.Title == m.Title && tile.Album == m.Album && tile.Path == m.Path &&
                            tile.Year == m.Year && tile.UpdateTime == m.UpdateTime && tile.ImageHash == m.ImageHash
                            ? tile : ArtistHelper.CreateArtistTile(m, name);
                }
            }

            PublishGroupedSource(distinctMap, m => m.Author, m => GetFirstLetterAdvanced(m.Author), source);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, ex.Message);
        }
    }

    private static bool MatchesSearchShape(Music m, string search)
    {
        return MusicMatchesSearch(m, search) ||
               (m.LastLevelFolderPath?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void PublishGroupedSource(Dictionary<string, Music> distinctMap, Func<Music, string> distinctSelector, Func<Music, string> groupSelector, CollectionViewSource source)
    {
        var key = Key();
        var pool = ArrayPool<Music>.Shared;
        var buf = pool.Rent(Math.Max(distinctMap.Count, 1));
        int count = 0;
        try
        {
            foreach (var kvp in distinctMap)
                buf[count++] = kvp.Value;

            var slice = buf.AsSpan(0, count);
            IComparer<Music> comparer = (SelectedSortOption.Tag as string) switch
            {
                "A-Z" => _songByTitle,
                "Artist" => _songByAuthor,
                "Album" => _songByAlbum,
                "AlbumArtist" => _songByAlbumArtist,
                "Genre" => _songByGenre,
                "YearASC" => _songByYearAsc,
                "YearDESC" => _songByYearDesc,
                "CreateTimeASC" => _songByCreateTimeAsc,
                "CreateTimeDESC" => _songByCreateTimeDesc,
                "UpdateTimeASC" => _songByUpdateTimeAsc,
                "UpdateTimeDESC" => _songByUpdateTimeDesc,
                _ => Comparer<Music>.Create((a, b) => CjkStringComparer.Compare(distinctSelector(a), distinctSelector(b))),
            };
            slice.Sort((a, b) =>
            {
                int comparison = comparer.Compare(a, b);
                return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(distinctSelector(a), distinctSelector(b));
            });

            var groupDict = new Dictionary<string, List<Music>>(count / 4 + 1);
            for (int i = 0; i < count; i++)
            {
                var gKey = groupSelector(buf[i]);
                if (!groupDict.TryGetValue(gKey, out var list))
                {
                    list = new List<Music>();
                    groupDict[gKey] = list;
                }
                list.Add(buf[i]);
            }

            var groupKeys = groupDict.Keys.ToList();
            groupKeys.Sort(static (a, b) => string.Compare(a == "ZZZ" ? "#" : a, b == "ZZZ" ? "#" : b, StringComparison.Ordinal));

            App.MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                if (!CanUpdateGroupedSource(source) || Key() != key ||
                    _published.TryGetValue(source, out var published) && published == key) return;
                if (DeferGroupedRefresh(source)) return;
                var groups = _published.TryGetValue(source, out published) && published with { Version = key.Version } == key
                    ? source.Source as List<MusicGroup> : null;
                var existingGroups = groups?.ToDictionary(group => group.Key);
                List<MusicGroup> orderedGroups = new(groupKeys.Count);
                foreach (string groupKey in groupKeys)
                {
                    var rows = groupDict[groupKey];
                    if (existingGroups is not null && existingGroups.TryGetValue(groupKey, out var group))
                    {
                        ObservableListUpdates.Apply(group, CollectionsMarshal.AsSpan(rows));
                        orderedGroups.Add(group);
                    }
                    else orderedGroups.Add(new MusicGroup(groupKey, rows));
                }
                // WinUI's grouped CollectionViewSource handles changes inside groups, but can
                // crash on outer Add/Remove notifications. Rebind only when the groups change.
                if (groups is null || !groups.SequenceEqual(orderedGroups)) source.Source = orderedGroups;
                _published[source] = key;
            });
        }
        finally
        {
            pool.Return(buf, clearArray: true);
        }
    }

    private static readonly Music s_unavailablePlaylistTrack = new() { IsMissing = true };

    internal List<PlayListMusicItem> GetPlaylistItems(int playlistId, string? search, int scope)
    {
        List<PlayListMusicItem> items = [];
        bool hasSearch = !string.IsNullOrWhiteSpace(search);
        foreach (var relation in AppData.AllPlayListMusics)
        {
            if (relation.PlayListId != playlistId) continue;
            var music = relation.RequestedMusicId is int requested ? queries.FindById(requested)
                : relation.SongId > 0 ? queries.FindDisplayVersion(relation.SongId, scope) : queries.FindById(relation.MusicId);
            bool unavailable;
            if (relation.M3u8Path is { } importedPath)
            {
                unavailable = PlaylistSummaryProjection.IsImportedTrackMissing(music, relation);
                bool matchesScope = music is null ? MusicPlaylistFile.MatchesScope(importedPath, scope) : LibraryQueries.MatchesSource(music, scope);
                if (!matchesScope) continue;
                if (unavailable)
                {
                    var entry = MusicPlaylistFile.Entry.From(relation);
                    music = new Music { Path = importedPath, Title = MusicPlaylistFile.DisplayTitle(entry), IsMissing = true };
                }
                if (hasSearch && !MusicMatchesSearch(music!, search!)) continue;
            }
            else
            {
                unavailable = music is null && relation.RemoteTrackGuid is { Length: > 0 } &&
                    relation.RequestedMusicId is null && (scope is -1 or -2 || scope == relation.RemoteSourceId) && !hasSearch;
                if (unavailable) music = s_unavailablePlaylistTrack;
                else if (music is null || !LibraryQueries.MatchesSource(music, scope) || hasSearch && !MusicMatchesSearch(music, search!)) continue;
            }
            items.Add(new PlayListMusicItem
            {
                EntryId = relation.Id, RequestedMusicId = relation.RequestedMusicId,
                Music = music!, PlayListOrder = relation.Order, IsUnavailable = unavailable,
                M3u8Relation = relation.M3u8Path is null ? null : relation
            });
        }
        items.Sort(_byPlayListOrderDesc);
        return items;
    }

    private static bool SamePlaylistOccurrence(PlayListMusicItem current, PlayListMusicItem desired) =>
        current.EntryId == desired.EntryId && (ReferenceEquals(current.Music, desired.Music) ||
            current.IsUnavailable && desired.IsUnavailable && current.M3u8Path is not null && current.M3u8Path == desired.M3u8Path) &&
        current.RequestedMusicId == desired.RequestedMusicId && current.PlayListOrder == desired.PlayListOrder &&
        current.IsUnavailable == desired.IsUnavailable;

    internal static bool SamePlaylistRows(IReadOnlyList<PlayListMusicItem> current, IReadOnlyList<PlayListMusicItem> desired)
    {
        if (current.Count != desired.Count) return false;
        for (int i = 0; i < current.Count; i++)
            if (!SamePlaylistOccurrence(current[i], desired[i])) return false;
        return true;
    }

    private int _publishedPlaylistId;

    public Task RefreshPlayListSongMapping(BulkObservableCollection<PlayListMusicItem> PlayListSongs)
    {
        int playlist = CurrentPlayListId;
        var key = Key();
        return App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
        {
            if (_stopped || state.Lifecycle.Phase == AppPhase.Stopping || CurrentPlayListId != playlist || Key() != key) return;
            var items = GetPlaylistItems(playlist, key.Search, key.Source);
            if (SamePlaylistRows(PlayListSongs, items))
            {
                _publishedPlaylistId = playlist;
                _published[PlayListSongs] = key;
                return;
            }
            if (_publishedPlaylistId == playlist && _published.TryGetValue(PlayListSongs, out var previous) &&
                previous with { Version = key.Version } == key)
            {
                var liveEntries = new Dictionary<int, PlayListMusicItem>(PlayListSongs.Count);
                foreach (var row in PlayListSongs) liveEntries.TryAdd(row.EntryId, row);
                for (int i = 0; i < items.Count; i++)
                {
                    var row = items[i];
                    if (liveEntries.TryGetValue(row.EntryId, out var live) && SamePlaylistOccurrence(live, row))
                        items[i] = live;
                }
                ObservableListUpdates.Apply(PlayListSongs, CollectionsMarshal.AsSpan(items));
            }
            else PlayListSongs.FillFrom(CollectionsMarshal.AsSpan(items));
            _publishedPlaylistId = playlist;
            _published[PlayListSongs] = key;
        });
    }

    internal static bool MusicMatchesSearch(Music m, string search)
    {
        return (m.Title is not null && m.Title.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
               (m.Album is not null && m.Album.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
               (m.Author is not null && m.Author.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
               AdditionalMusicMetadata.From(m).Matches(search) ||
               FileNameMatchesSearch(m.Path, search);
    }

    private static readonly char[] _pathSeparators = ['/', '\\'];

    /// <summary>按原始文件名（最后一个路径段，含扩展名）匹配搜索词；本地路径用切片零分配匹配。</summary>
    internal static bool FileNameMatchesSearch(string? path, string search)
    {
        if (string.IsNullOrEmpty(path)) return false;
        ReadOnlySpan<char> fileName = path.AsSpan(path.LastIndexOfAny(_pathSeparators) + 1);
        if (fileName.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
        // WebDAV 远程曲目的 Path 是 URL 编码的 href（空格等为 %XX 转义），解码后再匹配一次。
        if (fileName.IndexOf('%') < 0 || !path.StartsWith("webdav://", StringComparison.OrdinalIgnoreCase)) return false;
        return Uri.UnescapeDataString(fileName.ToString()).Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly System.Collections.Generic.IComparer<PlayListMusicItem> _byPlayListOrderDesc =
        Comparer<PlayListMusicItem>.Create((a, b) =>
        {
            int comparison = b.PlayListOrder.CompareTo(a.PlayListOrder);
            return comparison != 0 ? comparison : a.EntryId.CompareTo(b.EntryId);
        });
    // 空标签不会变成“未知”文本或新的身份；同键以曲目 ID/路径稳定排序。
    private static int CompareMetadata(SongRow a, SongRow b, bool byGenre)
    {
        string? left = byGenre ? a.Additional.Genre :
            string.IsNullOrWhiteSpace(a.Additional.AlbumArtist) ? a.Author : a.Additional.AlbumArtist;
        string? right = byGenre ? b.Additional.Genre :
            string.IsNullOrWhiteSpace(b.Additional.AlbumArtist) ? b.Author : b.Additional.AlbumArtist;
        bool leftEmpty = string.IsNullOrWhiteSpace(left), rightEmpty = string.IsNullOrWhiteSpace(right);
        int result = leftEmpty.CompareTo(rightEmpty); // 缺失值始终排在已知值之后。
        if (result == 0 && !leftEmpty) result = CjkStringComparer.Compare(left, right);
        if (result != 0) return result;
        if (!byGenre)
        {
            result = CjkStringComparer.Compare(a.Album, b.Album);
            if (result != 0) return result;
            result = a.Disk.CompareTo(b.Disk);
            if (result != 0) return result;
            result = a.Track.CompareTo(b.Track);
            if (result != 0) return result;
        }
        result = CjkStringComparer.Compare(a.Title, b.Title);
        if (result != 0) return result;
        result = CjkStringComparer.Compare(a.Author, b.Author);
        if (result != 0) return result;
        result = a.Id.CompareTo(b.Id);
        return result != 0 ? result : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>按发行年份排序；缺少年份（含 0）的曲目始终排在末尾，同年内再按专辑/音轨给出确定顺序。</summary>
    /// <remarks>
    /// 一整张专辑通常同年发行，年份本身不足以区分顺序；<see cref="Array.Sort{T}(T[], int, int, IComparer{T})"/>
    /// 不是稳定排序，没有次级键时同年级曲目每次刷新都会换位，因此沿用 <see cref="CompareMetadata"/> 的
    /// 专辑 → 光盘 → 音轨 → 标题 → Id/路径顺序收尾。
    /// </remarks>
    private static int CompareYear(SongRow a, SongRow b, bool descending)
    {
        // 缺失值始终排在已知值之后（与 CompareMetadata 的空标签约定一致），升降序都不把未知年份顶到列表头部。
        int result = (a.Year <= 0).CompareTo(b.Year <= 0);
        if (result != 0) return result;
        if (a.Year > 0)
        {
            result = descending ? b.Year.CompareTo(a.Year) : a.Year.CompareTo(b.Year);
            if (result != 0) return result;
        }
        result = CjkStringComparer.Compare(a.Album, b.Album);
        if (result != 0) return result;
        result = a.Disk.CompareTo(b.Disk);
        if (result != 0) return result;
        result = a.Track.CompareTo(b.Track);
        if (result != 0) return result;
        result = CjkStringComparer.Compare(a.Title, b.Title);
        if (result != 0) return result;
        result = a.Id.CompareTo(b.Id);
        return result != 0 ? result : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly IComparer<Music> _songByAlbumArtist =
        Comparer<Music>.Create((a, b) => CompareMetadata(new(a), new(b), byGenre: false));
    private static readonly IComparer<Music> _songByGenre =
        Comparer<Music>.Create((a, b) => CompareMetadata(new(a), new(b), byGenre: true));
    private static readonly IComparer<Music> _songByTitle =
        Comparer<Music>.Create((a, b) => CjkStringComparer.Compare(a.Title, b.Title));
    private static readonly IComparer<Music> _songByAuthor =
        Comparer<Music>.Create((a, b) => CjkStringComparer.Compare(a.Author, b.Author));
    private static readonly IComparer<Music> _songByAlbum =
        Comparer<Music>.Create((a, b) => CjkStringComparer.Compare(a.Album, b.Album));
    private static readonly IComparer<Music> _songByYearAsc =
        Comparer<Music>.Create((a, b) => CompareYear(new(a), new(b), descending: false));
    private static readonly IComparer<Music> _songByYearDesc =
        Comparer<Music>.Create((a, b) => CompareYear(new(a), new(b), descending: true));
    private static readonly IComparer<Music> _songByCreateTimeAsc =
        Comparer<Music>.Create((a, b) => a.CreateTime.CompareTo(b.CreateTime));
    private static readonly IComparer<Music> _songByCreateTimeDesc =
        Comparer<Music>.Create((a, b) => b.CreateTime.CompareTo(a.CreateTime));
    private static readonly IComparer<Music> _songByUpdateTimeAsc =
        Comparer<Music>.Create((a, b) => a.UpdateTime.CompareTo(b.UpdateTime));
    private static readonly IComparer<Music> _songByUpdateTimeDesc =
        Comparer<Music>.Create((a, b) => b.UpdateTime.CompareTo(a.UpdateTime));

}

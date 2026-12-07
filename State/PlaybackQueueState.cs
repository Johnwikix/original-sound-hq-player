using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Extensions;
using static WinUIMusicPlayer.Utils.ToolUtils;

namespace WinUIMusicPlayer.State;

/// <summary>规范队列与当前遍历顺序的唯一所有者。修改只通过队列操作，在 UI 线程发布。</summary>
public sealed class PlaybackQueueState : ObservableObject
{
    private readonly record struct Entry(long Id, Music Music, int MusicId)
    {
        public Entry(long id, Music music) : this(id, music, music.Id) { }
    }
    private List<Entry> _entries = [];
    private List<Entry> _order = [];
    private long _nextId;
    private long _currentEntryId;
    private bool _mutating;
    private NotifyCollectionChangedEventArgs? _pendingDragEdit;
    private object? _dragOwner;
    private bool _dragMoved;
    private bool _dragNeedsRebuild;
    private BulkObservableCollection<Music>? _reorderPlaying;
    private readonly Dictionary<long, int> _requestedVersions = [];
    private readonly Dictionary<long, int> _sourceScopes = [];
    private readonly Dictionary<long, int> _playlistEntries = [];
    public long CurrentEntryId => _currentEntryId;
    /// <summary>True while the current queue view is completing a drag.</summary>
    public bool IsReordering => _reorderPlaying is not null;
    /// <summary>Published after a complete order mutation, once per bulk operation.</summary>
    public long Version { get; private set; }
    internal long PersistenceVersion { get; private set; }

    private void CommitOrderChange(bool persisted = true)
    {
        Version++;
        if (persisted) PersistenceVersion++;
        OnPropertyChanged(nameof(Version));
        if (persisted) OnPropertyChanged(nameof(PersistenceVersion));
    }
    public PlaybackQueueState()
    {
        Playing = Sequential;
        Sequential.CollectionChanged += SequentialChanged;
    }
    /// <summary>从原始歌单顺序取得出现项，随机遍历顺序不影响定位。</summary>
    public long SequentialEntryIdAt(int index) => index >= 0 && index < _entries.Count ? _entries[index].Id : 0;
    public long EntryIdAt(int index) => index >= 0 && index < _order.Count ? _order[index].Id : 0;
    public int IndexOfEntry(long entryId)
    {
        for (int i = 0; i < _order.Count; i++)
            if (_order[i].Id == entryId) return i;
        return -1;
    }
    public void SelectEntry(long id, Music music)
    {
        foreach (var entry in _order)
            if (entry.Id == id && SameSong(entry.Music, music)) { _currentEntryId = id; return; }
        int index = IndexOf(music);
        _currentEntryId = EntryIdAt(index);
    }
    // Snapshots are cold save-path allocations; playback navigation only scans the existing entry array.
    public long[] CaptureEntryIds() => _entries.Select(e => e.Id).ToArray();
    public long[] CaptureOrderIds() => _order.Select(e => e.Id).ToArray();
    public int[] CaptureMusicIds() => _entries.Select(e => e.MusicId).ToArray();
    /// <summary>保存每个出现项的精确版本意图。</summary>
    public int[] CaptureRequestedVersions() => _entries.Select(e => _requestedVersions.GetValueOrDefault(e.Id)).ToArray();
    /// <summary>保存来源范围。</summary>
    public int[] CaptureSourceScopes() => _entries.Select(e => _sourceScopes.GetValueOrDefault(e.Id, -1)).ToArray();
    /// <summary>保存来源歌单出现项。</summary>
    public int[] CapturePlaylistEntries() => _entries.Select(e => _playlistEntries.GetValueOrDefault(e.Id)).ToArray();
    /// <summary>获取来源歌单关系。</summary>
    public int PlaylistEntry(long entryId) => _playlistEntries.GetValueOrDefault(entryId);
    /// <summary>查询精确版本，零表示按歌曲策略。</summary>
    public int RequestedVersion(long entryId) => _requestedVersions.GetValueOrDefault(entryId);
    /// <summary>查询出现项的来源范围。</summary>
    public int SourceScope(long entryId) => _sourceScopes.GetValueOrDefault(entryId, -1);
    /// <summary>设置一个出现项的精确版本。</summary>
    public void SetRequestedVersion(long entryId, int versionId)
    {
        if (entryId <= 0 || !_entries.Exists(entry => entry.Id == entryId)) return;
        if (RequestedVersion(entryId) == Math.Max(0, versionId)) return;
        if (versionId > 0) _requestedVersions[entryId] = versionId;
        else _requestedVersions.Remove(entryId);
        CommitOrderChange();
    }
    /// <summary>为来源页面建立的队列保存范围，文件夹可固定全部文件。</summary>
    public void ConfigureSource(int sourceId, bool exactFiles = false)
    {
        bool changed = false;
        foreach (var entry in _entries)
        {
            if (SourceScope(entry.Id) != sourceId)
            {
                _sourceScopes[entry.Id] = sourceId;
                changed = true;
            }
            if (exactFiles && RequestedVersion(entry.Id) != entry.MusicId)
            {
                _requestedVersions[entry.Id] = entry.MusicId;
                changed = true;
            }
        }
        if (changed) CommitOrderChange();
    }
    /// <summary>配置歌单出现项的固定版本，保留重复位置。</summary>
    public void ConfigurePlaylist(int[] playlistEntries, int[] requestedVersions, int sourceScope)
    {
        if (playlistEntries.Length != _entries.Count || requestedVersions.Length != _entries.Count) return;
        bool changed = false;
        for (int i = 0; i < _entries.Count; i++)
        {
            long id = _entries[i].Id;
            if (PlaylistEntry(id) != playlistEntries[i])
            {
                _playlistEntries[id] = playlistEntries[i];
                changed = true;
            }
            if (SourceScope(id) != sourceScope)
            {
                _sourceScopes[id] = sourceScope;
                changed = true;
            }
            if (requestedVersions[i] > 0 && RequestedVersion(id) != requestedVersions[i])
            {
                _requestedVersions[id] = requestedVersions[i];
                changed = true;
            }
        }
        if (changed) CommitOrderChange();
    }
    public void RestoreEntries(long[]? ids, long[]? order, int[]? musicIds, long currentId,
        int[]? requestedVersions = null, int[]? sourceScopes = null, bool legacyExact = false, int[]? playlistEntries = null,
        bool restoreRandomOrder = true)
    {
        if (ids is null || order is null || musicIds is null || ids.Length != Sequential.Count || musicIds.Length != ids.Length) return;
        var seen = new HashSet<long>();
        for (int i = 0; i < ids.Length; i++)
            if (ids[i] <= 0 || !seen.Add(ids[i]) || Sequential[i].Id != musicIds[i]) return;
        if (order.Length != ids.Length || !seen.SetEquals(order) || order.Distinct().Count() != order.Length) return;
        _entries = new(ids.Length);
        _requestedVersions.Clear();
        _sourceScopes.Clear();
        _playlistEntries.Clear();
        var byId = new Dictionary<long, Entry>(ids.Length);
        for (int i = 0; i < ids.Length; i++)
        {
            var entry = new Entry(ids[i], Sequential[i]);
            _entries.Add(entry);
            byId.Add(entry.Id, entry);
            _nextId = Math.Max(_nextId, entry.Id);
            int requested = requestedVersions?.Length == ids.Length ? requestedVersions[i] : legacyExact ? musicIds[i] : 0;
            if (requested > 0) _requestedVersions[entry.Id] = requested;
            if (sourceScopes?.Length == ids.Length) _sourceScopes[entry.Id] = sourceScopes[i];
            if (playlistEntries?.Length == ids.Length) _playlistEntries[entry.Id] = playlistEntries[i];
        }
        _currentEntryId = seen.Contains(currentId) ? currentId : 0;
        if (Mode == PlayMode.RandomLoop && !restoreRandomOrder)
        {
            RebuildOrder(entriesChanged: true);
            return;
        }
        _order = Mode == PlayMode.RandomLoop ? order.Select(id => byId[id]).ToList() : new(_entries);
        PublishOrder();
    }
    /// <summary>WinUI reports a single-selection drag as a Move or a pair of indexed edits.</summary>
    public void BeginReorder(object? owner = null)
    {
        if (IsReordering) return;
        _dragOwner = owner;
        _reorderPlaying = Playing;
        _reorderPlaying.CollectionChanged += OnDragCollectionChanged;
        OnPropertyChanged(nameof(IsReordering));
    }

    private void OnDragCollectionChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        if (_mutating || _dragNeedsRebuild || !ReferenceEquals(sender, Playing)) return;
        int from = change.OldStartingIndex;
        int to = change.NewStartingIndex;
        if (change.Action != NotifyCollectionChangedAction.Move)
        {
            if (_pendingDragEdit is null && (change.Action == NotifyCollectionChangedAction.Remove && change.OldItems?.Count == 1
                || change.Action == NotifyCollectionChangedAction.Add && change.NewItems?.Count == 1))
            {
                _pendingDragEdit = change;
                return;
            }
            var first = _pendingDragEdit;
            _pendingDragEdit = null;
            if (first?.Action == NotifyCollectionChangedAction.Remove && change.Action == NotifyCollectionChangedAction.Add
                && change.NewItems?.Count == 1 && ReferenceEquals(first.OldItems![0], change.NewItems[0]))
            {
                from = first.OldStartingIndex;
            }
            else if (first?.Action == NotifyCollectionChangedAction.Add && change.Action == NotifyCollectionChangedAction.Remove
                && change.OldItems?.Count == 1 && ReferenceEquals(first.NewItems![0], change.OldItems[0]))
            {
                to = first.NewStartingIndex;
                // WinUI inserted a second reference before removing the dragged occurrence.
                if (from > to) from--;
                else if (from < to) to--;
            }
            else
            {
                _dragNeedsRebuild = true;
                return;
            }
        }
        if (_pendingDragEdit is not null || (uint)from >= _order.Count || (uint)to >= _order.Count
            || _order.Count != Playing.Count || !ReferenceEquals(_order[from].Music, Playing[to]))
        {
            _dragNeedsRebuild = true;
            return;
        }
        if (from == to) return;
        MoveEntry(_order, from, to);
        if (ReferenceEquals(Sequential, Playing)) MoveEntry(_entries, from, to);
        _dragMoved = true;
    }

    private static void MoveEntry(List<Entry> entries, int from, int to)
    {
        var entry = entries[from];
        entries.RemoveAt(from);
        entries.Insert(to, entry);
    }

    public void EndReorder(object? owner = null)
    {
        if (_reorderPlaying is not { } source || owner is not null && !ReferenceEquals(owner, _dragOwner)) return;
        _dragOwner = null;
        source.CollectionChanged -= OnDragCollectionChanged;
        bool rebuild = _dragNeedsRebuild || _pendingDragEdit is not null;
        if (!_dragNeedsRebuild && ReferenceEquals(source, Playing) && _pendingDragEdit is { } pending)
        {
            // An actual deletion/insertion (e.g. a drop outside the list) keeps the
            // identities of the other copies, even when all refer to the same Music.
            if (pending.Action == NotifyCollectionChangedAction.Remove && (uint)pending.OldStartingIndex < _order.Count)
                _order.RemoveAt(pending.OldStartingIndex);
            else if (pending.Action == NotifyCollectionChangedAction.Add && (uint)pending.NewStartingIndex <= _order.Count)
                _order.Insert(pending.NewStartingIndex, new(++_nextId, source[pending.NewStartingIndex]));
        }
        bool moved = _dragMoved;
        _reorderPlaying = null;
        _pendingDragEdit = null;
        _dragNeedsRebuild = false;
        _dragMoved = false;
        if (!ReferenceEquals(source, Playing))
        {
            OnPropertyChanged(nameof(IsReordering));
            return;
        }
        if (rebuild)
        {
            // A reset or an unpaired edit can also change membership while the popup is open.
            _order = RebuildEntries(source, _order);
            if (ReferenceEquals(source, Sequential))
            {
                _entries = new(_order);
            }
            else
            {
                var remaining = new HashSet<long>(_order.Select(entry => entry.Id));
                _entries.RemoveAll(entry => !remaining.Remove(entry.Id));
                foreach (var entry in _order) if (remaining.Contains(entry.Id)) _entries.Add(entry);
                Sequential.CollectionChanged -= SequentialChanged;
                Sequential = new(_entries.Select(entry => entry.Music));
                Sequential.CollectionChanged += SequentialChanged;
                OnPropertyChanged(nameof(Sequential));
            }
            PruneEntryOptions();
        }
        if (moved || rebuild) CommitOrderChange();
        OnPropertyChanged(nameof(IsReordering));
    }

    /// <summary>按出现顺序把现有条目映射到给定顺序；未匹配的项创建新条目。</summary>
    private List<Entry> RebuildEntries(IReadOnlyList<Music> order, List<Entry> pool)
    {
        var available = new Dictionary<Music, Queue<Entry>>(ReferenceEqualityComparer.Instance);
        foreach (var entry in pool)
        {
            if (!available.TryGetValue(entry.Music, out var bucket)) available.Add(entry.Music, bucket = new());
            bucket.Enqueue(entry);
        }
        var updated = new List<Entry>(order.Count);
        foreach (var music in order)
            updated.Add(available.TryGetValue(music, out var bucket) && bucket.Count > 0 ? bucket.Dequeue() : new(++_nextId, music));
        return updated;
    }

    /// <summary>库刷新按条目批量替换引用，保留顺序和游标；避免每首更新都重建整条队列。</summary>
    public void ReconcileLibrary(IReadOnlyDictionary<int, Music> songs, Music? current, Func<int, int, Music?>? findDisplayVersion = null)
    {
        Dictionary<long, Entry?>? changes = null;
        bool persisted = false;
        bool referencesChanged = false;
        int written = 0;
        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            songs.TryGetValue(entry.Music.Id, out var refreshed);
            bool currentFile = entry.Music.Id == current?.Id && (_currentEntryId == 0 || entry.Id == _currentEntryId);
            var music = currentFile || entry.Music.Id == 0 ? entry.Music : refreshed;
            if ((refreshed is null || refreshed.IsMissing) && entry.Music.SongId > 0 && RequestedVersion(entry.Id) == 0)
                music = findDisplayVersion?.Invoke(refreshed?.SongId ?? entry.Music.SongId, SourceScope(entry.Id)) ?? music;
            if (music is null)
            {
                (changes ??= []).Add(entry.Id, null);
                persisted = true;
                referencesChanged = true;
                continue;
            }
            if (!ReferenceEquals(entry.Music, music) || entry.MusicId != music.Id)
            {
                persisted |= entry.MusicId != music.Id;
                referencesChanged |= !ReferenceEquals(entry.Music, music);
                entry = new(entry.Id, music);
                (changes ??= []).Add(entry.Id, entry);
            }
            _entries[written++] = entry;
        }
        if (changes is null)
        {
            // A file's availability can change in place. Playback observers still need to recheck it.
            CommitOrderChange(persisted: false);
            return;
        }
        bool removed = written != _entries.Count;
        _entries.RemoveRange(written, _entries.Count - written);
        if (removed) PruneEntryOptions();
        written = 0;
        for (int i = 0; i < _order.Count; i++)
        {
            var entry = _order[i];
            if (!changes.TryGetValue(entry.Id, out var replacement)) _order[written++] = entry;
            else if (replacement is { } retained) _order[written++] = retained;
        }
        _order.RemoveRange(written, _order.Count - written);
        if (!referencesChanged)
        {
            CommitOrderChange(persisted);
            return;
        }
        Sequential.CollectionChanged -= SequentialChanged;
        Sequential = new(_entries.Select(entry => entry.Music));
        Sequential.CollectionChanged += SequentialChanged;
        OnPropertyChanged(nameof(Sequential));
        PublishOrder(persisted);
    }
    private void SequentialChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_mutating) return;
        if (ReferenceEquals(sender, _reorderPlaying)) return;
        if (e.Action == NotifyCollectionChangedAction.Remove && e.OldStartingIndex >= 0)
            _entries.RemoveRange(e.OldStartingIndex, e.OldItems!.Count);
        else if (e.Action == NotifyCollectionChangedAction.Move && e.OldItems?.Count == 1)
        {
            var moved = _entries[e.OldStartingIndex];
            _entries.RemoveAt(e.OldStartingIndex);
            _entries.Insert(e.NewStartingIndex, moved);
        }
        _entries = RebuildEntries(Sequential, _entries);
        PruneEntryOptions();
        if (Mode == PlayMode.RandomLoop)
        {
            var remaining = new HashSet<long>(_entries.Select(entry => entry.Id));
            _order.RemoveAll(entry => !remaining.Contains(entry.Id));
            foreach (var entry in _order) remaining.Remove(entry.Id);
            foreach (var entry in _entries) if (remaining.Contains(entry.Id)) _order.Add(entry);
            PublishOrder();
        }
        else
        {
            _order = new(_entries);
            CommitOrderChange();
        }
    }
    private void PublishOrder(bool persisted = true)
    {
        var previous = Playing;
        Playing = Mode == PlayMode.RandomLoop ? new(_order.Select(entry => entry.Music)) : Sequential;
        if (!ReferenceEquals(previous, Playing)) EndReorder();
        OnPropertyChanged(nameof(Playing));
        CommitOrderChange(persisted);
    }

    private void PruneEntryOptions()
    {
        if (_requestedVersions.Count == 0 && _sourceScopes.Count == 0 && _playlistEntries.Count == 0) return;
        var retained = new HashSet<long>(_entries.Select(static entry => entry.Id));
        foreach (var key in _requestedVersions.Keys.ToArray()) if (!retained.Contains(key)) _requestedVersions.Remove(key);
        foreach (var key in _sourceScopes.Keys.ToArray()) if (!retained.Contains(key)) _sourceScopes.Remove(key);
        foreach (var key in _playlistEntries.Keys.ToArray()) if (!retained.Contains(key)) _playlistEntries.Remove(key);
    }
    public BulkObservableCollection<Music> Sequential { get; private set; } = [];
    public BulkObservableCollection<Music> Playing { get; private set; } = [];
    private PlayMode _mode = PlayMode.ListLoop;
    public PlayMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            EndReorder();
            SetProperty(ref _mode, value);
            RebuildOrder();
        }
    }

    public void Replace(BulkObservableCollection<Music>? songs, int sourceScope = -1, bool exactFiles = false,
        int[]? playlistEntries = null, int[]? requestedVersions = null)
    {
        if (ReferenceEquals(Sequential, songs)) return;
        bool entriesChanged = _entries.Count != 0 || songs?.Count > 0;
        Sequential.CollectionChanged -= SequentialChanged;
        Sequential = songs ?? [];
        Sequential.CollectionChanged += SequentialChanged;
        _entries = new(Sequential.Count);
        _requestedVersions.Clear();
        _sourceScopes.Clear();
        _playlistEntries.Clear();
        for (int i = 0; i < Sequential.Count; i++)
        {
            var music = Sequential[i];
            long entryId = ++_nextId;
            _entries.Add(new(entryId, music));
            if (sourceScope != -1) _sourceScopes[entryId] = sourceScope;
            if (playlistEntries is not null) _playlistEntries[entryId] = playlistEntries[i];
            int requested = exactFiles ? music.Id : requestedVersions?[i] ?? 0;
            if (requested > 0) _requestedVersions[entryId] = requested;
        }
        _currentEntryId = 0;
        OnPropertyChanged(nameof(Sequential));
        RebuildOrder(entriesChanged);
    }

    private void RebuildOrder(bool entriesChanged = false)
    {
        var oldOrder = _order;
        _order = new(_entries);
        if (Mode == PlayMode.RandomLoop)
            for (int i = _order.Count - 1; i > 0; i--)
            {
                int j = Random.Shared.Next(i + 1);
                (_order[i], _order[j]) = (_order[j], _order[i]);
            }
        bool persisted = entriesChanged || oldOrder.Count != _order.Count;
        for (int i = 0; !persisted && i < _order.Count; i++)
            persisted = oldOrder[i].Id != _order[i].Id;
        PublishOrder(persisted);
    }

    /// <summary>优先对象身份；库外 Id=0 必须比较路径，不能把任意外部文件视为同一曲。</summary>
    public int IndexOf(Music? current)
    {
        if (current is null) return -1;
        for (int i = 0; i < _order.Count; i++)
            if (_order[i].Id == _currentEntryId && SameSong(_order[i].Music, current)) return i;
        for (int i = 0; i < Playing.Count; i++)
            if (ReferenceEquals(Playing[i], current)) return i;
        for (int i = 0; i < Playing.Count; i++)
            if (current.Id != 0 ? Playing[i].Id == current.Id
                : Playing[i].Id == 0 && string.Equals(Playing[i].LocalTrackKey, current.LocalTrackKey, StringComparison.OrdinalIgnoreCase)) return i;
        if (current.SongId > 0)
            for (int i = 0; i < Playing.Count; i++) if (Playing[i].SongId == current.SongId) return i;
        return -1;
    }

    private static bool SameSong(Music left, Music right) => ReferenceEquals(left, right) || left.Id > 0 && left.Id == right.Id ||
        left.SongId > 0 && left.SongId == right.SongId;

    public void InsertNext(Music? current, IEnumerable<Music> songs, int sourceScope = -1, bool exactFiles = false,
        int[]? playlistEntries = null, int[]? requestedVersions = null)
    {
        List<Music> batch = [];
        foreach (var song in songs) if (song is not null) batch.Add(song);
        if (batch.Count == 0) return;
        int index = IndexOf(current);
        int insertion = index < 0 ? Playing.Count : index + 1;
        var entries = new List<Entry>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            var music = batch[i];
            long id = ++_nextId;
            entries.Add(new(id, music));
            if (sourceScope != -1) _sourceScopes[id] = sourceScope;
            if (playlistEntries is not null) _playlistEntries[id] = playlistEntries[i];
            int requested = exactFiles ? music.Id : requestedVersions?[i] ?? 0;
            if (requested > 0) _requestedVersions[id] = requested;
        }
        _mutating = true;
        try
        {
            if (ReferenceEquals(Sequential, Playing))
            {
                _entries.InsertRange(insertion, entries);
                _order.InsertRange(insertion, entries);
                Sequential.InsertRange(insertion, batch);
            }
            else
            {
                _entries.AddRange(entries);
                _order.InsertRange(insertion, entries);
                Sequential.AddRange(batch);
                Playing.InsertRange(insertion, batch);
            }
        }
        finally { _mutating = false; }
        CommitOrderChange();
    }
}

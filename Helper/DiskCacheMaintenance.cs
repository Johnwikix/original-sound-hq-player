using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Helper;

internal enum DiskCacheKind { Display, Cover, Audio, Loudness }
internal readonly record struct DiskCacheFile(string Path, long Length, DateTime Written, DiskCacheKind Kind);

/// <summary>One budget for the active cache location. File producers never enumerate or trim the cache.</summary>
internal sealed class DiskCacheMaintenance(RemoteAudioCache audio, Action<Exception> log)
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, PlaybackCoverCache.PublishedFile> _published = new(StringComparer.OrdinalIgnoreCase);
    private bool _active;
    private bool _usageChanged;
    private Task _work = Task.CompletedTask;
    private Task? _stopping;
    private FileSystemWatcher? _analysisWatcher;
    private RemoteAudioCache.DiskPolicy? _policy;
    private int _generation;
    private CoverDiskMaintenance.Inventory? _covers;
    private long _otherBytes;
    private long _legacyBytes;
    internal event Action? Trimmed;
    internal Task WhenIdle { get { lock (_gate) return _work; } }

    internal void Start()
    {
        lock (_gate)
        {
            if (_active || _stopping is not null) return;
            _active = true;
            PlaybackCoverCache.Published += OnPublished;
            audio.DiskUsageChanged += OnUsageChanged;
            OnUsageChanged();
        }
    }

    private void OnUsageChanged()
    {
        lock (_gate)
        {
            if (!_active) return;
            _usageChanged = true;
            Schedule();
        }
    }

    private void OnPublished(PlaybackCoverCache.PublishedFile file)
    {
        var policy = audio.Policy;
        if (policy is null || !CoverDiskMaintenance.TracksPublication(policy.Root, file.Path, policy.LimitBytes.HasValue))
            return;
        lock (_gate)
        {
            if (!_active) return;
            _published[file.Path] = file;
            Schedule();
        }
    }

    private void Schedule()
    {
        if (_work.IsCompleted) _work = Task.Run(DrainAsync);
    }

    private async Task DrainAsync()
    {
        var token = _stop.Token;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                try { Maintain(token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    _covers = null;
                    log(ex);
                }
                lock (_gate)
                {
                    if (_usageChanged || _published.Count > 0) continue;
                    _work = Task.CompletedTask;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void Maintain(CancellationToken token)
    {
        var policy = audio.Policy;
        int generation = PlaybackCoverCache.Generation;
        bool refresh;
        PlaybackCoverCache.PublishedFile[] changes;
        lock (_gate)
        {
            if (!ReferenceEquals(policy, audio.Policy)) return;
            refresh = _usageChanged;
            _usageChanged = false;
            changes = [.. _published.Values];
            _published.Clear();
        }
        if (policy is null) return;
        if (PlaybackCoverCache.IsClearing)
        {
            OnUsageChanged();
            return;
        }
        string root = policy.Root;
        bool limited = policy.LimitBytes.HasValue;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(policy, audio.Policy) &&
            !PlaybackCoverCache.IsClearing && generation == PlaybackCoverCache.Generation;

        if (!ReferenceEquals(policy, _policy) || _generation != generation || _covers is null)
        {
            _analysisWatcher?.Dispose();
            _analysisWatcher = null;
            _policy = policy;
            _generation = generation;
            _covers = null;
            if (limited)
            {
                WatchAnalysis(root);
                // Legacy matches live beside user files, so their space counts but their names alone cannot authorize deletion.
                _legacyBytes = CoverDiskMaintenance.CanReadLegacyMatches(root) ? CacheSizeCalculator.GetLegacyCoverBytes(root) : 0;
            }
            var inventory = new CoverDiskMaintenance.Inventory(limited);
            inventory.Inspect(root, token, Current);
            _covers = inventory;
            refresh = true;
        }
        if (!Current()) return;
        foreach (var change in changes)
        {
            if (change.Generation == generation && CoverDiskMaintenance.TracksPublication(root, change.Path, limited))
                _covers.Add(change.Path, change.Length, change.Written);
        }

        long previous = _covers.Bytes;
        _covers.RetireSuperseded(root, generation, token, Current);
        bool trimmed = previous != _covers.Bytes;
        if (policy.LimitBytes is long limit && Current())
        {
            // The large cover inventory is incremental. Recheck other producers on a change
            // or before eviction, including audio timestamps touched by recent playback.
            if (refresh && _covers.Bytes + _otherBytes <= limit)
                _otherBytes = MeasureOther(root, null, token);
            if (_covers.Bytes + _otherBytes > limit)
                trimmed |= Trim(_covers, policy, generation, limit, Current, token);
        }
        if (trimmed && Current()) Trimmed?.Invoke();
    }

    private bool Trim(CoverDiskMaintenance.Inventory covers, RemoteAudioCache.DiskPolicy policy, int generation, long limit,
        Func<bool> current, CancellationToken token)
    {
        string root = policy.Root;
        var files = new List<DiskCacheFile>(covers.Files);
        int audioRevision = audio.ContentsRevision;
        _otherBytes = MeasureOther(root, files, token);
        if (audioRevision != audio.ContentsRevision || !current() || covers.Bytes + _otherBytes <= limit)
            return false;
        // Discard derived display images first. All other caches share one age order.
        files.Sort(static (a, b) =>
        {
            int priority = (a.Kind != DiskCacheKind.Display).CompareTo(b.Kind != DiskCacheKind.Display);
            return priority != 0 ? priority : a.Written.CompareTo(b.Written);
        });
        bool audioChanged = false;
        long before = covers.Bytes + _otherBytes;
        try
        {
            foreach (var entry in files)
            {
                if (covers.Bytes + _otherBytes <= limit || !current()) break;
                if (entry.Kind is DiskCacheKind.Cover or DiskCacheKind.Display)
                {
                    covers.Evict(root, entry, generation, current);
                    continue;
                }
                try
                {
                    var file = new FileInfo(entry.Path);
                    if (!CoverDiskMaintenance.IsOwnedPath(root, file)) continue;
                    if (entry.Kind == DiskCacheKind.Audio)
                    {
                        if (!audio.TryEvict(policy, file, entry.Length, entry.Written)) continue;
                        audioChanged = true;
                    }
                    else if (!PlaybackCoverCache.TryEvict(file, entry.Length, entry.Written, generation, current)) continue;
                    _otherBytes -= entry.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log(ex); }
            }
        }
        finally
        {
            if (audioChanged) audio.NotifyEvicted();
        }
        return before > covers.Bytes + _otherBytes;
    }

    private long MeasureOther(string root, List<DiskCacheFile>? candidates, CancellationToken token)
    {
        long total = _legacyBytes;
        if (CoverDiskMaintenance.IsOwnedDirectory(new DirectoryInfo(WebDavCachePaths.Root(root))))
            Add(WebDavCachePaths.Audio(root), DiskCacheKind.Audio, static name => HasDigest(name, ".audio"));
        string analysis = Path.Combine(root, "Analysis");
        if (CoverDiskMaintenance.IsOwnedDirectory(new DirectoryInfo(analysis)))
        {
            // SQLite owns the database and its sidecars. Account for them without unlinking an attached database.
            foreach (var file in CoverDiskMaintenance.EnumerateOwned(analysis,
                static name => name is "Features.db" or "Features.db-wal" or "Features.db-shm" or "Features.db-journal"))
                total += file.Length;
            Add(Path.Combine(analysis, "Loudness"), DiskCacheKind.Loudness, static name => HasDigest(name, ".bin"));
        }
        // Count the whole reservation once, rather than also counting the growing .part file.
        return total + audio.ReservedBytes;

        void Add(string directory, DiskCacheKind kind, Func<string, bool> owns)
        {
            foreach (var file in CoverDiskMaintenance.EnumerateOwned(directory, owns))
            {
                token.ThrowIfCancellationRequested();
                total += file.Length;
                candidates?.Add(new(file.FullName, file.Length, file.LastWriteTimeUtc, kind));
            }
        }

        static bool HasDigest(string name, string suffix) => name.Length == 64 + suffix.Length &&
            name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
            name.AsSpan(0, 64).IndexOfAnyExcept("0123456789ABCDEF") < 0;
    }

    private void WatchAnalysis(string root)
    {
        // Loudness measurements are committed by the audio process, outside this process's publication events.
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "Analysis"));
            if (!CoverDiskMaintenance.IsOwnedDirectory(directory)) return;
            _analysisWatcher = new FileSystemWatcher(directory.FullName)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.DirectoryName,
                IncludeSubdirectories = true
            };
            _analysisWatcher.Created += AnalysisChanged;
            _analysisWatcher.Deleted += AnalysisChanged;
            _analysisWatcher.Renamed += AnalysisChanged;
            _analysisWatcher.Changed += AnalysisChanged;
            _analysisWatcher.Error += AnalysisError;
            _analysisWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _analysisWatcher?.Dispose();
            _analysisWatcher = null;
            log(ex);
        }
    }

    private void AnalysisChanged(object sender, FileSystemEventArgs args)
    {
        if (audio.Policy?.LimitBytes is null) return;
        if (args.Name is "Features.db" or "Features.db-wal" or "Loudness" ||
            args.Name?.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) == true)
            OnUsageChanged();
    }

    private void AnalysisError(object sender, ErrorEventArgs args)
    {
        log(args.GetException());
        OnUsageChanged();
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopping is not null) return _stopping;
            _active = false;
            PlaybackCoverCache.Published -= OnPublished;
            audio.DiskUsageChanged -= OnUsageChanged;
            _stop.Cancel();
            return _stopping = FinishAsync(_work);
        }
    }

    private async Task FinishAsync(Task pending)
    {
        try { await pending.ConfigureAwait(false); }
        finally
        {
            _analysisWatcher?.Dispose();
            Trimmed = null;
            _stop.Dispose();
            _covers = null;
            _published.Clear();
        }
    }
}

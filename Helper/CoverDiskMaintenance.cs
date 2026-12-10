using AnimatedWin2dControls.Impressionist;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Helper;

internal static class CoverDiskMaintenance
{
    private const long Budget = 512L * 1024 * 1024;
    private const long RemoteBudget = 256L * 1024 * 1024;
    private const string LegacyMatchesCleared = ".legacy-matches-cleared";

    internal static void Trim(string root, long retainedBytes = Budget, string? currentFile = null, CancellationToken token = default) =>
        new Inventory(remote: false).InspectAndTrim(root, retainedBytes, currentFile, token);

    internal static void TrimRemote(string root, long retainedBytes = RemoteBudget, string? currentFile = null, CancellationToken token = default) =>
        new Inventory(remote: true).InspectAndTrim(root, retainedBytes, currentFile, token);

    private readonly record struct CacheFile(string Path, long Length, DateTime Written, bool IsDisplay);

    private sealed class Inventory(bool remote)
    {
        private readonly Dictionary<string, CacheFile> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _retirementCandidates = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _legacyThumbnails = new(StringComparer.OrdinalIgnoreCase);
        private long _bytes;

        internal void InspectAndTrim(string root, long budget, string? currentFile, CancellationToken token)
        {
            int generation = PlaybackCoverCache.Generation;
            Inspect(root, token);
            Trim(root, budget, currentFile, generation, token);
        }

        internal void Inspect(string root, CancellationToken token)
        {
            foreach (var file in remote ? EnumerateRemote(root) : Enumerate(root))
            {
                token.ThrowIfCancellationRequested();
                if (file.Exists) Add(file.FullName, file.Length, file.LastWriteTimeUtc);
            }
        }

        internal void Add(string path, long length, DateTime written)
        {
            Remove(path);
            if (length == 0) return;
            string name = Path.GetFileName(path);
            string? displaySuffix = PlaybackCoverImage.GetDisplayCacheSuffix(name);
            _files[path] = new(path, length, written, remote && displaySuffix is not null);
            _bytes += length;

            if (displaySuffix == PlaybackCoverImage.LegacyCacheSuffix)
                _retirementCandidates.Add(path);
            else if (displaySuffix == PlaybackCoverImage.CacheSuffix &&
                PlaybackCoverImage.GetLegacyCachePath(path) is { } legacy && _files.ContainsKey(legacy))
                _retirementCandidates.Add(legacy);

            int size = GetThumbnailSize(name, out string? hash);
            if (hash is null) return;
            if (IsLegacyThumbnailSize(size))
            {
                if (!_legacyThumbnails.TryGetValue(hash, out var files)) _legacyThumbnails.Add(hash, files = new(1));
                files.Add(path);
                _retirementCandidates.Add(path);
            }
            else if (size == CoverImageLimits.MaxOutputDimension && _legacyThumbnails.TryGetValue(hash, out var oldFiles))
            {
                _retirementCandidates.UnionWith(oldFiles);
            }
        }

        private void Remove(string path)
        {
            if (!_files.Remove(path, out var entry)) return;
            _bytes -= entry.Length;
            _retirementCandidates.Remove(path);
            int size = GetThumbnailSize(Path.GetFileName(path), out string? hash);
            if (hash is not null && IsLegacyThumbnailSize(size) && _legacyThumbnails.TryGetValue(hash, out var files))
            {
                files.Remove(path);
                if (files.Count == 0) _legacyThumbnails.Remove(hash);
            }
        }

        internal void Trim(string root, long retainedBytes, string? currentFile, int generation, CancellationToken token)
        {
            if (PlaybackCoverCache.IsClearing || generation != PlaybackCoverCache.Generation) return;
            if (_retirementCandidates.Count == 0 && _bytes <= retainedBytes) return;
            string cache = remote ? WebDavCachePaths.Root(root) : Path.Combine(root, "Cache");
            if (!IsOwnedDirectory(new DirectoryInfo(cache))) return;

            // Inspect each obsolete name on discovery or when its replacement is published.
            // A display copy without a replacement may still be the only offline cover.
            if (_retirementCandidates.Count != 0)
            {
                var candidates = new List<string>(_retirementCandidates);
                _retirementCandidates.Clear();
                foreach (string obsoletePath in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (generation != PlaybackCoverCache.Generation) return;
                    if (_files.TryGetValue(obsoletePath, out var file) && CanRetire(root, file)) Evict(file, generation);
                }
            }

            if (_bytes <= retainedBytes) return;
            var files = new List<CacheFile>(_files.Values);
            files.Sort(static (left, right) => left.IsDisplay != right.IsDisplay
                ? right.IsDisplay.CompareTo(left.IsDisplay) : left.Written.CompareTo(right.Written));
            string? currentRaw = currentFile is { } path && PlaybackCoverImage.GetDisplayCacheSuffix(path) is { } suffix
                ? path[..^suffix.Length] + ".bin" : currentFile;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (_bytes <= retainedBytes || generation != PlaybackCoverCache.Generation) break;
                if (string.Equals(file.Path, currentFile, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(file.Path, currentRaw, StringComparison.OrdinalIgnoreCase)) continue;
                Evict(file, generation);
            }
        }

        private static bool CanRetire(string root, CacheFile file)
        {
            try
            {
                if (!file.Path.EndsWith(PlaybackCoverImage.LegacyCacheSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    int size = GetThumbnailSize(Path.GetFileName(file.Path), out string? hash);
                    if (hash is null || !IsLegacyThumbnailSize(size)) return false;
                    var thumbnails = new DirectoryInfo(Path.Combine(root, "Cache", "Thumbnails"));
                    if (!IsOwnedDirectory(thumbnails)) return false;
                    string name = FormattableString.Invariant($"{hash}_{CoverImageLimits.MaxOutputDimension}.bmp");
                    return CoverThumbnail.IsValidCache(Path.Combine(thumbnails.FullName, name), file.Written);
                }

                string stem = file.Path[..^PlaybackCoverImage.LegacyCacheSuffix.Length];
                DateTime rawTime = File.GetLastWriteTimeUtc(stem + ".bin");
                DateTime sourceTime = rawTime > file.Written ? rawTime : file.Written;
                return PlaybackCoverImage.IsValidCache(stem + PlaybackCoverImage.CacheSuffix, sourceTime);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        private void Evict(CacheFile file, int generation)
        {
            try
            {
                var info = new FileInfo(file.Path);
                if (!IsOwnedDirectory(info.Directory!)) return;
                if (PlaybackCoverCache.TryEvict(info, file.Length, file.Written, generation) ||
                    !info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    Remove(file.Path);
                else
                    Add(file.Path, info.Length, info.LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void Clear(string root)
    {
        foreach (var file in Enumerate(root))
            TryDelete(file);
        if (string.IsNullOrWhiteSpace(root)) return;
        var cache = new DirectoryInfo(Path.Combine(root, "Cache"));
        if (!cache.Exists) cache.Create();
        // Old releases left title-based .bin files at the selected root, which can also hold user files.
        // Remember the clear without deleting unrelated files from that root.
        if (IsOwnedDirectory(cache))
        {
            string marker = Path.Combine(cache.FullName, LegacyMatchesCleared);
            using var file = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        }
    }

    internal static bool CanReadLegacyMatches(string root) =>
        !string.IsNullOrWhiteSpace(root) && !File.Exists(Path.Combine(root, "Cache", LegacyMatchesCleared));

    private static bool TryDelete(FileInfo file)
    {
        try { file.Delete(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static IEnumerable<FileInfo> Enumerate(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) yield break;
        string cache = Path.Combine(root, "Cache");
        if (!IsOwnedDirectory(new DirectoryInfo(cache))) yield break;
        foreach (var file in EnumerateOwned(cache, static name =>
            HasKeySuffix(name, "_raw.bin") || IsDisplay(name) || IsThumbnail(name)))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Thumbnails"), IsThumbnail))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Display"), IsDisplay))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Matched"), static name =>
            name.Length == 68 && HasKeySuffix(name, ".bin")))
            yield return file;
    }

    private static bool HasKeySuffix(string name, string suffix) =>
        name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && WebDavCachePaths.IsCoverKey(name[..^suffix.Length]);

    private static bool IsDisplay(string name) =>
        PlaybackCoverImage.GetDisplayCacheSuffix(name) is { } suffix && HasKeySuffix(name, suffix);

    private static IEnumerable<FileInfo> EnumerateRemote(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !IsOwnedDirectory(new DirectoryInfo(WebDavCachePaths.Root(root)))) yield break;
        foreach (var file in EnumerateOwned(WebDavCachePaths.Covers(root), static name => HasKeySuffix(name, "_raw.bin") || IsDisplay(name)))
            yield return file;
    }

    private static bool IsThumbnail(string name) => GetThumbnailSize(name, out _) >= 0;

    private static bool IsLegacyThumbnailSize(int size) =>
        size > CoverImageLimits.MaxOutputDimension && size <= CoverThumbnail.LegacyMaxDimension;

    private static int GetThumbnailSize(string name, out string? hash)
    {
        hash = null;
        if (!name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)) return -1;
        var stem = name.AsSpan(0, name.Length - ".bmp".Length);
        int separator = stem.LastIndexOf('_');
        if (separator <= 0 || stem[(separator + 1)..].Length is < 1 or > 4 ||
            !int.TryParse(stem[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int size)) return -1;
        string key = stem[..separator].ToString();
        if (!WebDavCachePaths.IsCoverKey(key)) return -1;
        hash = key;
        return size;
    }

    private static IEnumerable<FileInfo> EnumerateOwned(string folder, Func<string, bool> owns)
    {
        var directory = new DirectoryInfo(folder);
        // Cache leaves are controlled by the application. A junction may point at unrelated files.
        if (!IsOwnedDirectory(directory)) yield break;
        foreach (var file in directory.EnumerateFiles())
            if (owns(file.Name) && (file.Attributes & FileAttributes.ReparsePoint) == 0)
                yield return file;
    }

    internal static bool IsOwnedDirectory(DirectoryInfo directory) =>
        directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0;

    internal sealed class BackgroundMaintenance
    {
        private sealed class PendingInventory(string root, int generation, bool remote)
        {
            internal readonly string Root = root;
            internal readonly int Generation = generation;
            internal readonly bool Remote = remote;
            internal readonly Dictionary<string, PlaybackCoverCache.PublishedFile> Changes = new(StringComparer.OrdinalIgnoreCase);
            internal Inventory? Files;
            internal string? CurrentPath;
            internal bool NeedsWork;
        }

        private readonly Func<string> _readRoot;
        private readonly Action<Exception> _log;
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private Task _work = Task.CompletedTask;
        private PendingInventory? _local;
        private PendingInventory? _remote;

        internal BackgroundMaintenance(Func<string> readRoot, Action<Exception> log)
        {
            _readRoot = readRoot;
            _log = log;
            PlaybackCoverCache.Published += OnPublished;
        }

        internal void ScheduleInitialTrim()
        {
            string root = _readRoot();
            if (string.IsNullOrWhiteSpace(root)) return;
            int generation = PlaybackCoverCache.Generation;
            lock (_gate)
            {
                if (_stop.IsCancellationRequested) return;
                var local = GetInventory(ref _local, root, generation, remote: false);
                var remote = GetInventory(ref _remote, root, generation, remote: true);
                local.NeedsWork |= local.Files is null;
                remote.NeedsWork |= remote.Files is null;
                if ((local.NeedsWork || remote.NeedsWork) && _work.IsCompleted)
                    _work = Task.Run(DrainAsync);
            }
        }

        private static PendingInventory GetInventory(ref PendingInventory? current, string root, int generation, bool remote)
        {
            if (current is null || current.Generation != generation || current.Root != root)
                current = new PendingInventory(root, generation, remote);
            return current;
        }

        private void OnPublished(PlaybackCoverCache.PublishedFile publication)
        {
            try
            {
                string root = _readRoot();
                if (string.IsNullOrWhiteSpace(root)) return;
                string path = Path.GetFullPath(publication.Path);
                string? directory = Path.GetDirectoryName(path);
                string local = Path.Combine(Path.GetFullPath(root), "Cache");
                bool remote = string.Equals(directory, WebDavCachePaths.Covers(root), StringComparison.OrdinalIgnoreCase);
                if (!remote && !string.Equals(directory, local, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetDirectoryName(directory), local, StringComparison.OrdinalIgnoreCase)) return;

                lock (_gate)
                {
                    if (_stop.IsCancellationRequested) return;
                    ref var current = ref (remote ? ref _remote : ref _local);
                    var inventory = GetInventory(ref current, root, publication.Generation, remote);
                    inventory.Changes[path] = publication;
                    inventory.CurrentPath = path;
                    inventory.NeedsWork = true;
                    if (_work.IsCompleted) _work = Task.Run(DrainAsync);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { _log(ex); }
        }

        private async Task DrainAsync()
        {
            var token = _stop.Token;
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                    PendingInventory? local, remote;
                    lock (_gate)
                    {
                        (local, remote) = (_local, _remote);
                    }
                    if (local is not null) RunTrim(local, token);
                    if (remote is not null) RunTrim(remote, token);
                    lock (_gate)
                    {
                        if (_local?.NeedsWork == true || _remote?.NeedsWork == true) continue;
                        _work = Task.CompletedTask;
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private void RunTrim(PendingInventory candidate, CancellationToken token)
        {
            try
            {
                lock (_gate)
                {
                    if (!candidate.NeedsWork) return;
                    candidate.NeedsWork = false;
                }
                if (candidate.Generation != PlaybackCoverCache.Generation || candidate.Root != _readRoot())
                {
                    lock (_gate) candidate.Changes.Clear();
                    return;
                }

                var files = candidate.Files;
                if (files is null)
                {
                    files = new Inventory(candidate.Remote);
                    files.Inspect(candidate.Root, token);
                }

                string? current;
                lock (_gate)
                {
                    candidate.Files = files;
                    foreach (var change in candidate.Changes)
                        files.Add(change.Key, change.Value.Length, change.Value.Written);
                    candidate.Changes.Clear();
                    candidate.NeedsWork = false;
                    current = candidate.CurrentPath;
                }
                files.Trim(candidate.Root, candidate.Remote ? RemoteBudget : Budget, current, candidate.Generation, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { _log(ex); }
        }

        internal async Task StopAsync()
        {
            PlaybackCoverCache.Published -= OnPublished;
            _stop.Cancel();
            Task work;
            lock (_gate) work = _work;
            await work.ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}

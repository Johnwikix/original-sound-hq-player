using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Helper;

internal static class CoverDiskMaintenance
{
    private const long Budget = 512L * 1024 * 1024;
    private const long RemoteBudget = 256L * 1024 * 1024;

    internal static void Trim(string root, long retainedBytes = Budget, string? currentFile = null, CancellationToken token = default) =>
        Trim(Enumerate(root), retainedBytes, currentFile, preferOriginals: false, token);

    internal static void TrimRemote(string root, long retainedBytes = RemoteBudget, string? currentFile = null, CancellationToken token = default) =>
        Trim(EnumerateRemote(root), retainedBytes, currentFile, preferOriginals: true, token);

    private readonly record struct CacheFile(FileInfo Info, long Length, DateTime Written, bool IsDisplay);

    private static void Trim(IEnumerable<FileInfo> candidates, long retainedBytes, string? currentFile, bool preferOriginals, CancellationToken token)
    {
        if (PlaybackCoverCache.IsClearing) return;
        var files = new List<CacheFile>();
        long total = 0;
        foreach (var file in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!file.Exists) continue;
            long length = file.Length;
            total += length;
            if (length > 0)
                files.Add(new(file, length, file.LastWriteTimeUtc, preferOriginals && IsDisplay(file.Name)));
        }
        if (total <= retainedBytes) return;

        files.Sort(static (left, right) => left.IsDisplay != right.IsDisplay
            ? right.IsDisplay.CompareTo(left.IsDisplay) : left.Written.CompareTo(right.Written));
        string? currentRaw = currentFile is { } path && IsDisplay(Path.GetFileName(path))
            ? path[..^PlaybackCoverImage.CacheSuffix.Length] + ".bin" : currentFile;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (total <= retainedBytes) break;
            if (string.Equals(file.Info.FullName, currentFile, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(file.Info.FullName, currentRaw, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                if (PlaybackCoverCache.TryEvict(file.Info, file.Length, file.Written)) total -= file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void Clear(string root)
    {
        foreach (var file in Enumerate(root))
            TryDelete(file);
    }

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
            HasKeySuffix(name, "_raw.bin") || HasKeySuffix(name, PlaybackCoverImage.CacheSuffix) || IsThumbnail(name)))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Thumbnails"), IsThumbnail))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Display"), static name => HasKeySuffix(name, PlaybackCoverImage.CacheSuffix)))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Matched"), static name =>
            name.Length == 68 && HasKeySuffix(name, ".bin")))
            yield return file;
    }

    private static bool HasKeySuffix(string name, string suffix) =>
        name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && WebDavCachePaths.IsCoverKey(name[..^suffix.Length]);

    private static bool IsDisplay(string name) => HasKeySuffix(name, PlaybackCoverImage.CacheSuffix);

    private static IEnumerable<FileInfo> EnumerateRemote(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !IsOwnedDirectory(new DirectoryInfo(WebDavCachePaths.Root(root)))) yield break;
        foreach (var file in EnumerateOwned(WebDavCachePaths.Covers(root), static name => HasKeySuffix(name, "_raw.bin") || IsDisplay(name)))
            yield return file;
    }

    private static bool IsThumbnail(string name)
    {
        if (!name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = name.AsSpan(0, name.Length - ".bmp".Length);
        int separator = stem.LastIndexOf('_');
        return separator > 0 && stem[(separator + 1)..].Length is > 0 and <= 4 &&
            stem[(separator + 1)..].IndexOfAnyExceptInRange('0', '9') < 0 &&
            WebDavCachePaths.IsCoverKey(stem[..separator].ToString());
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
        private readonly Func<string> _readRoot;
        private readonly Action<Exception> _log;
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private Task _work = Task.CompletedTask;
        private (string Root, string Path)? _local;
        private (string Root, string Path)? _remote;

        internal BackgroundMaintenance(Func<string> readRoot, Action<Exception> log)
        {
            _readRoot = readRoot;
            _log = log;
            PlaybackCoverCache.Published += OnPublished;
        }

        private void OnPublished(string path)
        {
            try
            {
                string root = _readRoot();
                if (string.IsNullOrWhiteSpace(root)) return;
                path = Path.GetFullPath(path);
                string? directory = Path.GetDirectoryName(path);
                string local = Path.Combine(Path.GetFullPath(root), "Cache");
                bool remote = string.Equals(directory, WebDavCachePaths.Covers(root), StringComparison.OrdinalIgnoreCase);
                if (!remote && !string.Equals(directory, local, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetDirectoryName(directory), local, StringComparison.OrdinalIgnoreCase)) return;

                lock (_gate)
                {
                    if (_stop.IsCancellationRequested) return;
                    if (remote) _remote = (root, path);
                    else _local = (root, path);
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
                    (string Root, string Path)? local, remote;
                    lock (_gate)
                    {
                        (local, remote) = (_local, _remote);
                        _local = _remote = null;
                    }
                    if (local is { } currentLocal) RunTrim(currentLocal, remote: false, token);
                    if (remote is { } currentRemote) RunTrim(currentRemote, remote: true, token);
                    lock (_gate)
                    {
                        if (_local is not null || _remote is not null) continue;
                        _work = Task.CompletedTask;
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private void RunTrim((string Root, string Path) candidate, bool remote, CancellationToken token)
        {
            try
            {
                if (remote) TrimRemote(candidate.Root, currentFile: candidate.Path, token: token);
                else Trim(candidate.Root, currentFile: candidate.Path, token: token);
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

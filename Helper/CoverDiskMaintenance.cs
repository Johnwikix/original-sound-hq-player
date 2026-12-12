using AnimatedWin2dControls.Impressionist;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Helper;

internal static class CoverDiskMaintenance
{
    private const string LegacyMatchesCleared = ".legacy-matches-cleared";

    internal sealed class Inventory(bool limited)
    {
        private readonly Dictionary<string, DiskCacheFile> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _retirementCandidates = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _legacyThumbnails = new(StringComparer.OrdinalIgnoreCase);
        internal long Bytes { get; private set; }
        internal IEnumerable<DiskCacheFile> Files => _files.Values;

        internal void Inspect(string root, CancellationToken token, Func<bool> current)
        {
            Read(Enumerate(root));
            Read(EnumerateRemote(root));

            void Read(IEnumerable<FileInfo> files)
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    if (!current()) return;
                    if (file.Exists && (limited || IsLegacy(file.Name)))
                        Add(file.FullName, file.Length, file.LastWriteTimeUtc);
                }
            }
        }

        private static bool IsLegacy(string name) =>
            name.EndsWith(PlaybackCoverImage.LegacyCacheSuffix, StringComparison.OrdinalIgnoreCase) ||
            IsLegacyThumbnailSize(GetThumbnailSize(name, out _));

        internal void Add(string path, long length, DateTime written)
        {
            Remove(path);
            if (length == 0) return;
            string name = Path.GetFileName(path);
            string? displaySuffix = PlaybackCoverImage.GetDisplayCacheSuffix(name);
            int size = GetThumbnailSize(name, out string? hash);
            // With no quota, only remember old formats that can later acquire a replacement.
            if (limited || displaySuffix == PlaybackCoverImage.LegacyCacheSuffix || IsLegacyThumbnailSize(size))
            {
                _files[path] = new(path, length, written, displaySuffix is null ? DiskCacheKind.Cover : DiskCacheKind.Display);
                Bytes += length;
            }

            if (displaySuffix == PlaybackCoverImage.LegacyCacheSuffix)
                _retirementCandidates.Add(path);
            else if (displaySuffix == PlaybackCoverImage.CacheSuffix &&
                PlaybackCoverImage.GetLegacyCachePath(path) is { } legacy && _files.ContainsKey(legacy))
                _retirementCandidates.Add(legacy);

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
            Bytes -= entry.Length;
            _retirementCandidates.Remove(path);
            int size = GetThumbnailSize(Path.GetFileName(path), out string? hash);
            if (hash is not null && IsLegacyThumbnailSize(size) && _legacyThumbnails.TryGetValue(hash, out var files))
            {
                files.Remove(path);
                if (files.Count == 0) _legacyThumbnails.Remove(hash);
            }
        }

        internal void RetireSuperseded(string root, int generation, CancellationToken token, Func<bool> current)
        {
            if (_retirementCandidates.Count == 0) return;
            var candidates = new List<string>(_retirementCandidates);
            _retirementCandidates.Clear();
            foreach (string path in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!current()) return;
                if (_files.TryGetValue(path, out var file) && CanRetire(root, file))
                    Evict(root, file, generation, current);
            }
        }

        private static bool CanRetire(string root, DiskCacheFile file)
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

        internal void Evict(string root, DiskCacheFile file, int generation, Func<bool> current)
        {
            try
            {
                var info = new FileInfo(file.Path);
                if (!IsOwnedPath(root, info)) return;
                if (PlaybackCoverCache.TryEvict(info, file.Length, file.Written, generation, current) ||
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
        foreach (var file in EnumerateOwned(cache, IsLocalCover))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Thumbnails"), IsThumbnail))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Display"), IsDisplay))
            yield return file;
        foreach (var file in EnumerateOwned(Path.Combine(cache, "Matched"), IsMatch))
            yield return file;
    }

    private static bool HasKeySuffix(string name, string suffix) =>
        name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && WebDavCachePaths.IsCoverKey(name[..^suffix.Length]);

    private static bool IsDisplay(string name) =>
        PlaybackCoverImage.GetDisplayCacheSuffix(name) is { } suffix && HasKeySuffix(name, suffix);

    private static bool IsMatch(string name) => name.Length == 68 && HasKeySuffix(name, ".bin");
    private static bool IsRemoteCover(string name) => HasKeySuffix(name, "_raw.bin") || IsDisplay(name);
    private static bool IsLocalCover(string name) => IsRemoteCover(name) || IsThumbnail(name);

    private static IEnumerable<FileInfo> EnumerateRemote(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !IsOwnedDirectory(new DirectoryInfo(WebDavCachePaths.Root(root)))) yield break;
        foreach (var file in EnumerateOwned(WebDavCachePaths.Covers(root), IsRemoteCover))
            yield return file;
    }

    internal static bool TracksPublication(string root, string path, bool limited)
    {
        string name = Path.GetFileName(path);
        if (!limited && !IsDisplay(name) && GetThumbnailSize(name, out _) < CoverImageLimits.MaxOutputDimension)
            return false;
        string? directory = Path.GetDirectoryName(path);
        string cache = Path.Combine(root, "Cache");
        if (string.Equals(directory, cache, StringComparison.OrdinalIgnoreCase))
            return IsLocalCover(name);
        if (string.Equals(directory, WebDavCachePaths.Covers(root), StringComparison.OrdinalIgnoreCase))
            return IsRemoteCover(name);
        if (string.Equals(directory, Path.Combine(cache, "Thumbnails"), StringComparison.OrdinalIgnoreCase))
            return IsThumbnail(name);
        if (string.Equals(directory, Path.Combine(cache, "Display"), StringComparison.OrdinalIgnoreCase))
            return IsDisplay(name);
        return string.Equals(directory, Path.Combine(cache, "Matched"), StringComparison.OrdinalIgnoreCase) && IsMatch(name);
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

    internal static IEnumerable<FileInfo> EnumerateOwned(string folder, Func<string, bool> owns)
    {
        var directory = new DirectoryInfo(folder);
        // Cache leaves are controlled by the application. A junction may point at unrelated files.
        if (!IsOwnedDirectory(directory)) yield break;
        foreach (var file in directory.EnumerateFiles())
            if (owns(file.Name) && (file.Attributes & FileAttributes.ReparsePoint) == 0)
                yield return file;
    }

    internal static bool IsOwnedPath(string root, FileInfo file)
    {
        for (var directory = file.Directory; directory is not null; directory = directory.Parent)
        {
            if (string.Equals(directory.FullName, root, StringComparison.OrdinalIgnoreCase)) return true;
            if (!IsOwnedDirectory(directory)) return false;
        }
        return false;
    }

    internal static bool IsOwnedDirectory(DirectoryInfo directory) =>
        directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0;
}

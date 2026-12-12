using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

internal static class LocalCoverSource
{
    private static readonly string[] Names =
        ["cover.jpg", "cover.jpeg", "cover.png", "folder.jpg", "folder.jpeg", "folder.png", "front.jpg", "front.jpeg", "front.png"];
    private const int ByteLimit = 16 * 1024 * 1024;
    private const int MetadataLifetimeMs = 10_000;
    internal readonly record struct AudioState(DateTime WrittenUtc, bool Exists);
    internal readonly record struct DirectoryState(string Revision, bool Exists);
    private sealed record AudioSnapshot(string Path, AudioState State, long Checked);
    private sealed record Snapshot(string Directory, string Metadata, DirectoryState State, long Checked);
    private sealed class Slot
    {
        internal readonly SemaphoreSlim Reader = new(1, 1);
        internal string? AudioPath;
        internal string? Revision;
        internal DateTime AudioTime;
        internal bool AudioExists;
        internal WeakReference<byte[]>? Picture;
    }

    // Bounded independently of library size. The weak reference shares a cold read among active consumers.
    private static readonly Slot[] Slots = Array.ConvertAll(new int[32], static _ => new Slot());
    private static Slot SlotFor(string key) => Slots[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % Slots.Length];
    private static readonly AudioSnapshot?[] AudioSnapshots = new AudioSnapshot?[1024];
    private static readonly Snapshot?[] DirectorySnapshots = new Snapshot?[256];
    private static readonly Lock MetadataPublication = new();
    private static long _cacheEpoch;

    private static int IndexFor(string key, int length) =>
        (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % length);

    // Only a live pair of recursive file and directory watchers can vouch for a library root.
    // At startup the existing cache is trusted. Store exceptions for changed paths and gaps in coverage.
    // All access is serialized with snapshot publication. No file system calls under this lock.
    private sealed class WatchedRoot(string root, bool trustExisting)
    {
        private readonly Dictionary<string, (long Epoch, long Ticks)> _audio = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (long Epoch, string? Stamp)> _folders = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _trees = new(StringComparer.OrdinalIgnoreCase);
        private long _epoch = trustExisting ? 0 : 1;

        // A directory move invalidates all its descendants without walking every known track
        // in a watcher callback. The newest ancestor change wins, including a move back.
        private long TreeEpoch(ReadOnlySpan<char> directory)
        {
            long epoch = trustExisting ? 0 : 1;
            if (_trees.Count == 0) return epoch;
            var trees = _trees.GetAlternateLookup<ReadOnlySpan<char>>();
            for (var current = directory; current.Length > root.Length; current = Path.GetDirectoryName(current))
                if (trees.TryGetValue(current, out long changed)) epoch = Math.Max(epoch, changed);
            return epoch;
        }

        internal void InvalidateTree(string directory)
        {
            if (root.Equals(directory, StringComparison.OrdinalIgnoreCase))
            {
                trustExisting = false;
                _trees.Clear();
                _audio.Clear();
                _folders.Clear();
                _epoch = 1;
            }
            else _trees[directory] = ++_epoch;
        }

        internal void InvalidateAudio(string path)
        {
            if (TreeEpoch(Path.GetDirectoryName(path.AsSpan())) == 0) _audio[path] = default;
            else _audio.Remove(path);
        }

        internal void InvalidateFolder(string directory)
        {
            if (TreeEpoch(directory) == 0) _folders[directory] = default;
            else _folders.Remove(directory);
        }

        internal void ConfirmAudio(string path, long ticks)
        {
            long epoch = TreeEpoch(Path.GetDirectoryName(path.AsSpan()));
            if (epoch != 0 || _audio.ContainsKey(path)) _audio[path] = (epoch, ticks);
        }

        internal void ConfirmFolder(string directory, string stamp)
        {
            long epoch = TreeEpoch(directory);
            if (epoch != 0 || _folders.ContainsKey(directory)) _folders[directory] = (epoch, stamp);
        }

        internal bool CanReuse(string path, ReadOnlySpan<char> directory, string stamp, long ticks, out long written)
        {
            written = 0;
            long epoch = TreeEpoch(directory);
            if (_folders.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(directory, out var folder))
            {
                if (folder.Epoch < epoch || folder.Stamp != stamp) return false;
            }
            else if (epoch != 0) return false;

            if (!_audio.TryGetValue(path, out var audio)) return epoch == 0;
            if (audio.Epoch < epoch || audio.Ticks == 0) return false;
            written = audio.Ticks;
            return ticks == written;
        }
    }

    private static readonly Dictionary<string, WatchedRoot> Watches = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsWithin(string path, string root) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && (path.Length == root.Length ||
            Path.EndsInDirectorySeparator(root) || path[root.Length] == Path.DirectorySeparatorChar);

    private static WatchedRoot? FindWatch(ReadOnlySpan<char> directory)
    {
        if (Watches.Count == 0 || !Path.IsPathFullyQualified(directory) ||
            directory.Contains(Path.AltDirectorySeparatorChar) || directory.Contains(@"\..\", StringComparison.Ordinal) ||
            directory.EndsWith(@"\..", StringComparison.Ordinal)) return null;
        var roots = Watches.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var current = directory; !current.IsEmpty; current = Path.GetDirectoryName(current))
            if (roots.TryGetValue(current, out var watch)) return watch;
        return null;
    }

    internal static void BeginWatch(string root, bool trustExisting)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        lock (MetadataPublication)
        {
            if (Watches.TryAdd(root, new(root, trustExisting))) ResetSnapshots();
        }
    }

    internal static void EndWatch(string root)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        lock (MetadataPublication)
        {
            if (!Watches.Remove(root)) return;
            // Removing a nested watch must not expose unchecked entries in a parent watch.
            FindWatch(root)?.InvalidateTree(root);
            ResetSnapshots();
        }
    }

    internal static void InvalidateTree(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(directory);
        lock (MetadataPublication)
        {
            foreach (var (root, watch) in Watches)
            {
                if (IsWithin(directory, root)) watch.InvalidateTree(directory);
                else if (IsWithin(root, directory)) watch.InvalidateTree(root);
            }
            ResetSnapshots();
        }
    }

    internal static bool IsWatchedCacheCurrent(string path, string sourceStamp, long expectedAudioTicks, string? cache = null)
    {
        ReadOnlySpan<char> directory = Path.GetDirectoryName(path.AsSpan());
        long epoch;
        long written;
        lock (MetadataPublication)
        {
            var watch = FindWatch(directory);
            if (watch is null) return false;
            if (watch.CanReuse(path, directory, sourceStamp, expectedAudioTicks, out written)) return true;
            epoch = _cacheEpoch;
        }
        // Legacy rows have no audio stamp. Compare only against the cache volume, outside the lock.
        return expectedAudioTicks == 0 && written != 0 && cache is not null && File.GetLastWriteTimeUtc(cache).Ticks > written &&
            epoch == Volatile.Read(ref _cacheEpoch);
    }

    private static void ResetSnapshots()
    {
        Array.Clear(AudioSnapshots);
        Array.Clear(DirectorySnapshots);
        foreach (var slot in Slots) Volatile.Write(ref slot.Picture, null);
        Interlocked.Increment(ref _cacheEpoch);
    }

    internal static void ClearCache()
    {
        lock (MetadataPublication)
        {
            foreach (var (root, watch) in Watches) watch.InvalidateTree(root);
            ResetSnapshots();
        }
    }

    internal static void InvalidatePath(string path)
    {
        lock (MetadataPublication)
        {
            if (IsCandidate(path))
            {
                string directory = Path.GetDirectoryName(path) ?? "";
                FindWatch(directory)?.InvalidateFolder(directory);
                ref var location = ref DirectorySnapshots[IndexFor(directory, DirectorySnapshots.Length)];
                if (string.Equals(location?.Directory, directory, StringComparison.OrdinalIgnoreCase))
                    Volatile.Write(ref location, null);
            }
            else
            {
                FindWatch(Path.GetDirectoryName(path.AsSpan()))?.InvalidateAudio(path);
                ref var audioLocation = ref AudioSnapshots[IndexFor(path, AudioSnapshots.Length)];
                if (string.Equals(audioLocation?.Path, path, StringComparison.OrdinalIgnoreCase))
                    Volatile.Write(ref audioLocation, null);
                Volatile.Write(ref SlotFor(path).Picture, null);
            }
            Interlocked.Increment(ref _cacheEpoch);
        }
    }

    internal static bool IsCandidate(string path)
    {
        ReadOnlySpan<char> fileName = Path.GetFileName(path.AsSpan());
        foreach (string candidate in Names)
            if (fileName.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static string GetRevision(string directory, bool verifyContent, CancellationToken token,
        IReadOnlyList<string>? candidatePaths = null, bool forceMetadataRefresh = false) =>
        GetDirectoryState(directory, verifyContent, token, candidatePaths, forceMetadataRefresh).Revision;

    internal static DirectoryState GetDirectoryState(string directory, bool verifyContent, CancellationToken token,
        IReadOnlyList<string>? candidatePaths = null, bool forceMetadataRefresh = false)
    {
        if (string.IsNullOrEmpty(directory)) return new("", false);
        token.ThrowIfCancellationRequested();
        long epoch = Volatile.Read(ref _cacheEpoch);
        ref var location = ref DirectorySnapshots[IndexFor(directory, DirectorySnapshots.Length)];
        var snapshot = Volatile.Read(ref location);
        var previous = string.Equals(snapshot?.Directory, directory, StringComparison.OrdinalIgnoreCase) ? snapshot : null;
        long now = Environment.TickCount64;
        if (!verifyContent && !forceMetadataRefresh && previous is not null && IsRecent(previous.Checked))
            return previous.State;
        List<FileInfo>? candidates = null;
        bool exists = Directory.Exists(directory);
        if (exists)
        {
            foreach (string name in Names)
            {
                token.ThrowIfCancellationRequested();
                if (candidatePaths is not null && !ContainsName(candidatePaths, name)) continue;
                var info = new FileInfo(Path.Combine(directory, name));
                if (info.Exists && info.Length is > 0 and <= ByteLimit) (candidates ??= []).Add(info);
            }
        }
        string metadata = candidates is null ? "" : string.Join("|", candidates.ConvertAll(
            static f => string.Concat(f.Name, "/", f.Length, "/", f.LastWriteTimeUtc.Ticks)));
        string revision = "";
        if (!verifyContent && previous?.Metadata == metadata) revision = previous.State.Revision;
        else if (candidates is not null)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[8192];
            foreach (var info in candidates)
            {
                token.ThrowIfCancellationRequested();
                using var file = info.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (file.Length != info.Length) throw new IOException("Cover changed while being inspected.");
                int read;
                while ((read = file.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer[..read]);
                }
            }
            revision = metadata + "|" + Convert.ToHexString(hash.GetHashAndReset());
        }
        token.ThrowIfCancellationRequested();
        var state = new DirectoryState(revision, exists);
        var inspected = new Snapshot(directory, metadata, state, now);
        // A watcher verifying content must not lose to a simultaneous metadata-only refresh.
        lock (MetadataPublication)
        {
            var latest = location;
            if (epoch == _cacheEpoch && (ReferenceEquals(latest, snapshot) ||
                verifyContent && latest is not null &&
                string.Equals(latest.Directory, directory, StringComparison.OrdinalIgnoreCase) &&
                latest.Metadata == metadata && latest.State.Revision == previous?.State.Revision))
            {
                Volatile.Write(ref location, inspected);
                if (state.Exists) FindWatch(directory)?.ConfirmFolder(directory, state.Revision);
            }
        }
        return state;
    }

    private static bool ContainsName(IReadOnlyList<string> paths, string name)
    {
        foreach (string path in paths)
            if (Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsRecent(long checkedAt) => Environment.TickCount64 - checkedAt < MetadataLifetimeMs;

    internal static AudioState GetAudioState(string path, bool forceRefresh = false)
    {
        if (string.IsNullOrEmpty(path)) return new(DateTime.FromFileTimeUtc(0), false);
        long epoch = Volatile.Read(ref _cacheEpoch);
        ref var location = ref AudioSnapshots[IndexFor(path, AudioSnapshots.Length)];
        var snapshot = Volatile.Read(ref location);
        if (!forceRefresh && snapshot is not null && string.Equals(snapshot.Path, path, StringComparison.OrdinalIgnoreCase) &&
            IsRecent(snapshot.Checked))
            return snapshot.State;

        var file = new FileInfo(path);
        var state = new AudioState(file.LastWriteTimeUtc, file.Exists);
        lock (MetadataPublication)
        {
            if (epoch == _cacheEpoch && ReferenceEquals(location, snapshot))
            {
                Volatile.Write(ref location, new AudioSnapshot(path, state, Environment.TickCount64));
                if (state.Exists) FindWatch(Path.GetDirectoryName(path.AsSpan()))?.ConfirmAudio(path, state.WrittenUtc.Ticks);
            }
        }
        return state;
    }

    internal static bool IsKnownCacheCurrent(string path, string sourceStamp, long expectedAudioTicks)
    {
        long epoch = Volatile.Read(ref _cacheEpoch);
        if (IsWatchedCacheCurrent(path, sourceStamp, expectedAudioTicks)) return true;
        var audio = Volatile.Read(ref AudioSnapshots[IndexFor(path, AudioSnapshots.Length)]);
        if (audio is null || !string.Equals(audio.Path, path, StringComparison.OrdinalIgnoreCase) || !IsRecent(audio.Checked))
            return false;
        ReadOnlySpan<char> directory = Path.GetDirectoryName(path.AsSpan());
        int index = (int)((uint)string.GetHashCode(directory, StringComparison.OrdinalIgnoreCase) % DirectorySnapshots.Length);
        var folder = Volatile.Read(ref DirectorySnapshots[index]);
        return folder is not null && directory.Equals(folder.Directory, StringComparison.OrdinalIgnoreCase) &&
            IsRecent(folder.Checked) && IsCacheCurrent(audio.State, folder.State, sourceStamp, expectedAudioTicks) &&
            epoch == Volatile.Read(ref _cacheEpoch);
    }

    internal static bool IsCacheCurrent(AudioState audio, DirectoryState folder, string sourceStamp,
        long expectedAudioTicks, string? cache = null)
    {
        if (folder.Revision != sourceStamp && (audio.Exists || folder.Exists)) return false;
        return !audio.Exists || expectedAudioTicks == audio.WrittenUtc.Ticks ||
            (expectedAudioTicks == 0 && cache is not null && File.GetLastWriteTimeUtc(cache) > audio.WrittenUtc);
    }

    internal static Task<byte[]> ReadAsync(Music music, string revision, Func<Music, byte[]> embedded, CancellationToken token) =>
        ReadAsync(music, music.Path, revision, embedded, token);

    internal static async Task<byte[]> ReadAsync<T>(T source, string path, string revision, Func<T, byte[]> embedded,
        CancellationToken token, AudioState? inspectedAudio = null)
    {
        var slot = SlotFor(path);
        await slot.Reader.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            long epoch = Volatile.Read(ref _cacheEpoch);
            var audio = inspectedAudio ?? GetAudioState(path, forceRefresh: true);
            var audioTime = audio.WrittenUtc;
            bool audioExists = audio.Exists;
            if (slot.AudioPath == path && slot.AudioTime == audioTime && slot.AudioExists == audioExists
                && slot.Revision == revision && Volatile.Read(ref slot.Picture) is { } picture &&
                picture.TryGetTarget(out var cached)) return cached;
            // Skip the embedded parser when the source is unavailable, while still looking for directory art.
            byte[] bytes = audioExists ? embedded(source) : [];
            token.ThrowIfCancellationRequested();
            if (bytes.Length == 0 && revision.Length != 0 && Path.GetDirectoryName(path) is { } directory)
            {
                foreach (string name in Names)
                {
                    token.ThrowIfCancellationRequested();
                    var info = new FileInfo(Path.Combine(directory, name));
                    if (!info.Exists || info.Length is <= 0 or > ByteLimit) continue;
                    try
                    {
                        using var file = info.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                        if (file.Length is <= 0 or > ByteLimit) continue;
                        using var stream = file.AsRandomAccessStream();
                        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
                        if ((ulong)decoder.PixelWidth * decoder.PixelHeight > 64_000_000) continue;
                        using var preview = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                            new BitmapTransform { ScaledWidth = 1, ScaledHeight = 1 }, ExifOrientationMode.IgnoreExifOrientation,
                            ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
                        file.Position = 0;
                        var candidate = new byte[(int)file.Length];
                        await file.ReadExactlyAsync(candidate, token).ConfigureAwait(false);
                        bytes = candidate;
                        break;
                    }
                    catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                    {
                        System.Diagnostics.Debug.WriteLine($"Cannot decode directory cover {info.Name}: {ex.Message}");
                    }
                }
            }
            // An unavailable file can reappear without a new library publication.
            token.ThrowIfCancellationRequested();
            if (audioExists || bytes.Length > 0)
            {
                lock (MetadataPublication)
                {
                    if (epoch == _cacheEpoch)
                    {
                        slot.AudioPath = path;
                        slot.AudioTime = audioTime;
                        slot.AudioExists = audioExists;
                        slot.Revision = revision;
                        Volatile.Write(ref slot.Picture, new WeakReference<byte[]>(bytes));
                    }
                }
            }
            return bytes;
        }
        finally { slot.Reader.Release(); }
    }
}

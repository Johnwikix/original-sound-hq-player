using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Helper;

/// <summary>Publishes cover files atomically and prevents a write started before a cache clear from restoring it.</summary>
internal static class PlaybackCoverCache
{
    private static readonly Lock Publication = new();
    private static int _generation;
    private static int _clearing;

    internal static int Generation => Volatile.Read(ref _generation);
    internal static bool IsClearing => Volatile.Read(ref _clearing) != 0;
    internal readonly record struct PublishedFile(string Path, long Length, DateTime Written, int Generation);
    internal static event Action<PublishedFile>? Published;

    internal static IDisposable BeginClear()
    {
        lock (Publication)
        {
            _clearing++;
            _generation++;
        }
        return new ClearLease();
    }

    private sealed class ClearLease : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            lock (Publication)
            {
                if (_disposed) return;
                _disposed = true;
                _generation++;
                _clearing--;
            }
        }
    }

    internal static bool TryPublish(string temporary, string path, int generation)
    {
        lock (Publication)
        {
            if (_clearing != 0 || generation != _generation) return false;
            var listener = Published;
            // Read the complete temporary file's metadata before moving it to the final path.
            var file = listener is not null ? new FileInfo(temporary) : null;
            long length = file?.Length ?? 0;
            DateTime written = file?.LastWriteTimeUtc ?? default;
            File.Move(temporary, path, overwrite: true);
            listener?.Invoke(new(path, length, written, generation));
        }
        return true;
    }

    internal static bool TryEvict(FileInfo file, long length, DateTime written, int generation, Func<bool> current)
    {
        lock (Publication)
        {
            if (_clearing != 0 || generation != _generation) return false;
            file.Refresh();
            if (!file.Exists) return true;
            if (file.Length != length || file.LastWriteTimeUtc != written ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0 || !current())
                return false;
            file.Delete();
            return true;
        }
    }

    public static async Task StoreAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken token,
        int? generation = null)
    {
        token.ThrowIfCancellationRequested();
        int expectedGeneration = generation ?? Generation;
        if (path.Length == 0 || IsClearing || expectedGeneration != Generation) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await file.WriteAsync(bytes, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            TryPublish(temporary, path, expectedGeneration);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

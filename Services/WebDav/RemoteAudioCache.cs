using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.WebDav;

/// <summary>只管理应用专用目录；完整文件原子提交，活动文件由租约保护。</summary>
public sealed class RemoteAudioCache
{
    private readonly object _gate = new();
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _readers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deleteOnRelease = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _initialized = new(StringComparer.OrdinalIgnoreCase);
    private int _generation;
    private int _contentsRevision;
    private string _directory = "";
    internal sealed record DiskPolicy(string Root, long? LimitBytes);
    private volatile DiskPolicy? _policy;
    internal DiskPolicy? Policy => _policy;
    internal event Action? DiskUsageChanged;
    private readonly HashSet<string> _deferredEvictions = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _enabled;
    public bool Enabled => _enabled;
    public event Action? Changed;
    public event Action? ContentsChanged;

    internal static string GetKey(string resource, WebDavEntry entry) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resource + "\n" + entry.ETag + "\n" + entry.Modified + "\n" + entry.Length)));

    internal readonly record struct CompleteFileAvailability(int Revision, bool Exists);

    // File additions and eviction invalidate availability observations without retiring existing read leases.
    internal int ContentsRevision => Volatile.Read(ref _contentsRevision);

    public bool HasCompleteFile(string resource, WebDavEntry entry) => ReadCompleteFileAvailability(resource, entry).Exists;

    internal CompleteFileAvailability ReadCompleteFileAvailability(string resource, WebDavEntry entry)
    {
        lock (_gate)
        {
            if (_directory.Length == 0 || entry.Length <= 0) return new(_contentsRevision, false);
            string path = Path.Combine(_directory, GetKey(resource, entry) + ".audio");
            try { return new(_contentsRevision, !_deleteOnRelease.Contains(path) && new FileInfo(path) is { Exists: true } file && file.Length == entry.Length); }
            catch (IOException) { return new(_contentsRevision, false); }
            catch (UnauthorizedAccessException) { return new(_contentsRevision, false); }
        }
    }

    /// <summary>后台刷新状态时一次枚举完整文件；绑定过程不访问磁盘，.part 不算已缓存。</summary>
    public Dictionary<string, long> GetCompleteFiles()
    {
        lock (_gate)
        {
            var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(_directory)) return files;
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.audio"))
                if (!_deleteOnRelease.Contains(file.FullName)) files[Path.GetFileNameWithoutExtension(file.Name)] = file.Length;
            return files;
        }
    }
    public void Configure(bool enabled, string parent, long? limit)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        string directory = WebDavCachePaths.Audio(root);
        var policy = new DiskPolicy(root, limit is long bytes ? Math.Max(0, bytes) : null);
        bool moved;
        bool policyChanged;
        lock (_gate)
        {
            moved = !string.Equals(directory, _directory, StringComparison.OrdinalIgnoreCase);
            if (moved)
            {
                _generation++;
                Interlocked.Increment(ref _contentsRevision);
            }
            _enabled = enabled;
            _directory = directory;
            policyChanged = _policy != policy;
            if (policyChanged)
            {
                _policy = policy;
                _deferredEvictions.Clear();
            }
        }
        if (policyChanged) DiskUsageChanged?.Invoke();
        Changed?.Invoke();
        // Only actual changes in available files should cause library-wide analysis and availability scans.
        if (moved) ContentsChanged?.Invoke();
    }

    internal long ReservedBytes
    {
        get
        {
            lock (_gate)
            {
                long bytes = 0;
                foreach (var reservation in _reserved)
                    if (IsInCurrentDirectory(reservation.Key)) bytes += reservation.Value;
                return bytes;
            }
        }
    }

    /// <summary>仅租用当前版本的完整文件，不建立目录、预留下载或清理partial。</summary>
    public CacheFile? AcquireCompleteRead(string resource, WebDavEntry entry)
    {
        lock (_gate)
        {
            if (_directory.Length == 0 || entry.Length <= 0) return null;
            string path = Path.Combine(_directory, GetKey(resource, entry) + ".audio");
            if ((_active.Contains(path) && !_readers.ContainsKey(path)) || _deleteOnRelease.Contains(path)) return null;
            try
            {
                if (new FileInfo(path) is not { Exists: true } file || file.Length != entry.Length) return null;
                var lease = new CacheFile(this, path, entry.Length, true, _generation);
                _active.Add(path);
                _readers[path] = _readers.GetValueOrDefault(path) + 1;
                return lease;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }
    public CacheFile? Acquire(string resource, WebDavEntry entry)
    {
        var lease = AcquireCore(resource, entry);
        if (lease is { IsComplete: false } && _policy?.LimitBytes is not null) DiskUsageChanged?.Invoke();
        return lease;
    }

    private CacheFile? AcquireCore(string resource, WebDavEntry entry)
    {
        lock (_gate)
        {
            if (_directory.Length == 0 || entry.Length <= 0) return null;
            string key = GetKey(resource, entry);
            string complete = Path.Combine(_directory, key + ".audio");
            if ((_active.Contains(complete) && !_readers.ContainsKey(complete)) || _deleteOnRelease.Contains(complete)) return null;
            try
            {
                Directory.CreateDirectory(_directory);
                if (_initialized.Add(_directory))
                    foreach (string partial in Directory.EnumerateFiles(_directory, "*.audio.*.part"))
                        try { File.Delete(partial); } catch (IOException) { }
                if (File.Exists(complete) && new FileInfo(complete).Length == entry.Length)
                {
                    // LRU触碰失败不能让正在被分析只读租用的离线文件退回网络。
                    try { File.SetLastWriteTimeUtc(complete, DateTime.UtcNow); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    var lease = new CacheFile(this, complete, entry.Length, true, _generation);
                    _active.Add(complete);
                    _readers[complete] = _readers.GetValueOrDefault(complete) + 1;
                    return lease;
                }
                // 无强版本不跨 Range 响应拼接。普通顺序播放仍能使用网络。
                if (!Enabled || entry.ETag.Length == 0 || entry.ETag.StartsWith("W/", StringComparison.Ordinal)) return null;
                // Only reserve simultaneous writes here. Completed audio competes with all other
                // files in the shared disk cache, and is never evicted on the playback thread.
                long available = new DriveInfo(Path.GetPathRoot(_directory)!).AvailableFreeSpace - 2L * 1024 * 1024 * 1024;
                if (_policy?.LimitBytes is long limit) available = Math.Min(available, limit);
                if (entry.Length > available - ReservedBytes) return null;
                _active.Add(complete);
                _reserved[complete] = entry.Length;
                try { return new(this, complete, entry.Length, false, _generation); }
                catch { _active.Remove(complete); _reserved.Remove(complete); throw; }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }
    }
    internal void Release(string file)
    {
        bool retry;
        lock (_gate)
        {
            if (_readers.TryGetValue(file, out int readers) && readers > 1)
            {
                _readers[file] = readers - 1;
                return;
            }
            _readers.Remove(file);
            _active.Remove(file);
            retry = _deferredEvictions.Remove(file);
            if (_reserved.Remove(file) && IsInCurrentDirectory(file)) retry = true;
            if (_deleteOnRelease.Remove(file))
            {
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                retry = true;
            }
        }
        if (retry && _policy?.LimitBytes is not null) DiskUsageChanged?.Invoke();
    }

    // Check the lease and file identity together with deletion. A later playback may have
    // touched the file since the background inventory was collected.
    internal bool TryEvict(DiskPolicy policy, FileInfo file, long length, DateTime written)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(policy, _policy) || policy.LimitBytes is null || !IsInCurrentDirectory(file.FullName))
                return false;
            if (_active.Contains(file.FullName))
            {
                _deferredEvictions.Add(file.FullName);
                return false;
            }
            file.Refresh();
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                file.Length != length || file.LastWriteTimeUtc != written) return false;
            file.Delete();
            Interlocked.Increment(ref _contentsRevision);
            return true;
        }
    }

    internal void NotifyEvicted() => ContentsChanged?.Invoke();
    private bool IsReadCurrent(string file, int generation)
    {
        lock (_gate) return generation == _generation && !_deleteOnRelease.Contains(file);
    }
    private bool CanWrite(string file, int generation, long length)
    {
        lock (_gate) return Enabled && CanCommit(file, generation, length);
    }
    private bool CanCommit(string file, int generation, long length)
    {
        // 关闭自动下载不丢弃已经完整写入的数据；清理、换目录仍使旧租约失效。
        lock (_gate) return generation == _generation && (_policy?.LimitBytes is not long limit || length <= limit)
            && !_deleteOnRelease.Contains(file);
    }

    private bool IsInCurrentDirectory(string file)
        => string.Equals(Path.GetDirectoryName(file), _directory, StringComparison.OrdinalIgnoreCase);

    private bool Commit(string partial, string complete, int generation, long length)
    {
        lock (_gate)
        {
            // 关闭文件与提交之间仍可能切换目录/清理，必须在同一锁内复查并发布。
            if (!CanCommit(complete, generation, length)) return false;
            File.Move(partial, complete, true);
            _reserved.Remove(complete);
            Interlocked.Increment(ref _contentsRevision);
        }
        if (_policy?.LimitBytes is not null) DiskUsageChanged?.Invoke();
        ContentsChanged?.Invoke();
        return true;
    }
    public long GetSize()
    {
        lock (_gate)
        {
            if (!Directory.Exists(_directory)) return 0;
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(_directory, "*.audio")) total += new FileInfo(file).Length;
            foreach (var file in Directory.EnumerateFiles(_directory, "*.audio.*.part")) total += new FileInfo(file).Length;
            return total;
        }
    }
    public void Clear()
    {
        lock (_gate)
        {
            if (!Directory.Exists(_directory)) return;
            _generation++;
            Interlocked.Increment(ref _contentsRevision);
            foreach (string path in _active)
                if (IsInCurrentDirectory(path)) _deleteOnRelease.Add(path);
            foreach (string path in Directory.EnumerateFiles(_directory, "*.audio"))
                if (!_active.Contains(path)) File.Delete(path);
        }
        if (_policy?.LimitBytes is not null) DiskUsageChanged?.Invoke();
        Changed?.Invoke();
        ContentsChanged?.Invoke();
    }

    /// <summary>写盘队列最多 2 MiB，慢盘降级；网络缓冲与写盘缓冲的所有权分开。</summary>
    public sealed class CacheFile : IAsyncDisposable
    {
        private readonly RemoteAudioCache _owner;
        private readonly string _completePath, _partialPath;
        private readonly long _length;
        private readonly FileStream _file;
        private readonly Channel<(long Offset, byte[] Bytes, int Count)>? _writes;
        private readonly Task _writer;
        private Task? _disposeTask;
        private readonly List<(long Start, long End)> _ranges = [];
        private readonly object _gate = new();
        private volatile bool _failed, _disposed;
        private readonly int _generation;
        public bool IsComplete { get; private set; }
        public bool CanWrite => !IsComplete && !_failed && !_disposed && _owner.CanWrite(_completePath, _generation, _length);
        public string? CompletePath => IsComplete ? _completePath : null;
        /// <summary>清理或目录切换使旧租约失效；读者结束前文件仍由租约保护。</summary>
        public bool IsCurrent => !_disposed && IsComplete && _owner.IsReadCurrent(_completePath, _generation);
        public void Abandon() => _failed = true;

        internal CacheFile(RemoteAudioCache owner, string path, long length, bool complete, int generation)
        {
            _generation = generation;
            _owner = owner;
            _completePath = path;
            _partialPath = path + "." + Guid.NewGuid().ToString("N") + ".part";
            _length = length;
            IsComplete = complete;
            _file = new FileStream(complete ? path : _partialPath, complete ? FileMode.Open : FileMode.CreateNew,
                complete ? FileAccess.Read : FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
            if (complete) { _ranges.Add((0, length)); _writer = Task.CompletedTask; }
            else
            {
                _writes = Channel.CreateBounded<(long, byte[], int)>(new BoundedChannelOptions(32) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
                _writer = WriteLoopAsync();
            }
        }
        public bool Contains(long start, int count)
        {
            lock (_gate)
            {
                foreach (var range in _ranges) if (range.Start <= start && range.End >= start + count) return true;
                return false;
            }
        }
        public async ValueTask<int> ReadAsync(Memory<byte> output, long offset, CancellationToken token)
        {
            if (!Contains(offset, output.Length)) return 0;
            return await RandomAccess.ReadAsync(_file.SafeFileHandle, output, offset, token).ConfigureAwait(false);
        }
        public bool TryWrite(long offset, ReadOnlySpan<byte> data)
        {
            if (!CanWrite || data.Length > 65536 || _writes is null) return false;
            byte[] owned = ArrayPool<byte>.Shared.Rent(65536);
            data.CopyTo(owned);
            if (!_writes.Writer.TryWrite((offset, owned, data.Length)))
            {
                ArrayPool<byte>.Shared.Return(owned);
                _failed = true;
                return false;
            }
            return true;
        }
        private async Task WriteLoopAsync()
        {
            await foreach (var item in _writes!.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    if (_failed) continue;
                    await RandomAccess.WriteAsync(_file.SafeFileHandle, item.Bytes.AsMemory(0, item.Count), item.Offset).ConfigureAwait(false);
                    lock (_gate)
                    {
                        long start = item.Offset, end = item.Offset + item.Count;
                        for (int i = _ranges.Count - 1; i >= 0; i--)
                        {
                            var range = _ranges[i];
                            if (range.End < start || range.Start > end) continue;
                            start = Math.Min(start, range.Start);
                            end = Math.Max(end, range.End);
                            _ranges.RemoveAt(i);
                        }
                        _ranges.Add((start, end));
                    }
                }
                catch (IOException) { _failed = true; }
                catch (UnauthorizedAccessException) { _failed = true; }
                finally { ArrayPool<byte>.Shared.Return(item.Bytes); }
            }
        }
        public ValueTask DisposeAsync()
        {
            lock (_gate) return new(_disposeTask ??= DisposeCoreAsync());
        }
        private async Task DisposeCoreAsync()
        {
            _disposed = true;
            _writes?.Writer.TryComplete();
            try
            {
                await _writer.ConfigureAwait(false);
                bool full = !IsComplete && !_failed && _owner.CanCommit(_completePath, _generation, _length) && Contains(0, checked((int)Math.Min(int.MaxValue, _length)));
                lock (_gate) full = full && _ranges.Count == 1 && _ranges[0] == (0, _length);
                if (full) _file.Flush(true);
                await _file.DisposeAsync().ConfigureAwait(false);
                if (full) IsComplete = _owner.Commit(_partialPath, _completePath, _generation, _length);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                await _file.DisposeAsync().ConfigureAwait(false);
                try { if (File.Exists(_partialPath)) File.Delete(_partialPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                finally { _owner.Release(_completePath); }
            }
        }
    }
}

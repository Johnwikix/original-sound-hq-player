using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.WebDav;

/// <summary>前台与补全共用最多两个读取窗口。普通会话每窗 1 MiB，预载会话每窗 256 KiB。</summary>
public sealed class RemoteReadSession : IAsyncDisposable
{
    private const int PlaybackWindowSize = 1024 * 1024;
    private const int CandidateWindowSize = 256 * 1024;
    private int _windowSize;
    private volatile bool _speculative;
    private readonly Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> _open;
    private readonly RemoteAudioCache _cache;
    private volatile RemoteAudioCache.CacheFile? _file;
    private readonly string _resource;
    private readonly RemoteResourceVersion _version;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<(long Start, int Capacity), Window> _windows = [];
    private readonly object _gate = new();
    private TaskCompletionSource _changed = Signal();
    private Task _fill = Task.CompletedTask;
    private volatile bool _rangeSupported;
    private bool _playing, _disposed, _cacheAllowed;
    public WebDavEntry Entry { get; }
    public bool CanSeek => _rangeSupported;
    public long NetworkBytes;
    public bool HasCompleteCache => _file?.IsComplete == true;
    private WebDavReadFailure? _failure;
    public WebDavReadFailure? Failure => Volatile.Read(ref _failure);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RemoteReadSession(WebDavTransport transport, WebDavConnection source, WebDavEntry entry, RemoteAudioCache cache, string resource)
        : this(transport, () => source, entry, cache, resource) { }

    public RemoteReadSession(WebDavTransport transport, Func<WebDavConnection> source, WebDavEntry entry, RemoteAudioCache cache, string resource)
        : this(CreateWebDavOpener(transport, source, entry.Href), entry, cache, resource, entry.Length > 0) { }

    private static Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> CreateWebDavOpener(
        WebDavTransport transport, Func<WebDavConnection> connect, string href)
    {
        var source = new Lazy<WebDavConnection>(connect);
        return (start, end, foreground, token) => transport.OpenAsync(source.Value, href, start, end, foreground, token);
    }

    internal static async Task<RemoteReadSession> CreateAsync(Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> open,
        WebDavEntry entry, RemoteAudioCache cache, string resource, bool probeRange, CancellationToken token, bool speculative = false, bool cacheOnly = false)
    {
        if ((speculative || probeRange || cacheOnly) && cache.AcquireCompleteRead(resource, entry) is { } complete)
            return new(open, entry, cache, resource, true, complete, speculative);
        if (cacheOnly) throw new WebDavException("SourceUnavailable");
        if (!probeRange) return new(open, entry, cache, resource, entry.Length > 0, speculative: speculative);

        WebDavResponse probe;
        try { probe = await open(0, 0, !speculative, token).ConfigureAwait(false); }
        catch (WebDavException ex) when (ex.Status == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            probe = await open(null, null, !speculative, token).ConfigureAwait(false);
        }
        bool canSeek;
        await using (probe.ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            var content = probe.Message.Content.Headers;
            if (probe.Message.StatusCode == HttpStatusCode.PartialContent &&
                content.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: long length } && length > 0)
            {
                canSeek = true;
                // 只按扫描时已知且经读取验证的版本持久化，保证重启后能用同一身份找到缓存。
                entry = entry with { Length = length, ETag = entry.Length == length ? entry.ETag : "" };
            }
            else
            {
                canSeek = false;
                long sequentialLength = probe.Message.StatusCode == HttpStatusCode.OK ? content.ContentLength ?? -1 : -1;
                entry = entry with { Length = sequentialLength, ETag = "" };
            }
        }
        return new(open, entry, cache, resource, canSeek, speculative: speculative);
    }

    private RemoteReadSession(Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> open,
        WebDavEntry entry, RemoteAudioCache cache, string resource, bool canSeek, RemoteAudioCache.CacheFile? complete = null, bool speculative = false)
    {
        _open = open;
        Entry = entry;
        _version = new(entry);
        _cache = cache;
        _resource = resource;
        _rangeSupported = canSeek;
        _speculative = speculative;
        _windowSize = speculative ? CandidateWindowSize : PlaybackWindowSize;
        _file = complete ?? (canSeek && !speculative ? cache.Acquire(resource, entry) : null);
        _cacheAllowed = canSeek && entry.ETag.Length != 0 && !entry.ETag.StartsWith("W/", StringComparison.Ordinal);
        if (!speculative) StartCacheFill();
    }

    private void StartCacheFill()
    {
        if (_cacheAllowed && !HasCompleteCache)
        {
            _cache.Changed += Wake;
            _fill = Task.Run(FillAsync);
        }
    }

    internal void Promote()
    {
        lock (_gate)
        {
            if (!_speculative || _disposed) return;
            _speculative = false;
            Volatile.Write(ref _windowSize, PlaybackWindowSize);
            StartCacheFill();
        }
    }

    public void SetPlaying(bool playing)
    {
        lock (_gate)
        {
            if (_playing == playing) return;
            _playing = playing;
            Pulse();
        }
    }
    private void Wake() { lock (_gate) Pulse(); }
    private void Pulse() { var old = _changed; _changed = Signal(); old.TrySetResult(); }

    public async ValueTask<int> ReadAsync(Memory<byte> output, long position, CancellationToken token)
    {
        if (position >= Entry.Length) return 0;
        int requested = (int)Math.Min(output.Length, Entry.Length - position);
        if (_file is not null && _file.Contains(position, requested))
            return await _file.ReadAsync(output[..requested], position, token).ConfigureAwait(false);
        var window = await AcquireAsync(position, Volatile.Read(ref _windowSize), token).ConfigureAwait(false);
        try
        {
            int offset = (int)(position - window.Start);
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (window.Error is not null)
                    {
                        if (!_stop.IsCancellationRequested && window.Error is not WebDavException { Code: "RangeNotSupported" })
                            Volatile.Write(ref _failure, WebDavReadFailure.From(window.Error));
                        throw window.Error;
                    }
                    int count = Math.Min(requested, window.Available - offset);
                    if (count > 0) { window.Bytes.AsMemory(offset, count).CopyTo(output); return count; }
                    if (window.Done) return 0;
                    wait = window.Changed.Task;
                }
                await wait.WaitAsync(token).ConfigureAwait(false);
            }
        }
        finally { Release(window); }
    }

    private async Task<Window> AcquireAsync(long position, int windowSize, CancellationToken token, bool foreground = true)
    {
        long start = position / windowSize * windowSize;
        var key = (start, windowSize);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task wait;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_windows.TryGetValue(key, out var current) ||
                    foreground && windowSize == PlaybackWindowSize &&
                    _windows.TryGetValue((position / CandidateWindowSize * CandidateWindowSize, CandidateWindowSize), out current))
                {
                    current.Users++;
                    return current;
                }
                if (_windows.Count == 2)
                {
                    Window? victim = null;
                    foreach (var candidate in _windows.Values)
                        if (candidate.Done && candidate.Users == 0 && (victim is null || candidate.Start < victim.Start)) victim = candidate;
                    if (victim is not null)
                    {
                        _windows.Remove((victim.Start, victim.Capacity));
                        ArrayPool<byte>.Shared.Return(victim.Bytes);
                    }
                }
                if (_windows.Count < 2)
                {
                    var window = new Window(start, (int)Math.Min(windowSize, Entry.Length - start), windowSize) { Users = 1 };
                    _windows.Add(key, window);
                    window.Pump = Task.Run(() => PumpAsync(window, foreground));
                    return window;
                }
                wait = _changed.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }
    private void Release(Window window) { lock (_gate) { window.Users--; Pulse(); } }

    private async Task PumpAsync(Window window, bool foreground)
    {
        try
        {
            await using var response = await _open(window.Start, window.Start + window.Count - 1, foreground && !_speculative, _stop.Token).ConfigureAwait(false);
            var range = response.Message.Content.Headers.ContentRange;
            if (response.Message.StatusCode != HttpStatusCode.PartialContent || range?.From != window.Start || range.To != window.Start + window.Count - 1 || range.Length is null)
            {
                _rangeSupported = false;
                throw new WebDavException("RangeNotSupported");
            }
            if (range.Length != Entry.Length)
                throw new WebDavException("ResourceChanged");
            ValidateVersion(response);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            int received = 0;
            window.CachedFile = _file;
            while (received < window.Count)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(15));
                int count = await response.Stream.ReadAsync(window.Bytes.AsMemory(received, Math.Min(65536, window.Count - received)), idle.Token).ConfigureAwait(false);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (count == 0) throw new EndOfStreamException();
                Interlocked.Add(ref NetworkBytes, count);
                if (window.CachedFile is { } cached && !cached.TryWrite(window.Start + received, window.Bytes.AsSpan(received, count)))
                    window.CachedFile = null; // 重新开启时补齐整个窗口，不误以为关闭期间的数据已写入。
                received += count;
                lock (_gate)
                {
                    window.Available = received;
                    var old = window.Changed;
                    window.Changed = Signal();
                    old.TrySetResult();
                }
            }
        }
        catch (Exception ex)
        {
            if (ex is WebDavException { Code: "ResourceChanged" }) _file?.Abandon();
            lock (_gate) window.Error = ex;
        }
        finally { lock (_gate) { window.Done = true; window.Changed.TrySetResult(); Pulse(); } }
    }

    private async Task FillAsync()
    {
        try
        {
            int windowSize = Volatile.Read(ref _windowSize);
            long offset = 0;
            while (offset < Entry.Length)
            {
                while (true)
                {
                    Task wait;
                    lock (_gate)
                    {
                        if (!_rangeSupported || !_cacheAllowed || _file?.IsComplete == true) return;
                        wait = _changed.Task;
                        if (_playing && _cache.Enabled)
                        {
                            _file ??= _cache.Acquire(_resource, Entry);
                            if (_file?.CanWrite == true) break;
                        }
                    }
                    await wait.WaitAsync(_stop.Token).ConfigureAwait(false);
                }
                int count = (int)Math.Min(windowSize, Entry.Length - offset);
                if (!_file!.Contains(offset, count))
                {
                    var window = await AcquireAsync(offset, windowSize, _stop.Token, foreground: false).ConfigureAwait(false);
                    try
                    {
                        await window.Pump.ConfigureAwait(false);
                        if (window.Error is not null) return;
                        // 开启缓存前已读入的窗口也需落盘。
                        for (int i = 0; i < window.Count; i += 65536)
                        {
                            int bytes = Math.Min(65536, window.Count - i);
                            if (!ReferenceEquals(window.CachedFile, _file) && !_file.Contains(offset + i, bytes) &&
                                !_file.TryWrite(offset + i, window.Bytes.AsSpan(i, bytes))) break;
                        }
                    }
                    finally { Release(window); }
                }
                // 开关在读取/排队期间关闭时保留当前位置，恢复后重试缺口。
                if (!_file.CanWrite) continue;
                offset += count;
                await Task.Delay(10, _stop.Token).ConfigureAwait(false); // 给前台定位与目录请求让出调度机会。
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    public async Task CopySequentialAsync(Stream destination, CancellationToken token)
    {
        await using var response = await OpenSequentialAsync(token).ConfigureAwait(false);
        try
        {
            if (Entry.Length >= 0 && response.Message.Content.Headers.ContentLength is { } length && length != Entry.Length)
                throw new WebDavException("ResourceChanged");
            ValidateVersion(response);
        }
        catch (WebDavException ex)
        {
            _file?.Abandon();
            Volatile.Write(ref _failure, WebDavReadFailure.From(ex));
            throw;
        }
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            long position = 0;
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(15));
                int count;
                try { count = await response.Stream.ReadAsync(buffer.AsMemory(0, 65536), idle.Token).ConfigureAwait(false); }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Volatile.Write(ref _failure, WebDavReadFailure.From(ex));
                    throw;
                }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (count == 0) break;
                Interlocked.Add(ref NetworkBytes, count);
                if (Entry.Length >= 0 && position + count > Entry.Length) throw new WebDavException("ResourceChanged");
                _file?.TryWrite(position, buffer.AsSpan(0, count));
                position += count;
                await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (Entry.Length >= 0 && position != Entry.Length)
            {
                Volatile.Write(ref _failure, new("ConnectionFailed", true));
                throw new EndOfStreamException();
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    private void ValidateVersion(WebDavResponse response)
    {
        if (_version.Validate(response)) return;
        lock (_gate)
        {
            _cacheAllowed = false;
            _file?.Abandon();
            Pulse();
        }
    }
    private async Task<WebDavResponse> OpenSequentialAsync(CancellationToken token)
    {
        try { return await _open(null, null, !_speculative, token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Volatile.Write(ref _failure, WebDavReadFailure.From(ex));
            throw;
        }
    }
    public async ValueTask DisposeAsync()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; Pulse(); }
        _cache.Changed -= Wake;
        _stop.Cancel();
        try { await _fill.ConfigureAwait(false); }
        finally
        {
            try
            {
                // 已关闭窗口接收，字典不会增删。桥接请求先排空，再归还读取数组。
                foreach (var window in _windows.Values) await window.Pump.ConfigureAwait(false);
                foreach (var window in _windows.Values)
                {
                    if (window.Users != 0) throw new InvalidOperationException("Remote reads must drain before disposal.");
                    ArrayPool<byte>.Shared.Return(window.Bytes);
                }
                _windows.Clear();
            }
            finally
            {
                try { if (_file is not null) await _file.DisposeAsync().ConfigureAwait(false); }
                finally { _stop.Dispose(); }
            }
        }
    }
    private sealed class Window(long start, int count, int capacity)
    {
        public readonly long Start = start;
        public readonly int Count = count;
        public readonly int Capacity = capacity;
        public readonly byte[] Bytes = ArrayPool<byte>.Shared.Rent(capacity);
        public int Users, Available;
        public bool Done;
        public Exception? Error;
        public RemoteAudioCache.CacheFile? CachedFile;
        public TaskCompletionSource Changed = Signal();
        public Task Pump = Task.CompletedTask;
    }
}

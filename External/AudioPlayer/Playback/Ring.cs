using System.Diagnostics;

namespace AudioPlayer.Playback;

/// <summary>
/// ECHO 语义的单生产者/单消费者帧环形缓冲：
/// 生产者满时等待消费/seek/取消通知；消费者在预缓冲门槛未到或欠载时输出静音并计数；
/// 计数器（FramesPlayed/欠载）只在 beginSession/Reset 时清零。
/// </summary>
internal abstract class FrameRingBase<T> : IDisposable where T : unmanaged
{
    private readonly T[] _buffer;
    private readonly AudioRingMemory<T>? _nativeBuffer;
    private bool _disposed;
    private readonly object _gate = new();
    private long _head; // 总写入帧数
    private long _tail; // 总读取帧数

    private int _prebufferFrames;
    private int _resumeFrames;
    private readonly int _reservedFrames, _standbyPrefixFrames;
    private int _standbyWriteLimit;
    private int _storageRotation;
    private volatile bool _standbyRefillEnabled;
    private int _bufferTarget;
    public bool IsBuffering { get { lock (_gate) return _prebuffering; } }
    private readonly bool _wholeWrites;
    private readonly int _prebufferTimeoutMs;
    private long _prebufferDeadlineTicks;
    private bool _prebuffering;
    private long _epoch; // 会话代数：BeginSession 递增，Push 据此丢弃 seek 前的旧数据

    protected readonly int Channels;
    private bool _sessionHasAudio;

    public volatile bool InputEnded;
    private long _framesPlayed;
    private long _underrunCallbacks;
    private long _underrunFrames;

    protected FrameRingBase(int channels, int capacityFrames, int prebufferFrames, int prebufferTimeoutMs,
        bool wholeWrites = false, int resumeFrames = 0, bool nativeStorage = false, int standbyFrames = 0)
    {
        Channels = Math.Max(1, channels);
        _reservedFrames = Math.Max(1, capacityFrames);
        CapacityFrames = standbyFrames > 0 ? standbyFrames : _reservedFrames;
        int samples = checked(_reservedFrames * Channels);
        _standbyWriteLimit = standbyFrames;
        _standbyPrefixFrames = standbyFrames;
        _buffer = nativeStorage ? [] : new T[samples];
        if (nativeStorage) _nativeBuffer = new AudioRingMemory<T>(samples, standbyFrames * Channels);
        _prebufferFrames = Math.Max(0, prebufferFrames);
        _wholeWrites = wholeWrites;
        _prebufferTimeoutMs = prebufferTimeoutMs;
        _resumeFrames = resumeFrames;
        BeginSession();
    }

    public long Epoch { get { lock (_gate) return _epoch; } }

    public int CapacityFrames { get; private set; }

    // The next ordinary read wakes the producer. No allocation or additional lock on the render thread.
    internal void EnableStandbyRefill() => _standbyRefillEnabled = true;

    internal void ActivateStandby(int prebufferFrames, int resumeFrames)
    {
        int limit = _standbyWriteLimit;
        if (limit == 0) return;
        bool expanded = limit < _reservedFrames && _nativeBuffer?.TryCommitAll() == true;
        lock (_gate)
        {
            if (_disposed) return;
            if (expanded)
            {
                // Refill can already have wrapped inside the prefix. Preserve unread samples by
                // starting the expanded ring at the old read cursor, followed by the new pages.
                if (_head > limit)
                {
                    _storageRotation = (int)(_tail % limit);
                    _head -= _tail;
                    _tail = 0;
                }
                CapacityFrames = _reservedFrames;
            }
            _prebufferFrames = Math.Min(prebufferFrames, CapacityFrames);
            _resumeFrames = Math.Min(resumeFrames, CapacityFrames);
            _standbyWriteLimit = 0;
            Monitor.PulseAll(_gate);
        }
    }
    public long FramesPlayed => Interlocked.Read(ref _framesPlayed);
    public long UnderrunCallbacks => Interlocked.Read(ref _underrunCallbacks);
    public bool IsDrained { get { lock (_gate) { return InputEnded && _head == _tail; } } }
    public int ReadyFrames { get { lock (_gate) { return (int)(_head - _tail); } } }

    internal (int ReadyFrames, bool Ended) GetInputStatus()
    {
        lock (_gate)
        {
            int ready = (int)(_head - _tail);
            // Overlap may observe the buffering gate without opening it. A normal Render still handles timeout.
            if (_prebuffering && ready < _bufferTarget && !InputEnded) ready = 0;
            return (ready, InputEnded);
        }
    }

    public void BeginSession()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _epoch++;
            _head = _tail = 0;
            _storageRotation = 0;
            _sessionHasAudio = false;
            InputEnded = false;
            _bufferTarget = _prebufferFrames;
            _prebuffering = _prebufferFrames > 0;
            _prebufferDeadlineTicks = Stopwatch.GetTimestamp()
                + Math.Max(1, _prebufferTimeoutMs) * Stopwatch.Frequency / 1000;
            Interlocked.Exchange(ref _framesPlayed, 0);
            Interlocked.Exchange(ref _underrunCallbacks, 0);
            Interlocked.Exchange(ref _underrunFrames, 0);
            Monitor.PulseAll(_gate);
        }
    }

    public void MarkInputEnded() { lock (_gate) InputEnded = true; }
    public bool MarkInputEnded(long epoch)
    {
        lock (_gate)
        {
            if (epoch != _epoch) return false;
            InputEnded = true;
            return true;
        }
    }

    /// <summary>唤醒可能在等待的生产者（seek 重置/销毁时调用）。</summary>
    public void WakeProducer() { lock (_gate) { Monitor.Pulse(_gate); } }

    /// <summary>
    /// 生产者推送 frameCount 帧（interleaved）。返回 false = 会话已重置（seek）或已取消，
    /// 调用方应回循环处理待决 seek / 退出。seek 竞态防护：阻塞在满环上的生产者被
    /// BeginSession 唤醒后，凭代数比对丢弃 seek 前的旧数据而非写入新会话。
    /// </summary>
    public bool Push(ReadOnlySpan<T> source, int frameCount, Func<bool> cancelled)
    {
        return Push(source, frameCount, cancelled, Epoch);
    }

    /// <summary>验证解码前捕获的代数，拒绝 seek 前仍在解码的旧块。</summary>
    public bool Push(ReadOnlySpan<T> source, int frameCount, Func<bool> cancelled, long epoch)
    {
        if (_wholeWrites && frameCount > CapacityFrames)
            throw new ArgumentOutOfRangeException(nameof(frameCount));
        int written = 0;
        while (written < frameCount)
        {
            lock (_gate)
            {
                if (_disposed || epoch != _epoch || cancelled()) return false;
                if (frameCount > 0) _sessionHasAudio = true;
                int free = CapacityFrames - (int)(_head - _tail);
                if (_standbyWriteLimit > 0 && !_standbyRefillEnabled)
                    free = Math.Min(free, _standbyWriteLimit - (int)_head);
                if (free > 0 && (!_wholeWrites || free >= frameCount))
                {
                    int take = Math.Min(free, frameCount - written);
                    int copied = 0;
                    while (copied < take)
                    {
                        int storageFrame = GetStorageFrame(_head + copied, take - copied, out int contiguous);
                        CopyIn(source, written + copied, storageFrame, contiguous);
                        copied += contiguous;
                    }
                    _head += take;
                    written += take;
                    continue;
                }
                Monitor.Wait(_gate);
            }
            if (cancelled()) return false;
        }
        return true;
    }

    /// <summary>
    /// 消费者渲染：先用静音填满整块（DoP 为标记静音），再搬运可用数据。
    /// 预缓冲期直接返回 0（全静音）。ECHO 语义：返回实际读取帧数。
    /// </summary>
    public int Render(Span<T> output, int frameCount)
    {
        if (frameCount <= 0 || output.Length < frameCount * Channels) return 0;
        long phaseBase = NextRenderPhase(frameCount);
        FillSilence(output, frameCount, phaseBase);
        if (HoldForPrebuffer()) return 0;

        int readTotal = 0;
        lock (_gate)
        {
            if (_disposed) return 0; // 输出已填充为与格式匹配的静音。
            int needed = frameCount;
            int outFrame = 0;
            while (needed > 0)
            {
                int ready = (int)(_head - _tail);
                if (ready <= 0)
                {
                    if (!InputEnded && _sessionHasAudio)
                    {
                        if (_resumeFrames > 0) { _bufferTarget = _resumeFrames; _prebuffering = true; }
                        Interlocked.Increment(ref _underrunCallbacks);
                        Interlocked.Add(ref _underrunFrames, needed);
                    }
                    break;
                }
                int take = Math.Min(ready, needed);
                int copied = 0;
                while (copied < take)
                {
                    int storageFrame = GetStorageFrame(_tail + copied, take - copied, out int contiguous);
                    CopyOut(storageFrame, output, outFrame + copied, contiguous);
                    copied += contiguous;
                }
                _tail += take;
                readTotal += take;
                outFrame += take;
                needed -= take;
            }
            if (readTotal > 0)
            {
                Interlocked.Add(ref _framesPlayed, readTotal);
                Monitor.PulseAll(_gate);
            }
        }
        if (readTotal > 0)
        {
            PostRender(output, frameCount, phaseBase);
        }
        return readTotal;
    }

    private bool HoldForPrebuffer()
    {
        lock (_gate)
        {
            if (!_prebuffering) return false;
            int ready = (int)(_head - _tail);
            bool enough = ready >= _bufferTarget;
            bool timedOut = _prebufferTimeoutMs >= 0 && (_prebufferTimeoutMs == 0 || Stopwatch.GetTimestamp() >= _prebufferDeadlineTicks);
            if (enough || timedOut || InputEnded)
            {
                _prebuffering = false;
                return false;
            }
            return true;
        }
    }

    /// <summary>块渲染前推进并返回相位基（DoP 用全局帧计数保证标记跨块连续；仅渲染线程调用）。</summary>
    protected virtual long NextRenderPhase(int frameCount) => 0;

    /// <summary>整块静音（DoP 覆盖为标记静音；phaseBase = 本块首帧的全局帧号）。</summary>
    protected virtual void FillSilence(Span<T> output, int frameCount, long phaseBase)
        => output[..(frameCount * Channels)].Clear();

    /// <summary>渲染后处理（DoP 在此按全局帧号重盖标记位）。</summary>
    protected virtual void PostRender(Span<T> output, int frameCount, long phaseBase) { }

    private int GetStorageFrame(long cursor, int count, out int contiguous)
    {
        int index = (int)(cursor % CapacityFrames);
        if (_storageRotation != 0 && index < _standbyPrefixFrames)
        {
            int rotated = index + _storageRotation;
            int storageFrame = rotated < _standbyPrefixFrames ? rotated : rotated - _standbyPrefixFrames;
            int prefixEnd = rotated < _standbyPrefixFrames ? _standbyPrefixFrames : _storageRotation;
            contiguous = Math.Min(count, prefixEnd - storageFrame);
            return storageFrame;
        }
        contiguous = Math.Min(count, CapacityFrames - index);
        return index;
    }

    private void CopyIn(ReadOnlySpan<T> source, int sourceFrame, int ringFrame, int frames)
    {
        var samples = source.Slice(sourceFrame * Channels, frames * Channels);
        if (_nativeBuffer != null) _nativeBuffer.CopyFrom(samples, ringFrame * Channels);
        else samples.CopyTo(_buffer.AsSpan(ringFrame * Channels, frames * Channels));
    }

    private void CopyOut(int ringFrame, Span<T> output, int outFrame, int frames)
    {
        var samples = output.Slice(outFrame * Channels, frames * Channels);
        if (_nativeBuffer != null) _nativeBuffer.CopyTo(ringFrame * Channels, samples);
        else _buffer.AsSpan(ringFrame * Channels, frames * Channels).CopyTo(samples);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _nativeBuffer?.Dispose();
            _head = _tail = 0;
            InputEnded = true;
            _prebuffering = false;
            Monitor.PulseAll(_gate);
        }
    }
}

/// <summary>PCM：float64（double）交织。</summary>
internal sealed class PcmRing : FrameRingBase<double>
{
    public PcmRing(int channels, int capacityFrames, int prebufferFrames, int prebufferMs, int resumeFrames = 0,
        bool nativeStorage = false, int standbyFrames = 0)
        : base(channels, capacityFrames, prebufferFrames, prebufferMs, resumeFrames: resumeFrames,
            nativeStorage: nativeStorage, standbyFrames: standbyFrames) { }
}

/// <summary>
/// DoP：uint32 采样（低 16 位 DSD 数据，位 16-23 标记）。标记按<b>全局</b>渲染帧计数
/// 交替（0x05 起始）：缓冲帧数为奇数时（如独占事件 6615 帧）按块内帧号交替会在每块
/// 边界翻转相位 → DAC 无法锁定 → 全程静音（KA13 实测）。静音低 16 位填 0x6969
/// （DSD 静音字节），避免锁定瞬间全 0 位流的直流跳变。
/// </summary>
internal sealed class DopRing : FrameRingBase<uint>
{
    private long _renderedFrames; // 渲染线程独占（BeginSession 重置）

    public DopRing(int channels, int capacityFrames, int prebufferFrames, int prebufferMs, int resumeFrames = 0, bool nativeStorage = false)
        : base(channels, capacityFrames, prebufferFrames, prebufferMs, resumeFrames: resumeFrames, nativeStorage: nativeStorage) { }

    protected override long NextRenderPhase(int frameCount)
    {
        long b = _renderedFrames;
        _renderedFrames += frameCount; // 静音块同样推进：相位在任何路径下连续
        return b;
    }

    protected override void FillSilence(Span<uint> output, int frameCount, long phaseBase)
    {
        for (int f = 0; f < frameCount; f++)
        {
            uint sample = (uint)(((phaseBase + f) & 1) == 0 ? 0x05u : 0xfau) << 16 | 0x6969u;
            for (int c = 0; c < Channels; c++)
                output[f * Channels + c] = sample;
        }
    }

    protected override void PostRender(Span<uint> output, int frameCount, long phaseBase)
    {
        for (int f = 0; f < frameCount; f++)
        {
            uint marker = (uint)(((phaseBase + f) & 1) == 0 ? 0x05u : 0xfau) << 16;
            for (int c = 0; c < Channels; c++)
                output[f * Channels + c] = (output[f * Channels + c] & 0x0000ffffu) | marker;
        }
    }
}

/// <summary>原生 DSD：每帧每声道 1 字节（MSB 优先）。静音 = 0x69（ECHO 约定）。</summary>
internal sealed class DsdByteRing : FrameRingBase<byte>
{
    public DsdByteRing(int channels, int capacityByteFrames, int prebufferFrames, int prebufferMs, int resumeFrames = 0, bool nativeStorage = false)
        : base(channels, capacityByteFrames, prebufferFrames, prebufferMs, resumeFrames: resumeFrames, nativeStorage: nativeStorage) { }

    protected override void FillSilence(Span<byte> output, int frameCount, long phaseBase)
        => output[..(frameCount * Channels)].Fill((byte)0x69);
}

internal sealed class Iec61937Ring(int capacityFrames, int prebufferFrames)
    : FrameRingBase<byte>(4, capacityFrames, prebufferFrames, 300, wholeWrites: true)
{
    // 仅发布完整的 IEC 突发包，避免缓冲欠载时在载荷内部插入静音。
    protected override void FillSilence(Span<byte> output, int frameCount, long phaseBase)
        => output[..(frameCount * 4)].Clear();
}

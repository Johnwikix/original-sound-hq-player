using AudioPlayer.Decode;
using AudioPlayer.Interop;
using BassPlayerIpc.Shared;

namespace AudioPlayer.Playback;

/// <summary>
/// 一次播放会话：解码线程 + 环形缓冲 +（PCM 时）EQ/增益，实现 IRenderSource
/// 供输出层拉取。提交位置 = 锚点帧 + 环已读帧；引擎另扣设备待播管线。
/// 解码器归解码线程独占；seek 请求经标志位投递、解码线程执行，天然免锁。
/// </summary>
internal sealed class Session : IRenderSource, IDisposable
{
    private readonly PlaybackEngine _engine;
    private readonly int _positionRate; // 环帧域的每秒帧数（用于 ms 换算）
    private static long _nextTimelineEpoch;
    public long TimelineEpoch { get; private set; } = Interlocked.Increment(ref _nextTimelineEpoch);

    private PcmDecoder? _pcm;
    private TempoProcessor? _tempo;
    public double PlaybackRate { get; private init; } = 1;
    public bool CanSeek { get; private set; } = true;
    public bool InputEnded => _pcmRing?.InputEnded ?? _dopRing?.InputEnded ?? _dsdRing?.InputEnded ?? _iecRing?.InputEnded ?? false;
    public bool IsBuffering => _pcmRing?.IsBuffering ?? _dopRing?.IsBuffering ?? _dsdRing?.IsBuffering ?? _iecRing?.IsBuffering ?? false;
    public int InitialBufferFrames { get; private set; }
    private int _activeInitialBufferFrames, _activeResumeBufferFrames;
    private bool _standbyBuffer;
    internal bool HasStandbyBuffer => _standbyBuffer;
    internal int StandbyOverlapFrames { get; private init; }
    public long CompletedSeekId;
    private long _pendingSeekId;
    public void CancelIo()
    {
        _pcm?.CancelIo();
        _dsd?.CancelIo();
    }
    private DsdRawReader? _dsd;
    private Eac3BitstreamReader? _eac3;
    private Exception? _decodeFailure;
    public Exception? DecodeFailure => Volatile.Read(ref _decodeFailure);
    private Iec61937Ring? _iecRing;
    private Thread? _thread;
    private volatile bool _cancelled;
    private long _pendingSeekMs = long.MinValue; // long.MinValue = 无请求
    private const long _pendingSeekSentinel = long.MinValue;
    private readonly object _seekGate = new();
    private readonly Func<bool> _isCancelled;
    private long _decodeEpoch;
    private int _disposed;
    private readonly object _decodeEndGate = new();
    private readonly TaskCompletionSource<object?> _decodeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 解码 scratch（按渲染种类在构造时分配实配，未用种类保持空数组：这些缓冲均超
    // 85KB 直接进 LOH，按需分配避免每会话 ~0.46MB 无谓流失）
    private readonly double[] _decodeScratchF = [];
    private readonly byte[] _decodeScratchB = [];
    private readonly uint[] _dopPackBuffer = [];
    private readonly byte[] _dsdLeftover = [];
    private readonly byte[] _dsdMergeBuffer = []; // DoP 残留字节帧拼接（预分配，解码路径零分配）
    private int _dsdLeftoverBytes;

    private PcmRing? _pcmRing;
    private DopRing? _dopRing;
    private DsdByteRing? _dsdRing;

    internal readonly Equalizer Eq = new();
    internal GainRamp? Gain { get; private set; }
    internal readonly PcmEffects? Effects;
    private bool _dspEnabled = true;
    private int _dspResetVersion, _renderDspResetVersion;
    private bool _tailStarted, _hasRenderedPcm;
    private int _tailRemaining, _tailFramesRendered;
    private long _renderedFrames;
    // The standby decoder publishes one bounded measurement. The render thread only reads the result.
    private double _introMeanSquare = double.NaN;
    internal double IntroMeanSquare => Volatile.Read(ref _introMeanSquare);
    internal bool PcmInputDrained => _pcmRing?.IsDrained == true;
    internal (int ReadyFrames, bool Ended) PcmInputStatus => _pcmRing?.GetInputStatus() ?? default;
    internal bool DspReady => Effects?.IsPrepared ?? true;
    internal bool TailStarted => _tailStarted;
    internal long DspDelayMs => Kind == RenderKind.Pcm && Volatile.Read(ref _dspEnabled)
        ? (long)Math.Ceiling(Math.Max(0, (Effects?.DelayFrames ?? 0) - (_tailStarted ? Volatile.Read(ref _tailFramesRendered) : 0)) * 1000.0 / SampleRate) : 0;

    /// <summary>发布音效设置；总开关关闭时音频块跳过整条效果链。</summary>
    internal void ConfigureDsp(BassPlayerIpc.Shared.DspSettings settings)
    {
        bool wasEnabled = Volatile.Read(ref _dspEnabled);
        if (!settings.IsEnabled) Volatile.Write(ref _dspEnabled, false);
        Effects?.Configure(settings);
        if (wasEnabled != settings.IsEnabled) Interlocked.Increment(ref _dspResetVersion);
        if (settings.IsEnabled) Volatile.Write(ref _dspEnabled, true);
    }

    internal bool ConfigureStandbyDsp(Session current)
    {
        if (!Effects!.ConfigureStandby(current.Effects!)) return false;
        Volatile.Write(ref _dspEnabled, Volatile.Read(ref current._dspEnabled));
        return true;
    }

    internal void ActivateStandbyBuffer()
    {
        if (!_standbyBuffer) return;
        _pcmRing!.ActivateStandby(_activeInitialBufferFrames, _activeResumeBufferFrames);
        _standbyBuffer = false;
    }

    internal void EnableStandbyRefill()
    {
        if (HasStandbyBuffer) _pcmRing!.EnableStandbyRefill();
    }

    public RenderKind Kind { get; }
    public int Channels { get; }
    public bool DitherEnabled => Kind == RenderKind.Pcm && Volatile.Read(ref _dspEnabled) && Effects?.DitherEnabled == true;
    public uint ChannelMask { get; private init; }
    public bool IsAtmos { get; private init; }
    internal bool EnhancementActive { get; private init; }
    public uint EncodedChannelMask { get; private init; }
    public long TotalMs { get; }
    private AudioSampleRange? _sampleRange;
    public long AnchorFrames; // 引擎线程写、渲染线程不读（位置在引擎侧合成）

    private readonly int _channels;

    public int SampleRate { get; } // 设备侧速率

    private Session(PlaybackEngine engine, RenderKind kind, int channels, int positionRate,
        int deviceRate, long totalMs, int gainRampRate)
    {
        _engine = engine;
        _isCancelled = Cancelled;
        Kind = kind;
        _channels = Channels = channels;
        _positionRate = positionRate;
        SampleRate = deviceRate;
        TotalMs = totalMs;
        Gain = kind == RenderKind.Pcm && gainRampRate > 0 ? new GainRamp(gainRampRate) : null;
        Effects = kind == RenderKind.Pcm ? new PcmEffects(deviceRate, channels) : null;
        if (Effects != null) Eq.ResponseChanged += Effects.ConfigureEqualizer;
        int ch = Math.Max(1, channels);
        if (kind == RenderKind.Pcm)
        {
            _decodeScratchF = new double[16384 * ch];
        }
        else if (kind == RenderKind.Eac3)
        {
            _decodeScratchB = new byte[Eac3BitstreamReader.BurstBytes];
        }
        else if (kind == RenderKind.Dop)
        {
            _dsdLeftover = new byte[ch * 2]; // 文件末尾最后一个字节帧及一个静音帧。
            _decodeScratchB = new byte[65536 * ch];
            _dopPackBuffer = new uint[32768 * ch];
            _dsdMergeBuffer = new byte[65536 * ch + ch];
        }
        else // 原生 DSD 输出
        {
            _decodeScratchB = new byte[65536 * ch];
        }
    }

    // ─────────────── 工厂 ───────────────

    public static Session? Open(PlaybackEngine engine, string path, RenderKind kind,
        int dsdPcmFreq, int dsdGainDb, int latencyMs, int? forcedRate = null, int? forcedChannels = null,
        int? maxChannels = null, bool experimentalSurround51 = false, AtmosProbeCache? atmosProbeCache = null, PlaybackSource? source = null, CancellationToken cancellationToken = default, double playbackRate = 1,
        SpectralEnhancementMode enhancement = SpectralEnhancementMode.Off, int? enhancementDeviceRate = null,
        PcmResampleMode resampleMode = PcmResampleMode.Source, int resampleTargetRate = 192000, bool measureTransitionIntro = false,
        Session? requiredPcmFormat = null, AudioSampleRange? sampleRange = null, int standbyMilliseconds = 0)
    {
        Session? pending = null;
        IDisposable? input = null;
        try
        {
            if (sampleRange.HasValue && kind != RenderKind.Pcm) return null;
            switch (kind)
            {
                case RenderKind.Pcm:
                {
                    var dec = new PcmDecoder();
                    input = dec;
                    if (!dec.Open(path, dsdPcmFreq, dsdGainDb, forcedRate, forcedChannels, maxChannels, experimentalSurround51, source,
                        cancellationToken, enhancement, enhancementDeviceRate, resampleMode, resampleTargetRate, sampleRange,
                        boundedNetworkProbe: standbyMilliseconds > 0)) { dec.Dispose(); return null; }
                    // 不可定位的流在采样率变化后无法安全地从可听位置重建。
                    if (!dec.CanSeek) playbackRate = 1;
                    int rate = dec.SampleRate;
                    int channels = dec.Channels;
                    if (requiredPcmFormat != null && (rate != requiredPcmFormat.SampleRate || channels != requiredPcmFormat.Channels
                        || dec.ChannelMask != requiredPcmFormat.ChannelMask
                        || standbyMilliseconds > 0 && playbackRate != requiredPcmFormat.PlaybackRate)) { dec.Dispose(); return null; }
                    cancellationToken.ThrowIfCancellationRequested();
                    bool http = source?.Kind == PlaybackSourceKind.Http;
                    const int standbyPcmByteLimit = 4 * 1024 * 1024;
                    int standbyFrames = (int)Math.Min((long)rate * standbyMilliseconds / 1000, standbyPcmByteLimit / (sizeof(double) * channels));
                    int ringFrames = http
                        ? (int)Math.Min((long)rate * source!.Buffer.CapacityMs / 1000, 64 * 1024 * 1024 / (sizeof(double) * channels))
                        : RingCapacity(rate, latencyMs);
                    if (http) standbyFrames = Math.Min(ringFrames, standbyFrames);
                    else ringFrames = Math.Max(ringFrames, standbyFrames);
                    int activeInitial = http ? Math.Min(ringFrames, (int)((long)rate * source!.Buffer.InitialMs / 1000)) : PrebufferFrames(rate);
                    int activeResume = http ? Math.Min(ringFrames, (int)((long)rate * source!.Buffer.ResumeMs / 1000)) : 0;
                    int initialFrames = standbyFrames > 0 ? Math.Min(activeInitial, standbyFrames) : activeInitial;
                    var s = new Session(engine, kind, channels, rate, rate, dec.TotalMs, rate)
                    {
                        _pcm = dec,
                        _sampleRange = sampleRange,
                        EnhancementActive = dec.EnhancementActive,
                        PlaybackRate = playbackRate,
                        _tempo = playbackRate == 1 ? null : new TempoProcessor(rate, channels, playbackRate),
                        ChannelMask = dec.ChannelMask,
                        _pcmRing = new PcmRing(channels, ringFrames, initialFrames, http ? -1 : 300,
                            standbyFrames > 0 ? Math.Min(activeResume, standbyFrames) : activeResume,
                            nativeStorage: http || standbyFrames > 0, standbyFrames: standbyFrames),
                        CanSeek = dec.CanSeek,
                        InitialBufferFrames = initialFrames,
                        _standbyBuffer = standbyFrames > 0,
                        _activeInitialBufferFrames = activeInitial,
                        _activeResumeBufferFrames = activeResume,
                        StandbyOverlapFrames = standbyFrames - Math.Min(standbyFrames / 4, rate / 4)
                    };
                    s.Effects!.SetFile(path, dsdPcmFreq, dsdGainDb, source, dec.AnalysisChannelMask, sampleRange);
                    pending = s;
                    s.StartThread(measureTransitionIntro ? s.PcmDecodeWithIntroMeasurement : s.PcmDecodeProc);
                    return s;
                }
                case RenderKind.Dop:
                {
                    var reader = new DsdRawReader();
                    input = reader;
                    if (!reader.Open(path, source, cancellationToken)) { reader.Dispose(); return null; }
                    int dopRate = reader.DopSampleRate;
                    int channels = reader.Channels;
                    var buffering = DsdBuffering(source, dopRate, channels * sizeof(uint), latencyMs);
                    var s = new Session(engine, kind, channels, dopRate, dopRate, reader.TotalMs, 0)
                    {
                        _dsd = reader,
                        _dopRing = new DopRing(channels, buffering.Capacity, buffering.Initial, buffering.Timeout, buffering.Resume,
                            nativeStorage: source?.Kind == PlaybackSourceKind.Http),
                        InitialBufferFrames = buffering.Initial,
                        CanSeek = reader.CanSeek,
                    };
                    pending = s;
                    s.StartThread(s.DopDecodeProc);
                    return s;
                }
                case RenderKind.Eac3:
                {
                    var reader = atmosProbeCache?.TryOpen(path);
                    if (atmosProbeCache == null)
                    {
                        reader = new Eac3BitstreamReader();
                        if (!reader.Open(path)) { reader.Dispose(); return null; }
                    }
                    if (reader == null) return null;
                    input = reader;
                    const int rate = Eac3BitstreamReader.CarrierRate;
                    var s = new Session(engine, kind, 2, rate, rate, reader.TotalMs, 0)
                    {
                        _eac3 = reader,
                        IsAtmos = reader.IsAtmos,
                        EncodedChannelMask = reader.EncodedChannelMask,
                        _iecRing = new Iec61937Ring(RingCapacity(rate, latencyMs), PrebufferFrames(rate)),
                    };
                    pending = s;
                    s.StartThread(s.Eac3DecodeProc);
                    return s;
                }
                default:
                {
                    var reader = new DsdRawReader();
                    input = reader;
                    if (!reader.Open(path, source, cancellationToken)) { reader.Dispose(); return null; }
                    int byteRate = reader.ByteRatePerChannel;
                    int channels = reader.Channels;
                    var buffering = DsdBuffering(source, byteRate, channels, latencyMs);
                    var s = new Session(engine, kind, channels, byteRate, reader.DsdBitRate, reader.TotalMs, 0)
                    {
                        _dsd = reader,
                        _dsdRing = new DsdByteRing(channels, buffering.Capacity, buffering.Initial, buffering.Timeout, buffering.Resume,
                            nativeStorage: source?.Kind == PlaybackSourceKind.Http),
                        InitialBufferFrames = buffering.Initial,
                        CanSeek = reader.CanSeek,
                    };
                    pending = s;
                    s.StartThread(s.DsdDecodeProc);
                    return s;
                }
            }
        }
        catch
        {
            // 环形缓冲区分配或线程启动失败时，不得遗留原生解码器或回调。
            if (pending != null) pending.Dispose();
            else input?.Dispose();
            throw;
        }
    }

    private static (int Capacity, int Initial, int Resume, int Timeout) DsdBuffering(PlaybackSource? source, int rate, int bytesPerFrame, int latencyMs)
    {
        if (source?.Kind != PlaybackSourceKind.Http)
            return (RingCapacity(rate, latencyMs), PrebufferFrames(rate), 0, 300);
        int capacity = (int)Math.Min((long)rate * source.Buffer.CapacityMs / 1000, 64 * 1024 * 1024 / bytesPerFrame);
        return (capacity, (int)Math.Min(capacity, (long)rate * source.Buffer.InitialMs / 1000),
            (int)Math.Min(capacity, (long)rate * source.Buffer.ResumeMs / 1000), -1);
    }

    private static int RingCapacity(int framesPerSecond, int latencyMs)
    {
        // 环 ≥ 2× 设备缓冲，且夹在 [0.5s, 2s] 之间（ECHO 量级）
        long byLatency = (long)framesPerSecond * Math.Clamp(latencyMs, 50, 2000) * 2 / 1000;
        return (int)Math.Clamp(byLatency, framesPerSecond / 2, Math.Min(int.MaxValue, (long)framesPerSecond * 2));
    }

    private static int PrebufferFrames(int framesPerSecond)
        => Math.Min(framesPerSecond * 3 / 10, 262144); // ~300ms

    private void StartThread(ThreadStart proc)
    {
        _thread = new Thread(proc) { IsBackground = true, Name = $"decode-{Kind}" };
        _thread.Start();
    }

    // ─────────────── 引擎侧控制 ───────────────

    public long SubmittedFrames => Kind == RenderKind.Pcm ? Interlocked.Read(ref _renderedFrames) : FramesPlayed;
    public long FramesPlayed => _pcmRing?.FramesPlayed ?? _dopRing?.FramesPlayed ?? _dsdRing?.FramesPlayed ?? _iecRing?.FramesPlayed ?? 0;
    public int ReadyFrames => _pcmRing?.ReadyFrames ?? _dopRing?.ReadyFrames ?? _dsdRing?.ReadyFrames ?? _iecRing?.ReadyFrames ?? 0;
    public bool IsDrained => DecodeFailure == null && (_pcmRing != null ? _pcmRing.IsDrained && (!_hasRenderedPcm || _tailStarted && _tailRemaining == 0) : _dopRing?.IsDrained ?? _dsdRing?.IsDrained ?? _iecRing?.IsDrained ?? false);

    /// <summary>seek：立即重置环与锚点（进度条即时响应），解码线程随后转到新位置。</summary>
    public void RequestSeek(long targetMs, long seekId = 0)
    {
        if (_sampleRange.HasValue) targetMs = Math.Clamp(targetMs, 0, TotalMs);
        lock (_seekGate)
        {
            _pendingSeekId = seekId;
            Effects?.RequestReset();
            Interlocked.Increment(ref _dspResetVersion);
            Volatile.Write(ref AnchorFrames, MsToFrames(targetMs));
            _pcmRing?.BeginSession();
            _dopRing?.BeginSession();
            _dsdRing?.BeginSession();
            _iecRing?.BeginSession();
            Interlocked.Exchange(ref _pendingSeekMs, targetMs);
            TimelineEpoch = Interlocked.Increment(ref _nextTimelineEpoch);
            _engine.ResetFft(TimelineEpoch, Kind == RenderKind.Pcm ? SampleRate : 0);
        }
        WakeProducer();
    }

    public void WakeProducer()
    {
        _pcmRing?.WakeProducer();
        _dopRing?.WakeProducer();
        _dsdRing?.WakeProducer();
        _iecRing?.WakeProducer();
        lock (_decodeEndGate) Monitor.PulseAll(_decodeEndGate);
    }

    public long CurrentMs => FramesToMs(Volatile.Read(ref AnchorFrames) + FramesPlayed);

    public long MsToFrames(long ms) => (long)Math.Round(ms * _positionRate / (1000.0 * PlaybackRate));

    public long FramesToMs(long frames)
        => _positionRate > 0 ? (long)Math.Round(frames * 1000.0 * PlaybackRate / _positionRate) : 0;

    // ─────────────── 解码线程 ───────────────

    private bool TakeSeek(out long ms)
    {
        long v = Interlocked.Exchange(ref _pendingSeekMs, _pendingSeekSentinel);
        if (v == _pendingSeekSentinel) { ms = 0; return false; }
        ms = v;
        return true;
    }

    private void HandleSeek()
    {
        lock (_seekGate)
        {
            if (TakeSeek(out long ms))
            {
                bool ok = _pcm?.SeekToMs(ms) ?? _dsd?.SeekToMs(ms) ?? _eac3?.SeekToMs(ms) ?? false;
                if (!ok) throw new IOException("Seek failed.");
                _tempo?.Reset();
                Volatile.Write(ref CompletedSeekId, _pendingSeekId);
                _dsdLeftoverBytes = 0;
            }
            _decodeEpoch = _pcmRing?.Epoch ?? _dopRing?.Epoch ?? _dsdRing?.Epoch ?? _iecRing?.Epoch ?? 0;
        }
    }

    private void DisposeDecoder()
    {
        // 解码线程独占原生资源；控制线程等待超时后仍会在这里最终归还。
        _pcm?.Dispose(); _dsd?.Dispose(); _eac3?.Dispose();
        _eac3 = null;
        _pcm = null; _dsd = null;
    }

    internal Task DecodeCompletion => _decodeCompletion.Task;

    private void CompleteDecodeThread()
    {
        try { DisposeDecoder(); }
        finally { _decodeCompletion.TrySetResult(null); }
    }

    private bool Cancelled() => _cancelled;

    private bool WaitForSeekAfterEnd()
    {
        // 到达文件末尾后仍保留解码器或位流读取器，因为设备可能仍在排空，
        // 且 RequestSeek 必须能在不替换会话的情况下重新启动解码。
        lock (_decodeEndGate)
        {
            while (!_cancelled && Interlocked.Read(ref _pendingSeekMs) == _pendingSeekSentinel)
                Monitor.Wait(_decodeEndGate);
            return !_cancelled;
        }
    }

    private void PcmDecodeProc() => DecodePcm(measureTransitionIntro: false);

    private void PcmDecodeWithIntroMeasurement() => DecodePcm(measureTransitionIntro: true);

    private void DecodePcm(bool measureTransitionIntro)
    {
        int introFramesRemaining = measureTransitionIntro ? SampleRate / 5 : 0;
        double introSum = 0;
        int introCount = 0;
        try
        {
            while (!_cancelled)
            {
                HandleSeek();
                int frames = _tempo?.Read(_pcm!, _decodeScratchF) ?? _pcm!.Read(_decodeScratchF);
                if (frames <= 0)
                {
                    if (introFramesRemaining > 0 && introCount > 0)
                        Volatile.Write(ref _introMeanSquare, introSum / introCount);
                    introFramesRemaining = 0;
                    if (!_pcmRing!.MarkInputEnded(_decodeEpoch)) continue;
                    if (WaitForSeekAfterEnd()) continue;
                    break;
                }
                if (introFramesRemaining > 0)
                {
                    int take = Math.Min(introFramesRemaining, frames);
                    foreach (double sample in _decodeScratchF.AsSpan(0, take * _channels))
                    {
                        if (!double.IsFinite(sample)) continue;
                        introSum += sample * sample;
                        introCount++;
                    }
                    introFramesRemaining -= take;
                    if (introFramesRemaining == 0 && introCount > 0)
                        Volatile.Write(ref _introMeanSquare, introSum / introCount);
                }
                if (!_pcmRing!.Push(_decodeScratchF, frames, _isCancelled, _decodeEpoch))
                {
                    if (_cancelled) break;
                    continue; // 会话被 seek 重置：回循环顶处理待决 seek，从新位置继续
                }
            }
        }
        catch (Exception ex) { if (!_cancelled) Volatile.Write(ref _decodeFailure, ex); _pcmRing?.MarkInputEnded(_decodeEpoch); }
        finally { CompleteDecodeThread(); }
    }

    private void DopDecodeProc()
    {
        try
        {
            while (!_cancelled)
            {
                HandleSeek();
                int bytes = _dsd!.ReadInterleaved(_decodeScratchB);
                if (bytes <= 0)
                {
                    // 收尾：残留奇数字节帧补一个静音字节凑对
                    if (_dsdLeftoverBytes > 0 && _dopRing != null)
                    {
                        _dsdLeftover.AsSpan(_channels, _channels).Fill(0x69);
                        if (!PushDop(_dsdLeftover.AsSpan(0, _channels * 2))) continue;
                        _dsdLeftoverBytes = 0;
                    }
                    if (!_dopRing!.MarkInputEnded(_decodeEpoch)) continue;
                    if (WaitForSeekAfterEnd()) continue;
                    break;
                }

                bool pushed;
                if (_dsdLeftoverBytes > 0)
                {
                    // 拼接上一个包的残留字节帧：预分配缓冲复用，解码路径零分配
                    //（标准 DSF/DFF 块为偶数帧不走这里；块对齐为奇数的文件会逐包走到）
                    var merged = _dsdMergeBuffer.AsSpan(0, _dsdLeftoverBytes + bytes);
                    _dsdLeftover.AsSpan(0, _dsdLeftoverBytes).CopyTo(merged);
                    _decodeScratchB.AsSpan(0, bytes).CopyTo(merged[_dsdLeftoverBytes..]);
                    pushed = PushDop(merged);
                }
                else
                {
                    pushed = PushDop(_decodeScratchB.AsSpan(0, bytes));
                }

                if (!pushed && !_cancelled)
                    continue; // 会话被 seek 重置：回循环顶处理待决 seek，从新位置继续
            }
        }
        catch (Exception ex) { if (!_cancelled) Volatile.Write(ref _decodeFailure, ex); _dopRing?.MarkInputEnded(_decodeEpoch); }
        finally { CompleteDecodeThread(); }
    }

    /// <summary>把交织 DSD 字节（每帧每声道 1 字节）装配为 DoP uint 采样并推送。
    /// 返回 false = 会话被 seek 重置（旧数据已丢弃，调用方应回循环处理待决 seek）。</summary>
    private bool PushDop(ReadOnlySpan<byte> interleaved)
    {
        int ch = _channels;
        int byteFrames = interleaved.Length / ch;
        int wholeFrames = byteFrames / 2; // 2 字节帧 = 1 DoP 帧
        int leftoverFrames = byteFrames % 2;

        int dopFrames = wholeFrames;
        if (_dopPackBuffer.Length < dopFrames * ch) dopFrames = _dopPackBuffer.Length / ch;

        for (int f = 0; f < dopFrames; f++)
        {
            int base0 = (f * 2) * ch;
            int base1 = (f * 2 + 1) * ch;
            for (int c = 0; c < ch; c++)
                _dopPackBuffer[f * ch + c] = (uint)((interleaved[base0 + c] << 8) | interleaved[base1 + c]);
        }
        if (!_dopRing!.Push(_dopPackBuffer, dopFrames, _isCancelled, _decodeEpoch)) return false;

        if (leftoverFrames > 0)
        {
            interleaved.Slice(dopFrames * 2 * ch, ch).CopyTo(_dsdLeftover);
            _dsdLeftoverBytes = ch;
        }
        else _dsdLeftoverBytes = 0;
        return true;
    }

    private void DsdDecodeProc()
    {
        try
        {
            while (!_cancelled)
            {
                HandleSeek();
                int bytes = _dsd!.ReadInterleaved(_decodeScratchB);
                if (bytes <= 0)
                {
                    if (!_dsdRing!.MarkInputEnded(_decodeEpoch)) continue;
                    if (WaitForSeekAfterEnd()) continue;
                    break;
                }
                int frames = bytes / _channels;
                if (frames > 0 && !_dsdRing!.Push(_decodeScratchB, frames, _isCancelled, _decodeEpoch))
                {
                    if (_cancelled) break;
                    continue; // 会话被 seek 重置：回循环顶处理待决 seek
                }
            }
        }
        catch (Exception ex) { if (!_cancelled) Volatile.Write(ref _decodeFailure, ex); _dsdRing?.MarkInputEnded(_decodeEpoch); }
        finally { CompleteDecodeThread(); }
    }

    // ─────────────── IRenderSource（输出渲染线程调用） ───────────────

    private void Eac3DecodeProc()
    {
        try
        {
            while (!_cancelled)
            {
                HandleSeek();
                int bytes = _eac3!.ReadBurst(_decodeScratchB);
                if (bytes == 0)
                {
                    if (!_iecRing!.MarkInputEnded(_decodeEpoch)) continue;
                    if (WaitForSeekAfterEnd()) continue;
                    break;
                }
                if (!_iecRing!.Push(_decodeScratchB, bytes / 4, _isCancelled, _decodeEpoch) && _cancelled) break;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[decode] E-AC-3 bitstream: {ex.Message}");
            Volatile.Write(ref _decodeFailure, ex); // 由引擎处理失败，不能报告为自然结束。
        }
        finally { CompleteDecodeThread(); }
    }

    public void FillIec61937(Span<byte> buffer, int frames) => _iecRing?.Render(buffer, frames);

    public void FillPcm(Span<double> buffer, int frames)
        => RenderPcm(buffer, frames);

    internal void ContinueDspFrom(Session previous, bool preserveInputGain)
    {
        if (!Volatile.Read(ref _dspEnabled) || !Volatile.Read(ref previous._dspEnabled)) return;
        Eq.ContinueFrom(previous.Eq);
        if (Effects != null && previous.Effects != null) Effects.ContinueFrom(previous.Effects, preserveInputGain);
        _renderDspResetVersion = Volatile.Read(ref _dspResetVersion);
    }

    internal void ShareOutputGain(Session current) => Gain = current.Gain;

    internal int ReadPcm(Span<double> buffer, int frames)
    {
        if (_pcmRing == null || Gain == null) { buffer[..(frames * _channels)].Clear(); return 0; }
        int reset = Volatile.Read(ref _dspResetVersion);
        if (reset != _renderDspResetVersion)
        {
            bool dspEnabled = Volatile.Read(ref _dspEnabled);
            if (dspEnabled) Eq.ResetHistory();
            Effects?.ResetRenderState(releaseEffects: !dspEnabled);
            _tailStarted = _hasRenderedPcm = false; _tailRemaining = _tailFramesRendered = 0;
            _renderDspResetVersion = reset;
        }
        int audible = _pcmRing.Render(buffer, frames);
        if (audible > 0) _hasRenderedPcm = true;
        return audible;
    }

    internal int RenderPcm(Span<double> buffer, int frames, bool drainTail = true)
    {
        int audible = ReadPcm(buffer, frames);
        if (drainTail && PcmInputDrained)
        {
            bool enabled = Volatile.Read(ref _dspEnabled);
            if (!_tailStarted)
            {
                _tailStarted = true;
                _tailRemaining = _hasRenderedPcm && enabled ? (Effects?.TailFrames ?? 0) + (Effects?.DelayFrames ?? 0) : 0;
            }
            _tailRemaining = Math.Min(_tailRemaining, enabled ? (Effects?.TailFrames ?? 0) + (Effects?.DelayFrames ?? 0) : 0);
            int extra = Math.Min(frames - audible, _tailRemaining);
            audible += extra; _tailRemaining -= extra;
            _tailFramesRendered += extra;
        }
        ProcessPcm(buffer, audible);
        return audible;
    }

    internal void ApplyPcmInputGain(Span<double> buffer, int frames)
    {
        if (Volatile.Read(ref _dspEnabled)) Effects?.ApplyInput(buffer, frames);
    }

    internal void ProcessPcm(Span<double> buffer, int frames, bool inputGainApplied = false)
    {
        if (frames <= 0) return; // 暂时欠载不推进处理历史。
        bool enabled = Volatile.Read(ref _dspEnabled);
        if (enabled)
        {
            if (!inputGainApplied) Effects?.ApplyInput(buffer, frames);
            Eq.Process(buffer, frames, _channels);
            Effects?.ApplyConvolution(buffer, frames);
            Effects?.ApplyConcertHall(buffer, frames);
            Effects?.ApplyStereo(buffer, frames);
            Effects?.ApplyDynamics(buffer, frames);
        }
        Gain?.Apply(buffer, frames, _channels);
        if (enabled) Effects?.ApplyFinal(buffer, frames);
        Interlocked.Add(ref _renderedFrames, frames);
        _engine.CaptureFft(buffer, frames, _channels, ChannelMask, SampleRate);
    }

    public void FillDop(Span<uint> buffer, int frames)
        => _dopRing?.Render(buffer, frames);

    public void FillDsdBytes(Span<byte> buffer, int byteFrames)
        => _dsdRing?.Render(buffer, byteFrames);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancelAndReleaseBuffers();
        Effects?.Dispose();
        if (_thread == null || !_thread.IsAlive) CompleteDecodeThread();
        else if (!_thread.Join(1000))
            Console.WriteLine("[decode] shutdown pending; decoder thread retains resource ownership");
    }

    internal void CancelAndReleaseBuffers()
    {
        _cancelled = true;
        CancelIo();
        WakeProducer();
        // 环形缓冲区锁等待在途复制完成，并拒绝迟到的生产方或渲染回调。
        // 即使解码器仍在退出 I/O，也可以释放大型网络内存页。
        _pcmRing?.Dispose();
        _dopRing?.Dispose();
        _dsdRing?.Dispose();
        _iecRing?.Dispose();
    }
}

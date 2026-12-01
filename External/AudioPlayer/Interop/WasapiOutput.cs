using System.Runtime.InteropServices;
using AudioPlayer.Playback;
using BassPlayerIpc.Shared;

namespace AudioPlayer.Interop;

/// <summary>
/// WASAPI 输出（ECHO wasapi_exclusive/wasapi_shared 移植）：
/// - 共享：AUTOCONVERTPCM 直传源格式（float32@源率/声道），采样率转换与声道矩阵交给音频引擎
///   ——DirectSound 的"全自动"语义：系统改输出格式、换默认设备都不需要会话重建；事件驱动渲染，会话音量。
///   引擎拒绝直传（罕见）时回退为端点混音格式精确初始化（虚拟声卡兼容路径）；
/// - 独占 Push/Event：候选格式协商（PCM: float32→24in32→16→32；DoP: 24packed→24in32→32）、
///   缓冲对齐重试（AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED）、MMCSS Pro Audio 渲染线程；
///   独占换曲仅复用同格式 PCM；格式变化由引擎停止并释放旧输出后重建；
/// - DoP：uint32 采样位精确透传（24packed 取低 24 位、24in32/32 左移 8 位）。
/// 管线内部 float64：渲染拉取 double，出口按端点格式转换（float32 端点为 double→float 截断）。
/// Initialize 走 3 秒超时包装（驱动死锁时放弃而非挂死整个进程，ECHO future-graveyard 语义）。
/// </summary>
internal sealed unsafe class WasapiOutput : IAudioOutput, IDisposable
{
    private readonly bool _exclusive;
    private readonly bool _pushMode; // 独占轮询模式（非事件驱动）

    private RawAudioClient? _client;
    private IntPtr _clientPtr; // 原生引用（我方持有，Dispose 时 Release）
    private IntPtr _devicePtr;
    private RawRenderClient? _render;
    private IntPtr _renderPtr;
    private RawSessionVolume? _sessionVolume;
    private IntPtr _sessionVolumePtr;
    private IntPtr _renderEvent;
    private IntPtr _stopEvent;
    private Thread? _thread;
    private Thread? _initWorker;
    private IntPtr _retainedFormat;
    private int _disposed;
    private readonly OutputDrainTracker _drain = new();
    public long PendingAudioMs => (long)Math.Ceiling(_drain.PendingFrames * 1000.0 / Math.Max(1, _source.SampleRate));
    public bool IsDrained => _drain.IsDrained;
    private int _failed;
    private volatile bool _pausedFlag; // 渲染线程暂停门控：暂停期间不得消费环形缓冲
    private volatile bool _initTimedOut; // Initialize 超时：worker 仍持有 client，Dispose 不得再触碰（墓园语义）
    private long _lastRenderTick; // 最近成功提交/恢复的单调时钟，满缓冲不能证明设备仍在消费
    private int _renderCycles; // 渲染线程完成的整写周期数：Start 起播消费验证用

    private uint _bufferFrames;
    private int _pipelineFrames;
    private uint _channels;
    private int _endpointKind; // 端点格式类别
    private OutputStreamFormat _streamFormat;
    private OutputStreamFormat _mixFormat;
    private volatile IRenderSource _source = null!; // 换曲复用会被引擎线程原子替换；渲染块每次只认一份快照
    private double[] _pcmScratch = [];
    private uint[] _dopScratch = [];

    public bool IsFailed => Volatile.Read(ref _failed) != 0;

    public int LatencyMs { get; private set; }

    public string? DeviceId { get; private set; }

    public ConfirmedAudioOutput? ConfirmedOutput { get; private set; }

    public bool FollowsDefaultDevice { get; private set; }

    /// <summary>共享模式直传被拒且源格式≠混音格式：引擎需按混音格式重建会话后重试（回退路径）。</summary>
    public bool NeedsMixFormatSession { get; private set; }

    public WasapiOutput(bool exclusive, bool pushMode)
    {
        _exclusive = exclusive;
        _pushMode = pushMode;
        IsExclusive = exclusive;
    }

    // ── 换曲复用面（引擎持 _streamLock 调用；渲染块经 _source 快照隔离）──

    /// <summary>独占输出（共享输出不参与换曲复用）。</summary>
    public bool IsExclusive { get; }
    public bool IsPushMode => _pushMode;

    /// <summary>当前渲染源种类/声道/速率（Start 成功后有效）。</summary>
    public RenderKind SourceKind => _source.Kind;
    public int SourceChannels => _source.Channels;
    public int SourceSampleRate => _source.SampleRate;

    /// <summary>创建本输出时绑定的设备索引（-1 = 系统默认；设备变更须重建）。</summary>
    public int DeviceIndex { get; private set; } = -1;
    public int LastError { get; private set; }

    public bool Start(int deviceIndex, int latencyMs, IRenderSource source, float sessionVolume = 1, string? endpointId = null, Action<string?>? prepareSource = null)
    {
        if (source.Kind == RenderKind.Eac3 && !_exclusive) return false;
        LastError = unchecked((int)0x80004005);
        _source = source;
        DeviceIndex = deviceIndex;
        int apartment = Win32.CoInitializeEx(IntPtr.Zero, Win32.COINIT_MULTITHREADED);
        try
        {
            _devicePtr = WasapiDeviceList.ResolveDevicePtr(deviceIndex, out bool isDefault, endpointId);
            if (_devicePtr == IntPtr.Zero) { LastError = WasapiTypes.AudclntEDeviceInvalidated; Console.WriteLine("[wasapi] ResolveDevice failed"); return false; }
            FollowsDefaultDevice = isDefault;
            DeviceId = WasapiDeviceList.GetDeviceIdRaw(_devicePtr);
            prepareSource?.Invoke(DeviceId);
            _clientPtr = WasapiDeviceList.ActivateAudioClient(_devicePtr);
            if (_clientPtr == IntPtr.Zero) return false;
            _client = new RawAudioClient(_clientPtr);

            if (_exclusive)
            {
                int bufferFramesWanted = (int)((long)source.SampleRate * Math.Max(10, latencyMs) / 8000);
                if (!InitializeExclusive(source, bufferFramesWanted))
                {
                    Console.WriteLine($"[wasapi] exclusive init failed mode={(_pushMode ? "push" : "event")}");
                    return false;
                }
            }
            else
            {
                if (!InitializeShared(source, latencyMs)) return false;
            }

            Guid iidRender = WasapiTypes.IidIAudioRenderClient;
            int gsr = _client.GetService(&iidRender, out IntPtr renderPtr);
            if (gsr != 0) { LastError = gsr; Console.WriteLine($"[wasapi] GetService(render) hr=0x{gsr:X8}"); return false; }
            _renderPtr = renderPtr;
            _render = new RawRenderClient(renderPtr);

            // 共享模式会话音量（与 bass WasapiShared 语义一致）
            if (!_exclusive)
            {
                Guid iidVolume = WasapiTypes.IidISimpleAudioVolume;
                if (_client.GetService(&iidVolume, out IntPtr volPtr) == 0 && volPtr != IntPtr.Zero)
                {
                    _sessionVolumePtr = volPtr;
                    _sessionVolume = new RawSessionVolume(volPtr);
                    SetSessionVolume(sessionVolume);
                }
            }

            _renderEvent = Win32.CreateEventW(IntPtr.Zero, false, false, null);
            _stopEvent = Win32.CreateEventW(IntPtr.Zero, true, false, null);
            if (_renderEvent == IntPtr.Zero || _stopEvent == IntPtr.Zero) return false;

            if (source.Kind == RenderKind.Pcm) _pcmScratch = new double[_bufferFrames * source.Channels];
            else if (source.Kind == RenderKind.Dop) _dopScratch = new uint[_bufferFrames * source.Channels];
            _pipelineFrames = (int)_bufferFrames;
            if (_client.GetStreamLatency(out long latency) == 0 && latency is > 0 and < 100000000)
                _pipelineFrames = Math.Max(_pipelineFrames, (int)Math.Ceiling(latency * source.SampleRate / 10000000.0));
            LatencyMs = (int)Math.Ceiling(_pipelineFrames * 1000.0 / Math.Max(1, source.SampleRate));

            if (!_pushMode && _client.SetEventHandle(_renderEvent) != 0) return false;

            // 预置静音整块缓冲
            if (_render.GetBuffer(_bufferFrames, out byte* pre) == 0)
            {
                new Span<byte>(pre, (int)(_bufferFrames * _channels * BytesPerSample(_endpointKind))).Clear();
                _render.ReleaseBuffer(_bufferFrames, WasapiTypes.BufferFlagsSilent);
            }

            _thread = new Thread(RenderThreadProc)
            {
                IsBackground = true,
                Name = _exclusive ? "wasapi-excl-render" : "wasapi-render",
            };
            _thread.Start();
            int started = _client.Start();
            if (started != 0)
            {
                LastError = started;
                Console.WriteLine($"[wasapi] Start hr=0x{started:X8}");
                return false;
            }

            // 起播消费验证：部分驱动接受 Initialize/Start 却从不推进消费（Senary 独占 DoP 实测：
            // padding 恒满、静默无声）。渲染线程须在 1.5s 内跑出渲染周期，否则按失败处理，
            // 交由引擎"独占失败→回退共享"链路兜底（成功路径首个周期 ~10ms 内即返回）
            for (int i = 0; i < 75; i++)
            {
                Thread.Sleep(20);
                if (Volatile.Read(ref _renderCycles) >= 2)
                {
                    var transport = source.Kind switch
                    {
                        RenderKind.Pcm => OutputTransport.Pcm,
                        RenderKind.Dop => OutputTransport.Dop,
                        RenderKind.Eac3 => OutputTransport.Eac3,
                        _ => OutputTransport.None
                    };
                    ConfirmedOutput = new(WasapiDeviceList.GetFriendlyNameRaw(_devicePtr), transport,
                        _streamFormat, _mixFormat, source.Kind == RenderKind.Dop ? source.SampleRate * 16 : 0, _pushMode);
                    LastError = 0;
                    return true;
                }
            }
            Console.WriteLine("[wasapi] 起播后无渲染周期（驱动未消费该格式）→ 按失败处理");
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[wasapi] Start exception: {ex.Message}");
            return false;
        }
        finally { if (apartment >= 0) Win32.CoUninitialize(); }
    }

    public void Pause()
    {
        if (_pausedFlag || Volatile.Read(ref _disposed) != 0) return;
        _pausedFlag = true;
        try
        {
            if (_client is { } client)
            {
                int hr = client.Stop();
                if (hr < 0) Fail("Stop", hr);
            }
        }
        catch (Exception ex) { Fail("Stop: " + ex.Message); }
    }

    public void Resume()
    {
        if (!_pausedFlag || IsFailed || Volatile.Read(ref _disposed) != 0 || _client == null) return;
        // Start 可以立刻唤醒渲染线程；必须先开放门控，避免丢掉第一个事件。
        Volatile.Write(ref _lastRenderTick, Environment.TickCount64);
        _pausedFlag = false;
        try
        {
            int hr = _client.Start();
            if (hr < 0) { _pausedFlag = true; Fail("Resume/Start", hr); }
        }
        catch (Exception ex) { _pausedFlag = true; Fail("Resume/Start: " + ex.Message); }
    }

    /// <summary>共享模式会话音量（0..1）。</summary>
    public void SetSessionVolume(float volume)
    {
        try { _sessionVolume?.SetMasterVolume(Math.Clamp(volume, 0f, 1f)); } catch { }
    }

    /// <summary>同格式换源（独占 PCM 换曲复用）：纯引用替换，零设备交互。
    /// 新环预缓冲期回静音，交接间隙自然被盖住。</summary>
    public bool AttachSource(IRenderSource source)
    {
        if (!_exclusive || _client == null || _source == null || IsFailed) return false;
        if (source.Kind != RenderKind.Pcm || _source.Kind != RenderKind.Pcm) return false;
        if (source.SampleRate != _source.SampleRate || source.Channels != _source.Channels) return false;
        if (source.ChannelMask != _source.ChannelMask) return false;
        _source = source;
        return true;
    }

    // ─────────────── 初始化与协商 ───────────────

    private bool InitializeShared(IRenderSource source, int latencyMs)
    {
        // ① 直传源格式：AUTOCONVERTPCM + SRC_DEFAULT_QUALITY 让音频引擎自行做采样率转换与声道矩阵。
        //    会话不再与端点格式绑定——系统改"输出音频格式"/换默认设备时只需换输出，解码环原地续播。
        //    Latency 是请求的缓冲时长；实际大小由音频引擎决定，用 GetBufferSize 读取。
        long bufferDuration = Math.Max(1, latencyMs) * 10000L;
        var direct = WAVEFORMATEXTENSIBLE.Create((uint)source.SampleRate, (ushort)source.Channels, 32, 32, SubFormats.IeeeFloat);
        int hr = InitializeWithTimeout(WasapiTypes.ShareModeShared,
            WasapiTypes.StreamFlagsEventCallback | WasapiTypes.StreamFlagsNoPersist
            | WasapiTypes.StreamFlagsAutoConvertPcm | WasapiTypes.StreamFlagsSrcDefaultQuality,
            bufferDuration, 0, &direct);
        if (hr == 0)
        {
            int gbr0 = _client!.GetBufferSize(out _bufferFrames);
            if (gbr0 != 0) { Console.WriteLine($"[wasapi] GetBufferSize hr=0x{gbr0:X8}"); return false; }
            _endpointKind = FormatKind.Float32;
            _channels = (uint)source.Channels;
            _streamFormat = ReadFormat(&direct.Format);
            var mixFormat = _client.GetMixFormat();
            if (mixFormat != null)
            {
                try { _mixFormat = ReadFormat(mixFormat); }
                finally { Win32.CoTaskMemFree((IntPtr)mixFormat); }
            }
            Console.WriteLine($"[wasapi] shared autoconvert rate={source.SampleRate} ch={source.Channels} buffer={_bufferFrames}");
            return true;
        }
        Console.WriteLine($"[wasapi] shared Initialize(autoconvert) hr=0x{hr:X8} rate={source.SampleRate} ch={source.Channels}");
        if (hr == WasapiTypes.EPending) return false; // 超时墓园：client 归 worker，不得复用

        // ② 回退：端点混音格式精确初始化（只接受混音格式的虚拟声卡）。源格式与混音不一致时
        //    无法直接用（会变速变声），告知引擎按混音格式重建会话后重试
        WAVEFORMATEX* mix = _client!.GetMixFormat();
        if (mix == null)
        {
            Console.WriteLine("[wasapi] GetMixFormat failed");
            return false;
        }
        if (mix->nSamplesPerSec != (uint)source.SampleRate || mix->nChannels != source.Channels)
        {
            NeedsMixFormatSession = true;
            Console.WriteLine($"[wasapi] fallback needs mix-format session rate={mix->nSamplesPerSec} ch={mix->nChannels}");
            Win32.CoTaskMemFree((IntPtr)mix);
            return false;
        }

        hr = InitializeNativeWithTimeout(WasapiTypes.ShareModeShared,
            WasapiTypes.StreamFlagsEventCallback | WasapiTypes.StreamFlagsNoPersist,
            bufferDuration, 0, mix);
        if (hr != 0)
        {
            Console.WriteLine($"[wasapi] shared Initialize(mix) hr=0x{hr:X8} rate={mix->nSamplesPerSec} ch={mix->nChannels} bits={mix->wBitsPerSample}");
            if (hr != WasapiTypes.EPending) Win32.CoTaskMemFree((IntPtr)mix); // 超时路径 worker 仍持有，泄漏
            return false;
        }

        // 解析端点采样格式
        bool isFloat = mix->wFormatTag == 0x0003;
        if (mix->wFormatTag == 0xFFFE && mix->cbSize >= 22)
        {
            var ext = (WAVEFORMATEXTENSIBLE*)mix;
            isFloat = ext->SubFormat == SubFormats.IeeeFloat;
        }
        _endpointKind = isFloat ? FormatKind.Float32
            : mix->wBitsPerSample switch
            {
                16 => FormatKind.Pcm16,
                24 => FormatKind.Pcm24In32,
                _ => FormatKind.Pcm32,
            };
        _channels = mix->nChannels;
        _streamFormat = _mixFormat = ReadFormat(mix);
        int mix2Rate = (int)mix->nSamplesPerSec;
        Win32.CoTaskMemFree((IntPtr)mix);

        int gbr = _client!.GetBufferSize(out _bufferFrames);
        if (gbr != 0)
        {
            Console.WriteLine($"[wasapi] GetBufferSize hr=0x{gbr:X8}");
            return false;
        }
        Console.WriteLine($"[wasapi] shared mix-initialized rate={_source.SampleRate} endpoint-rate={mix2Rate} buffer={_bufferFrames} kind={_endpointKind} ch={_channels}");
        return true;
    }

    private static OutputStreamFormat ReadFormat(WAVEFORMATEX* format)
    {
        ReadSampleEncoding(format, out var encoding, out ushort validBits);
        return new((int)format->nSamplesPerSec, format->nChannels,
            (byte)Math.Min(validBits, byte.MaxValue), (byte)Math.Min(format->wBitsPerSample, byte.MaxValue), encoding);
    }

    private static void ReadSampleEncoding(WAVEFORMATEX* format, out OutputSampleEncoding encoding, out ushort validBits)
    {
        validBits = format->wBitsPerSample;
        encoding = format->wFormatTag switch
        {
            WaveFormatTags.WAVE_FORMAT_PCM => OutputSampleEncoding.Integer,
            WaveFormatTags.WAVE_FORMAT_IEEE_FLOAT => OutputSampleEncoding.Float,
            _ => OutputSampleEncoding.Unknown
        };
        if (format->wFormatTag != WaveFormatTags.WAVE_FORMAT_EXTENSIBLE || format->cbSize < 22) return;
        var extensible = (WAVEFORMATEXTENSIBLE*)format;
        encoding = extensible->SubFormat == SubFormats.Pcm ? OutputSampleEncoding.Integer
            : extensible->SubFormat == SubFormats.IeeeFloat ? OutputSampleEncoding.Float : OutputSampleEncoding.Unknown;
        validBits = encoding == OutputSampleEncoding.Unknown || extensible->wValidBitsPerSample > validBits
            ? (ushort)0 : extensible->wValidBitsPerSample;
    }

    /// <summary>共享模式：直接用原生 GetMixFormat 指针初始化（驱动持有期间指针有效）。</summary>
    private int InitializeNativeWithTimeout(int shareMode, int flags, long bufferDuration, long periodicity,
        WAVEFORMATEX* format)
    {
        var client = _client;
        if (client == null) return unchecked((int)0x80004005);
        int hr = unchecked((int)0x80004005);
        var worker = new Thread(() =>
        {
            try { hr = client.Initialize(shareMode, flags, bufferDuration, periodicity, format); }
            catch { hr = unchecked((int)0x80004005); }
        })
        { IsBackground = true, Name = "wasapi-init" };
        _initWorker = worker;
        worker.Start();
        bool ok = worker.Join(3000);
        if (ok) return Volatile.Read(ref hr);
        // 超时：泄漏格式内存与线程（进程退出回收）
        _initTimedOut = true;
        _retainedFormat = (IntPtr)format;
        return WasapiTypes.EPending;
    }

    private bool InitializeExclusive(IRenderSource source, int requestedBufferFrames)
    {
        if (source.Kind == RenderKind.Eac3) return InitializeEac3(source, requestedBufferFrames);
        int[] kinds = source.Kind == RenderKind.Dop
            ? new[] { FormatKind.Pcm24Packed, FormatKind.Pcm24In32, FormatKind.Pcm32 }
            : new[] { FormatKind.Float32, FormatKind.Pcm24In32, FormatKind.Pcm16, FormatKind.Pcm32 };

        bool firstAttempt = true;
        foreach (int kind in kinds)
        {
            if (!firstAttempt && !ReplaceClientForInitialize()) return false;
            firstAttempt = false;
            var format = MakeFormat(source, kind);
            long hns = (long)(10000000.0 * requestedBufferFrames / source.SampleRate + 0.5);
            int hr = InitializeExclusiveAligned(&format, hns);
            if (hr == 0 && _client!.GetBufferSize(out _bufferFrames) == 0)
            {
                _endpointKind = kind;
                _channels = (uint)source.Channels;
                _streamFormat = ReadFormat(&format.Format);
                Console.WriteLine($"[wasapi] exclusive format={kind} rate={source.SampleRate} buffer={_bufferFrames}");
                return true;
            }
            if (hr != 0)
                Console.WriteLine($"[wasapi] exclusive candidate kind={kind} hr=0x{hr:X8}");
            if (hr != WasapiTypes.AudclntEUnsupportedFormat && hr != WasapiTypes.AudclntEBufferSizeNotAligned)
                return false; // 设备占用/独占被拒等：换格式无意义
        }
        return false;
    }

    private bool InitializeEac3(IRenderSource source, int requestedFrames)
    {
        // 压缩字节不能按 PCM 协商格式；通用 DD+ 路径同样保留未改动的 JOC 元数据。
        int attempts = source.IsAtmos ? 2 : 1;
        int frames = Math.Max(6144, (requestedFrames + 6143) / 6144 * 6144);
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0 && !ReplaceClientForInitialize()) return false;
            var format = WAVEFORMATEXTENSIBLE_IEC61937.Eac3(source.EncodedChannelMask, source.IsAtmos && attempt == 0);
            int hr = InitializeExclusiveAligned(&format.FormatExt, (long)Math.Round(frames * 10000000.0 / 192000));
            LastError = hr == 0 ? unchecked((int)0x80004005) : hr;
            if (hr == 0 && _client!.GetBufferSize(out _bufferFrames) == 0)
            {
                _endpointKind = FormatKind.Pcm16; // 仅用于载波存储；FillEndpoint 跳过 PCM 转换。
                _channels = 2;
                _streamFormat = ReadFormat(&format.FormatExt.Format);
                Console.WriteLine($"[wasapi] experimental E-AC-3 HDMI passthrough Atmos={source.IsAtmos} buffer={_bufferFrames}");
                return true;
            }
            Console.WriteLine($"[wasapi] E-AC-3 IEC61937 rejected hr=0x{hr:X8}");
            if (hr != WasapiTypes.AudclntEUnsupportedFormat) return false;
        }
        return false;
    }

    /// <summary>带对齐重试的独占初始化（ECHO initialize_exclusive_client 移植）。</summary>
    private int InitializeExclusiveAligned(WAVEFORMATEXTENSIBLE* format, long bufferHns)
    {
        // 推送模式不得带 EVENT_CALLBACK：带标志又不设事件句柄会让 Start 失败
        // （独占"不是独占"实际是被回退到共享的元凶）
        int flags = WasapiTypes.StreamFlagsNoPersist
            | (_pushMode ? 0 : WasapiTypes.StreamFlagsEventCallback);
        int hr = InitializeWithTimeout(WasapiTypes.ShareModeExclusive, flags, bufferHns, bufferHns, format);
        if (hr == WasapiTypes.AudclntEBufferSizeNotAligned)
        {
            // 对齐重试：GetBufferSize → 换算 hns → 再初始化
            if (_client!.GetBufferSize(out uint aligned) == 0 && aligned > 0)
            {
                long retry = (long)(10000000.0 * aligned / format->Format.nSamplesPerSec + 0.5);
                if (!ReplaceClientForInitialize()) return unchecked((int)0x80004005);
                hr = InitializeWithTimeout(WasapiTypes.ShareModeExclusive, flags, retry, retry, format);
            }
        }
        return hr;
    }

    /// <summary>初始化失败后释放旧客户端，再激活新实例；不得重用部分初始化的驱动状态。</summary>
    private bool ReplaceClientForInitialize()
    {
        if (_initTimedOut || _initWorker is { IsAlive: true } || _devicePtr == IntPtr.Zero) return false;
        _client = null;
        IntPtr previous = _clientPtr;
        _clientPtr = IntPtr.Zero;
        if (previous != IntPtr.Zero) Marshal.Release(previous);
        _clientPtr = WasapiDeviceList.ActivateAudioClient(_devicePtr);
        if (_clientPtr == IntPtr.Zero) return false;
        _client = new RawAudioClient(_clientPtr);
        return true;
    }

    /// <summary>
    /// ECHO future-graveyard：Initialize 在专用线程执行，3 秒超时即放弃。
    /// 必须用 Thread.Join（不可内联）——Task.Wait 会把尚未开跑的任务体内联到
    /// 调用线程上，驱动挂死时“超时”永不触发（Senary 虚拟声卡实测会挂）。
    /// 超时后由 Dispose 的退休线程等待在途调用结束，再释放 client 和设备。
    /// </summary>
    private int InitializeWithTimeout(int shareMode, int flags, long bufferDuration, long periodicity, WAVEFORMATEXTENSIBLE* format)
    {
        // 格式放非托管内存：worker 持有指针，超时也必须等调用返回后才释放。
        // （GCHandle.AddrOfPinnedObject 对装箱结构返回的是对象头，不可用。）
        nuint formatBytes = (nuint)(sizeof(WAVEFORMATEX) + format->Format.cbSize);
        var pFmt = (WAVEFORMATEXTENSIBLE*)NativeMemory.Alloc(formatBytes);
        NativeMemory.Copy(format, pFmt, formatBytes);
        var client = _client;
        if (client == null) { NativeMemory.Free(pFmt); return unchecked((int)0x80004005); }

        int hr = unchecked((int)0x80004005);
        var worker = new Thread(() =>
        {
            int apartment = Win32.CoInitializeEx(IntPtr.Zero, Win32.COINIT_MULTITHREADED);
            try
            {
                // 能力查询与 Initialize 共用同一个固定端点，以及
                // 相同的超时和弃用生命周期，避免驱动阻塞控制循环。
                hr = shareMode == WasapiTypes.ShareModeExclusive && pFmt->Format.cbSize == 34
                    ? client.IsExclusiveFormatSupported((WAVEFORMATEX*)pFmt) : 0;
                if (hr == 0) hr = client.Initialize(shareMode, flags, bufferDuration, periodicity, (WAVEFORMATEX*)pFmt);
            }
            catch { hr = unchecked((int)0x80004005); }
            finally
            {
                NativeMemory.Free(pFmt);
                if (apartment >= 0) Win32.CoUninitialize();
            }
        })
        { IsBackground = true, Name = "wasapi-init" };
        _initWorker = worker;
        worker.Start();
        if (worker.Join(3000)) return Volatile.Read(ref hr);
        _initTimedOut = true;
        return WasapiTypes.EPending;
    }

    internal static WAVEFORMATEXTENSIBLE MakeFormat(IRenderSource source, int kind)
    {
        var format = kind switch
        {
            FormatKind.Float32 => WAVEFORMATEXTENSIBLE.Create((uint)source.SampleRate, (ushort)source.Channels, 32, 32, SubFormats.IeeeFloat),
            FormatKind.Pcm24In32 => WAVEFORMATEXTENSIBLE.Create((uint)source.SampleRate, (ushort)source.Channels, 32, 24, SubFormats.Pcm),
            FormatKind.Pcm32 => WAVEFORMATEXTENSIBLE.Create((uint)source.SampleRate, (ushort)source.Channels, 32, 32, SubFormats.Pcm),
            FormatKind.Pcm24Packed => WAVEFORMATEXTENSIBLE.Create((uint)source.SampleRate, (ushort)source.Channels, 24, 24, SubFormats.Pcm),
            FormatKind.Pcm16 => WAVEFORMATEXTENSIBLE.Create((uint)source.SampleRate, (ushort)source.Channels, 16, 16, SubFormats.Pcm),
            _ => default,
        };
        if (source.ChannelMask != 0) format.dwChannelMask = source.ChannelMask;
        return format;
    }

    private static int BytesPerSample(int kind) => kind switch
    {
        FormatKind.Pcm16 => 2,
        FormatKind.Pcm24Packed => 3,
        _ => 4,
    };

    private static class FormatKind
    {
        public const int Float32 = 0;
        public const int Pcm24Packed = 1;
        public const int Pcm24In32 = 2;
        public const int Pcm32 = 3;
        public const int Pcm16 = 4;
    }

    // ─────────────── 渲染线程 ───────────────

    private void RenderThreadProc()
    {
        Win32.CoInitializeEx(IntPtr.Zero, Win32.COINIT_MULTITHREADED);
        uint mmcssIndex = 0;
        IntPtr avrt = Win32.AvSetMmThreadCharacteristicsW("Pro Audio", ref mmcssIndex);
        // 事件句柄固定；数组在线程入口分配一次，避免每个渲染周期产生托管垃圾。
        IntPtr[] waitHandles = [_stopEvent, _renderEvent];
        Volatile.Write(ref _lastRenderTick, Environment.TickCount64);
        try
        {
            while (Win32.WaitForSingleObject(_stopEvent, 0) != 0)
            {
                if (_pausedFlag)
                {
                    Thread.Sleep(50);
                    continue;
                }
                uint frames;
                if (_pushMode)
                {
                    if (_client!.GetCurrentPadding(out uint padding) != 0) { Fail(); break; }
                    if (_pausedFlag) continue;
                    if (padding > _bufferFrames) { Fail("Invalid padding"); break; }
                    frames = _bufferFrames - padding;
                    if (frames == 0)
                    {
                        if (RenderStalled()) { Fail("No buffer consumption"); break; }
                        Thread.Sleep(2); continue;
                    }
                }
                else
                {
                    // 双事件等待（stopEvent 在前：双触发优先停机）。暂停期间 client 已 Stop、
                    // 渲染事件不再触发，Dispose 置位 stopEvent 也能立即唤醒退出，
                    // 避免 Join 超时后与在途渲染并发释放 COM 对象。
                    // 共享模式事件周期 10ms，1s 无事件即判失效（端点失效时事件停发，靠超时兜底，
                    // 主动通知由 EndpointNotifications 提前给到引擎）；独占大缓冲保留 2s
                    uint wait = Win32.WaitForMultipleObjects(2, waitHandles, false, RenderStallTimeoutMs);
                    if (wait == 0) break; // stopEvent：停机
                    if (wait == 1)
                    {
                        if (_pausedFlag) continue; // 等待期间进入暂停：醒来后本轮不消费
                        if (_exclusive)
                        {
                            frames = _bufferFrames; // 独占事件模式：每周期整块可用
                        }
                        else
                        {
                            // 共享事件：按实际空闲量写
                            if (_client!.GetCurrentPadding(out uint pad2) != 0) { Fail(); break; }
                            frames = _bufferFrames - pad2;
                            if (frames == 0) continue;
                        }
                    }
                    else
                    {
                        if (_pausedFlag) continue;
                        // 满缓冲也可能是驱动停止消费；不能据此无限忽略事件超时。
                        // Resume 恰好发生在旧等待到期前时，给予完整的新恢复窗口。
                        if (wait == 0x102 && !RenderStalled()) continue;
                        Fail("Render event wait", unchecked((int)wait));
                        break;
                    }
                }

                int hr = _render!.GetBuffer(frames, out byte* dst);
                if (hr != 0) { Fail("GetBuffer", hr); break; }

                try
                {
                    FillEndpoint(dst, frames);
                    if (Diagnostics.BufferDump.Enabled)
                        Diagnostics.BufferDump.Write(dst, (int)(frames * _channels * BytesPerSample(_endpointKind)));
                }
                catch
                {
                    new Span<byte>(dst, (int)(frames * _channels * BytesPerSample(_endpointKind))).Clear();
                    Fail();
                    _render.ReleaseBuffer(frames, WasapiTypes.BufferFlagsSilent);
                    break;
                }

                int released = _render.ReleaseBuffer(frames, 0);
                if (released != 0) { Fail("ReleaseBuffer", released); break; }
                Volatile.Write(ref _lastRenderTick, Environment.TickCount64);
                Interlocked.Increment(ref _renderCycles); // 成功写满一块 = 设备侧在消费/驱动事件在推进
            }
        }
        finally
        {
            if (avrt != IntPtr.Zero) Win32.AvRevertMmThreadCharacteristics(avrt);
            Win32.CoUninitialize();
        }
    }

    private int RenderStallTimeoutMs => _exclusive ? 2000 : 1000;

    private bool RenderStalled() => Environment.TickCount64 - Volatile.Read(ref _lastRenderTick) >= RenderStallTimeoutMs;

    private void Fail(string? operation = null, int hr = 0)
    {
        if (Interlocked.Exchange(ref _failed, 1) == 0 && operation != null)
            Console.WriteLine($"[wasapi] {operation} failed/stalled hr=0x{hr:X8}");
    }

    private void FillEndpoint(byte* dst, uint frames)
    {
        // 整块只认一份源快照：换曲复用会在引擎线程原子替换 _source。
        // 环渲染对整块先写静音再填数据（预缓冲/欠载也不例外），无需外部清零
        var source = _source;
        _drain.BeginBlock();
        long before = source.SubmittedFrames;
        long total = frames * _channels;
        switch (source.Kind)
        {
            case RenderKind.Eac3:
                source.FillIec61937(new Span<byte>(dst, checked((int)frames * 4)), (int)frames);
                break;
            case RenderKind.Dop:
                source.FillDop(_dopScratch, (int)frames);
                ConvertDopToEndpoint(_dopScratch, dst, (int)total, _endpointKind);
                break;
            default:
                source.FillPcm(_pcmScratch, (int)frames);
                ConvertDoubleToEndpoint(_pcmScratch, dst, (int)total, _endpointKind);
                break;
        }
        _drain.CompleteBlock((int)frames, Math.Max(0, source.SubmittedFrames - before), Math.Max(_pipelineFrames, (int)_bufferFrames));
    }

    private PcmQuantizer _quantizer;
    private void ConvertDoubleToEndpoint(double[] src, byte* dst, int total, int kind)
    {
        bool dither = _source.DitherEnabled;
        fixed (double* p = src)
        {
            switch (kind)
            {
                case FormatKind.Float32:
                    {
                        float* d = (float*)dst;
                        for (int i = 0; i < total; i++)
                            d[i] = (float)ClampSample(p[i]);
                        break;
                    }
                case FormatKind.Pcm24In32:
                    {
                        int* d = (int*)dst;
                        for (int i = 0; i < total; i++)
                        {
                            double s = p[i];
                            d[i] = _quantizer.Convert(s, 24, dither) << 8;
                        }
                        break;
                    }
                case FormatKind.Pcm24Packed:
                    {
                        for (int i = 0; i < total; i++)
                        {
                            double s = p[i];
                            int v = _quantizer.Convert(s, 24, dither);
                            dst[i * 3] = (byte)(v & 0xff);
                            dst[i * 3 + 1] = (byte)((v >> 8) & 0xff);
                            dst[i * 3 + 2] = (byte)((v >> 16) & 0xff);
                        }
                        break;
                    }
                case FormatKind.Pcm32:
                    {
                        int* d = (int*)dst;
                        for (int i = 0; i < total; i++)
                            d[i] = _quantizer.Convert(p[i], 32, dither);
                        break;
                    }
                case FormatKind.Pcm16:
                    {
                        short* d = (short*)dst;
                        for (int i = 0; i < total; i++)
                            d[i] = (short)_quantizer.Convert(p[i], 16, dither);
                        break;
                    }
            }
        }
    }

    private static void ConvertDopToEndpoint(uint[] src, byte* dst, int total, int kind)
    {
        fixed (uint* p = src)
        {
            switch (kind)
            {
                case FormatKind.Pcm24Packed:
                    for (int i = 0; i < total; i++)
                    {
                        uint sample = p[i] & 0x00ffffffu;
                        dst[i * 3] = (byte)(sample & 0xff);
                        dst[i * 3 + 1] = (byte)((sample >> 8) & 0xff);
                        dst[i * 3 + 2] = (byte)((sample >> 16) & 0xff);
                    }
                    break;
                case FormatKind.Pcm24In32:
                case FormatKind.Pcm32:
                    {
                        uint* d = (uint*)dst;
                        for (int i = 0; i < total; i++)
                            d[i] = p[i] << 8;
                        break;
                    }
            }
        }
    }

    private static double ClampSample(double s) => !double.IsFinite(s) ? 0 : s > 1.0 ? 1.0 : s < -1.0 ? -1.0 : s;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_stopEvent != IntPtr.Zero) Win32.SetEvent(_stopEvent);
        bool renderedStopped = _thread == null || _thread.Join(2000);
        if (!renderedStopped || (_initTimedOut && _initWorker is { IsAlive: true }))
        {
            // 隔离在途原生调用；最终完成后再归还，控制线程不 Stop/Release 同一 client。
            new Thread(() =>
            {
                _initWorker?.Join();
                _thread?.Join();
                ReleaseResources();
            }) { IsBackground = true, Name = "wasapi-retire" }.Start();
            return;
        }
        ReleaseResources();
    }

    private void ReleaseResources()
    {
        try { _client?.Stop(); } catch { }
        try { _client?.Reset(); } catch { }
        if (_renderPtr != IntPtr.Zero) { Marshal.Release(_renderPtr); _renderPtr = IntPtr.Zero; }
        if (_sessionVolumePtr != IntPtr.Zero) { Marshal.Release(_sessionVolumePtr); _sessionVolumePtr = IntPtr.Zero; }
        if (_clientPtr != IntPtr.Zero) { Marshal.Release(_clientPtr); _clientPtr = IntPtr.Zero; }
        if (_devicePtr != IntPtr.Zero) { Marshal.Release(_devicePtr); _devicePtr = IntPtr.Zero; }
        if (_retainedFormat != IntPtr.Zero) { Win32.CoTaskMemFree(_retainedFormat); _retainedFormat = IntPtr.Zero; }
        if (_renderEvent != IntPtr.Zero) { Win32.CloseHandle(_renderEvent); _renderEvent = IntPtr.Zero; }
        if (_stopEvent != IntPtr.Zero) { Win32.CloseHandle(_stopEvent); _stopEvent = IntPtr.Zero; }
    }
}

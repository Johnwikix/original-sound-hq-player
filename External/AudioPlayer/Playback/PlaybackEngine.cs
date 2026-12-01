using AudioPlayer.Decode;
using AudioPlayer.Interop;
using BassPlayerIpc.Shared;

namespace AudioPlayer.Playback;

/// <summary>
/// 播放引擎：BassPlayerSharp PlayBackService 的全功能替代（IPC 面逐一对应）。
/// 输出模式串与 bass IPC 完全一致：
/// "DirectSound" / "WasapiShared" / "WasapiExclusivePush" / "WasapiExclusiveEvent" / "ASIO"。
/// 行为对等要点：
/// - 暂停=冻结（共享/独占 IAudioClient::Stop、ASIO ASIOStop，环内数据保留续播）；
/// - 换设备/模式（IsSettingChanged）保进度重建会话；
/// - DoP/NativeDSD 位流旁路全部 DSP，保存用户偏好并向 UI 提供实际会话状态；
/// - 自然结束只发 PlayEnded（不发 PlayState，与 bass SyncFlags.End 一致）；
/// - 进度由提交帧减去设备待播管线估算，精度受输出回调周期约束。
/// "DirectSound 全自动"语义（共享直传 + 端点通知）：
/// - 共享会话（DirectSound/WasapiShared）按源格式直传（AUTOCONVERTPCM），采样率/声道转换
///   交给音频引擎——系统改"输出音频格式"不再需要会话重建；
/// - EndpointNotifications 跟随默认设备切换/端点禁用拔出/格式变化，播放中静默换输出
///   （保解码环与进度），暂停中丢弃旧输出待恢复时落新设备；
/// - 输出失效（渲染失败）先静默快速恢复，穷尽后如实停机告知——UI 不再随暂态失效闪烁。
/// 淡入淡出（全 PCM 模式采样精确斜坡）竞态修复：
/// - 恢复播放递增停机令牌：取消在途的"淡出后延迟 Pause"，不再出现"UI 播放中、实际已停"；
/// - 换曲淡出单飞行任务 + 最新优先：淡出期间的新 PlayMusic 只更新请求音源，到期切最新，
///   不再被重入保护丢弃；淡出期间被暂停则备好新会话不起播（PlayButton 直接续播新曲）；
/// - 斜坡 300ms（原 500ms）；WasapiShared 模式增益稳态回 1（音量由会话音量承担，不叠加）。
/// 独占换曲复用（ASIO 与 WASAPI 独占）：仅同设备、同采样率、同声道的 PCM 换源。
/// 采样率/声道/位流格式变化先停止并释放旧输出，再为新会话协商驱动格式和缓冲。
/// </summary>
public sealed partial class PlaybackEngine : IDisposable
{
    private readonly PlayerIpcService _ipc;
    private readonly FftAnalyzer _fftAnalyzer;

    private const int FadeMs = 300; // 淡入/淡出斜坡时长

    private readonly object _streamLock = new();
    private Session? _session;
    private AtmosProbeCache? _atmosProbeCache;
    private int _dspPublishQueued;

    // 所有会话赋值均经过此入口，包括回退和设备恢复。
    private void SetSession(Session? session)
    {
        if (_session?.Effects is { } oldEffects) oldEffects.StateChanged -= QueueDspState;
        _session = session;
        if (session?.Effects is { } effects) effects.StateChanged += QueueDspState;
        _fftAnalyzer.Reset(session?.TimelineEpoch ?? 0, session?.Kind == RenderKind.Pcm ? session.SampleRate : 0);
        QueueDspState();
    }

    private void QueueDspState()
    {
        if (_ipc is null || Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _dspPublishQueued, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(static engine =>
        {
            lock (engine._streamLock)
            {
                Interlocked.Exchange(ref engine._dspPublishQueued, 0);
                if (Volatile.Read(ref engine._disposed) != 0) return;
                // 状态变更释放流锁后才读取；将读取与发布串行化，
                // 也能防止迟到的工作线程发布较旧状态。
                try { engine._ipc?.PublishDspState(engine.GetDspState()); }
                catch (Exception ex) { Console.WriteLine($"DSP state publication failed: {ex.Message}"); }
            }
        }, this, preferLocal: false);
    }

    private IAudioOutput? _output;
    private bool _outputEnded;
    private Timer? _endedWatchdog;
    private int _disposed;
    private int _fadeBusy; // 使用 Interlocked 原子访问：换曲淡出任务单飞行
    private volatile bool _pauseFadeActive; // 暂停淡出进行中（音量同步让路）
    private int _pauseFadeToken; // 暂停淡出停机令牌：恢复播放/再次暂停递增，使在途延迟停机作废
    private long _playGen; // 用户操作代数（切歌/换设置/停止递增）：使在途失效恢复计划作废
    private long _outputStartedTick; // 当前输出生效时刻：用于识别"重建后秒挂"的设备抖动
    private int _fastFailStreak; // 连续快速失败（重建后 <4s 又挂）：达 2 次停止自动恢复
    private volatile string? _lastDefaultDeviceId; // 端点通知报告的系统默认设备 ID：独占复用门判断默认设备是否已变

    /// <summary>输出失效后的自动恢复计划。Silent=不改动播放状态与 UI（共享直传的暂态多数可静默恢复）。</summary>
    private sealed class RecoveryPlan
    {
        public long Gen; public long PositionMs; public int Attempts; public long NextTickMs; public bool Silent;
    }
    private RecoveryPlan? _recovery;

    public bool IsPlaying;
    public string OutputMode = "DirectSound";
    public int BassOutputDeviceId = -1;
    public string? WasapiEndpointId;
    public int BassASIODeviceId = 0;
    public int Latency = 300;
    public SpectralEnhancementMode SpectralEnhancement;
    private SpectralEnhancementMode EffectiveEnhancement => _dspSettings?.IsEnabled != false
        ? SpectralEnhancement : SpectralEnhancementMode.Off;
    public bool IsDopEnabled;
    public bool ExperimentalSurround51;
    public bool ExperimentalAtmosPassthrough;
    private long _lastProgressSeekId;
    private AudioInput? _requestedInput;
    private AudioInput? _activeInput;
    private bool _hasPendingInput;
    public int DsdGain = 6;
    public int DsdPcmFreq = 88200;
    private PcmResampleMode EffectiveResampleMode => _dspSettings?.IsEnabled != false ? _dspSettings?.ResampleMode ?? PcmResampleMode.Source : PcmResampleMode.Source;
    private int EffectiveResampleTarget => _dspSettings?.ResampleTargetRate ?? 192000;
    public bool IsEqualizerEnabled;
    public bool IsFadingEnabled;
    public float Volume = 0.5f;
    private DspSettings? _dspSettings = new();
    private DeviceCorrections _deviceCorrections = new();
    private long _outputGeneration;
    private long _previewSequence;
    private string? _previewDeviceId;
    private DspSettings? _previewSettings;

    public readonly float[] EqGains = new float[10];
    public readonly float[] EqQ = Enumerable.Repeat(EqParameters.DefaultQ, 10).ToArray();

    private static readonly string DsfExtension = ".dsf";
    private static readonly string DffExtension = ".dff";

    public PlaybackEngine(PlayerIpcService ipc)
    {
        _ipc = ipc;
        _fftAnalyzer = new FftAnalyzer(ipc.PublishFft);
        _endedWatchdog = new Timer(_ => WatchdogTick(), null, 50, 50);
        // "DirectSound 全自动"的设备侧：默认设备/端点格式变化主动通知（注册失败退化为渲染失效探测）
        if (!EndpointNotifications.Start()) Console.WriteLine("[engine] endpoint notifications unavailable");
    }

    /// <summary>供后续可视化功能使用的入口，不重建音频输出。</summary>
    public void SetFftEnabled(bool enabled)
    {
        lock (_streamLock)
        {
            if (enabled)
            {
                _fftAnalyzer.Reset(_session?.TimelineEpoch ?? 0, _session?.Kind == RenderKind.Pcm ? _session.SampleRate : 0);
                _fftAnalyzer.SetEnabled(true);
            }
            else
            {
                _fftAnalyzer.SetEnabled(false);
            }
        }
    }

    internal void ResetFft(long epoch, int sampleRate) => _fftAnalyzer.Reset(epoch, sampleRate);

    internal void CaptureFft(ReadOnlySpan<double> samples, int frames, int channels, uint channelMask, int sampleRate)
        => _fftAnalyzer.Capture(samples, frames, channels, channelMask, sampleRate);

    // ─────────────── 文件类别 ───────────────

    private static bool IsRawDsdContainer(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 4) return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(DsfExtension, StringComparison.OrdinalIgnoreCase)
            || ext.Equals(DffExtension, StringComparison.OrdinalIgnoreCase)
            || (ext.Equals(".wv", StringComparison.OrdinalIgnoreCase) && WavPackDsdReader.IsDsdFile(path));
    }

    /// <summary>当前曲目是否为位流路径（DoP / NativeDSD）。
    /// 模式判定与 IsSharedMode 同一精确集合：裸 "WasapiExclusive"（非法串）若被
    /// Contains 放行，会建出位流会话却落共享输出（无位流转换路径）→ 全程静音。</summary>
    private bool IsBitstreamActive(string? url) =>
        IsDopEnabled && !IsSharedMode(OutputMode) && IsRawDsdContainer(url);

    /// <summary>当前会话实际渲染种类（无会话时按设置预判）。</summary>
    private RenderKind EffectiveKind =>
        _session?.Kind ?? ((_activeInput ?? _requestedInput) is { SampleRange: null } input && IsBitstreamActive(input.Path)
            ? (OutputMode == "ASIO" ? RenderKind.NativeDsd : RenderKind.Dop)
            : RenderKind.Pcm);

    /// <summary>软件增益的稳态目标：WasapiShared 的音量由会话音量承担（SetSessionVolume），
    /// 增益只承担淡入淡出形状，稳态必须回 1 否则音量被乘两次；自动 5.1 独占及其余模式使用软件音量。</summary>
    private float GainVolumeTarget => OutputMode == "WasapiShared" && !IsSurroundSession(_session) ? 1f : Volume;

    // ─────────────── 播放控制（IPC 面） ───────────────

    // The active input stays with its playback ID while the outgoing decoder drains its fade.
    private long _requestedPlaybackId, _activePlaybackId;

    public void SetAudioInput(AudioInput input)
    {
        if (input.SampleRange.HasValue) input.Validate();
        lock (_streamLock)
        {
            _requestedInput = input;
            _requestedPlaybackId = 0;
            _hasPendingInput = true;
        }
    }

    public void PlayMusic(string musicUrl, long playbackId = 0) => PlayMusic(new AudioInput(musicUrl), playbackId);

    public void PlayMusic(AudioInput input, long playbackId)
    {
        if (input.SampleRange.HasValue) input.Validate();
        CancelStreams();
        lock (_streamLock)
        {
            AdoptGapless();
            CancelGapless();
            _requestedPlaybackId = playbackId;
            _requestedInput = input;
            _hasPendingInput = true;
            if (IsFadingEnabled && IsPlaying && _session is { Kind: RenderKind.Pcm } && _output is { IsFailed: false })
            {
                // 换曲淡出完成后读取最新请求。
                if (Interlocked.CompareExchange(ref _fadeBusy, 1, 0) == 0)
                    Task.Run(FadeOutAndSwitchAsync);
            }
            else
            {
                SwitchTo(input);
            }
        }
    }

    private void SwitchTo(AudioInput input)
    {
        Interlocked.Increment(ref _playGen);
        _recovery = null;
        ResetAtmosAttempt();
        ResetSurroundAttempt();
        var next = OpenSession(input); // 先开新会话：复用时旧会话须存活到源替换完成
        if (next != null && TryReuseExclusiveOutput(next))
        {
            var old = _session;
            ActivateRequestedInput(input);
            SetSession(next);
            old?.Dispose(); // 输出已指向新源（回调整周期只认旧快照），旧会话安全释放
            AfterAttachToLiveOutput(resumeIfStopped: true);
            return;
        }
        DisposeSession();
        ActivateRequestedInput(input);
        SetSession(next);
        if (_session != null) StartOutputAndPlay();
        else
        {
            StopAndNotifyLocked();
            NotifySampleRangeFailure();
        }
    }

    /// <summary>备好新会话但不起播（换曲淡出期间被暂停）：UI 已显示新曲，PlayButton 直接续播新曲。</summary>
    private void PrepareNext(AudioInput input)
    {
        Interlocked.Increment(ref _playGen);
        _recovery = null;
        ResetAtmosAttempt();
        ResetSurroundAttempt();
        var next = OpenSession(input);
        if (next != null && TryReuseExclusiveOutput(next))
        {
            var old = _session;
            ActivateRequestedInput(input);
            SetSession(next);
            old?.Dispose();
            next.RequestSeek(0);
            AfterAttachToLiveOutput(resumeIfStopped: false);
            return;
        }
        DisposeSession();
        ActivateRequestedInput(input);
        SetSession(next);
        if (_session != null) _session.RequestSeek(0);
        else NotifySampleRangeFailure();
    }

    private void ActivateRequestedInput(AudioInput input)
    {
        _activeInput = input;
        _activePlaybackId = _requestedPlaybackId;
        _hasPendingInput = false;
        _currentGaplessToken = 0;
        _lastProgressSeekId = 0;
    }

    private void NotifySampleRangeFailure()
    {
        if (_activeInput is { SampleRange: not null } && !_hasPendingInput)
            _ipc?.PlaybackFailure(_activePlaybackId);
    }

    /// <summary>
    /// 独占输出仅复用同设备、同格式 PCM。格式变化返回 false，由调用方先 Dispose 旧输出
    /// 再创建新输出：ASIO 需重新协商缓冲/通道类型；WASAPI 需先退出渲染线程再释放 client，
    /// 不得在它仍使用旧格式/指针时原地重初始化。调用方持锁。
    /// </summary>
    private bool TryReuseExclusiveOutput(Session next)
    {
        bool surround = IsSurroundSession(next);
        if ((IsSharedMode(OutputMode) && !surround) || next.Kind != RenderKind.Pcm) return false;
        if (OutputMode == "ASIO" && _output is AsioOutput asio && !asio.IsFailed)
        {
            if (asio.SourceKind != RenderKind.Pcm) return false;
            if (asio.SourceChannels != next.Channels || asio.DeviceIndex != BassASIODeviceId) return false;
            next.ConfigureDsp(ResolveDsp(asio.DeviceId));
            var source = new GaplessSource(next);
            if (!asio.AttachSource(source)) return false;
            CancelGapless();
            _gaplessSource = source;
            return true;
        }
        if ((OutputMode is "WasapiExclusivePush" or "WasapiExclusiveEvent" || (surround && OutputMode != "ASIO"))
            && _output is WasapiOutput wasapi && wasapi.IsExclusive && !wasapi.IsFailed)
        {
            if (wasapi.SourceKind != RenderKind.Pcm) return false;
            if (wasapi.IsPushMode != (OutputMode == "WasapiExclusivePush")) return false;
            string? requestedEndpoint = OutputMode == "DirectSound" ? null : WasapiEndpointId;
            int requestedIndex = OutputMode == "DirectSound" ? -1 : BassOutputDeviceId;
            if (!string.IsNullOrEmpty(requestedEndpoint))
            {
                if (!string.Equals(wasapi.DeviceId, requestedEndpoint, StringComparison.OrdinalIgnoreCase)) return false;
            }
            else if (wasapi.DeviceIndex != requestedIndex) return false;
            // 自动独占模式固定已解析的设备 ID，但用户偏好仍可设为跟随默认设备。
            bool followsDefault = wasapi.FollowsDefaultDevice || (surround && requestedIndex < 0 && string.IsNullOrEmpty(requestedEndpoint));
            if (followsDefault && _lastDefaultDeviceId != null
                && !string.Equals(_lastDefaultDeviceId, wasapi.DeviceId ?? "", StringComparison.OrdinalIgnoreCase))
                return false;
            next.ConfigureDsp(ResolveDsp(wasapi.DeviceId));
            var source = new GaplessSource(next);
            bool attached = wasapi.AttachSource(source);
            if (attached)
            {
                CancelGapless();
                _gaplessSource = source;
            }
            if (attached && IsSurroundSession(next)) _surroundEndpoint = wasapi.DeviceId;
            return attached;
        }
        return false;
    }

    /// <summary>复用输出接上新会话后的收尾（StartOutputAndPlay 尾段对等）：
    /// 播放态/EQ/音量/淡入/抖动计时。<paramref name="resumeIfStopped"/>：SwitchTo 传入 true——
    /// 自然结束（PlayEnded 已停机）后切歌也要照常起播，与 StartOutputAndPlay 的
    /// "无会话起播即置播放态"语义对齐；PrepareNext（备播）传 false 保持停机。
    /// 驱动侧可能在排空/暂停时被 Stop：播放态下调用幂等 Resume，运行中的客户端不重复 Start。</summary>
    private void AfterAttachToLiveOutput(bool resumeIfStopped)
    {
        if (resumeIfStopped && !IsPlaying)
        {
            IsPlaying = true;
            _ipc.PlayStateUpdate(true);
        }
        if (IsPlaying)
        {
            _output?.Resume();
            _outputEnded = false;
        }
        ApplyEqToSession();
        ApplyVolumeToOutput();
        _outputStartedTick = Environment.TickCount64;
    }

    /// <summary>输出失效后的重建（保进度）。调用方持有 _streamLock。恢复计划由调用方管理。</summary>
    private bool TryRebuildOutput(long positionMs)
    {
        var previous = _session;
        CancelGapless();
        if (!ReferenceEquals(_session, previous)) positionMs = _session?.CurrentMs ?? 0;
        if (_activeInput is not { } input || string.IsNullOrWhiteSpace(input.Path)) return false;
        var kind = _session?.Kind;
        DisposeSession();
        SetSession(OpenSession(input, kindOverride: kind));
        if (_session == null) { if (IsPlaying) { IsPlaying = false; _ipc.PlayStateUpdate(false); } return false; }
        if (positionMs > 0) _session.RequestSeek(positionMs);
        StartOutputAndPlay(); // 内部按成败发 PlayStateUpdate（仅在状态变化时）
        return IsPlaying && _output != null;
    }

    private Session? OpenSession(AudioInput input, bool forceSharedFormat = false, RenderKind? kindOverride = null)
    {
        string url = input.Path;
        bool ranged = input.SampleRange.HasValue;
        if (!ranged && _streamSlots.TryGetValue(_currentStream, out var remote) && remote.Source.Location == url)
        {
            bool needsMix = forceSharedFormat || (EffectiveEnhancement != SpectralEnhancementMode.Off && IsSharedMode(OutputMode));
            var mix = needsMix ? GetEndpointMixFormat(OutputMode is "DirectSound" or "ASIO" ? -1 : BassOutputDeviceId) : null;
            if (needsMix && mix is null) return null;
            var remoteKind = forceSharedFormat ? RenderKind.Pcm : kindOverride ?? StreamingKind(remote.Source);
            return Session.Open(this, url, remoteKind, DsdPcmFreq, DsdGain, Latency,
                forcedRate: forceSharedFormat ? mix?.SampleRate : null, forcedChannels: forceSharedFormat ? mix?.Channels : null, maxChannels: 2,
                source: remote.Source, cancellationToken: remote.Cancel.Token, playbackRate: EffectivePlaybackRate,
                enhancement: EffectiveEnhancement, enhancementDeviceRate: mix?.SampleRate, resampleMode: EffectiveResampleMode, resampleTargetRate: EffectiveResampleTarget);
        }
        if (!ranged && ExperimentalAtmosPassthrough && !forceSharedFormat && !_atmosUseSharedPcm && !_surroundFallback
            && kindOverride is null or RenderKind.Eac3)
        {
            var encoded = Session.Open(this, url, RenderKind.Eac3, DsdPcmFreq, DsdGain, Latency,
                atmosProbeCache: _atmosProbeCache ??= new AtmosProbeCache());
            if (encoded != null)
            {
                if (OutputMode != "ASIO" || !string.IsNullOrEmpty(AtmosEndpointId))
                {
                    _atmosStatus = AtmosPlaybackStatus.Ready;
                    return encoded;
                }
                encoded.Dispose();
                _atmosReason = AtmosFailure.SelectDevice;
            }
            kindOverride = null;
        }
        if (kindOverride == RenderKind.Eac3) kindOverride = RenderKind.Pcm;
        // 回退共享时强制 PCM：位流会话（DoP/NativeDSD）在共享模式必然失败
        // 换曲复用会在旧会话仍存活时打开新会话。EffectiveKind 表示旧会话的实际格式
        //（可能已回退为 PCM/DoP），不能拿它决定新文件的解码/位流路径。
        var kind = forceSharedFormat || ranged ? RenderKind.Pcm : kindOverride
            ?? (IsBitstreamActive(url)
                ? (OutputMode == "ASIO" ? RenderKind.NativeDsd : RenderKind.Dop)
                : RenderKind.Pcm);
        int? forcedRate = null;
        int? forcedChannels = null;
        int? maxChannels = null;
        if (kind == RenderKind.Pcm && (forceSharedFormat || _atmosUseSharedPcm || _surroundFallback || IsSharedMode(OutputMode)))
        {
            if (forceSharedFormat)
            {
                // 独占/ASIO 失败回退共享的旧路径：会话精确按端点混音格式构建
                //（虚拟声卡常只接受混音格式，Senary 实测 44.1k 全拒）
                var mix = GetEndpointMixFormat(OutputMode == "DirectSound" || OutputMode == "ASIO" ? -1 : BassOutputDeviceId);
                if (mix != null)
                {
                    forcedRate = mix.SampleRate;
                    forcedChannels = mix.Channels;
                }
                else
                {
                    // 查询失败（设备重启/格式切换中）直接失败，交给恢复计划稍后重试
                    Console.WriteLine("[engine] mix format unavailable (device restarting?)");
                    return null;
                }
            }
            else
            {
                // 共享直传（AUTOCONVERTPCM）：源采样率直出，格式转换交给音频引擎；
                // 声道 >2 压到 2（EQ 只处理 ≤2 声道，下混在 swresample 完成）
                maxChannels = 2;
            }
        }
        bool surround51 = ExperimentalSurround51 && !forceSharedFormat && !_atmosUseSharedPcm && !_surroundFallback && kind == RenderKind.Pcm;
        int? enhancementMix = kind == RenderKind.Pcm ? EnhancementMixRate(forceSharedFormat) : null;
        if (kind == RenderKind.Pcm && EffectiveEnhancement != SpectralEnhancementMode.Off
            && (forceSharedFormat || IsSharedMode(OutputMode)) && enhancementMix == null) return null;
        var session = Session.Open(this, url, kind, DsdPcmFreq, DsdGain, Latency, forcedRate, forcedChannels, maxChannels, surround51, playbackRate: EffectivePlaybackRate,
            enhancement: _atmosUseSharedPcm ? SpectralEnhancementMode.Off : EffectiveEnhancement,
            enhancementDeviceRate: enhancementMix, resampleMode: EffectiveResampleMode, resampleTargetRate: EffectiveResampleTarget,
            sampleRange: input.SampleRange);
        if (session != null)
        {
            session.ConfigureDsp(_deviceCorrections.Enabled
                ? (_dspSettings ?? new DspSettings()) with { ConvolutionEnabled = false }
                : ResolveDsp(_output?.DeviceId));
            if (session.Gain != null)
            {
                float gainTarget = OutputMode == "WasapiShared" && !IsSurroundSession(session) ? 1f : Volume;
                session.Gain.SetImmediately(IsFadingEnabled ? 0 : gainTarget);
                if (IsFadingEnabled) session.Gain.RampTo(gainTarget, FadeMs);
            }
            if (session.Kind == RenderKind.Pcm)
                session.Eq.Configure(session.SampleRate, IsEqualizerEnabled, EqGains, EqQ);
        }
        if (session == null) Console.WriteLine($"[engine] OpenSession failed: kind={kind} url={url}");
        return session;
    }

    /// <summary>淡出后等待端点缓冲排空的余量（渲染领先可闻播放 LatencyMs）。</summary>
    private int FadeDrainMs => Math.Min(1500, (_output?.LatencyMs ?? 0) + 100);

    private int? EnhancementMixRate(bool forceShared = false)
        => EffectiveEnhancement != SpectralEnhancementMode.Off && (forceShared || IsSharedMode(OutputMode))
            ? GetEndpointMixFormat(OutputMode is "DirectSound" or "ASIO" ? -1 : BassOutputDeviceId)?.SampleRate : null;

    private static bool IsSharedMode(string mode) => mode is not ("WasapiExclusivePush" or "WasapiExclusiveEvent" or "ASIO");

    // 不缓存混音格式：系统改"输出音频格式"会变更混音格式而设备 ID 不变，陈旧缓存
    // 会让会话按旧率构建、端点按新率初始化 → 速率错配（变声）。每次现查（毫秒级）。
    private WasapiDeviceList.SharedMixFormat? GetEndpointMixFormat(int deviceIndex)
        => WasapiDeviceList.GetSharedMixFormat(_atmosUseSharedPcm || _surroundFallback ? -1 : deviceIndex,
            _atmosUseSharedPcm ? _atmosResolvedEndpoint : _surroundFallback ? _surroundEndpoint : OutputMode is "DirectSound" or "ASIO" ? null : WasapiEndpointId).Mix;

    /// <summary>创建输出并开始播放；首选输出失败回退 WASAPI 共享（对应 bass 回退 DirectSound）。
    /// 播放状态只在变化时通知：静默恢复路径（设备切换/失效重建）不打扰 UI。</summary>
    private void StartOutputAndPlay()
    {
        var session = _session!;
        // 共享模式会话暂停期间混音格式可能变化，恢复播放前需重新协商。
        if (session.EnhancementActive && IsSharedMode(OutputMode)
            && EnhancementMixRate() is { } deviceRate
            && session.SampleRate != SpectralEnhancementPolicy.OutputRate(44100, deviceRate))
        {
            long position = session.CurrentMs;
            DisposeSession();
            SetSession(OpenSession(_activeInput!.Value));
            if (_session == null) { StopAndNotifyLocked(); return; }
            _session.RequestSeek(position);
            session = _session;
        }
        if (session.Kind == RenderKind.Eac3 && session.DecodeFailure != null)
        {
            if (!ResolveAtmosEndpoint()) { StopAtmosForDeviceChange(); return; }
            if (!RebuildBitstreamAsPcm(session)) { StopAndNotifyLocked(); return; }
            session = _session!;
        }
        IAudioOutput? output = CreateOutput(session);
        if (output == null && session.Kind == RenderKind.Eac3)
        {
            FailAtmosOutput(session);
            return;
        }
        if (output == null && IsSurroundSession(session))
        {
            FailSurroundOutput(session);
            return;
        }
        if (output == null && OutputMode == "ASIO" && session.Kind == RenderKind.NativeDsd)
        {
            // ASIO native DSD 协商失败（驱动无 DSD 扩展/采样率域不符）→ 先试 ASIO DoP：
            // 仍走 ASIO 与位流，优于直接整体退到共享 PCM
            Console.WriteLine("[engine] asio native dsd failed, retry as dop");
            long keepMs = session.CurrentMs;
            DisposeSession();
            SetSession(OpenSession(_activeInput!.Value, kindOverride: RenderKind.Dop));
            if (_session != null)
            {
                _session.RequestSeek(keepMs);
                session = _session;
                output = CreateOutput(session);
            }
        }
        if (output == null && !_atmosUseSharedPcm && !_surroundFallback && !IsSharedMode(OutputMode))
        {
            // 独占/ASIO 失败 → 回退共享：会话按混音格式重建（率/声道可能与源不同）
            Console.WriteLine("[engine] primary output failed, fallback to shared");
            long keepMs = session.CurrentMs; // 回退重建会话必须保留位置（否则从头播放）
            DisposeSession();
            SetSession(OpenSession(_activeInput!.Value, forceSharedFormat: true));
            if (_session == null) { StopAndNotifyLocked(); return; }
            _session.RequestSeek(keepMs);
            output = CreateSharedOutput(_session);
            if (output == null) { StopAndNotifyLocked(); return; }
        }
        if (output == null) { StopAndNotifyLocked(); return; }
        _output = output;
        _outputEnded = false;
        CompleteAtmosStart(true);
        CompleteSurroundStart(true);
        QueueDspState();
        ApplyEqToSession();
        ApplyVolumeToOutput();
        _outputStartedTick = Environment.TickCount64;
        if (!IsPlaying)
        {
            IsPlaying = true;
            _ipc.PlayStateUpdate(true);
        }
    }

    /// <summary>仅在控制锁内调用；保留可听位置和用户设置，以 PCM 模式重试一次。</summary>
    private bool RebuildBitstreamAsPcm(Session failed)
    {
        if (!ReferenceEquals(failed, _session) || failed.Kind != RenderKind.Eac3 || failed.DecodeFailure == null) return false;
        _atmosReason = AtmosFailure.DecodeFailed;
        return RebuildAtmosFallback(failed);
    }

    private IAudioOutput? CreateOutput(Session session)
    {
        if (session.Kind == RenderKind.Eac3) return CreateAtmosOutput(session);
        if (_atmosUseSharedPcm || (_surroundFallback && OutputMode != "ASIO")) return CreateSharedOutput(session);
        if (IsSurroundSession(session) && OutputMode != "ASIO") return CreateSurroundOutput(session);
        switch (OutputMode)
        {
            case "WasapiExclusivePush":
            case "WasapiExclusiveEvent":
            {
                var output = new WasapiOutput(true, OutputMode == "WasapiExclusivePush");
                if (output.Start(BassOutputDeviceId, Latency, OutputSource(session), 1, WasapiEndpointId, id => PrepareOutputDsp(session, id))) return output;
                output.Dispose();
                return null;
            }
            case "ASIO":
            {
                var output = new AsioOutput();
                if (output.Start(BassASIODeviceId, OutputSource(session), id => PrepareOutputDsp(session, id))) return output;
                output.Dispose();
                return null;
            }
            default: // DirectSound 回退路径 / WasapiShared → WASAPI 共享
                return CreateSharedOutput(session, OutputMode == "WasapiShared" ? BassOutputDeviceId : -1);
        }
    }


    private IAudioOutput? CreateSharedOutput(Session session, int deviceIndex = -1)
    {
        try
        {
            if (_atmosUseSharedPcm && string.IsNullOrEmpty(_atmosResolvedEndpoint)) return null;
            if (_surroundFallback && string.IsNullOrEmpty(_surroundEndpoint)) return null;
            if (_atmosUseSharedPcm || _surroundFallback) deviceIndex = -1;
            string? endpointId = _atmosUseSharedPcm ? _atmosResolvedEndpoint
                : _surroundFallback ? _surroundEndpoint : OutputMode is "DirectSound" or "ASIO" ? null : WasapiEndpointId;
            var output = new WasapiOutput(false, false);
            if (output.Start(deviceIndex, Latency, OutputSource(session), OutputMode == "WasapiShared" ? Volume : 1, endpointId,
                id => PrepareOutputDsp(session, id))) return output;
            if (!output.NeedsMixFormatSession)
            {
                output.Dispose();
                return null;
            }
            // 直传被拒（罕见）：退回旧路径——会话按端点混音格式重建后重试
            Console.WriteLine("[engine] autoconvert rejected, rebuild session at mix format");
            long keepMs = session.CurrentMs;
            output.Dispose();
            if (_activeInput is not { } input || string.IsNullOrWhiteSpace(input.Path)) return null;
            DisposeSession();
            SetSession(OpenSession(input, forceSharedFormat: true));
            if (_session == null) return null;
            _session.RequestSeek(keepMs);
            var retry = new WasapiOutput(false, false);
            if (retry.Start(deviceIndex, Latency, OutputSource(_session), OutputMode == "WasapiShared" ? Volume : 1,
                endpointId,
                id => PrepareOutputDsp(_session, id))) return retry;
            retry.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[engine] shared fallback error: {ex.Message}");
            return null;
        }
    }

    /// <summary>只重建共享输出，会话/解码环/进度原地保留（默认设备切换、端点失效的静默恢复）。
    /// 调用方持锁；失败时输出已被释放，由调用方走停机/重试路径。</summary>
    private bool SwapSharedOutput()
    {
        if (_session is { EnhancementActive: true } enhanced) return TryRebuildOutput(enhanced.CurrentMs);
        CancelGapless();
        try { _output?.Dispose(); } catch { }
        _output = null;
        QueueDspState();
        var session = _session;
        if (session == null) return false;
        var output = CreateSharedOutput(session);
        if (output == null) return false;
        _output = output;
        _outputEnded = false;
        ApplyEqToSession();
        ApplyVolumeToOutput();
        return true;
    }

    /// <summary>
    /// 静默恢复输出（不改动播放状态与 UI）。共享 PCM：会话与端点格式已解耦（AUTOCONVERTPCM），
    /// 只换输出原地续播；独占/ASIO：会话格式与设备绑定，保进度整会话重建。调用方持锁。
    /// </summary>
    private bool TryRecoverSilently(long positionMs)
    {
        var previous = _session;
        CancelGapless();
        var session = _session;
        if (session == null) return false;
        if (!ReferenceEquals(session, previous)) positionMs = session.CurrentMs;
        if (session.Kind == RenderKind.Pcm && (_atmosUseSharedPcm || IsSharedMode(OutputMode))) return SwapSharedOutput();
        if (_activeInput is not { } input || string.IsNullOrWhiteSpace(input.Path)) return false;
        var kind = session.Kind;
        DisposeSession();
        SetSession(OpenSession(input, kindOverride: kind));
        if (_session == null) return false;
        if (positionMs > 0) _session.RequestSeek(positionMs);
        StartOutputAndPlay();
        return IsPlaying && _output != null && !_output.IsFailed;
    }

    public void PlayButton()
    {
        lock (_streamLock)
        {
            if (_requestedStream != _currentStream && _streamSlots.TryGetValue(_requestedStream, out var pending))
            {
                pending.WantsPlay = !pending.WantsPlay;
                if (pending.WantsPlay && pending.Prepared is not null) CommitStream(pending);
                return;
            }
            if (IsPlaying) PauseCore();
            else ResumeCore();
        }
    }

    /// <summary>暂停（持锁）：淡入淡出开启且输出健康时后台淡完再停机（延迟停机可被恢复取消）。</summary>
    private void PauseCore()
    {
        AdoptGapless();
        CancelGapless();
        if (_streamSlots.TryGetValue(_requestedStream, out var pending)) pending.WantsPlay = false;
        if (_streamSlots.TryGetValue(_currentStream, out var current)) current.WantsPlay = false;
        if (!IsPlaying) return;
        _recovery = null; // 用户暂停：接管，自动恢复计划作废
        if (IsFadingEnabled && _session is { Kind: RenderKind.Pcm, Gain: not null } && _output is { IsFailed: false })
        {
            // 淡出（bass：按下即通知，音频在后台淡完）。渲染领先可闻播放一个端点缓冲，
            // 必须等斜坡"排空到喇叭"再 Stop，否则尾段被硬裁
            _session.Gain.RampTo(0f, FadeMs);
            IsPlaying = false;
            _ipc.PlayStateUpdate(false);
            int token = ++_pauseFadeToken;
            _pauseFadeActive = true;
            int drain = FadeDrainMs;
            Task.Run(async () =>
            {
                await Task.Delay(FadeMs + drain);
                lock (_streamLock)
                {
                    // 令牌已递增（期间恢复了播放/再次暂停）或已回播放态 = 本次停机被取消
                    if (token != _pauseFadeToken) return;
                    _pauseFadeActive = false;
                    if (!IsPlaying && _session != null)
                    {
                        _output?.Pause();
                        QueueDspState();
                        RetireInactiveEffects();
                    }
                }
            });
        }
        else
        {
            _output?.Pause();
            IsPlaying = false;
            QueueDspState();
            RetireInactiveEffects();
            _ipc.PlayStateUpdate(false);
        }
    }

    /// <summary>恢复/起播（持锁）。</summary>
    private void ResumeCore()
    {
        AdoptGapless();
        if (_streamSlots.TryGetValue(_currentStream, out var current)) current.WantsPlay = true;
        // 关键（旧实现错位根源）：淡出已调度"延迟停机"，恢复若不递增令牌，
        // 延迟任务到点仍会 Pause 掉刚恢复的输出 → UI 播放中、实际静音
        _pauseFadeToken++;
        _pauseFadeActive = false;
        if (_session == null || _hasPendingInput && Volatile.Read(ref _fadeBusy) == 0)
        {
            if (_requestedInput is { } input && !string.IsNullOrWhiteSpace(input.Path))
            {
                SwitchTo(input);
                return;
            }
        }
        else if (_output is { IsFailed: true })
        {
            // 输出已死（设备格式切换/失效）：Resume 无意义，保进度重建
            Interlocked.Increment(ref _playGen);
            TryRebuildOutput(_session.CurrentMs);
            return;
        }
        else if (_output == null)
        {
            // 会话已备好（换曲淡出期间被暂停 / 端点切换时丢弃了旧输出）：直接起播
            StartOutputAndPlay();
            return;
        }
        else
        {
            if (_activeInput is { SampleRange: not null } && _session.IsDrained) _session.RequestSeek(0);
            _output.Resume();
            _outputEnded = false;
            QueueDspState();
            if (IsFadingEnabled && _session is { Kind: RenderKind.Pcm, Gain: not null })
                _session.Gain.RampTo(GainVolumeTarget, FadeMs);
        }
        IsPlaying = true;
        _ipc.PlayStateUpdate(true);
    }

    /// <summary>
    /// 换曲淡出（bass 规则：剩余&lt;3s 或时长未知跳过；时长 min(剩余/2,300)ms）。单飞行任务：
    /// ① 淡出期间的新 PlayMusic 只更新请求音源（最新优先），本任务到期切到最新——旧实现
    /// 会被重入保护直接丢弃，造成"UI 显示新曲、实际继续播旧曲"；② 淡出期间被暂停时备好
    /// 新会话不起播，PlayButton 直接续播新曲。
    /// </summary>
    private async Task FadeOutAndSwitchAsync()
    {
        try
        {
            int fadeMs;
            int drain;
            long switchGeneration;
            lock (_streamLock)
            {
                if (_disposed != 0 || !_hasPendingInput || _requestedInput is not { } input)
                {
                    Interlocked.Exchange(ref _fadeBusy, 0);
                    return;
                }
                if (_session is not { Kind: RenderKind.Pcm, Gain: not null } || _output is not { IsFailed: false })
                {
                    if (IsPlaying) SwitchTo(input);
                    else if (_session != null) PrepareNext(input);
                    Interlocked.Exchange(ref _fadeBusy, 0);
                    return;
                }
                var (curMs, totalMs) = GetTimeProgress();
                long remainingMs = totalMs - curMs;
                if (remainingMs < 3000 || totalMs <= 0)
                {
                    if (IsPlaying) SwitchTo(input);
                    else PrepareNext(input);
                    Interlocked.Exchange(ref _fadeBusy, 0);
                    return;
                }
                switchGeneration = _playGen;
                fadeMs = (int)Math.Min(remainingMs / 2, FadeMs);
                _session.Gain.RampTo(0f, fadeMs);
                drain = FadeDrainMs;
            }
            await Task.Delay(fadeMs + drain).ConfigureAwait(false);
            lock (_streamLock)
            {
                try
                {
                    if (_playGen != switchGeneration) return;
                    if (_requestedInput is { } input)
                    {
                        if (IsPlaying) SwitchTo(input);
                        else PrepareNext(input);
                    }
                }
                finally
                {
                    // 与 PlayMusic 的 CAS 同锁释放：不存在"忙但已切完"的丢失窗口
                    Interlocked.Exchange(ref _fadeBusy, 0);
                }
            }
        }
        catch
        {
            Interlocked.Exchange(ref _fadeBusy, 0);
        }
    }

    public void FadeOut()
    {
        lock (_streamLock)
        {
            PauseCore();
        }
    }

    public void MusicEnd()
    {
        CancelStreams();
        lock (_streamLock)
        {
            AdoptGapless();
            CancelGapless();
            Interlocked.Increment(ref _playGen);
            _recovery = null; // 用户停止：取消自动恢复
            try
            {
                _output?.Pause();
                // Stop 后可能仍有一个在途渲染周期（已置位的事件 + 整拍缓冲），
                // 等它落地后再复位，否则进度会停在 ~1 拍而非 0
                Thread.Sleep(40);
                if (_hasPendingInput) DisposeSession();
                else
                {
                    if (_session?.Kind == RenderKind.Eac3) { _output?.Dispose(); _output = null; }
                    _session?.RequestSeek(0);
                }
            }
            catch { }
            IsPlaying = false;
            InvalidateConfirmedOutput();
            RetireInactiveEffects();
        }
    }

    public void ChangeWaveChannelTime(long positionMs, long seekId = 0)
    {
        lock (_streamLock)
        {
            try
            {
                AdoptGapless();
                CancelGapless();
                if (_session is { CanSeek: false }) return;
                positionMs = _activeInput?.SampleRange is { } range
                    ? Math.Clamp(positionMs, 0, range.DurationMs)
                    : Math.Max(0, positionMs);
                bool restartCarrier = _session?.Kind == RenderKind.Eac3 && _output != null;
                if (restartCarrier) { _output!.Dispose(); _output = null; }
                _session?.RequestSeek(positionMs, seekId);
                // 开始不同的突发包序列前，先排空接收器的旧载波。
                if (restartCarrier)
                {
                    if (IsPlaying) StartOutputAndPlay();
                    else InvalidateConfirmedOutput();
                }
            }
            catch { }
            var plan = _recovery; // 失效暂停期间手动 seek：恢复时落到新位置
            if (plan != null) plan.PositionMs = positionMs;
            if (seekId > 0) _lastProgressSeekId = seekId;
        }
    }

    public void SetVolume(double volume)
    {
        lock (_streamLock)
        {
            Volume = double.IsFinite(volume) ? (float)Math.Clamp(volume, 0, 1) : 0;
            ApplyVolumeToOutput();
        }
    }

    /// <summary>按模式施加音量：共享=会话音量；DirectSound/独占/ASIO(PCM)=软件斜坡；位流=无增益。</summary>
    private void ApplyVolumeToOutput()
    {
        if (_pauseFadeActive) return; // 暂停淡出进行中：音量同步会让淡出斜坡跳回，等暂停完成后再说
        var session = _gaplessSource?.Current ?? _session;
        var output = _output;
        if (session == null || output == null) return;
        switch (OutputMode)
        {
            case "WasapiShared":
                if (output is WasapiOutput { IsExclusive: true }) session.Gain?.RampTo(Volume, 20);
                else if (output is WasapiOutput shared) shared.SetSessionVolume(Volume);
                break;
            case "WasapiExclusivePush":
            case "WasapiExclusiveEvent":
            case "ASIO":
                session.Gain?.RampTo(Volume, 20); // PCM 才有 Gain；位流忽略
                break;
            default: // DirectSound 回退路径
                session.Gain?.RampTo(Volume, 20);
                break;
        }
    }

    public (long currentMs, long totalMs) GetTimeProgress()
    {
        var session = _session;
        if (session == null) return (0, 0);
        long delay = (_output?.PendingAudioMs ?? 0) + session.DspDelayMs;
        return (GetAudiblePosition(session, session.CurrentMs, delay), session.TotalMs);
    }

    private static long GetAudiblePosition(Session session, long currentMs, long delayMs)
    {
        long anchor = session.FramesToMs(Volatile.Read(ref session.AnchorFrames));
        return Math.Min(Math.Max(anchor, currentMs - (long)(delayMs * session.PlaybackRate)),
            session.TotalMs > 0 ? session.TotalMs : long.MaxValue);
    }

    // 仅供定时器或控制线程调用；设备正在重建时跳过，避免延误命令和渲染。
    public bool TryCaptureProgress(out ProgressSnapshot snapshot)
    {
        snapshot = default;
        if (!Monitor.TryEnter(_streamLock)) return false;
        try
        {
            AdoptGapless();
            var session = _session;
            var output = _output;
            long delay = session == null ? 0 : (output?.PendingAudioMs ?? 0) + session.DspDelayMs;
            bool playing = IsPlaying && output is { IsFailed: false };
            long current = session == null ? 0 : GetAudiblePosition(session, session.CurrentMs, delay);
            snapshot = new(0, session?.TimelineEpoch ?? 0, current, session?.TotalMs ?? 0,
                System.Diagnostics.Stopwatch.GetTimestamp(), playing, _lastProgressSeekId, session?.PlaybackRate ?? 1, _currentGaplessToken,
                PlaybackId: _activeInput is { SampleRange: not null } ? _activePlaybackId : 0);
            if (playing && session != null && _gaplessSource?.TryCaptureOverlap(session, out var incoming, out long token, out long position) == true
                && incoming != null)
            {
                // Both tracks are in the outgoing session's shared DSP/endpoint pipeline until handoff.
                snapshot = snapshot with
                {
                    TransitionToken = token,
                    TransitionEpoch = incoming.TimelineEpoch,
                    TransitionCurrentMs = GetAudiblePosition(incoming, position, delay),
                    TransitionTotalMs = incoming.TotalMs,
                    TransitionPlaybackRate = incoming.PlaybackRate,
                };
            }
            return true;
        }
        finally { Monitor.Exit(_streamLock); }
    }

    public void UpdateSettings(IpcSetting s)
    {
        lock (_streamLock)
        {
            if (!Enum.IsDefined(s.SpectralEnhancement)) throw new ArgumentException("Invalid enhancement mode.");
            if (s.OutputMode is not (null or "DirectSound" or "WasapiShared" or "WasapiExclusivePush" or "WasapiExclusiveEvent" or "ASIO"))
                throw new ArgumentException("Unknown audio output mode", nameof(s));
            bool rebuild = OutputMode != (s.OutputMode ?? "DirectSound") || BassOutputDeviceId != s.BassOutputDeviceId
                || WasapiEndpointId != s.WasapiEndpointId || BassASIODeviceId != s.BassASIODeviceId
                || Latency != Math.Clamp(s.Latency, 10, 2000) || IsDopEnabled != s.IsDopEnabled
                || SpectralEnhancement != s.SpectralEnhancement
                || ExperimentalSurround51 != s.ExperimentalSurround51
                || ExperimentalAtmosPassthrough != s.ExperimentalAtmosPassthrough || AtmosEndpointId != s.AtmosEndpointId
                || DsdGain != Math.Clamp(s.DsdGain, -24, 24) || DsdPcmFreq != Math.Clamp(s.DsdPcmFreq, 8000, 768000);
            if (!string.IsNullOrWhiteSpace(s.CacheRoot)) LoudnessScanner.ConfigureCacheRoot(s.CacheRoot);
            OutputMode = s.OutputMode ?? "DirectSound";
            BassOutputDeviceId = s.BassOutputDeviceId;
            WasapiEndpointId = s.WasapiEndpointId;
            BassASIODeviceId = s.BassASIODeviceId;
            Latency = Math.Clamp(s.Latency, 10, 2000);
            SpectralEnhancement = s.SpectralEnhancement;
            IsDopEnabled = s.IsDopEnabled;
            ExperimentalSurround51 = s.ExperimentalSurround51;
            ExperimentalAtmosPassthrough = s.ExperimentalAtmosPassthrough;
            AtmosEndpointId = s.AtmosEndpointId;
            DsdGain = Math.Clamp(s.DsdGain, -24, 24);
            DsdPcmFreq = Math.Clamp(s.DsdPcmFreq, 8000, 768000);
            Volume = float.IsFinite(s.Volume) ? Math.Clamp(s.Volume, 0, 1) : 0;
            IsFadingEnabled = s.IsFadeEnabled;
            IsEqualizerEnabled = s.IsEqualizerEnabled;
            ApplyEqToSession();
            if (s.IsSettingChanged || (rebuild && _session != null)) ChangingSetting();
            else
            {
                ApplyVolumeToOutput();
                QueueDspState();
            }
        }
    }

    /// <summary>设备/模式热切换：保进度重建会话（bass ChangingSetting 对等）。</summary>
    public void ChangingSetting()
    {
        try
        {
            lock (_streamLock)
            {
                CancelGapless();
                Interlocked.Increment(ref _playGen);
                _recovery = null; // 用户改设置：接管恢复
                var (curMs, _) = GetTimeProgress();
                bool wasPlaying = IsPlaying;
                bool pendingInput = _hasPendingInput;
                var input = pendingInput ? _requestedInput : _activeInput;
                _pauseFadeToken++;
                _pauseFadeActive = false;
                DisposeSession();
                ResetAtmosAttempt();
                ResetSurroundAttempt();
                if (input is not { } next) { QueueDspState(); return; }
                if (pendingInput) ActivateRequestedInput(next);
                SetSession(OpenSession(next));
                if (_session != null)
                {
                    if (_session.CanSeek && curMs > 0 && !pendingInput) _session.RequestSeek(curMs);
                    if (wasPlaying || IsPlaying) StartOutputAndPlay();
                }
                else
                {
                    StopAndNotifyLocked();
                    throw new InvalidOperationException("Audio session could not apply output settings");
                }
                if (wasPlaying && _output == null)
                    throw new InvalidOperationException("Audio output could not restart after settings change");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[engine] settings change failed: {ex.Message}");
            throw;
        }
    }

    // ─────────────── EQ（IPC 面） ───────────────

    public EqStateResponse SetEqualizerState(UpdateEqRequest req)
    {
        lock (_streamLock)
        {
            EqGains[0] = req.Band0;
            EqGains[1] = req.Band1;
            EqGains[2] = req.Band2;
            EqGains[3] = req.Band3;
            EqGains[4] = req.Band4;
            EqGains[5] = req.Band5;
            EqGains[6] = req.Band6;
            EqGains[7] = req.Band7;
            EqGains[8] = req.Band8;
            EqGains[9] = req.Band9;
            EqQ[0] = (float)EqParameters.NormalizeQ(req.Q0);
            EqQ[1] = (float)EqParameters.NormalizeQ(req.Q1);
            EqQ[2] = (float)EqParameters.NormalizeQ(req.Q2);
            EqQ[3] = (float)EqParameters.NormalizeQ(req.Q3);
            EqQ[4] = (float)EqParameters.NormalizeQ(req.Q4);
            EqQ[5] = (float)EqParameters.NormalizeQ(req.Q5);
            EqQ[6] = (float)EqParameters.NormalizeQ(req.Q6);
            EqQ[7] = (float)EqParameters.NormalizeQ(req.Q7);
            EqQ[8] = (float)EqParameters.NormalizeQ(req.Q8);
            EqQ[9] = (float)EqParameters.NormalizeQ(req.Q9);


            bool requested = req.IsEnabled;
            // 位流模式（DoP/NativeDSD）不应用 EQ，响应仍报告实际是否可用。
            bool accepted = requested && (_dspSettings?.IsEnabled ?? true) && EffectiveKind == RenderKind.Pcm;
            // 保存用户偏好；实际旁路按当前会话判定，回退 PCM 时也能正确恢复。
            IsEqualizerEnabled = requested;
            QueueDspState();

            ApplyEqToSession();
            return new EqStateResponse { IsEnabled = accepted, IsActive = accepted && _session is { Kind: RenderKind.Pcm } };
        }
    }

    private void ApplyEqToSession()
    {
        if (_gaplessSource?.Pending is { } next)
            next.Eq.Configure(next.SampleRate, IsEqualizerEnabled, EqGains, EqQ);
        var session = _gaplessSource?.Current ?? _session;
        if (session == null || session.Kind != RenderKind.Pcm) return;
        session.Eq.Configure(session.SampleRate, IsEqualizerEnabled, EqGains, EqQ);
    }

    /// <summary>更新 PCM 音效；倍速变化保进度重建会话，其他参数实时发布。位流旁路。</summary>
    public void UpdateDsp(DspSettings settings)
    {
        var normalized = settings.Sanitize();
        lock (_streamLock)
        {
            AdoptGapless();
            bool rateChanged = _session is { Kind: RenderKind.Pcm, CanSeek: true } pcm && pcm.PlaybackRate != (normalized.IsEnabled ? normalized.PlaybackRate : 1);
            bool topologyChanged = _session is { Kind: RenderKind.Pcm, CanSeek: true }
                && (EffectiveResampleMode != (normalized.IsEnabled ? normalized.ResampleMode : PcmResampleMode.Source)
                    || normalized.IsEnabled && normalized.ResampleMode != PcmResampleMode.Source && EffectiveResampleTarget != normalized.ResampleTargetRate
                    || ((_dspSettings?.IsEnabled ?? true) && (_dspSettings?.TruePeakLimiterEnabled ?? false))
                        != (normalized.IsEnabled && normalized.TruePeakLimiterEnabled));
            bool enhancementChanged = _session is { Kind: RenderKind.Pcm }
                && SpectralEnhancement != SpectralEnhancementMode.Off
                && (_dspSettings?.IsEnabled ?? true) != normalized.IsEnabled;
            if (rateChanged || topologyChanged || enhancementChanged || !normalized.GaplessPlayback) CancelGapless();
            _previewDeviceId = null;
            _previewSettings = null;
            _dspSettings = normalized;
            if (_gaplessPreloader?.Request is { } plan)
                _gaplessSource?.UpdateTransition(ResolveTransitionStyle(plan, normalized), normalized.CrossfadeMilliseconds);
            if (rateChanged || topologyChanged || enhancementChanged) ChangingSetting();
            ApplyDspToSessions();
            QueueDspState();
        }
    }

    /// <summary>拒绝输出重建前或已结束试听之前的延迟命令。</summary>
    public void PreviewDsp(DspPreview request)
    {
        lock (_streamLock)
        {
            AdoptGapless();
            if (request.Sequence <= _previewSequence) return;
            _previewSequence = request.Sequence;
            if (request.End)
            {
                _previewSettings = null;
                _previewDeviceId = null;
            }
            else
            {
                if (_output is not { IsFailed: false } output || request.Generation != _outputGeneration
                    || string.IsNullOrEmpty(request.DeviceId)
                    || !string.Equals(request.DeviceId, output.DeviceId, StringComparison.OrdinalIgnoreCase)) return;
                _previewDeviceId = request.DeviceId;
                _previewSettings = request.Settings.Sanitize();
            }
            ApplyDspToSessions();
            QueueDspState();
        }
    }

    /// <summary>原子替换校正集合；不改变其他音效和输出设备。</summary>
    public void UpdateDeviceCorrections(DeviceCorrections settings)
    {
        var validated = settings.Validate();
        lock (_streamLock)
        {
            AdoptGapless();
            _deviceCorrections = validated;
            _previewDeviceId = null;
            _previewSettings = null;
            ApplyDspToSessions();
            QueueDspState();
        }
    }

    private void PrepareOutputDsp(Session session, string? deviceId)
    {
        _outputGeneration = Math.Max(_outputGeneration + 1, DateTime.UtcNow.Ticks);
        _previewSettings = null;
        _previewDeviceId = null;
        if (_deviceCorrections.Enabled) session.Effects?.ResetForOutput(ResolveDsp(deviceId));
        session.ConfigureDsp(ResolveDsp(deviceId));
    }

    private DspSettings ResolveDsp(string? deviceId)
    {
        var global = _dspSettings ?? new DspSettings();
        return _previewSettings != null && _previewDeviceId != null && string.Equals(_previewDeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
            ? _previewSettings : _deviceCorrections.Resolve(global, deviceId);
    }

    /// <summary>读取实际会话状态，供已打开的音效界面持续同步。</summary>
    public DspState GetDspState()
    {
        lock (_streamLock)
        {
            byte kind = (byte)(_session?.Kind ?? RenderKind.Pcm);
            bool enabled = _dspSettings?.IsEnabled ?? true;
            bool eq = enabled && kind == 0 && IsEqualizerEnabled && (_session == null || _session.Channels <= 2);
            var state = _session?.Effects?.GetState(kind, eq)
                ?? new DspState(kind, eq, _session?.Channels ?? 0, LoudnessStatus.Off, 0, double.NaN, enabled);
            var output = _output is { IsFailed: false } live ? live : null;
            return state with
            {
                CanChangePlaybackRate = _session == null || _session.Kind == RenderKind.Pcm && _session.CanSeek,
                OutputGeneration = _outputGeneration,
                OutputDeviceId = output?.DeviceId ?? "",
                ConfirmedOutput = _outputEnded ? null : output?.ConfirmedOutput,
                AtmosStatus = !ExperimentalAtmosPassthrough ? AtmosPlaybackStatus.Off
                    : _atmosStatus == AtmosPlaybackStatus.Off ? AtmosPlaybackStatus.Waiting : _atmosStatus,
                SurroundStatus = GetSurroundStatus(), SurroundFailureSequence = _surroundFailureSequence,
                SurroundFailureStopped = _surroundFailureStopped,
                AtmosReason = _atmosReason, AtmosFailureSequence = _atmosFailureSequence,
                LastAtmosFailure = _lastAtmosFailure, AtmosFailureStopped = _atmosFailureStopped,
                ActualOutput = !_outputEnded ? output switch
                {
                    WasapiOutput { IsExclusive: true } => ActualOutputMode.Exclusive,
                    WasapiOutput => ActualOutputMode.Shared,
                    AsioOutput => ActualOutputMode.Asio,
                    _ => ActualOutputMode.None
                } : ActualOutputMode.None
            };
        }
    }

    // ─────────────── 设备枚举（IPC 面） ───────────────

    public (int id, string name, string endpoint)[] GetWasapiDevices()
    {
        var list = WasapiDeviceList.Enumerate();
        return list.Devices.Select(d => (d.Index, d.FriendlyName, d.Id)).ToArray();
    }

    public (int id, string name, string endpoint)[] GetAsioDevices()
        => Win32.EnumerateAsioDrivers().Select((d, i) => (i, d.Name, "asio:" + d.Clsid.ToString("D"))).ToArray();

    // ─────────────── 结束看门狗 ───────────────

    private void WatchdogTick()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var plan = _recovery;
            if (plan != null) { TickRecovery(plan); return; }
            SynchronizeGapless();
            HandleEndpointEvents();
            PrepareGaplessIfDue();
            if (!IsPlaying)
            {
                if (_output is { IsFailed: true } failed)
                {
                    lock (_streamLock)
                    {
                        if (!IsPlaying && ReferenceEquals(failed, _output)) InvalidateConfirmedOutput();
                    }
                }
                return;
            }
            var session = _session;
            var output = _output;
            if (session == null) return;
            if (session.Kind == RenderKind.Pcm && session.DecodeFailure != null)
            {
                lock (_streamLock)
                {
                    if (ReferenceEquals(session, _session))
                    {
                        StopAndNotifyLocked(session);
                        NotifySampleRangeFailure();
                    }
                }
                return;
            }
            if (session.Kind == RenderKind.Eac3 && session.DecodeFailure != null)
            {
                lock (_streamLock)
                {
                    if (!IsPlaying || !ReferenceEquals(session, _session)) return;
                    if (RebuildBitstreamAsPcm(session)) StartOutputAndPlay();
                    else StopAndNotifyLocked();
                }
                return; // 传输失败不得触发 PlayEnded 或推进播放列表。
            }
            if (output is { IsFailed: true })
            {
                if (output is AsioOutput { IsRestartPending: true, IsRestartReady: false })
                {
                    lock (_streamLock)
                    {
                        if (ReferenceEquals(output, _output)) InvalidateConfirmedOutput();
                    }
                    return;
                }
                lock (_streamLock)
                {
                    if (IsPlaying && ReferenceEquals(output, _output) && output.IsFailed)
                    {
                        // Stop the pending splice before choosing the session/position to reopen.
                        CancelGapless();
                        session = _session;
                        if (session == null) return;
                        if (IsSurroundSession(session) && output is not AsioOutput { IsRestartPending: true })
                        {
                            FailSurroundOutput(session);
                            return;
                        }
                        if (session.Kind == RenderKind.Eac3)
                        {
                            _atmosReason = AtmosFailure.OutputFailed;
                            FailAtmosOutput(session);
                            return;
                        }
                        // 重建后 4 秒内又挂 = 设备抖动：连续两次后交还用户，避免播放/暂停每秒抖动
                        bool driverReconfigured = output is AsioOutput { IsRestartPending: true };
                        bool fastFail = !driverReconfigured && Environment.TickCount64 - _outputStartedTick < 4000;
                        _fastFailStreak = fastFail ? _fastFailStreak + 1 : 0;
                        if (_fastFailStreak >= 2)
                        {
                            Console.WriteLine("[engine] output keeps failing fast, auto-recovery suspended");
                            StopAndNotifyLocked();
                            return;
                        }
                        long pos = session.CurrentMs;
                        Console.WriteLine(driverReconfigured
                            ? "[engine] ASIO driver configuration changed, rebuilding output"
                            : "[engine] output failed or callbacks stalled, silent recovery");
                        if (driverReconfigured)
                        {
                            // 主动改驱动设置不算设备故障。先释放旧输出，给驱动短暂稳定时间；
                            // 解码会话/进度保留，用户暂停或换曲会取消这份计划。
                            output.Dispose();
                            _output = null;
                            InvalidateConfirmedOutput();
                            _recovery = new RecoveryPlan
                            {
                                Gen = Volatile.Read(ref _playGen), PositionMs = pos,
                                NextTickMs = Environment.TickCount64 + 250, Silent = true,
                            };
                            return;
                        }
                        // 先静默快速恢复（不改动播放状态，UI 不闪烁）；失败再计划延迟静默重试，
                        // 重试穷尽才如实停机——格式切换/设备重启等暂态对用户完全透明
                        if (TryRecoverSilently(pos))
                        {
                            _outputStartedTick = Environment.TickCount64;
                            return;
                        }
                        InvalidateConfirmedOutput();
                        _recovery = new RecoveryPlan
                        {
                            Gen = Volatile.Read(ref _playGen),
                            PositionMs = pos,
                            Attempts = 0,
                            NextTickMs = Environment.TickCount64 + 250,
                            Silent = true,
                        };
                    }
                }
                return;
            }
            if (session.IsDrained)
            {
                lock (_streamLock)
                {
                    AdoptGapless();
                    if (Volatile.Read(ref _disposed) == 0 && IsPlaying && ReferenceEquals(session, _session)
                        && ReferenceEquals(output, _output) && session.IsDrained && output is { IsDrained: true })
                    {
                        CancelGapless();
                        if (!ReferenceEquals(session, _session)) return; // 渲染仍可能在最后一次检查之后完成交接。
                        output.Pause();
                        IsPlaying = false;
                        InvalidateConfirmedOutput();
                        // 网络会话通过带 SessionId 的 status 结束，避免旧无身份通知重复切歌。
                        if (_currentStream == Guid.Empty) _ipc.PlayBackEnded(new(_activePlaybackId, session.TimelineEpoch));
                    }
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// 端点通知消费（共享模式的"全自动"设备侧，ECHO DeviceWatcher 对等）：
    /// 默认设备切换 → 跟随换输出；当前端点被禁用/拔出/系统改输出格式 → 换输出。
    /// PCM 在事件与当前输出相关时行动；共享模式保留解码会话，独占模式保进度重建。
    /// 位流仍走失效→重建路径。播放中静默换输出；
    /// 暂停中只丢弃旧输出，PlayButton 恢复时按新设备起播。
    /// </summary>
    private void HandleEndpointEvents()
    {
        if (!EndpointNotifications.TryDrain(out var defaultId, out var events)) return;
        if (defaultId != null) _lastDefaultDeviceId = defaultId;
        lock (_streamLock)
        {
            if (_output is not WasapiOutput wasapi || _session == null) return;
            bool relevant = false;
            if (wasapi.FollowsDefaultDevice && defaultId != null
                && !string.Equals(defaultId, wasapi.DeviceId ?? "", StringComparison.OrdinalIgnoreCase))
                relevant = true;
            foreach (var (kind, deviceId) in events)
            {
                if (!string.Equals(deviceId, wasapi.DeviceId, StringComparison.OrdinalIgnoreCase)) continue;
                if (kind != EndpointEventKind.StateChanged || !IsPlaying) relevant = true;
            }
            if (IsSurroundSession(_session) || _surroundFallback)
            {
                foreach (var (_, deviceId) in events)
                    if (string.Equals(deviceId, wasapi.DeviceId, StringComparison.OrdinalIgnoreCase)) relevant = true;
                bool followsDefault = OutputMode == "DirectSound" || (BassOutputDeviceId < 0 && string.IsNullOrEmpty(WasapiEndpointId));
                if (followsDefault && defaultId != null
                    && !string.Equals(defaultId, wasapi.DeviceId, StringComparison.OrdinalIgnoreCase)) relevant = true;
                if (relevant) StopSurroundForDeviceChange();
                return;
            }
            if (_session.Kind == RenderKind.Eac3 || _atmosUseSharedPcm)
            {
                foreach (var (_, deviceId) in events)
                    if (string.Equals(deviceId, wasapi.DeviceId, StringComparison.OrdinalIgnoreCase)) relevant = true;
                // 默认路由变化时需要用户重新决定，不能静默地从 HDMI 接收器
                // 切换到无关的扬声器。
                bool followsDefault = string.IsNullOrEmpty(AtmosEndpointId)
                    && (OutputMode == "DirectSound" || (BassOutputDeviceId < 0 && string.IsNullOrEmpty(WasapiEndpointId)));
                if (followsDefault && defaultId != null
                    && !string.Equals(defaultId, wasapi.DeviceId, StringComparison.OrdinalIgnoreCase)) relevant = true;
                if (relevant) StopAtmosForDeviceChange();
                return;
            }
            if (!relevant) return;
            if (_session.Kind != RenderKind.Pcm && IsPlaying) return;
            if (IsPlaying)
            {
                Console.WriteLine("[engine] endpoint changed, silent output swap");
                long positionMs = _session.CurrentMs;
                if (IsSharedMode(OutputMode) ? SwapSharedOutput() : TryRebuildOutput(positionMs))
                {
                    _outputStartedTick = Environment.TickCount64;
                    _fastFailStreak = 0;
                    return;
                }
                InvalidateConfirmedOutput();
                _recovery = new RecoveryPlan
                {
                    Gen = Volatile.Read(ref _playGen),
                    PositionMs = positionMs,
                    Attempts = 0,
                    NextTickMs = Environment.TickCount64 + 250,
                    Silent = true,
                };
            }
            else
            {
                _output?.Dispose();
                _output = null; // 暂停中：PlayButton 恢复时按当前默认设备重新起播
                QueueDspState();
            }
        }
    }

    private void InvalidateConfirmedOutput()
    {
        if (_outputEnded) return;
        _outputEnded = true;
        QueueDspState();
    }

    /// <summary>停机并如实上报（持锁）：静默恢复穷尽/快速失败抖动后的最终让位。</summary>
    private void StopAndNotifyLocked(Session? failedSession = null)
    {
        CancelGapless();
        if (failedSession != null && !ReferenceEquals(failedSession, _session)) return;
        CompleteSurroundStart(false);
        CompleteAtmosStart(false);
        try { _output?.Pause(); } catch { }
        InvalidateConfirmedOutput();
        if (IsPlaying)
        {
            IsPlaying = false;
            _ipc.PlayStateUpdate(false);
        }
    }

    /// <summary>
    /// 自动恢复节拍。Silent：+250ms/+500ms/+1s/+2s 四次静默重试，穷尽后如实停机告知；
    /// 非静默：+1s/+3s/+7s 三次重建（保进度）。用户操作（代数变化）即作废。
    /// </summary>
    private void TickRecovery(RecoveryPlan plan)
    {
        if (Volatile.Read(ref _playGen) != plan.Gen) { _recovery = null; return; }
        if (Environment.TickCount64 < plan.NextTickMs) return;
        lock (_streamLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(plan, _recovery)) return;
            if (Volatile.Read(ref _playGen) != plan.Gen) { _recovery = null; return; }
            plan.Attempts++;
            Console.WriteLine($"[engine] output recovery attempt {plan.Attempts}{(plan.Silent ? " (silent)" : "")}");
            bool recovered = plan.Silent ? TryRecoverSilently(plan.PositionMs) : TryRebuildOutput(plan.PositionMs);
            if (recovered)
            {
                _recovery = null; // 必须清除：否则下次 tick 计划时间已过 → 无限销毁刚建的会话再重建
                _outputStartedTick = Environment.TickCount64;
                _fastFailStreak = 0;
                return;
            }
            if (plan.Silent)
            {
                if (plan.Attempts >= 4)
                {
                    Console.WriteLine("[engine] silent recovery exhausted, stop");
                    _recovery = null;
                    StopAndNotifyLocked();
                    return;
                }
                plan.NextTickMs = Environment.TickCount64 + (plan.Attempts switch { 1 => 500, 2 => 1000, _ => 2000 });
                return;
            }
            if (plan.Attempts >= 3) { _recovery = null; return; } // 放弃：等用户手动操作
            plan.NextTickMs = Environment.TickCount64 + (plan.Attempts == 1 ? 2000 : 4000);
        }
    }

    // ─────────────── 释放 ───────────────

    private void DisposeSession()
    {
        AdoptGapless();
        CancelGapless();
        _output?.Dispose();
        _output = null;
        _gaplessSource = null;
        _session?.Dispose();
        SetSession(null);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancelStreams();
        if (_endedWatchdog != null)
        {
            using var stopped = new ManualResetEvent(false);
            if (_endedWatchdog.Dispose(stopped)) stopped.WaitOne();
        }
        EndpointNotifications.Stop();
        lock (_streamLock)
        {
            Interlocked.Increment(ref _playGen);
            _recovery = null;
            IsPlaying = false;
            DisposeSession();
            PreparedCorrectionCache.Clear();
        }
        _fftAnalyzer.Dispose();
        if (!StopGaplessAsync().Wait(1500))
            Console.WriteLine("[gapless] preload shutdown pending; worker retains decoder ownership");
    }
}

using BassPlayerIpc.Shared;

namespace AudioPlayer.Playback;

/// <summary>PCM 音效链：控制线程发布不可变目标，渲染线程独占平滑值和滤波历史。</summary>
internal sealed class PcmEffects : IDisposable
{
    internal event Action? StateChanged;

    private sealed record Target(DspSettings Settings, double Gain, ConvolutionFilter? Filter = null, double ConvolutionGain = 1, double CrossfeedAlpha = 0, ConvolutionStatus Preparation = ConvolutionStatus.Off, ConcertHallReverb? Hall = null);
    private ConvolutionFilter? _filter, _renderFilter;
    private ConvolutionFilter? _continuedFilter, _continuedTargetFilter;
    private string? _impulsePath;
    private string? _curveKey;
    private bool _autoHeadroom;
    private bool _requiresSpectrum;
    private double _autoGainDb;
    private System.Numerics.Complex[][]? _spectra;
    // 缓存弱引用分析结果；只有需要自动前级/旧版余量的会话强持有完整频谱。
    private PreparedCorrectionCache.Prepared? _prepared;
    private PeakCoefficients[] _equalizer = [];
    private double _preampDb = -1;
    private int _preampVersion;
    private CancellationTokenSource? _preampCancellation;

    internal void ConfigureEqualizer(PeakCoefficients[] coefficients)
    {
        lock (_control)
        {
            if (_disposed) return;
            _equalizer = coefficients;
            Publish();
        }
    }
    private CancellationTokenSource? _prepareCancellation;
    private ConvolutionFilter? _oldFilter;
    private readonly double[] _dryConvolution, _oldConvolution;
    private double _oldMix, _oldGain;
    private ConvolutionStatus _convolutionStatus;
    private int _impulseVersion;
    private double _convolutionMix, _convolutionGain = 1;
    private readonly object _control = new();
    private readonly int _rate, _channels;
    private readonly double _parameterStep;
    private double _lowPassAlpha;
    private Target _target = new(new(), 1);
    private Target? _renderTarget;
    private DspSettings _settings = new();
    private LoudnessMeasurement? _measurement;
    private LoudnessStatus _status;
    private CancellationTokenSource? _scan;
    private string? _path;
    private AudioSampleRange? _sampleRange;
    private PlaybackSource? _source;
    private int _dsdRate, _dsdGain;
    private uint _channelMask;
    private TruePeakLimiter? _limiter;
    private bool _limiterActive;
    private ConcertHallReverb? _hall, _renderHall, _renderHallTarget;
    internal bool IsPrepared
    {
        get
        {
            var target = Volatile.Read(ref _target);
            return target.Settings is not { IsEnabled: true, ConvolutionEnabled: true } || target.Preparation != ConvolutionStatus.Loading;
        }
    }
    internal bool DitherEnabled => Volatile.Read(ref _target).Settings.DitherEnabled;
    internal int DelayFrames => Volatile.Read(ref _target).Settings is { IsEnabled: true, TruePeakLimiterEnabled: true } ? _limiter?.DelayFrames ?? 0 : 0;
    internal int TailFrames
    {
        get
        {
            var target = Volatile.Read(ref _target);
            int convolutionTail = Math.Max(target.Filter?.TailFrames ?? 0,
                Math.Max(_renderFilter?.TailFrames ?? 0, _oldFilter?.TailFrames ?? 0));
            // 音乐厅混响接收卷积的尾音，排空时间按串联累加。
            return convolutionTail + (target.Hall?.TailFrames ?? 0);
        }
    }
    private bool _disposed, _attempted, _standby;
    private int _resetVersion, _renderResetVersion;
    private double _gain = 1, _gainStep;
    private int _gainFrames;
    private double _balance, _width = 1, _crossfeed, _swap, _mono;
    private double _lowLeft, _lowRight;
    private readonly DynamicsProcessor _dynamics;

    internal PcmEffects(int rate, int channels)
    {
        _rate = rate; _channels = channels;
        _dryConvolution = new double[512 * channels]; _oldConvolution = new double[_dryConvolution.Length];
        _dynamics = new(rate, channels);
        _lowPassAlpha = 1 - Math.Exp(-2 * Math.PI * 700 / rate);
        _parameterStep = 1.0 / Math.Max(1, rate / 50);
    }

    internal void SetFile(string path, int dsdRate, int dsdGain, PlaybackSource? source = null, uint channelMask = 0,
        AudioSampleRange? sampleRange = null)
    {
        _channelMask = channelMask;
        _path = path; _dsdRate = dsdRate; _dsdGain = dsdGain; _source = source;
        _sampleRange = sampleRange;
    }

    internal void Configure(DspSettings settings)
    {
        lock (_control)
        {
            if (_disposed) return;
            _standby = false;
            // 控制线程先准备完整实例，再发布启用快照；默认旁路不创建前瞻缓冲。
            if (settings.IsEnabled && settings.TruePeakLimiterEnabled && _limiter == null && _channels is >= 1 and <= 8)
                Volatile.Write(ref _limiter, new TruePeakLimiter(_rate, _channels));
            _hall = settings is { IsEnabled: true, ConcertHallEnabled: true }
                && _channels is 1 or 2 && _rate is >= 8000 and <= 768000
                ? _hall ?? new ConcertHallReverb(_rate, _channels)
                : null;
            _settings = settings;
            ConfigureConvolution();
            if (!settings.IsEnabled || !settings.NormalizeLoudness)
            {
                _scan?.Cancel();
                _scan = null;
                _attempted = false;
                _status = LoudnessStatus.Off;
            }
            else if (_measurement != null) _status = LoudnessStatus.Applied;
            else if (_channels is < 1 or > 8 || _rate < 8000 || string.IsNullOrEmpty(_path))
                _status = LoudnessStatus.Unavailable;
            else if (!_attempted)
            {
                _attempted = true;
                _status = LoudnessStatus.Analyzing;
                var scan = new CancellationTokenSource();
                _scan = scan;
                _ = AnalyzeAsync(scan);
            }
            Publish();
        }
        StateChanged?.Invoke();
    }

    internal bool ConfigureStandby(PcmEffects active)
    {
        lock (active._control)
        {
            if (active._disposed || !active.IsPrepared) return false;
            lock (_control)
            {
                if (_disposed) return false;
                _standby = true;
                _settings = active._settings;
                if (_settings is { IsEnabled: true, TruePeakLimiterEnabled: true } && active._limiter != null)
                    Volatile.Write(ref _limiter, _limiter ?? new TruePeakLimiter(_rate, _channels));
                // Only input gain is used before handoff. The outgoing session keeps exclusive access to
                // the convolution and reverb histories until the renderer promotes this session.
                _hall = active._hall;
                _filter = active._filter;
                _convolutionStatus = active._convolutionStatus;
                _impulsePath = active._impulsePath;
                _curveKey = active._curveKey;
                _autoHeadroom = active._autoHeadroom;
                _requiresSpectrum = active._requiresSpectrum;
                _autoGainDb = active._autoGainDb;
                _spectra = active._spectra;
                _prepared = active._prepared;
                _preampDb = active._preampDb;
                PublishTarget();
                return true;
            }
        }
    }

    /// <summary>仅在旧输出已停止、新输出尚未启动时调用，禁止旧设备曲线和尾音进入新设备。</summary>
    internal void ResetForOutput(DspSettings? next = null)
    {
        lock (_control)
        {
            bool curve = next != null && CorrectionCurve.UsesCurve(next);
            if (next != null && _filter != null
                && _curveKey == (curve ? next.CurvePoints : null)
                && _impulsePath == (curve ? null : next.ImpulsePath)
                && _autoHeadroom == (!next.AutoPreamp.HasValue && curve && next.AutoConvolutionHeadroom)
                && _requiresSpectrum == (next.AutoPreamp == true || !next.AutoPreamp.HasValue && curve && next.AutoConvolutionHeadroom))
            {
                _filter.Reset();
                ResetRenderState();
                return;
            }
            _prepareCancellation?.Cancel();
            ++_impulseVersion;
            _impulsePath = _curveKey = null;
            _filter = _renderFilter = _oldFilter = null;
            _spectra = null;
            _prepared = null;
            _autoGainDb = 0;
            ResetRenderState();
        }
    }

    private void ConfigureConvolution()
    {
        if (!_settings.IsEnabled || !_settings.ConvolutionEnabled)
        {
            _prepareCancellation?.Cancel();
            _prepareCancellation?.Dispose();
            _prepareCancellation = null;
            ++_impulseVersion;
            _filter = null;
            _spectra = null;
            _prepared = null;
            _impulsePath = _curveKey = null;
            _autoGainDb = 0;
            _convolutionStatus = ConvolutionStatus.Off;
            // 渲染历史由音频线程淡出或在总开关代数变更后退休。
            return;
        }
        bool curve = CorrectionCurve.UsesCurve(_settings);
        string? curveKey = curve ? _settings.CurvePoints : null;
        string? path = curve ? null : _settings.ImpulsePath;
        bool autoHeadroom = !_settings.AutoPreamp.HasValue && curve && _settings.AutoConvolutionHeadroom;
        bool requiresSpectrum = _settings.AutoPreamp == true || autoHeadroom;
        if (_impulsePath == path && _curveKey == curveKey && _autoHeadroom == autoHeadroom && _requiresSpectrum == requiresSpectrum) return;
        _impulsePath = path; _curveKey = curveKey; _autoHeadroom = autoHeadroom;
        _requiresSpectrum = requiresSpectrum;
        _prepareCancellation?.Cancel();
        _prepareCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _prepareCancellation = cancellation;
        var token = cancellation.Token;
        int version = ++_impulseVersion;
        _convolutionStatus = ConvolutionStatus.Off;
        if (!curve && string.IsNullOrEmpty(path)) { _filter = null; _spectra = null; _prepared = null; _autoGainDb = 0; return; }
        if (_channels is < 1 or > 8) { _filter = null; _convolutionStatus = ConvolutionStatus.Unsupported; return; }
        _convolutionStatus = ConvolutionStatus.Loading;
        var settings = _settings;
        _ = Task.Run(() =>
        {
            ConvolutionFilter? filter = null;
            double autoGain = 0;
            System.Numerics.Complex[][]? spectra = null;
            PreparedCorrectionCache.Prepared? prepared = null;
            try
            {
                prepared = PreparedCorrectionCache.Get(settings, _rate, _channels, token, _channelMask);
                spectra = prepared.Spectra;
                if (autoHeadroom) autoGain = prepared.AutoGainDb;
                token.ThrowIfCancellationRequested();
                filter = new ConvolutionFilter(prepared.Coefficients);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Console.WriteLine($"[convolution] IR load failed: {ex.Message}"); }
            lock (_control)
            {
                if (_disposed || version != _impulseVersion) return;
                _filter = filter;
                _spectra = filter != null ? spectra : null;
                _prepared = filter != null ? prepared : null;
                _autoGainDb = autoGain;
                _convolutionStatus = filter != null ? ConvolutionStatus.Active : ConvolutionStatus.Failed;
                Publish();
            }
            StateChanged?.Invoke();
        });
    }

    private async Task AnalyzeAsync(CancellationTokenSource scan)
    {
        LoudnessMeasurement? result = null;
        bool failed = false, changed = false;
        try
        {
            result = await LoudnessScanner.ScanAsync(_path!, _rate, _channels, _dsdRate, _dsdGain, scan.Token, source: _source,
                channelMask: _channelMask, sampleRange: _sampleRange).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { failed = true; Console.WriteLine($"[loudness] analysis failed: {ex.Message}"); }
        lock (_control)
        {
            if (!_disposed && ReferenceEquals(_scan, scan) && !scan.IsCancellationRequested)
            {
                _measurement = result;
                _status = result != null ? LoudnessStatus.Applied : failed ? LoudnessStatus.Failed : LoudnessStatus.Unavailable;
                _scan = null;
                Publish();
                changed = true;
            }
        }
        scan.Dispose();
        if (changed) StateChanged?.Invoke();
    }

    private void Publish()
    {
        PublishTarget();
        int version = ++_preampVersion;
        _preampCancellation?.Cancel(); _preampCancellation?.Dispose(); _preampCancellation = null;
        if (_standby || !_settings.IsEnabled || _settings.AutoPreamp != true) return;
        _preampCancellation = new CancellationTokenSource();
        var cancellation = _preampCancellation.Token;
        var eq = _channels <= 2 ? _equalizer : [];
        var spectra = _settings.ConvolutionEnabled ? _spectra : null;
        _ = Task.Run(() =>
        {
            double gain;
            try { gain = ResponseMath.AutoPreampDb(eq, spectra, _rate, cancellation); }
            catch (OperationCanceledException) { return; }
            lock (_control)
            {
                if (_disposed || version != _preampVersion) return;
                _preampDb = gain;
                PublishTarget();
            }
            StateChanged?.Invoke();
        });
    }

    private void PublishTarget()
    {
        double normalization = NormalizationGainDb;
        if (_settings.IsEnabled && _settings.NormalizeLoudness && _measurement != null)
        {
            normalization = _measurement.GainDb(_settings.TargetLufs, _settings.TruePeakCeilingDb);
            _status = normalization < _settings.TargetLufs - _measurement.IntegratedLufs - 0.01
                ? LoudnessStatus.PeakLimited : LoudnessStatus.Applied;
        }
        Volatile.Write(ref _target, new Target(_settings, _settings.IsEnabled
            ? Math.Pow(10, (normalization + (_settings.AutoPreamp == true ? _preampDb : _settings.HeadroomDb)) / 20) : 1,
            _settings.IsEnabled && _settings.ConvolutionEnabled ? _filter : null, _settings.AutoPreamp.HasValue ? 1 : Math.Pow(10, (_settings.ConvolutionTrimDb + _autoGainDb) / 20),
            1 - Math.Exp(-2 * Math.PI * Math.Min(_settings.CrossfeedCutoffHz, _rate * 0.45) / _rate), _convolutionStatus, _hall));
    }

    /// <summary>
    /// 未知本地文件响度采用固定保守衰减；网络源先以中性增益播放，后台分析完成后再平滑归一化。
    /// 网络读取可能很慢，不能让首次播放一直保持人为的低音量。
    /// </summary>
    private double NormalizationGainDb => !_settings.IsEnabled || !_settings.NormalizeLoudness
        ? 0
        : _measurement?.GainDb(_settings.TargetLufs, _settings.TruePeakCeilingDb)
            ?? (_source?.Kind == PlaybackSourceKind.Http ? 0 : Math.Min(-12, _settings.TargetLufs + 6));

    internal DspState GetState(byte kind, bool eq)
    {
        lock (_control)
            return new(kind, eq, _channels, _status,
                NormalizationGainDb,
                _measurement?.IntegratedLufs ?? double.NaN, _settings.IsEnabled,
                !_settings.IsEnabled || !_settings.ConvolutionEnabled ? ConvolutionStatus.Off : _convolutionStatus, _rate);
    }

    /// <summary>seek 仅投递代数，滤波历史由渲染线程在下一块清空。</summary>
    internal void RequestReset() => Interlocked.Increment(ref _resetVersion);

    /// <summary>仅在输出渲染屏障内调用。暂停时直接释放已关闭的滤波和混响历史。</summary>
    internal void RetireInactiveEffects()
    {
        var target = Volatile.Read(ref _target);
        if (target.Hall == null) _renderHall = _renderHallTarget = null;
        if (target.Settings is { IsEnabled: true, ConvolutionEnabled: true }) return;
        _renderTarget = null;
        _renderFilter = _oldFilter = null;
        _continuedFilter = _continuedTargetFilter = null;
        _convolutionMix = 0;
    }

    /// <summary>仅由渲染线程或停机屏障内调用；总开关旁路时释放渲染工作区。</summary>
    internal void ResetRenderState(bool releaseEffects = false)
    {
        _continuedFilter = _continuedTargetFilter = null;
        _dynamics.Reset();
        _renderHall?.Reset();
        if (releaseEffects) _renderHall = _renderHallTarget = null;
        _limiter?.Reset(); _limiterActive = false;
        _renderTarget = null;
        if (releaseEffects) _renderFilter = null;
        else _renderFilter?.Reset();
        _oldFilter = null;
        _convolutionMix = 0;
        _gainFrames = 0;
        _gain = 1;
        _gainStep = _lowLeft = _lowRight = 0;
    }

    /// <summary>控制线程在取得 gapless 渲染快照后收敛目标所有权，不修改在用滤波历史。</summary>
    internal void CompleteContinuation()
    {
        lock (_control)
        {
            var expected = Volatile.Read(ref _continuedTargetFilter);
            var continued = Volatile.Read(ref _continuedFilter);
            if (_disposed || expected == null || continued == null || !ReferenceEquals(_filter, expected)) return;
            _filter = continued;
            PublishTarget();
            // 下一音频块以已转移实例为目标，自然清除映射并释放未使用的新工作区。
        }
    }

    /// <summary>跨无缝播放边界转移渲染历史，并保留各曲目自身的响度目标。
    /// 仅由音频线程在停止渲染前一会话后调用。</summary>
    internal void ContinueFrom(PcmEffects previous, bool preserveInputGain = false)
    {
        if (!preserveInputGain)
        {
            _renderTarget = previous._renderTarget;
            _gain = previous._gain;
        }
        _balance = previous._balance;
        _width = previous._width;
        _crossfeed = previous._crossfeed;
        _swap = previous._swap;
        _mono = previous._mono;
        _lowLeft = previous._lowLeft;
        _lowRight = previous._lowRight;
        _dynamics.ContinueFrom(previous._dynamics);
        _lowPassAlpha = previous._lowPassAlpha;
        if (_limiter != null && previous._limiter != null) _limiter.ContinueFrom(previous._limiter);
        _limiterActive = previous._limiterActive;
        var target = Volatile.Read(ref _target);
        if (target.Hall != null && previous._renderHallTarget != null && previous._renderHall != null
            && ReferenceEquals(previous._renderHallTarget, Volatile.Read(ref previous._target).Hall))
        {
            _renderHallTarget = target.Hall;
            _renderHall = previous._renderHall;
            previous._renderHall = previous._renderHallTarget = null;
        }
        // 只复用完全相同的滤波器，通过转移独占渲染所有权来保留状态，
        // 无需复制历史；缓存曲线比较引用，文件脉冲响应比较系数。
        if (target.Filter != null && previous._renderFilter is { } filter
            && (ReferenceEquals(target.Filter, filter) || target.Filter.HasSameCoefficients(filter)))
        {
            _continuedTargetFilter = target.Filter;
            _continuedFilter = _renderFilter = filter;
            _convolutionMix = previous._convolutionMix;
            _convolutionGain = previous._convolutionGain;
            _oldFilter = previous._oldFilter;
            _oldMix = previous._oldMix;
            _oldGain = previous._oldGain;
        }
    }

    internal void ApplyDynamics(Span<double> samples, int frames) =>
        _dynamics.Process(samples, frames, Volatile.Read(ref _target).Settings);

    /// <summary>先施加固定响度增益和前置衰减；.NET 11 Span 热路径无锁、无分配。</summary>
    internal void ApplyInput(Span<double> samples, int frames)
    {
        var target = Volatile.Read(ref _target);
        if (!ReferenceEquals(target, _renderTarget))
        {
            if (_renderTarget == null)
            {
                _gain = target.Gain;
                _balance = target.Settings.Balance; _width = target.Settings.StereoWidth;
                _crossfeed = target.Settings.Crossfeed; _mono = target.Settings.Mono ? 1 : 0;
                _swap = target.Settings.SwapChannels ? 1 : 0;
            }
            _renderTarget = target;
            // 降低增益在 50ms 内完成，抬升用 1s，避免分析完成时突然变响。
            // .NET 11 渲染路径只更新标量，不分配、不锁定、不跟踪短时响度。
            _gainFrames = Math.Max(1, target.Gain < _gain ? _rate / 20 : _rate);
            _gainStep = (target.Gain - _gain) / _gainFrames;
        }
        int reset = Volatile.Read(ref _resetVersion);
        if (reset != _renderResetVersion)
        {
            _lowLeft = _lowRight = 0;
            _renderFilter?.Reset();
            _oldFilter = null;
            _renderHall?.Reset();
            _renderResetVersion = reset;
        }
        if (_gain == target.Gain)
        {
            _gainFrames = 0;
            if (_gain == 1) return;
        }
        for (int frame = 0; frame < frames; frame++)
        {
            if (_gainFrames > 0)
            {
                _gain += _gainStep;
                if (--_gainFrames == 0) _gain = target.Gain;
            }
            for (int ch = 0; ch < _channels; ch++) samples[frame * _channels + ch] *= _gain;
        }
    }

    internal void ApplyConcertHall(Span<double> samples, int frames)
    {
        var hall = _renderTarget?.Hall;
        if (hall != null && !ReferenceEquals(hall, _renderHallTarget))
            _renderHall = hall;
        _renderHallTarget = hall;
        if (_renderHall?.Process(samples, frames, hall != null) == false)
            _renderHall = null;
    }

    /// <summary>处理双声道空间设置；其他声道布局明确直通。</summary>
    internal void ApplyStereo(Span<double> samples, int frames)
    {
        if (_channels != 2 || _renderTarget == null) return;
        DspSettings settings = _renderTarget.Settings;
        if (settings.Balance == 0 && settings.StereoWidth == 1 && settings.Crossfeed == 0
            && !settings.Mono && !settings.SwapChannels && _balance == 0 && _width == 1
            && _crossfeed == 0 && _mono == 0 && _swap == 0)
        {
            _lowLeft = _lowRight = 0;
            return;
        }
        for (int frame = 0; frame < frames; frame++)
        {
            _lowPassAlpha += (_renderTarget.CrossfeedAlpha - _lowPassAlpha) * _parameterStep;
            _balance = Move(_balance, settings.Balance);
            _width = Move(_width, settings.StereoWidth);
            _crossfeed = Move(_crossfeed, settings.Crossfeed);
            _swap = Move(_swap, settings.SwapChannels ? 1 : 0);
            _mono = Move(_mono, settings.Mono ? 1 : 0);
            int offset = frame * 2;
            double left = samples[offset], right = samples[offset + 1];
            double swappedLeft = left + (right - left) * _swap;
            right += (left - right) * _swap;
            left = swappedLeft;
            double middle = (left + right) * 0.5;
            double side = (left - right) * 0.5 * _width * (1 - _mono);
            // 扩宽时预留峰值余量；原始宽度下增益精确为 1。
            double widthScale = 1 / Math.Max(1, _width);
            left = (middle + side) * widthScale;
            right = (middle - side) * widthScale;
            _lowLeft += _lowPassAlpha * (left - _lowLeft);
            _lowRight += _lowPassAlpha * (right - _lowRight);
            double crossfeedScale = 1 / (1 + _crossfeed);
            double outputLeft = (left + _crossfeed * _lowRight) * crossfeedScale;
            double outputRight = (right + _crossfeed * _lowLeft) * crossfeedScale;
            samples[offset] = outputLeft * (1 - Math.Max(0, _balance));
            samples[offset + 1] = outputRight * (1 + Math.Min(0, _balance));
        }
    }

    /// <summary>最终音量之后执行保护限幅；未启用时完全直通。</summary>
    internal void ApplyFinal(Span<double> samples, int frames)
    {
        var settings = Volatile.Read(ref _target).Settings;
        var limiter = Volatile.Read(ref _limiter);
        if (settings.IsEnabled && settings.TruePeakLimiterEnabled && limiter != null)
        {
            limiter.Process(samples, frames, settings.TruePeakCeilingDb);
            _limiterActive = true;
        }
        else if (_limiterActive) { limiter?.Reset(); _limiterActive = false; }
    }

    internal void ApplyConvolution(Span<double> samples, int frames)
    {
        var filter = _renderTarget?.Filter;
        if (_continuedTargetFilter != null)
        {
            if (ReferenceEquals(filter, _continuedTargetFilter)) filter = _continuedFilter;
            else _continuedFilter = _continuedTargetFilter = null;
        }
        if (!ReferenceEquals(filter, _renderFilter))
        {
            _oldFilter = _renderFilter;
            _oldMix = _convolutionMix;
            _oldGain = _convolutionGain;
            _renderFilter = filter;
            filter?.Reset();
            _convolutionMix = 0;
            _convolutionGain = _renderTarget?.ConvolutionGain ?? 1;
        }
        if (filter == null && _oldFilter == null) return;
        double gain = _renderTarget?.ConvolutionGain ?? 1;
        for (int offset = 0; offset < frames; offset += 512)
        {
            int count = Math.Min(512, frames - offset);
            var block = samples.Slice(offset * _channels, count * _channels);
            if (_oldFilter != null)
            {
                block.CopyTo(_dryConvolution);
                block.CopyTo(_oldConvolution);
            }
            filter?.Process(block, count, gain, ref _convolutionMix, ref _convolutionGain, _parameterStep);
            if (_oldFilter != null)
            {
                _oldFilter.Process(_oldConvolution, count, _oldGain, ref _oldMix, ref _oldGain, _parameterStep, false);
                for (int i = 0; i < block.Length; i++) block[i] += _oldConvolution[i] - _dryConvolution[i];
                if (_oldMix == 0) _oldFilter = null;
            }
        }
    }

    private double Move(double current, double target) => current < target
        ? Math.Min(target, current + _parameterStep) : Math.Max(target, current - _parameterStep);

    public void Dispose()
    {
        lock (_control)
        {
            _disposed = true;
            _preampCancellation?.Cancel(); _preampCancellation?.Dispose(); _preampCancellation = null;
            _prepareCancellation?.Cancel();
            _prepareCancellation?.Dispose();
            _prepareCancellation = null;
            _scan?.Cancel();
            _scan = null;
        }
    }
}

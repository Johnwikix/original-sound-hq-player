using BassPlayerIpc.Shared;

namespace AudioPlayer.Playback;

public sealed partial class PlaybackEngine
{
    private const double GaplessLeadTimeMs = 10_000;
    private GaplessSource? _gaplessSource;
    private GaplessPreloader? _gaplessPreloader;
    private long _currentGaplessToken;
    private long _committedGaplessEpoch, _committedGaplessPositionMs;
    private long _cancelledGaplessEpoch, _cancelledGaplessToken;
    private GaplessPlan? _committedGaplessRequest, _lastManualTransition;
    private bool _gaplessStopping, _manualTransitionPending;

    private double EffectivePlaybackRate => _dspSettings is { IsEnabled: true } dsp ? dsp.PlaybackRate : 1;

    private IRenderSource OutputSource(Session session)
    {
        if (session.Kind != RenderKind.Pcm) return session;
        if (_gaplessSource?.Current != session)
        {
            CancelGapless();
            _gaplessSource = new(session);
        }
        return _gaplessSource;
    }

    // 加锁顺序为流锁后渲染锁，不能反向；分离操作等待在途拼接完成，
    // 必须先接管再使计划失效，确保已提交曲目的身份保持不变。
    private void CancelGapless()
    {
        var cancelled = _gaplessSource?.Cancel();
        AdoptGapless();
        _manualTransitionPending = false;
        _gaplessPreloader?.Cancel();
        if (cancelled?.HasStandbyBuffer == true) cancelled.CancelAndReleaseBuffers();
        RetireGaplessSession(cancelled);
    }

    public void SynchronizeGapless()
    {
        lock (_streamLock) AdoptGapless();
    }

    public (long Token, long Epoch) GetGaplessIdentity()
    {
        lock (_streamLock)
        {
            AdoptGapless();
            return (_currentGaplessToken, _session?.TimelineEpoch ?? 0);
        }
    }

    private void AdoptGapless()
    {
        // Current is published by the renderer. Only a changed session needs the token/ownership barrier.
        if (_gaplessSource is not { } source || source.Current == _session) return;
        var rendered = source.Snapshot();
        if (rendered.Current == _session || rendered.CompletedToken == 0) return;
        var old = _session;
        var request = _gaplessPreloader?.Request;
        rendered.Current.Effects?.CompleteContinuation();
        bool boundedStandby = rendered.Current.HasStandbyBuffer;
        if (boundedStandby)
        {
            old?.CancelAndReleaseBuffers();
            rendered.Current.ActivateStandbyBuffer();
        }
        SetSession(rendered.Current);
        if (boundedStandby) rendered.Current.ConfigureDsp(ResolveDsp(_output?.DeviceId));
        if (request != null && request.Token == rendered.CompletedToken)
        {
            AdoptStreamHandoff(request);
            _requestedInput = _activeInput = request.Input;
            _hasPendingInput = false;
            _currentGaplessToken = request.Token;
            _activePlaybackId = _requestedPlaybackId = request.Token;
            _committedGaplessEpoch = rendered.Current.TimelineEpoch;
            _committedGaplessRequest = request;
            _lastProgressSeekId = 0;
            _committedGaplessPositionMs = GetTimeProgress().currentMs;
            _ipc?.GaplessTransition(request.Token, _committedGaplessEpoch, _committedGaplessPositionMs);
        }
        _manualTransitionPending = false;
        _lastManualTransition = null;
        _gaplessPreloader?.Cancel();
        RetireGaplessSession(old);
    }

    private void RetireGaplessSession(Session? session)
    {
        if (session == null) return;
        if (_gaplessPreloader != null) _gaplessPreloader.Retire(session);
        else session.Dispose();
    }

    public void QueueNext(GaplessRequest request) => TryQueueNext(request);

    // 确认响应接受的是轻量计划，解码器尚未打开。
    public bool TryQueueNext(GaplessRequest request) => TryQueueNext(request, out _);

    internal bool TryQueueNext(GaplessRequest request, out (long Token, long Epoch, long PositionMs) receipt)
    {
        lock (_streamLock)
        {
            AdoptGapless();
            if (!TryQueueNextLocked(request))
            {
                receipt = default;
                return false;
            }
            AdoptGapless();
            long epoch = _session?.TimelineEpoch ?? 0;
            long position = epoch == _committedGaplessEpoch ? _committedGaplessPositionMs : 0;
            receipt = (_currentGaplessToken, epoch, position);
            return true;
        }
    }

    private bool TryQueueNextLocked(GaplessPlan request)
    {
        if (Volatile.Read(ref _disposed) != 0 || _gaplessStopping) return false;
        if (request.Path.Length == 0)
        {
            CancelQueuedThrough(request.Epoch, request.Token);
            return true;
        }
        if (request.Epoch != _session?.TimelineEpoch || IsCancelledPlan(request) || Volatile.Read(ref _fadeBusy) != 0) return false;
        if (_gaplessPreloader?.Request is { } pending && pending.Epoch == request.Epoch)
        {
            if (request.Token < pending.Token) return false;
            if (request.Token == pending.Token)
                return SameTransition(pending, request) && pending.PreserveAlbumBoundary == request.PreserveAlbumBoundary;
        }
        if (_manualTransitionPending || !CanPrepareGaplessTarget(request)) return false;
        CancelGapless();
        if (request.Epoch != _session?.TimelineEpoch || !IsPlaying || _dspSettings?.GaplessPlayback != true
            || _session is not { Kind: RenderKind.Pcm } || _gaplessSource == null) return false;
        _gaplessPreloader ??= new(_streamLock, OpenGaplessSession, PublishGaplessSession);
        _gaplessPreloader.SetPlan(request);
        PrepareGaplessIfDue();
        return true;
    }

    private void CancelQueuedThrough(long epoch, long token)
    {
        if (epoch == 0)
        {
            CancelGapless();
            return;
        }
        if (epoch != _session?.TimelineEpoch) return;
        if (token > 0)
        {
            if (_cancelledGaplessEpoch != epoch) _cancelledGaplessToken = 0;
            _cancelledGaplessEpoch = epoch;
            _cancelledGaplessToken = Math.Max(_cancelledGaplessToken, token);
        }
        if (_gaplessPreloader?.Request is { } pending && pending.Epoch == epoch && (token == 0 || pending.Token <= token))
            CancelGapless();
    }

    private bool IsCancelledPlan(GaplessPlan plan) =>
        plan.Epoch == _cancelledGaplessEpoch && plan.Token <= _cancelledGaplessToken;

    public TransitionNowStatus TryTransitionNow(GaplessRequest request)
    {
        lock (_streamLock)
        {
            AdoptGapless();
            return TryTransitionNowLocked(request);
        }
    }

    public TransitionNowStatus GetTransitionNowStatus(long originEpoch, long token) =>
        GetTransitionNowStatus(originEpoch, token, Guid.Empty);

    private TransitionNowStatus GetTransitionNowStatus(long originEpoch, long token, Guid streamSessionId)
    {
        if (originEpoch <= 0 || token <= 0) return TransitionNowStatus.Unavailable;
        lock (_streamLock)
        {
            AdoptGapless();
            if (_committedGaplessRequest is { } committed && committed.Epoch == originEpoch && committed.Token == token
                && committed.StreamSessionId == streamSessionId
                && HasCommittedTransition(committed)) return TransitionNowStatus.Committed;
            if (_manualTransitionPending && _lastManualTransition is { } active && active.Epoch == originEpoch && active.Token == token
                && active.StreamSessionId == streamSessionId)
                return TryTransitionNowLocked(active);
            return TransitionNowStatus.Unavailable;
        }
    }

    private TransitionNowStatus TryTransitionNowLocked(GaplessPlan request)
    {
        if (HasCommittedTransition(request)) return TransitionNowStatus.Committed;

        bool sameManual = SameTransition(_lastManualTransition, request);
        if (Volatile.Read(ref _disposed) != 0 || _gaplessStopping || !IsPlaying || Volatile.Read(ref _fadeBusy) != 0
            || _output is not { IsFailed: false } || IsCancelledPlan(request)
            || _session is not { Kind: RenderKind.Pcm, DecodeFailure: null } current || request.Epoch != current.TimelineEpoch
            || _gaplessSource is not { } source || request.Token <= 0 || !CanPrepareGaplessTarget(request)
            || _dspSettings is not { GaplessPlayback: true, TransitionStyle: TrackTransitionStyle.Crossfade or TrackTransitionStyle.Smart } settings)
            return sameManual && _manualTransitionPending ? CancelManualTransition(request) : TransitionNowStatus.Unavailable;

        // Tokens increase within the host. A late poll must never resurrect a replaced or cancelled attempt.
        if (_lastManualTransition is { } last && last.Epoch == request.Epoch && last.Token >= request.Token)
        {
            if (!_manualTransitionPending || !sameManual) return TransitionNowStatus.Unavailable;
        }
        else
        {
            var plan = _gaplessPreloader?.Request;
            if (plan is not null && plan.Epoch == request.Epoch && plan.Token > request.Token) return TransitionNowStatus.Unavailable;
            if (plan?.Token == request.Token && !SameTransition(plan, request)) return TransitionNowStatus.Unavailable;
            if (!SameTransition(plan, request) || _gaplessPreloader!.State == GaplessPreparationState.Failed)
            {
                CancelGapless();
                if (HasCommittedTransition(request)) return TransitionNowStatus.Committed;
                if (_session != current || current.TimelineEpoch != request.Epoch) return TransitionNowStatus.Unavailable;
                _gaplessPreloader ??= new(_streamLock, OpenGaplessSession, PublishGaplessSession);
                _gaplessPreloader.SetPlan(request);
            }
            _lastManualTransition = request;
            _manualTransitionPending = true;
        }

        var preloader = _gaplessPreloader!;
        switch (preloader.State)
        {
            case GaplessPreparationState.Waiting:
                StartGaplessPreparation(preloader, preloader.Request!, current, source);
                return TransitionNowStatus.Preparing;
            case GaplessPreparationState.Preparing:
                return TransitionNowStatus.Preparing;
            case GaplessPreparationState.Ready:
                var status = source.RequestTransitionNow(request.Epoch, request.Token, settings.TransitionStyle, settings.CrossfadeMilliseconds);
                if (status != TransitionNowStatus.Unavailable) return status;
                break;
        }
        return CancelManualTransition(request);
    }

    private static bool SameTransition(GaplessPlan? plan, GaplessPlan request) =>
        plan != null && plan.Epoch == request.Epoch && plan.Token == request.Token && plan.Input == request.Input
        && plan.StreamSessionId == request.StreamSessionId && plan.RemoteSource?.ResourceId == request.RemoteSource?.ResourceId;

    private bool CanPrepareGaplessTarget(GaplessPlan request)
    {
        if (_streamSlots.Count > (_currentStream == Guid.Empty ? 0 : 1)) return false;
        if (request.RemoteSource is { } remote)
            return !_streamSlots.ContainsKey(request.StreamSessionId) && StreamingKind(remote) == RenderKind.Pcm;
        // A ranged target is PCM. Normal playback may need Atmos probing for an entire local file.
        return (!ExperimentalAtmosPassthrough || request.SampleRange.HasValue) && Path.IsPathFullyQualified(request.Path);
    }

    private bool HasCommittedTransition(GaplessPlan request) =>
        request.Token == _currentGaplessToken && _session?.TimelineEpoch == _committedGaplessEpoch
        && SameTransition(_committedGaplessRequest, request);

    private TransitionNowStatus CancelManualTransition(GaplessPlan request)
    {
        CancelGapless();
        return HasCommittedTransition(request) ? TransitionNowStatus.Committed : TransitionNowStatus.Unavailable;
    }

    // 由现有控制看门狗调用；窗口外不探测文件，也不产生额外分配。
    private void PrepareGaplessIfDue()
    {
        lock (_streamLock)
        {
            AdoptGapless();
            if (_gaplessPreloader?.State == GaplessPreparationState.Ready && _gaplessSource?.HasFailedPending == true)
                CancelGapless();
            if (Volatile.Read(ref _disposed) != 0 || _gaplessStopping || !IsPlaying || _dspSettings?.GaplessPlayback != true
                || _gaplessPreloader is not { State: GaplessPreparationState.Waiting, Request: { } request } preloader
                || _session is not { Kind: RenderKind.Pcm } current || _gaplessSource is not { } source) return;
            if (request.Epoch != current.TimelineEpoch) { CancelGapless(); return; }
            var (position, duration) = GetTimeProgress();
            if (duration <= 0 && UsesNetworkTransition(request) && !current.InputEnded) return;
            var style = ResolveTransitionStyle(request, _dspSettings);
            double leadTimeMs = GaplessLeadTimeMs;
            if (style is TrackTransitionStyle.Crossfade or TrackTransitionStyle.Smart)
            {
                leadTimeMs = Math.Max(leadTimeMs, _dspSettings.CrossfadeMilliseconds + 3000);
                position = current.CurrentMs;
            }
            if (duration > 0 && (duration - position) / current.PlaybackRate > leadTimeMs) return;
            StartGaplessPreparation(preloader, request, current, source);
        }
    }

    private bool UsesNetworkTransition(GaplessPlan request) => request.RemoteSource != null || _currentStream != Guid.Empty;

    private void StartGaplessPreparation(GaplessPreloader preloader, GaplessPlan request, Session current, GaplessSource source)
        => preloader.Start(new(request, current, source, DsdPcmFreq, DsdGain, Latency,
            ExperimentalSurround51 && request.RemoteSource == null, EffectivePlaybackRate, IsDopEnabled && !IsSharedMode(OutputMode),
            request.RemoteSource == null ? EffectiveEnhancement : SpectralEnhancementMode.Off,
            request.RemoteSource == null ? EnhancementMixRate() : null,
            EffectiveResampleMode, EffectiveResampleTarget, _dspSettings?.TransitionStyle == TrackTransitionStyle.Smart,
            UsesNetworkTransition(request), (_dspSettings?.CrossfadeMilliseconds ?? DspSettings.DefaultCrossfadeMilliseconds) + 250));

    private Session? OpenGaplessSession(GaplessPreparation preparation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (preparation.Request.RemoteSource == null && preparation.BitstreamEnabled && IsRawDsdContainer(preparation.Request.Path)) return null;
        // 解码器探测在此工作线程执行，包括慢速 UNC 路径上的本地文件。
        return Session.Open(this, preparation.Request.Path, RenderKind.Pcm,
            preparation.DsdRate, preparation.DsdGain, preparation.Latency,
            maxChannels: preparation.Request.RemoteSource != null || preparation.Current.Channels <= 2 ? 2 : null,
            experimentalSurround51: preparation.Surround, source: preparation.Request.RemoteSource, cancellationToken: token,
            playbackRate: preparation.PlaybackRate, enhancement: preparation.Enhancement,
            enhancementDeviceRate: preparation.EnhancementDeviceRate, resampleMode: preparation.ResampleMode,
            resampleTargetRate: preparation.ResampleTargetRate, measureTransitionIntro: preparation.MeasureTransitionIntro,
            requiredPcmFormat: preparation.Current, sampleRange: preparation.Request.SampleRange,
            standbyMilliseconds: preparation.NetworkTransition ? preparation.StandbyMilliseconds : 0);
    }

    // 由预加载器在流锁内调用，避免渲染或释放与所有权转移发生竞争。
    private bool PublishGaplessSession(GaplessPreparation preparation, Session next)
    {
        if (Volatile.Read(ref _disposed) != 0 || _session != preparation.Current
            || _gaplessSource != preparation.Source || !CanPrepareGaplessTarget(preparation.Request)) return false;
        if (preparation.NetworkTransition)
        {
            if (!next.ConfigureStandbyDsp(preparation.Current)) return false;
        }
        else next.ConfigureDsp(ResolveDsp(_output?.DeviceId));
        next.Eq.Configure(next.SampleRate, IsEqualizerEnabled, EqGains, EqQ);
        var style = _manualTransitionPending ? _dspSettings?.TransitionStyle ?? TrackTransitionStyle.Gapless
            : ResolveTransitionStyle(preparation.Request, _dspSettings);
        if (_manualTransitionPending && style == TrackTransitionStyle.Gapless) return false;
        return preparation.Source.Queue(next, preparation.Request.Token, style,
            _dspSettings?.CrossfadeMilliseconds ?? DspSettings.DefaultCrossfadeMilliseconds, _manualTransitionPending);
    }

    private TrackTransitionStyle ResolveTransitionStyle(GaplessPlan request, DspSettings? settings)
    {
        if (request.PreserveAlbumBoundary && _activeInput is { } active && active.IsImmediatelyFollowedBy(request.Input))
            return TrackTransitionStyle.Gapless;
        return settings?.TransitionStyle switch
        {
            TrackTransitionStyle.Crossfade => TrackTransitionStyle.Crossfade,
            TrackTransitionStyle.Smart when !request.PreserveAlbumBoundary => TrackTransitionStyle.Smart,
            _ => TrackTransitionStyle.Gapless,
        };
    }

    // 相对于渲染边界的拼接操作，原子地快照两个借用引用。
    // 在渲染锁外发布目标时，由流锁防止对象被释放。
    private void ApplyDspToSessions()
    {
        var settings = ResolveDsp(_output?.DeviceId);
        if (_gaplessSource is { } source)
        {
            var rendered = source.Snapshot();
            rendered.Current.ConfigureDsp(settings);
            if (rendered.Pending is { } pending)
            {
                if (!pending.HasStandbyBuffer) pending.ConfigureDsp(settings);
                else if (!pending.ConfigureStandbyDsp(rendered.Current)) CancelGapless();
            }
        }
        else _session?.ConfigureDsp(settings);
        if (!settings.IsEnabled || !settings.ConvolutionEnabled) PreparedCorrectionCache.Clear();
        RetireInactiveEffects();
    }

    private void RetireInactiveEffects()
    {
        if (IsPlaying || _pauseFadeActive) return;
        if (_gaplessSource is { } source) source.RetireInactiveEffects();
        // 所有实际 PCM 输出均经 OutputSource 包装；无包装且无输出的会话尚未开始渲染。
        else if (_output == null) _session?.Effects?.RetireInactiveEffects();
    }

    public Task StopGaplessAsync()
    {
        lock (_streamLock)
        {
            _gaplessStopping = true;
            CancelGapless();
            return _gaplessPreloader?.StopAsync() ?? Task.CompletedTask;
        }
    }
}

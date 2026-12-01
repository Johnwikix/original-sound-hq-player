using BassPlayerIpc.Shared;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

/// <summary>远程播放控制与供数生命周期。会话身份隔离迟到状态，显式意图独立于实际缓冲状态。</summary>
public sealed partial class RemotePlaybackService(WebDavLibraryService library, RemoteAudioCache cache,
    AppViewModel state, PlaybackStatsService statistics, ILogger<RemotePlaybackService> logger)
{
    private readonly StreamingClient _client = new();
    private readonly SemaphoreSlim _switch = new(1, 1);
    private readonly SemaphoreSlim _control = new(1, 1);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sessionSlots = new(2, 2);
    private readonly SemaphoreSlim _candidateSlot = new(1, 1);
    private readonly CancellationTokenSource _candidateLifetime = new();
    private StreamSession? _session;
    private StreamSession? _candidate;
    private CancellationTokenSource? _opening;
    private Task _retiring = Task.CompletedTask;
    private Task? _shutdown;
    private long _generation, _intentVersion, _seekId, _engineEpoch;
    private long _playbackOccurrence;
    private long _failedPositionMs, _startPositionMs;
    private bool _intent = true, _active, _needsRestart, _holdFailedProgress;
    private bool _canResumeOccurrence, _resumedOccurrence;
    private ProgressSnapshot? _snapshot;
    private Music? _music;
    public event Action? Ended;
    internal event Action<ProgressSnapshot>? PlaybackCompleted;
    internal event Action<long, long, long>? TransitionCommitted;
    internal event Func<bool>? ReconcileTransition;
    public event Action<Music, ProgressSnapshot, bool>? PlaybackStarted;
    public event Action<Music, long, bool>? Failed;
    public bool IsActive { get { lock (_gate) return _active; } }
    public bool WantsPlay { get { lock (_gate) return _intent; } }
    public bool NeedsStart { get { lock (_gate) return !_active || _needsRestart; } }
    public ProgressSnapshot? GetProgress() => GetProgress(default);

    internal ProgressSnapshot? GetProgress(ProgressSnapshot engineProgress)
    {
        lock (_gate)
        {
            if (!_active && !_holdFailedProgress) return null;
            var progress = _snapshot ?? new ProgressSnapshot(0, -_generation, _failedPositionMs, 0, Stopwatch.GetTimestamp(), false);
            if (engineProgress.TransitionToken == 0 || engineProgress.Epoch != _engineEpoch) return progress;
            // The display occurrence keeps its remote identity. Only the matching mix clock comes from IPC.
            return progress with
            {
                TransitionToken = engineProgress.TransitionToken,
                TransitionEpoch = engineProgress.TransitionEpoch,
                TransitionCurrentMs = engineProgress.TransitionCurrentMs,
                TransitionTotalMs = engineProgress.TransitionTotalMs,
                TransitionPlaybackRate = engineProgress.TransitionPlaybackRate
            };
        }
    }

    internal bool IsEngineEpoch(long epoch)
    {
        lock (_gate) return _active && _engineEpoch == epoch;
    }

    public long BeginSelection(Music music, bool resumeInterrupted = false)
    {
        lock (_gate)
        {
            _resumedOccurrence = resumeInterrupted && _needsRestart && _canResumeOccurrence &&
                (ReferenceEquals(_music, music) || (music.Id > 0 && _music?.Id == music.Id));
            _engineEpoch = 0;
            _startPositionMs = _resumedOccurrence ? _failedPositionMs : 0;
            long totalMs = _snapshot?.TotalMs ?? (long)music.Duration.TotalMilliseconds;
            _music = music;
            _failedPositionMs = 0;
            _active = true;
            _needsRestart = false;
            _holdFailedProgress = false;
            _canResumeOccurrence = false;
            _intent = true;
            _intentVersion++;
            long generation = ++_generation;
            if (!_resumedOccurrence) _playbackOccurrence = generation;
            _snapshot = _startPositionMs > 0
                ? new ProgressSnapshot(0, -generation, _startPositionMs, Math.Max(0, totalMs),
                    Stopwatch.GetTimestamp(), false, PlaybackId: _playbackOccurrence) : null;
            return generation;
        }
    }
    public async Task PlayAsync(Music music, long generation, CancellationToken token)
    {
        await _switch.WaitAsync(token).ConfigureAwait(false);
        StreamSession? opened = null;
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken sessionToken = default;
        try
        {
            lock (_gate)
            {
                if (_shutdown is not null || generation != _generation) return;
                _opening = opening;
            }
            await StopSessionCoreAsync().ConfigureAwait(false);
            opening.Token.ThrowIfCancellationRequested();
            opened = await OpenSessionAsync(music, speculative: false, opening.Token).ConfigureAwait(false);
            long positionMs;
            StreamSession session;
            lock (_gate)
            {
                if (generation != _generation) return;
                if (!opened.Bridge.CanSeek && _startPositionMs > 0)
                {
                    _startPositionMs = 0;
                    _snapshot = null;
                }
                positionMs = _startPositionMs;
                opened.Generation = generation;
                session = _session = opened;
                opened = null;
            }

            sessionToken = session.Token;
            using var preparation = CancellationTokenSource.CreateLinkedTokenSource(opening.Token, sessionToken);
            var prepareToken = preparation.Token;
            var reply = await _client.PrepareAsync(session.Source, session.Id, positionMs, prepareToken).ConfigureAwait(false);
            if (!reply.Accepted) throw new WebDavException("PlaybackFailed");
            prepareToken.ThrowIfCancellationRequested();
            await SetIntentAsync(null).WaitAsync(prepareToken).ConfigureAwait(false);
            prepareToken.ThrowIfCancellationRequested();
            StartMonitoring(session, music, generation);
        }
        catch (OperationCanceledException) when (opening.IsCancellationRequested || sessionToken.IsCancellationRequested)
        {
            await StopSessionCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var failure = _session?.Bridge.SourceFailure ?? (sessionToken.CanBeCanceled
                ? new WebDavReadFailure("PlaybackFailed", false) : WebDavReadFailure.From(ex));
            await StopSessionCoreAsync().ConfigureAwait(false);
            ReportFailure(failure.Code, generation, music, failure.SourceUnavailable);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_opening, opening)) _opening = null;
            }
            if (opened is not null) await RetireSessionAsync(opened, stopEngine: false).ConfigureAwait(false);
            _switch.Release();
        }
    }

    private bool IsCurrent(long generation)
    {
        lock (_gate) return generation == _generation;
    }

    public async Task SetIntentAsync(bool? playing)
    {
        long generation;
        Music? music;
        StreamSession? session;
        lock (_gate)
        {
            if (!_active) return;
            if (playing.HasValue) { _intent = playing.Value; _intentVersion++; }
            if (_needsRestart) return;
            generation = _generation;
            music = _music;
            session = _session;
        }
        if (session is null) return;
        await _control.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                if (session.Token.IsCancellationRequested) return;
                bool intent; long version;
                lock (_gate)
                {
                    if (generation != _generation || session.Generation != generation || !ReferenceEquals(_session, session)) return;
                    intent = _intent;
                    version = _intentVersion;
                }
                var response = intent
                    ? await _client.PlayAsync(session.Id, session.Token).ConfigureAwait(false)
                    : await _client.PauseAsync(session.Id, session.Token).ConfigureAwait(false);
                if (!response.Accepted) return;
                session.Bridge.SetPlaying(intent && response.Phase == StreamPhase.Playing);
                lock (_gate) { if (version == _intentVersion) return; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (music is not null) ReportFailure("PlaybackFailed", generation, music); }
        finally { _control.Release(); }
    }
    public async Task SeekAsync(long milliseconds)
    {
        StreamSession? session;
        lock (_gate) session = _session is { } ready && ready.Generation == _generation ? ready : null;
        if (session is null || session.Token.IsCancellationRequested || !session.Bridge.CanSeek) return;
        long seekId = Interlocked.Increment(ref _seekId);
        state.BeginProgressSeek(milliseconds, seekId);
        try
        {
            var response = await _client.SeekAsync(session.Id, milliseconds, seekId, session.Token);
            if (!response.Accepted) state.CancelProgressSeek(seekId);
        }
        catch { state.CancelProgressSeek(seekId); }
    }
    private bool StartMonitoring(StreamSession session, Music music, long generation, ProgressSnapshot? confirmed = null)
    {
        lock (_gate)
        {
            if (generation != _generation || !ReferenceEquals(session, _session) || session.Retirement is not null ||
                session.Token.IsCancellationRequested) return false;
            session.Monitor = MonitorAsync(session, music, generation, confirmed);
            return true;
        }
    }

    private async Task MonitorAsync(StreamSession session, Music music, long generation, ProgressSnapshot? confirmed)
    {
        var token = session.Token;
        bool started = confirmed.HasValue;
        bool previousCanSeek = false;
        StreamPhase? previous = confirmed is { Playing: true } ? StreamPhase.Playing : null;
        long? previousDuration = confirmed?.TotalMs;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            do
            {
                // 先识别已渲染成交接的旧 ID，再处理旧来源断流或结束。
                var reply = await _client.StatusAsync(session.Id, token).ConfigureAwait(false);
                if (reply is { Accepted: true, Phase: StreamPhase.Stopped, GaplessToken: > 0, TimelineEpoch: > 0 })
                {
                    PublishRetiredTransition(generation, reply.GaplessToken, reply.TimelineEpoch, reply.PositionMs);
                    return;
                }
                if (session.Bridge.SourceFailure is { } readFailure)
                {
                    ReportFailure(readFailure.Code, generation, music, readFailure.SourceUnavailable);
                    return;
                }
                if (!reply.Accepted || reply.SessionId != session.Id) throw new WebDavException("PlaybackFailed");
                ProgressSnapshot progress;
                lock (_gate)
                {
                    if (generation != _generation) return;
                    _engineEpoch = reply.TimelineEpoch;
                    long positionMs = reply.PositionMs;
                    // 解码器失败回复可能已清掉当前位置；同一次定位内保留最后一次实际播放进度。
                    if (reply.Phase == StreamPhase.Failed && _snapshot is { } lastProgress &&
                        lastProgress.SeekId == reply.SeekId)
                        positionMs = Math.Max(positionMs, lastProgress.CurrentMs);
                    progress = new ProgressSnapshot(0, -generation, positionMs, reply.DurationMs ?? 0,
                        Stopwatch.GetTimestamp(), reply.Phase == StreamPhase.Playing, reply.SeekId,
                        double.IsFinite(reply.PlaybackRate) ? Math.Clamp(reply.PlaybackRate, 0.25, 5) : 1,
                        GaplessToken: reply.GaplessToken, PlaybackId: _playbackOccurrence);
                    _snapshot = progress;
                }
                // Opening and initial buffering can report the descriptor's hint before the decoder is ready.
                bool canSeek = reply.CanSeek && session.Bridge.CanSeek &&
                    (reply.Phase is StreamPhase.Ready or StreamPhase.Playing or StreamPhase.Paused ||
                    reply.Phase == StreamPhase.Buffering && previousCanSeek);
                bool seekChanged = canSeek != previousCanSeek;
                previousCanSeek = canSeek;
                // Duration may arrive while the stream stays in Buffering; its timer is stopped then.
                if (seekChanged || reply.DurationMs != previousDuration)
                    PublishTimelineChange(generation, seekChanged ? canSeek : null, reply.DurationMs, token);
                previousDuration = reply.DurationMs;
                session.Bridge.SetPlaying(reply.Phase == StreamPhase.Playing);
                if (reply.Phase != previous)
                {
                    previous = reply.Phase;
                    if (await PublishPhaseAsync(session, music, generation, reply.Phase, progress, started).ConfigureAwait(false))
                    {
                        started = true;
                        await statistics.RecordPlaybackStartAsync(music).ConfigureAwait(false);
                    }
                }
                if (reply.Phase is StreamPhase.Failed)
                {
                    ReportFailure(session.Bridge.Error ?? "PlaybackFailed", generation, music);
                    return;
                }
                if (reply.Phase is StreamPhase.Ended or StreamPhase.Stopped) return;
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { ReportFailure("PlaybackFailed", generation, music); }
    }
    private void PublishRetiredTransition(long generation, long token, long epoch, long positionMs)
    {
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (IsCurrent(generation) && state.CanPublishState)
                TransitionCommitted?.Invoke(token, epoch, positionMs);
        });
    }

    private void PublishTimelineChange(long generation, bool? canSeek, long? durationMs, CancellationToken token)
    {
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (token.IsCancellationRequested || !IsCurrent(generation) || !state.CanPublishState) return;
            if (canSeek.HasValue) state.State.Playback.CanSeekRemote = canSeek.Value;
            if (durationMs is > 0 && state.ProgressSliderMax != durationMs.Value / 1000.0)
                state.UpdateProgressTimerUI();
        });
    }

    private async Task<bool> PublishPhaseAsync(StreamSession session, Music music, long generation,
        StreamPhase phase, ProgressSnapshot progress, bool started)
    {
        bool countStart = false;
        await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
        {
            if (session.Token.IsCancellationRequested || !IsCurrent(generation) || !state.CanPublishState) return;
            // EOF can race a handoff on a separate telemetry pipe.
            if (phase == StreamPhase.Ended)
            {
                if (ReconcileTransition?.Invoke() == true) return;
                PlaybackCompleted?.Invoke(progress);
            }
            state.IsPlaying = phase == StreamPhase.Playing;
            state.RemotePlaybackStatus = ToolUtils.GetString("WebDav" + phase);
            if (progress.TotalMs > 0) music.Duration = TimeSpan.FromMilliseconds(progress.TotalMs);
            if (state.IsPlaying)
            {
                if (!started)
                {
                    statistics.StartSession(music);
                    countStart = true;
                    PlaybackStarted?.Invoke(music, progress, _resumedOccurrence);
                }
                state.StartProgressTimer();
            }
            else state.StopProgressTimer();
            state.UpdateProgressTimerUI();
            if (phase == StreamPhase.Ended)
            {
                lock (_gate) { _intent = false; _needsRestart = true; }
                Ended?.Invoke();
            }
        }).ConfigureAwait(false);
        return countStart;
    }

    private void ReportFailure(string code, long generation, Music music, bool sourceUnavailable = false)
    {
        bool advance;
        long intentVersion;
        lock (_gate)
        {
            if (generation != _generation || _needsRestart) return;
            advance = _intent;
            intentVersion = _intentVersion;
        }
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrent(generation) || !state.CanPublishState || ReconcileTransition?.Invoke() == true) return;
            bool shouldAdvance;
            lock (_gate)
            {
                if (generation != _generation || _needsRestart) return;
                // 准备阶段再次失败时尚无新快照，仍保留上次断流位置供下次重试。
                _failedPositionMs = Math.Max(0, _snapshot?.CurrentMs ?? _startPositionMs);
                shouldAdvance = advance && intentVersion == _intentVersion;
                _intent = false;
                _needsRestart = true;
                _canResumeOccurrence = true;
            }
            if (sourceUnavailable) library.ReportSourceFailure(music.SourceId);
            logger.LogWarning("Remote playback failed: {Code}", code);
            state.IsPlaying = false;
            state.State.Playback.CanSeekRemote = false;
            state.StopProgressTimer();
            state.RemotePlaybackStatus = ToolUtils.GetString("WebDavFailed");
            state.State.Shell.InfoBarTitle = ToolUtils.GetString("Error");
            state.State.Shell.InfoBarMessage = WebDavText.Error(code);
            state.State.Shell.InfoBarIsOpen = true;
            Failed?.Invoke(music, generation, shouldAdvance);
        });
    }
    public Task StopAsync() => StopAsync(preserveFailedProgress: false);

    public Task StopAsync(bool preserveFailedProgress) => StopAsync(preserveFailedProgress, sourceId: null);

    /// <summary>停止刚禁用或移除的来源，已经接手的新选曲受会话代次保护。</summary>
    public Task StopSourceAsync(int sourceId) => StopAsync(preserveFailedProgress: false, sourceId);

    private Task StopAsync(bool preserveFailedProgress, int? sourceId)
    {
        long generation;
        lock (_gate)
        {
            if (sourceId is int disabled && (!_active || _music?.SourceId != disabled)) return Task.CompletedTask;
            if (preserveFailedProgress && _music is not null)
            {
                _failedPositionMs = Math.Max(_failedPositionMs, _snapshot?.CurrentMs ?? 0);
                _needsRestart = true;
                _holdFailedProgress = true;
                _canResumeOccurrence = true;
                if (_snapshot is { } last)
                    _snapshot = last with { Playing = false, Timestamp = Stopwatch.GetTimestamp() };
            }
            else
            {
                _failedPositionMs = 0;
                _needsRestart = false;
                _holdFailedProgress = false;
                _canResumeOccurrence = false;
                _snapshot = null;
            }
            generation = ++_generation;
            _engineEpoch = 0;
            _intent = false;
            _opening?.Cancel();
            _session?.Cancel.Cancel();
        }
        // 先同步记录停止意图，磁盘 Flush 和会话清理留在后台；迟到的停止不能覆盖新选曲。
        return Task.Run(() => StopCoreAsync(generation, sourceId));
    }
    private async Task StopCoreAsync(long generation, int? sourceId)
    {
        await _switch.WaitAsync();
        try
        {
            await StopSessionCoreAsync(generation).ConfigureAwait(false);
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _active = false;
                    if (!_holdFailedProgress) _snapshot = null;
                }
            }
            App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
            {
                if (generation != _generation || !state.CanPublishState) return;
                state.State.Playback.CanSeekRemote = false;
                if (sourceId is not int disabled || state.CurrentPlayingMusic?.SourceId != disabled) return;
                state.IsPlaying = false;
                state.StopProgressTimer();
                state.RemotePlaybackStatus = "";
                statistics.FlushSession();
            });
        }
        finally { _switch.Release(); }
    }
    private async Task StopSessionCoreAsync(long? generation = null)
    {
        StreamSession? session;
        Task retiring;
        lock (_gate)
        {
            if (generation.HasValue && generation != _generation) return;
            session = _session;
            _session = null;
            retiring = _retiring;
        }
        if (session is not null) await RetireSessionAsync(session, stopEngine: true).ConfigureAwait(false);
        await retiring.ConfigureAwait(false);
    }
}

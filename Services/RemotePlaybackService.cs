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
public sealed class RemotePlaybackService(WebDavLibraryService library, RemoteAudioCache cache,
    AppViewModel state, PlaybackStatsService statistics, ILogger<RemotePlaybackService> logger)
{
    private readonly StreamingClient _client = new();
    private readonly SemaphoreSlim _switch = new(1, 1);
    private readonly SemaphoreSlim _control = new(1, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _sessionCancel;
    private WebDavPlaybackBridge? _bridge;
    private Task _monitor = Task.CompletedTask;
    private Guid _sessionId;
    private long _generation, _sessionGeneration, _intentVersion, _seekId;
    private long _playbackOccurrence;
    private long _failedPositionMs, _startPositionMs;
    private bool _intent = true, _active, _needsRestart, _holdFailedProgress;
    private bool _canResumeOccurrence, _resumedOccurrence;
    private Snapshot? _snapshot;
    private Music? _music;
    private sealed record Snapshot(ProgressSnapshot Progress);
    public event Action? Ended;
    internal event Action<ProgressSnapshot>? PlaybackCompleted;
    public event Action<Music, ProgressSnapshot, bool>? PlaybackStarted;
    public event Action<Music, long, bool>? Failed;
    public bool IsActive { get { lock (_gate) return _active; } }
    public bool WantsPlay { get { lock (_gate) return _intent; } }
    public bool NeedsStart { get { lock (_gate) return !_active || _needsRestart; } }
    public ProgressSnapshot? GetProgress()
    {
        lock (_gate) return _active || _holdFailedProgress
            ? _snapshot?.Progress ?? new ProgressSnapshot(0, -_generation, _failedPositionMs, 0, Stopwatch.GetTimestamp(), false)
            : null;
    }

    public long BeginSelection(Music music, bool resumeInterrupted = false)
    {
        lock (_gate)
        {
            _resumedOccurrence = resumeInterrupted && _needsRestart && _canResumeOccurrence &&
                (ReferenceEquals(_music, music) || (music.Id > 0 && _music?.Id == music.Id));
            _startPositionMs = _resumedOccurrence ? _failedPositionMs : 0;
            long totalMs = _snapshot?.Progress.TotalMs ?? (long)music.Duration.TotalMilliseconds;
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
                ? new(new ProgressSnapshot(0, -generation, _startPositionMs, Math.Max(0, totalMs),
                    Stopwatch.GetTimestamp(), false, PlaybackId: _playbackOccurrence)) : null;
            return generation;
        }
    }
    public async Task PlayAsync(Music music, long generation, CancellationToken token)
    {
        await _switch.WaitAsync(token);
        WebDavReadFailure? openFailure = null;
        CancellationToken sessionToken = default;
        try
        {
            await StopSessionCoreAsync();
            token.ThrowIfCancellationRequested();
            long startPositionMs;
            lock (_gate)
            {
                if (generation != _generation) return;
                startPositionMs = _startPositionMs;
            }
            var (source, track) = await library.ResolveAsync(music);
            token.ThrowIfCancellationRequested();
            lock (_gate) { if (generation != _generation) return; }
            // 选曲等待和正在播放的会话有不同寿命：下次探活取消，不能停掉旧歌的监控。
            // 准备阶段由 token 中断并收尾；成功后只由会话 Stop/应用退出取消。
            lock (_gate)
            {
                if (generation != _generation) return;
                _sessionCancel = new CancellationTokenSource();
                sessionToken = _sessionCancel.Token;
            }
            using var preparation = CancellationTokenSource.CreateLinkedTokenSource(token, sessionToken);
            var prepareToken = preparation.Token;
            string resource = WebDavLibraryService.GetResourceIdentity(track);
            // 完整缓存从租约读取，不要求网络或 PasswordVault；连接仅在缺失字节时建立。
            RemoteReadSession session;
            try
            {
                session = await RemoteReadSession.CreateAsync(library.CreateAudioOpener(source, track), WebDavLibraryService.ToEntry(track),
                    cache, resource, source.Kind != RemoteSourceKind.WebDav, prepareToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!prepareToken.IsCancellationRequested)
            {
                openFailure = WebDavReadFailure.From(ex);
                throw;
            }
            _bridge = new WebDavPlaybackBridge(session);
            if (!session.HasCompleteCache && library.IsSourceOffline(source.Id) &&
                !await library.EnsureAvailableAsync(source, prepareToken)) throw new WebDavException("SourceUnavailable");
            prepareToken.ThrowIfCancellationRequested();
            bool current;
            lock (_gate)
            {
                current = generation == _generation;
                if (current && !session.CanSeek && startPositionMs > 0)
                {
                    _startPositionMs = startPositionMs = 0;
                    _snapshot = null;
                }
            }
            if (!current) { await StopSessionCoreAsync(); return; }
            _bridge.Start();
            _sessionGeneration = generation;
            _sessionId = Guid.NewGuid();
            var reply = await _client.PrepareAsync(new PlaybackSource
            {
                Kind = PlaybackSourceKind.Http, ResourceId = resource, Location = _bridge.Location,
                FileExtension = track.Extension.Length == 0 ? System.IO.Path.GetExtension(track.Href) : "." + track.Extension,
                ContentLength = session.Entry.Length, ETag = session.Entry.ETag,
                CanSeek = session.CanSeek
            }, _sessionId, startPositionMs, prepareToken);
            if (!reply.Accepted) throw new WebDavException("PlaybackFailed");
            prepareToken.ThrowIfCancellationRequested();
            lock (_gate) current = generation == _generation;
            if (!current) { await StopSessionCoreAsync(); return; }
            await SetIntentAsync(null).WaitAsync(prepareToken);
            prepareToken.ThrowIfCancellationRequested();
            _monitor = MonitorAsync(music, _sessionId, generation, sessionToken);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || sessionToken.IsCancellationRequested) { await StopSessionCoreAsync(); }
        catch (Exception ex)
        {
            var failure = _bridge?.SourceFailure ?? openFailure;
            await StopSessionCoreAsync();
            ReportFailure(failure?.Code ?? (ex is WebDavException dav ? dav.Code : "PlaybackFailed"), generation, music, failure?.SourceUnavailable == true);
        }
        finally { _switch.Release(); }
    }
    public async Task SetIntentAsync(bool? playing)
    {
        long generation;
        Music? music;
        lock (_gate)
        {
            if (!_active) return;
            if (playing.HasValue) { _intent = playing.Value; _intentVersion++; }
            if (_needsRestart) return;
            generation = _generation;
            music = _music;
        }
        await _control.WaitAsync();
        try
        {
            while (true)
            {
                Guid id = _sessionId;
                if (id == Guid.Empty || _sessionCancel?.IsCancellationRequested != false) return;
                bool intent; long version;
                lock (_gate)
                {
                    if (generation != _generation || generation != _sessionGeneration) return;
                    intent = _intent;
                    version = _intentVersion;
                }
                var response = intent ? await _client.PlayAsync(id, _sessionCancel.Token) : await _client.PauseAsync(id, _sessionCancel.Token);
                if (!response.Accepted) return;
                _bridge?.SetPlaying(intent && response.Phase == StreamPhase.Playing);
                lock (_gate) { if (version == _intentVersion) return; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (music is not null) ReportFailure("PlaybackFailed", generation, music); }
        finally { _control.Release(); }
    }
    public async Task SeekAsync(long milliseconds)
    {
        Guid id = _sessionId;
        if (id == Guid.Empty || _sessionCancel?.IsCancellationRequested != false) return;
        long seekId = Interlocked.Increment(ref _seekId);
        state.BeginProgressSeek(milliseconds, seekId);
        try
        {
            var response = await _client.SeekAsync(id, milliseconds, seekId, _sessionCancel.Token);
            if (!response.Accepted) state.CancelProgressSeek(seekId);
        }
        catch { state.CancelProgressSeek(seekId); }
    }
    private async Task MonitorAsync(Music music, Guid id, long generation, CancellationToken token)
    {
        bool started = false;
        bool previousCanSeek = false;
        StreamPhase? previous = null;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            do
            {
                // 源端读取失败可能先于解码器耗尽缓冲；不等播放器超时才恢复队列。
                if (_bridge?.SourceFailure is { } failure)
                {
                    ReportFailure(failure.Code, generation, music, failure.SourceUnavailable);
                    return;
                }
                var reply = await _client.StatusAsync(id, token);
                if (_bridge?.SourceFailure is { } failureAfterStatus)
                {
                    ReportFailure(failureAfterStatus.Code, generation, music, failureAfterStatus.SourceUnavailable);
                    return;
                }
                if (!reply.Accepted || reply.SessionId != id) throw new WebDavException("PlaybackFailed");
                ProgressSnapshot progress;
                lock (_gate)
                {
                    if (generation != _generation) return;
                    long positionMs = reply.PositionMs;
                    // 解码器失败回复可能已清掉当前位置；同一次定位内保留最后一次实际播放进度。
                    if (reply.Phase == StreamPhase.Failed && _snapshot is { } lastProgress &&
                        lastProgress.Progress.SeekId == reply.SeekId)
                        positionMs = Math.Max(positionMs, lastProgress.Progress.CurrentMs);
                    progress = new ProgressSnapshot(0, -generation, positionMs, reply.DurationMs ?? 0,
                        Stopwatch.GetTimestamp(), reply.Phase == StreamPhase.Playing, reply.SeekId,
                        double.IsFinite(reply.PlaybackRate) ? Math.Clamp(reply.PlaybackRate, 0.25, 5) : 1,
                        PlaybackId: _playbackOccurrence);
                    _snapshot = new(progress);
                }
                // Opening and initial buffering can report the descriptor's hint before the decoder is ready.
                bool canSeek = reply.CanSeek && _bridge?.CanSeek == true &&
                    (reply.Phase is StreamPhase.Ready or StreamPhase.Playing or StreamPhase.Paused ||
                    reply.Phase == StreamPhase.Buffering && previousCanSeek);
                bool seekChanged = canSeek != previousCanSeek;
                previousCanSeek = canSeek;
                // Duration may arrive while the stream stays in Buffering; its timer is stopped then.
                if (seekChanged || reply.DurationMs is > 0)
                    App.MainWindow.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (token.IsCancellationRequested || generation != _generation || !state.CanPublishState) return;
                        if (seekChanged) state.State.Playback.CanSeekRemote = canSeek;
                        if (reply.DurationMs is > 0 && state.ProgressSliderMax != reply.DurationMs.Value / 1000.0)
                            state.UpdateProgressTimerUI();
                    });
                _bridge?.SetPlaying(reply.Phase == StreamPhase.Playing);
                if (reply.Phase != previous)
                {
                    previous = reply.Phase;
                    bool countStart = false;
                    await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                    {
                        if (token.IsCancellationRequested || generation != _generation || !state.CanPublishState) return;
                        // Publish the final render clock before stop/advance observers replace the active occurrence.
                        if (reply.Phase == StreamPhase.Ended) PlaybackCompleted?.Invoke(progress);
                        state.IsPlaying = reply.Phase == StreamPhase.Playing;
                        state.RemotePlaybackStatus = ToolUtils.GetString("WebDav" + reply.Phase);
                        if (reply.DurationMs is > 0) music.Duration = TimeSpan.FromMilliseconds(reply.DurationMs.Value);
                        if (state.IsPlaying)
                        {
                            if (!started)
                            {
                                statistics.StartSession(music);
                                started = true;
                                countStart = true;
                                if (GetProgress() is { } confirmed) PlaybackStarted?.Invoke(music, confirmed, _resumedOccurrence);
                            }
                            state.StartProgressTimer();
                        }
                        else state.StopProgressTimer();
                        state.UpdateProgressTimerUI();
                        if (reply.Phase == StreamPhase.Ended)
                        {
                            lock (_gate) { _intent = false; _needsRestart = true; }
                            Ended?.Invoke();
                        }
                    });
                    if (countStart) await statistics.RecordPlaybackStartAsync(music);
                }
                if (reply.Phase is StreamPhase.Failed)
                {
                    var readFailure = _bridge?.SourceFailure;
                    ReportFailure(readFailure?.Code ?? _bridge?.Error ?? "PlaybackFailed", generation, music, readFailure?.SourceUnavailable == true);
                    return;
                }
                if (reply.Phase is StreamPhase.Ended or StreamPhase.Stopped) return;
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { ReportFailure("PlaybackFailed", generation, music); }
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
            // 准备阶段再次失败时尚无新快照，仍保留上次断流位置供下次重试。
            _failedPositionMs = Math.Max(0, _snapshot?.Progress.CurrentMs ?? _startPositionMs);
            _intent = false;
            _needsRestart = true;
            _canResumeOccurrence = true;
        }
        if (sourceUnavailable) library.ReportSourceFailure(music.SourceId);
        logger.LogWarning("Remote playback failed: {Code}", code);
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (generation != _generation || !state.CanPublishState) return;
            state.IsPlaying = false;
            state.State.Playback.CanSeekRemote = false;
            state.StopProgressTimer();
            state.RemotePlaybackStatus = ToolUtils.GetString("WebDavFailed");
            state.State.Shell.InfoBarTitle = ToolUtils.GetString("Error");
            state.State.Shell.InfoBarMessage = WebDavText.Error(code);
            state.State.Shell.InfoBarIsOpen = true;
            // 错误入队后用户仍可能暂停；恢复不能覆盖更晚的显式意图。
            bool shouldAdvance;
            lock (_gate) shouldAdvance = advance && intentVersion == _intentVersion;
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
                _failedPositionMs = Math.Max(_failedPositionMs, _snapshot?.Progress.CurrentMs ?? 0);
                _needsRestart = true;
                _holdFailedProgress = true;
                _canResumeOccurrence = true;
                if (_snapshot is { } last)
                    _snapshot = new(last.Progress with { Playing = false, Timestamp = Stopwatch.GetTimestamp() });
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
            _intent = false;
            _sessionCancel?.Cancel();
        }
        // 先同步记录停止意图，磁盘 Flush 和会话清理留在后台；迟到的停止不能覆盖新选曲。
        return Task.Run(() => StopCoreAsync(generation, sourceId));
    }
    private async Task StopCoreAsync(long generation, int? sourceId)
    {
        await _switch.WaitAsync();
        try
        {
            lock (_gate) { if (generation != _generation) return; }
            await StopSessionCoreAsync();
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
    private async Task StopSessionCoreAsync()
    {
        lock (_gate) _sessionCancel?.Cancel();
        await _monitor;
        _monitor = Task.CompletedTask;
        await _control.WaitAsync();
        try
        {
            if (_sessionId != Guid.Empty)
            {
                try { await _client.StopAsync(_sessionId); }
                catch (Exception) { logger.LogWarning("Remote playback stop was not acknowledged"); }
            }
            _sessionId = Guid.Empty;
            try { if (_bridge is not null) await _bridge.DisposeAsync(); }
            catch (Exception) { logger.LogWarning("Remote playback cleanup failed"); }
            finally
            {
                _bridge = null;
                await _client.DisconnectAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    _sessionCancel?.Dispose();
                    _sessionCancel = null;
                }
            }
        }
        finally { _control.Release(); }
    }
}

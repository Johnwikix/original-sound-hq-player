using BassPlayerIpc.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public sealed partial class RemotePlaybackService
{
    // 播放与候播共用两个租约。旧桥释放前，排队的候播不能再打开第三个读取会话。
    internal sealed class StreamSession
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly WebDavPlaybackBridge Bridge;
        public readonly PlaybackSource Source;
        public readonly CancellationTokenSource Cancel = new();
        public readonly CancellationToken Token;
        public Task Monitor = Task.CompletedTask;
        public Task? Retirement;
        public long Generation;
        public int OwnsCandidateSlot;

        public StreamSession(WebDavPlaybackBridge bridge, PlaybackSource source, bool speculative)
        {
            Bridge = bridge;
            Source = source;
            Token = Cancel.Token;
            OwnsCandidateSlot = speculative ? 1 : 0;
        }
    }

    private async Task<StreamSession> OpenSessionAsync(Music music, bool speculative, CancellationToken token)
    {
        bool leased = false, handedOff = false;
        WebDavPlaybackBridge? bridge = null;
        try
        {
            await _sessionSlots.WaitAsync(token).ConfigureAwait(false);
            leased = true;
            var (source, track) = await library.ResolveAsync(music).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string resource = WebDavLibraryService.GetResourceIdentity(track);
            var session = await RemoteReadSession.CreateAsync(library.CreateAudioOpener(source, track),
                WebDavLibraryService.ToEntry(track), cache, resource, source.Kind != RemoteSourceKind.WebDav, token,
                speculative, cacheOnly: track.Missing || (speculative && library.IsSourceOffline(source.Id))).ConfigureAwait(false);
            bridge = new WebDavPlaybackBridge(session, speculative);
            if (!speculative && !session.HasCompleteCache && library.IsSourceOffline(source.Id) &&
                !await library.EnsureAvailableAsync(source, token).ConfigureAwait(false))
                throw new WebDavException("SourceUnavailable");
            token.ThrowIfCancellationRequested();
            bridge.Start();
            var transport = new StreamSession(bridge, new PlaybackSource
            {
                Kind = PlaybackSourceKind.Http,
                ResourceId = resource,
                Location = bridge.Location,
                FileExtension = track.Extension.Length == 0 ? System.IO.Path.GetExtension(track.Href) : "." + track.Extension,
                ContentLength = session.Entry.Length,
                ETag = session.Entry.ETag,
                CanSeek = session.CanSeek
            }, speculative);
            handedOff = true;
            return transport;
        }
        finally
        {
            if (!handedOff)
            {
                try { if (bridge is not null) await bridge.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    if (leased) _sessionSlots.Release();
                    if (speculative) _candidateSlot.Release();
                }
            }
        }
    }

    internal Task<StreamSession> OpenTransitionCandidateAsync(Music music, CancellationToken token)
    {
        lock (_gate)
        {
            if (_shutdown is not null) return Task.FromCanceled<StreamSession>(new CancellationToken(canceled: true));
            var opening = CancellationTokenSource.CreateLinkedTokenSource(token, _candidateLifetime.Token);
            // Register the waiter before scheduling work so shutdown can drain all admitted opens.
            var slot = _candidateSlot.WaitAsync(opening.Token);
            return Task.Run(() => OpenCandidateAsync(music, opening, slot));
        }
    }

    private async Task<StreamSession> OpenCandidateAsync(Music music, CancellationTokenSource opening, Task slot)
    {
        using (opening)
        {
            await slot.ConfigureAwait(false);
            var session = await OpenSessionAsync(music, speculative: true, opening.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_shutdown is null && !opening.IsCancellationRequested) return _candidate = session;
            }
            await RetireSessionAsync(session, stopEngine: false).ConfigureAwait(false);
            throw new OperationCanceledException(opening.Token);
        }
    }

    internal Task<StreamReply> QueueTransitionCandidateAsync(StreamSession session, long epoch, long token, bool preserveAlbumBoundary,
        CancellationToken cancellation)
        => _client.QueueNextAsync(session.Id, session.Source, epoch, token, preserveAlbumBoundary, cancellation);

    internal async Task<TransitionNowStatus> StartTransitionCandidateAsync(StreamSession session, long epoch, long token,
        bool preserveAlbumBoundary, CancellationToken cancellation)
    {
        var reply = await _client.TransitionNowAsync(session.Id, session.Source, epoch, token, preserveAlbumBoundary, cancellation);
        return reply.Accepted ? reply.TransitionStatus : TransitionNowStatus.Unavailable;
    }

    internal async Task<TransitionNowStatus> PollTransitionCandidateAsync(StreamSession session, long epoch, long token,
        CancellationToken cancellation)
    {
        var reply = await _client.QueryTransitionAsync(session.Id, epoch, token, cancellation);
        return reply.Accepted ? reply.TransitionStatus : TransitionNowStatus.Unavailable;
    }

    // 在 UI 线程写入远程代次后，旧监控以及其已经排队的状态都不能覆盖新曲目。
    internal long CommitTransition(Music? next, StreamSession? incoming, ProgressSnapshot renderProgress)
    {
        lock (_gate)
        {
            var outgoing = _session;
            _session = incoming;
            long generation = ++_generation;
            ++_intentVersion;
            bool playing = renderProgress.Playing;
            _active = incoming is not null;
            _music = next;
            _intent = playing;
            _needsRestart = _holdFailedProgress = _resumedOccurrence = _canResumeOccurrence = false;
            _failedPositionMs = _startPositionMs = 0;
            _snapshot = null;
            _engineEpoch = incoming is null ? 0 : renderProgress.Epoch;
            if (incoming is not null)
            {
                incoming.Generation = generation;
                if (ReferenceEquals(_candidate, incoming)) _candidate = null;
                ReleaseCandidateSlot(incoming);
                _playbackOccurrence = generation;
                _snapshot = renderProgress with { Epoch = -generation, Playing = playing, SeekId = 0, PlaybackId = generation };
            }

            if (outgoing is not null)
            {
                // 精确 ID 已被引擎退役。关闭供数，不再对新时间线发布 Stop。
                var retiring = RetireSessionAsync(outgoing, stopEngine: false);
                _retiring = _retiring.IsCompletedSuccessfully ? retiring : Task.WhenAll(_retiring, retiring);
            }
            return incoming is null ? 0 : generation;
        }
    }

    internal void StartCommittedTransition(Music music, StreamSession session, long generation)
    {
        if (GetProgress() is not { } progress || !IsCurrent(generation)) return;
        session.Bridge.Promote();
        session.Bridge.SetPlaying(progress.Playing);
        if (progress.TotalMs > 0) music.Duration = TimeSpan.FromMilliseconds(progress.TotalMs);
        state.RemotePlaybackStatus = ToolUtils.GetString(progress.Playing ? "WebDavPlaying" : "WebDavPaused");
        if (StartMonitoring(session, music, generation, progress)) PlaybackStarted?.Invoke(music, progress, false);
    }

    internal Task ReleaseTransitionCandidateAsync(StreamSession session) =>
        RetireSessionAsync(session, stopEngine: false);

    private Task RetireSessionAsync(StreamSession session, bool stopEngine)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_candidate, session)) _candidate = null;
            return session.Retirement ??= Task.Run(() => RetireSessionCoreAsync(session, stopEngine));
        }
    }

    private async Task RetireSessionCoreAsync(StreamSession session, bool stopEngine)
    {
        Task cancel = session.Cancel.CancelAsync();
        // Close the transport even if a status callback or native Stop acknowledgement is still pending.
        var bridge = CloseBridgeAsync(session);
        try
        {
            try
            {
                try { await cancel.ConfigureAwait(false); }
                finally { await session.Monitor.ConfigureAwait(false); }
            }
            catch (Exception ex)
            {
                logger.LogWarning("Remote playback monitor cleanup failed: {ExceptionType}", ex.GetType().Name);
            }
            if (stopEngine)
            {
                await _control.WaitAsync().ConfigureAwait(false);
                try { await _client.StopAsync(session.Id).ConfigureAwait(false); }
                catch (Exception) { logger.LogWarning("Remote playback stop was not acknowledged"); }
                finally { _control.Release(); }
            }
        }
        finally
        {
            try { await bridge.ConfigureAwait(false); }
            finally
            {
                session.Cancel.Dispose();
                _sessionSlots.Release();
                ReleaseCandidateSlot(session);
            }
        }
    }

    private async Task CloseBridgeAsync(StreamSession session)
    {
        try { await session.Bridge.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            logger.LogWarning("Remote playback bridge cleanup failed: {ExceptionType}", ex.GetType().Name);
        }
    }

    private void ReleaseCandidateSlot(StreamSession session)
    {
        if (Interlocked.Exchange(ref session.OwnsCandidateSlot, 0) != 0) _candidateSlot.Release();
    }

    internal Task StopForShutdownAsync()
    {
        lock (_gate) return _shutdown ??= Task.Run(StopForShutdownCoreAsync);
    }

    private async Task StopForShutdownCoreAsync()
    {
        try
        {
            var stop = StopAsync();
            try
            {
                await _candidateLifetime.CancelAsync().ConfigureAwait(false);
                StreamSession? candidate;
                lock (_gate) candidate = _candidate;
                if (candidate is not null) await ReleaseTransitionCandidateAsync(candidate).ConfigureAwait(false);
                // Candidate cancellation can settle on the UI before its transport gives back the lease.
                await _candidateSlot.WaitAsync().ConfigureAwait(false);
                _candidateSlot.Release();
            }
            finally { await stop.ConfigureAwait(false); }
        }
        finally
        {
            _candidateLifetime.Dispose();
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }
}

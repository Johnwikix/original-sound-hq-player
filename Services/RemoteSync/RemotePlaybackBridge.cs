using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using BassPlayerIpc.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.State;

namespace WinUIMusicPlayer.Services.RemoteSync;

internal sealed class RemotePlaybackBridge(AppState state, PlaybackCoordinator coordinator, RemotePlaybackService remote,
    IpcService ipc, RemoteSyncService sync, MusicDatabaseService database, IRemoteSyncApi api, ILogger<RemotePlaybackBridge> logger)
{
    private readonly HashSet<Task> _pending = [];
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();
    private DispatcherQueue? _dispatcher;
    private DispatcherQueueTimer? _timer;
    private Occurrence? _occurrence;
    private (int MusicId, bool Remote, long Id) _observedOccurrence;
    private bool _confirmed;
    private Task? _stopping;

    private sealed class Occurrence(Music music, bool remote, long id, IReadOnlyList<RemoteSyncSettings> connections, ProgressSnapshot initial)
    {
        public int MusicId { get; } = music.Id;
        public int SourceId { get; } = music.SourceId;
        public bool Remote { get; } = remote;
        public long Id { get; } = id;
        public IReadOnlyList<RemoteSyncSettings> Connections { get; } = connections;
        public string EventId { get; } = Guid.NewGuid().ToString("N");
        public long OccurredAt { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public RemotePlaybackProgress Progress { get; } = new(initial);
        public IReadOnlyList<RemotePlaybackTarget> Targets { get; set; } = [];
        public bool Resolved { get; set; }
        public bool Enqueued { get; set; }
    }

    internal void Start(DispatcherQueue dispatcher)
    {
        if (_dispatcher is not null || _stopping is not null) return;
        _dispatcher = dispatcher;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += Tick;
        coordinator.PlaybackSelecting += SampleBeforeSelection;
        coordinator.TrackStarted += Selecting;
        coordinator.LocalPlaybackEnded += LocalEnded;
        remote.PlaybackCompleted += RemoteEnded;
        coordinator.PlaybackConfirmed += LocalConfirmed;
        remote.PlaybackStarted += RemoteConfirmed;
        state.Playback.PropertyChanged += PlaybackChanged;
        sync.Changed += SettingsChanged;
        sync.PlaybackDrain += DrainAsync;
    }

    private void SampleBeforeSelection() => Sample();

    private void Selecting(Music music, long positionMs, CancellationToken token)
    {
        Sample();
        _confirmed = false;
        _timer?.Stop();
    }

    private void LocalEnded(PlaybackEnded ended)
    {
        if (_occurrence is { Remote: false } occurrence && occurrence.Id == ended.PlaybackId)
        {
            Sample();
            _timer?.Stop();
        }
    }

    private void RemoteEnded(ProgressSnapshot final)
    {
        if (_occurrence is not { Remote: true } occurrence || occurrence.Id != final.PlaybackId) return;
        // Ended stops the clock. The last interval can still contain rendered audio.
        occurrence.Progress.Advance(final with { Playing = true });
        TryEnqueue(occurrence);
        _timer?.Stop();
    }

    private void LocalConfirmed(Music music, ProgressSnapshot progress) =>
        Confirm(music, progress, remote: false, coordinator.LocalPlaybackOccurrence);

    private void RemoteConfirmed(Music music, ProgressSnapshot progress, bool resumed) =>
        Confirm(music, progress, remote: true, progress.PlaybackId);

    private void Confirm(Music music, ProgressSnapshot progress, bool remote, long id)
    {
        if (_stop.IsCancellationRequested || music.Id <= 0 || id <= 0 || !ReferenceEquals(state.Playback.CurrentPlayingMusic, music)) return;
        _confirmed = true;
        var identity = (music.Id, remote, id);
        if (_observedOccurrence == identity)
        {
            // Decoder recreation changes its telemetry epoch, but does not create a new occurrence.
            _occurrence?.Progress.Rebase(progress);
            UpdateTimer();
            return;
        }
        _observedOccurrence = identity;
        _occurrence = null;
        var connections = sync.Connections;
        if (!AnyEnabledConnection(connections))
        {
            UpdateTimer();
            return;
        }
        var occurrence = _occurrence = new(music, remote, id, connections, progress);
        Track(ResolveAsync(occurrence));
        UpdateTimer();
    }

    private async Task ResolveAsync(Occurrence occurrence)
    {
        try
        {
            occurrence.Targets = await RemotePlaybackStore.ResolveTargetsAsync(database.GetDbConnection(),
                occurrence.Connections, occurrence.SourceId, occurrence.MusicId, _stop.Token);
        }
        finally
        {
            occurrence.Resolved = true;
            TryEnqueue(occurrence);
            if (ReferenceEquals(_occurrence, occurrence)) UpdateTimer();
        }
    }

    private void SettingsChanged(RemoteSyncStatus status) => _dispatcher?.TryEnqueue(UpdateTimer);

    private void PlaybackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(PlaybackState.IsPlaying)) return;
        if (_occurrence is { } occurrence && TryReadProgress(occurrence, out var progress))
            occurrence.Progress.Rebase(progress with { Playing = progress.Playing && state.Playback.IsPlaying });
        UpdateTimer();
    }

    private bool TryReadProgress(Occurrence occurrence, out ProgressSnapshot progress)
    {
        if (!ipc.TryGetProgressSnapshot(out progress) || (progress.Epoch < 0) != occurrence.Remote) return false;
        if (occurrence.Remote) return progress.PlaybackId == occurrence.Id;
        return coordinator.LocalPlaybackOccurrence == occurrence.Id && progress.GaplessToken == occurrence.Progress.GaplessToken &&
            (progress.PlaybackId == 0 || progress.PlaybackId == occurrence.Id);
    }

    private void UpdateTimer()
    {
        if (_confirmed && !_stop.IsCancellationRequested && state.Playback.IsPlaying && _occurrence is { } occurrence &&
            state.Playback.CurrentPlayingMusic?.Id == occurrence.MusicId && HasPendingRoute(occurrence))
            _timer?.Start();
        else _timer?.Stop();
    }

    private static bool AnyEnabledConnection(IReadOnlyList<RemoteSyncSettings> connections)
    {
        for (int index = 0; index < connections.Count; index++)
            if (connections[index] is { PlaybackEnabled: true, SourceId: > 0, AccountKey.Length: > 0 }) return true;
        return false;
    }

    private bool HasPendingRoute(Occurrence occurrence)
    {
        if (occurrence.Enqueued) return false;
        if (occurrence.Resolved)
        {
            var targets = occurrence.Targets;
            for (int index = 0; index < targets.Count; index++)
                if (sync.IsPlaybackRouteCurrent(targets[index].Settings)) return true;
        }
        else
        {
            var connections = occurrence.Connections;
            for (int index = 0; index < connections.Count; index++)
                if (connections[index] is { PlaybackEnabled: true, AccountKey.Length: > 0 } settings &&
                    sync.IsPlaybackRouteCurrent(settings)) return true;
        }
        return false;
    }

    private void Tick(DispatcherQueueTimer sender, object args)
    {
        Sample();
        if (_occurrence is { } occurrence && !HasPendingRoute(occurrence)) sender.Stop();
    }

    private void Sample()
    {
        if (!_confirmed || _occurrence is not { } occurrence || !HasPendingRoute(occurrence) ||
            !TryReadProgress(occurrence, out var progress)) return;
        // The monitor can expose the stopped EOF clock before its completion callback reaches the dispatcher.
        // Pause and buffering transitions rebase the clock in PlaybackChanged.
        if (occurrence.Remote && !progress.Playing || !occurrence.Progress.Advance(progress)) return;
        TryEnqueue(occurrence);
    }

    private void TryEnqueue(Occurrence occurrence)
    {
        if (!occurrence.Resolved || !occurrence.Progress.HasFirstProgress || !HasPendingRoute(occurrence)) return;
        occurrence.Enqueued = true;
        Track(EnqueueAsync(occurrence, occurrence.Progress.DurationMs, occurrence.Progress.ListenedMs,
            occurrence.Progress.PositionMs));
    }

    private async Task EnqueueAsync(Occurrence occurrence, long durationMs, long listenedMs, long positionMs)
    {
        var db = database.GetDbConnection();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var target in occurrence.Targets)
        {
            var settings = target.Settings;
            if (!sync.IsPlaybackRouteCurrent(settings)) continue;
            bool added = await RemotePlaybackStore.EnqueueAsync(db, new()
            {
                EventId = RemotePlaybackStore.EventKey(occurrence.EventId, settings.AccountKey),
                RunId = _runId, SourceId = settings.SourceId, AccountKey = settings.AccountKey,
                ConfigurationRevision = settings.PlaybackRevision, MusicId = occurrence.MusicId, TrackGuid = target.TrackGuid,
                OccurredAt = occurrence.OccurredAt, EnqueuedAt = now,
                DurationMs = durationMs, PlayedMs = listenedMs, PositionMs = positionMs, PlaySessionId = occurrence.EventId
            }, CancellationToken.None);
            if (added) sync.RequestPlaybackSync(settings.SourceId);
        }
    }

    private async Task DrainAsync(RemoteSyncSettings settings, WebDavSource source, RemoteAccountIdentity identity, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        token = linked.Token;
        if (!settings.PlaybackEnabled || settings.SourceId != source.Id || settings.AccountKey != identity.AccountKey) return;
        if (api.GetCapabilities(source.Kind) is null) return;
        var db = database.GetDbConnection();
        while (!token.IsCancellationRequested && sync.IsPlaybackRouteCurrent(settings))
        {
            var next = await RemotePlaybackStore.ClaimAsync(db, settings, _runId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), token).ConfigureAwait(false);
            if (next is null) return;
            RemotePlaybackDelivery result = RemotePlaybackDelivery.Unsent;
            try
            {
                token.ThrowIfCancellationRequested();
                await api.ReportPlaybackAsync(source, identity.AccountKey, new(next.TrackGuid, next.OccurredAt,
                    next.DurationMs, next.PlayedMs, next.PositionMs, next.PlaySessionId), token).ConfigureAwait(false);
                result = RemotePlaybackDelivery.Reported;
            }
            catch (RemoteSyncException e) when (e.Failure == RemoteSyncFailure.UnknownWriteOutcome)
            {
                result = RemotePlaybackDelivery.Uncertain;
                throw;
            }
            catch (RemoteSyncException e) when (e.Failure is RemoteSyncFailure.Rejected or RemoteSyncFailure.NotFound)
            {
                logger.LogDebug("Remote source rejected a playback report: {Failure}, {BusinessCode}", e.Failure, e.BusinessCode);
            }
            finally
            {
                await RemotePlaybackStore.FinishAsync(db, next.EventId, result).ConfigureAwait(false);
            }
        }
    }

    private void Track(Task task)
    {
        _pending.Add(task);
        _ = ObserveAsync(task);
    }

    private async Task ObserveAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { logger.LogWarning("Remote playback observation failed: {ExceptionType}", e.GetType().Name); }
        finally { _pending.Remove(task); }
    }

    internal Task StopAsync() => _stopping ??= StopCoreAsync();

    private async Task StopCoreAsync()
    {
        Sample();
        _confirmed = false;
        _timer?.Stop();
        if (_timer is not null) _timer.Tick -= Tick;
        coordinator.PlaybackSelecting -= SampleBeforeSelection;
        coordinator.TrackStarted -= Selecting;
        coordinator.LocalPlaybackEnded -= LocalEnded;
        remote.PlaybackCompleted -= RemoteEnded;
        coordinator.PlaybackConfirmed -= LocalConfirmed;
        remote.PlaybackStarted -= RemoteConfirmed;
        state.Playback.PropertyChanged -= PlaybackChanged;
        sync.Changed -= SettingsChanged;
        sync.PlaybackDrain -= DrainAsync;
        // A final qualifying sample may still be waiting for its database target lookup.
        while (_pending.Count != 0)
        {
            Task[] pending = [.. _pending];
            try { await Task.WhenAll(pending); }
            catch (Exception) { /* Each operation is observed independently. */ }
            await Task.Yield();
        }
        _stop.Cancel();
        _occurrence = null;
    }
}

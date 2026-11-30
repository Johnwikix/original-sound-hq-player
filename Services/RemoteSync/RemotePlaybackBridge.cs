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
    private CancellationTokenSource? _nowPlaying;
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
        public int EnqueuedModes { get; set; }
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
        remote.Ended += RemoteEnded;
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
        _nowPlaying?.Cancel();
        _timer?.Stop();
    }

    private void LocalEnded(PlaybackEnded ended)
    {
        if (_occurrence is { Remote: false } occurrence && occurrence.Id == ended.PlaybackId)
            CompleteNaturally(occurrence);
    }

    private void RemoteEnded()
    {
        if (_occurrence is { Remote: true } occurrence && TryReadProgress(occurrence, out _))
            CompleteNaturally(occurrence);
    }

    private void CompleteNaturally(Occurrence occurrence)
    {
        Sample();
        occurrence.Progress.CompleteNaturally();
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
        _nowPlaying?.Cancel();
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
            var resolution = await RemotePlaybackStore.ResolveTargetsAsync(database.GetDbConnection(),
                occurrence.Connections, occurrence.SourceId, occurrence.MusicId, _stop.Token);
            occurrence.Targets = resolution.Targets;
            foreach (int sourceId in resolution.ChoiceSourceIds) sync.RequestPlaybackSync(sourceId);
        }
        finally
        {
            occurrence.Resolved = true;
            TryEnqueue(occurrence);
            if (ReferenceEquals(_occurrence, occurrence))
            {
                if (_confirmed && _stopping is null) StartNowPlaying(occurrence);
                UpdateTimer();
            }
        }
    }

    private void StartNowPlaying(Occurrence occurrence)
    {
        foreach (var target in occurrence.Targets)
        {
            if (api.GetCapabilities(target.Settings.Kind)?.SupportsNowPlaying != true ||
                !sync.IsPlaybackRouteCurrent(target.Settings)) continue;
            var request = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _nowPlaying = request;
            Track(SendNowPlayingAsync(occurrence.Targets, request));
            return;
        }
    }

    private async Task SendNowPlayingAsync(IReadOnlyList<RemotePlaybackTarget> targets, CancellationTokenSource request)
    {
        try
        {
            List<Task> sends = [];
            foreach (var target in targets)
                if (api.GetCapabilities(target.Settings.Kind)?.SupportsNowPlaying == true && sync.IsPlaybackRouteCurrent(target.Settings))
                    sends.Add(SendNowPlayingAsync(target, request.Token));
            await Task.WhenAll(sends);
        }
        finally
        {
            if (ReferenceEquals(_nowPlaying, request)) _nowPlaying = null;
            request.Dispose();
        }
    }

    private async Task SendNowPlayingAsync(RemotePlaybackTarget target, CancellationToken token)
    {
        var settings = target.Settings;
        try
        {
            if (await database.GetRemoteSourceAsync(settings.SourceId) is { Enabled: true } source &&
                !token.IsCancellationRequested && sync.IsPlaybackRouteCurrent(settings))
                await api.ReportNowPlayingAsync(source, settings.AccountKey, target.TrackGuid, token);
        }
        catch (Exception) { /* 正在播放通知是临时状态，失败无需告警。 */ }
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
        if (occurrence.Resolved)
        {
            var targets = occurrence.Targets;
            for (int index = 0; index < targets.Count; index++)
                if (PendingMode(occurrence, targets[index].Settings) is not null) return true;
        }
        else
        {
            var connections = occurrence.Connections;
            for (int index = 0; index < connections.Count; index++)
                if (PendingMode(occurrence, connections[index]) is not null) return true;
        }
        return false;
    }

    private RemotePlaybackTriggerMode? PendingMode(Occurrence occurrence, RemoteSyncSettings settings)
    {
        if (settings is { PlaybackEnabled: true, AccountKey.Length: > 0 } &&
            GetTriggerMode(settings) is { } mode && (occurrence.EnqueuedModes & (int)mode) == 0 &&
            sync.IsPlaybackRouteCurrent(settings)) return mode;
        return null;
    }

    private RemotePlaybackTriggerMode? GetTriggerMode(RemoteSyncSettings settings) =>
        api.GetCapabilities(settings.Kind)?.PlaybackTriggerMode;

    private void Tick(DispatcherQueueTimer sender, object args)
    {
        Sample();
        if (_occurrence is { } occurrence && !HasPendingRoute(occurrence)) sender.Stop();
    }

    private void Sample()
    {
        if (!_confirmed || _occurrence is not { } occurrence || !HasPendingRoute(occurrence) ||
            !TryReadProgress(occurrence, out var progress) || !occurrence.Progress.Advance(progress)) return;
        TryEnqueue(occurrence);
    }

    private void TryEnqueue(Occurrence occurrence)
    {
        if (!occurrence.Resolved) return;
        int modes = 0;
        for (int index = 0; index < occurrence.Targets.Count; index++)
            if (PendingMode(occurrence, occurrence.Targets[index].Settings) is { } mode && occurrence.Progress.IsQualified(mode))
                modes |= (int)mode;
        if (modes == 0) return;
        occurrence.EnqueuedModes |= modes;
        Track(EnqueueAsync(occurrence, modes, occurrence.Progress.DurationMs, occurrence.Progress.ListenedMs,
            occurrence.Progress.PositionMs));
    }

    private async Task EnqueueAsync(Occurrence occurrence, int modes, long durationMs, long listenedMs, long positionMs)
    {
        var db = database.GetDbConnection();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var target in occurrence.Targets)
        {
            var settings = target.Settings;
            if (api.GetCapabilities(settings.Kind) is not { } capabilities ||
                (modes & (int)capabilities.PlaybackTriggerMode) == 0 || !sync.IsPlaybackRouteCurrent(settings)) continue;
            // A real-time threshold report records qualification time, which may be minutes after playback started.
            long occurredAt = !capabilities.SupportsHistoricalPlayback &&
                capabilities.PlaybackTriggerMode == RemotePlaybackTriggerMode.ListeningThreshold ? now : occurrence.OccurredAt;
            bool added = await RemotePlaybackStore.EnqueueAsync(db, new()
            {
                EventId = RemotePlaybackStore.EventKey(occurrence.EventId, settings.AccountKey),
                RunId = _runId, SourceId = settings.SourceId, AccountKey = settings.AccountKey,
                ConfigurationRevision = settings.Revision, MusicId = occurrence.MusicId, TrackGuid = target.TrackGuid,
                OccurredAt = occurredAt, EnqueuedAt = now,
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
        if (api.GetCapabilities(source.Kind) is not { } capabilities) return;
        var db = database.GetDbConnection();
        while (!token.IsCancellationRequested && sync.IsPlaybackRouteCurrent(settings))
        {
            var next = await RemotePlaybackStore.ClaimAsync(db, settings, _runId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), capabilities, token).ConfigureAwait(false);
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
            catch (RemoteSyncException e) when (capabilities.SupportsHistoricalPlayback && e.Failure == RemoteSyncFailure.Connection)
            {
                // A connection-class failure is known to precede dispatch. Revisit it on the next wake.
                result = RemotePlaybackDelivery.Ready;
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
        _nowPlaying?.Cancel();
        _timer?.Stop();
        if (_timer is not null) _timer.Tick -= Tick;
        coordinator.PlaybackSelecting -= SampleBeforeSelection;
        coordinator.TrackStarted -= Selecting;
        coordinator.LocalPlaybackEnded -= LocalEnded;
        remote.Ended -= RemoteEnded;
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

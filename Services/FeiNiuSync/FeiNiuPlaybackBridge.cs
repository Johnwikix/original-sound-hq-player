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

namespace WinUIMusicPlayer.Services.FeiNiuSync;

internal sealed class FeiNiuPlaybackBridge(AppState state, PlaybackCoordinator coordinator, RemotePlaybackService remote,
    IpcService ipc, FeiNiuSyncService sync, MusicDatabaseService database, IFeiNiuSyncApi api, ILogger<FeiNiuPlaybackBridge> logger)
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

    private sealed class Occurrence(Music music, bool remote, long id, IReadOnlyList<FeiNiuSyncSettings> connections, ProgressSnapshot initial)
    {
        public int MusicId { get; } = music.Id;
        public int SourceId { get; } = music.SourceId;
        public bool Remote { get; } = remote;
        public long Id { get; } = id;
        public IReadOnlyList<FeiNiuSyncSettings> Connections { get; } = connections;
        public string EventId { get; } = Guid.NewGuid().ToString("N");
        public long OccurredAt { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public FeiNiuPlaybackProgress Progress { get; } = new(initial);
        public IReadOnlyList<FeiNiuPlaybackTarget> Targets { get; set; } = [];
        public bool Resolved { get; set; }
        public bool Qualified { get; set; }
        public bool EnqueueStarted { get; set; }
    }

    internal void Start(DispatcherQueue dispatcher)
    {
        if (_dispatcher is not null || _stopping is not null) return;
        _dispatcher = dispatcher;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += Tick;
        coordinator.TrackStarted += Selecting;
        coordinator.PlaybackConfirmed += LocalConfirmed;
        remote.PlaybackStarted += RemoteConfirmed;
        state.Playback.PropertyChanged += PlaybackChanged;
        sync.Changed += SettingsChanged;
        sync.PlaybackDrain += DrainAsync;
    }

    private void Selecting(Music music, long positionMs, CancellationToken token)
    {
        _confirmed = false;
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
            var resolution = await FeiNiuPlaybackStore.ResolveTargetsAsync(database.GetDbConnection(),
                occurrence.Connections, occurrence.SourceId, occurrence.MusicId, _stop.Token);
            occurrence.Targets = resolution.Targets;
            foreach (int sourceId in resolution.ChoiceSourceIds) sync.RequestPlaybackSync(sourceId);
        }
        finally
        {
            occurrence.Resolved = true;
            if (ReferenceEquals(_occurrence, occurrence)) UpdateTimer();
        }
        TryEnqueue(occurrence);
    }

    private void SettingsChanged(FeiNiuSyncStatus status) => _dispatcher?.TryEnqueue(UpdateTimer);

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
        if (_confirmed && !_stop.IsCancellationRequested && state.Playback.IsPlaying && _occurrence is { Qualified: false } occurrence &&
            state.Playback.CurrentPlayingMusic?.Id == occurrence.MusicId && HasCurrentConnection(occurrence))
            _timer?.Start();
        else _timer?.Stop();
    }

    private static bool AnyEnabledConnection(IReadOnlyList<FeiNiuSyncSettings> connections)
    {
        for (int index = 0; index < connections.Count; index++)
            if (connections[index] is { PlaybackEnabled: true, SourceId: > 0, AccountKey.Length: > 0 }) return true;
        return false;
    }

    private bool HasCurrentConnection(Occurrence occurrence)
    {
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
                if (connections[index] is { PlaybackEnabled: true, SourceId: > 0, AccountKey.Length: > 0 } source &&
                    sync.IsPlaybackRouteCurrent(source))
                    return true;
        }
        return false;
    }

    private void Tick(DispatcherQueueTimer sender, object args) => Sample();

    private void Sample()
    {
        if (!_confirmed || !state.Playback.IsPlaying || _occurrence is not { Qualified: false } occurrence ||
            state.Playback.CurrentPlayingMusic?.Id != occurrence.MusicId || !HasCurrentConnection(occurrence) ||
            !TryReadProgress(occurrence, out var progress) || !occurrence.Progress.Advance(progress)) return;
        occurrence.Qualified = true;
        _timer?.Stop();
        TryEnqueue(occurrence);
    }

    private void TryEnqueue(Occurrence occurrence)
    {
        if (!occurrence.Qualified || occurrence.EnqueueStarted || !occurrence.Resolved || occurrence.Targets.Count == 0) return;
        occurrence.EnqueueStarted = true;
        Track(EnqueueAsync(occurrence));
    }

    private async Task EnqueueAsync(Occurrence occurrence)
    {
        var db = database.GetDbConnection();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var target in occurrence.Targets)
        {
            var settings = target.Settings;
            if (!sync.IsPlaybackRouteCurrent(settings)) continue;
            bool added = await FeiNiuPlaybackStore.EnqueueAsync(db, new()
            {
                EventId = FeiNiuPlaybackStore.EventKey(occurrence.EventId, settings.AccountKey),
                RunId = _runId, SourceId = settings.SourceId, AccountKey = settings.AccountKey,
                ConfigurationRevision = settings.Revision, MusicId = occurrence.MusicId, TrackGuid = target.TrackGuid,
                OccurredAt = occurrence.OccurredAt, EnqueuedAt = now
            }, CancellationToken.None);
            if (added) sync.RequestPlaybackSync(settings.SourceId);
        }
    }

    private async Task DrainAsync(FeiNiuSyncSettings settings, WebDavSource source, FeiNiuIdentity identity, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        token = linked.Token;
        if (!settings.PlaybackEnabled || settings.SourceId != source.Id || settings.AccountKey != identity.AccountKey) return;
        var db = database.GetDbConnection();
        while (!token.IsCancellationRequested && sync.IsPlaybackRouteCurrent(settings))
        {
            var next = await FeiNiuPlaybackStore.ClaimAsync(db, settings, _runId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), token).ConfigureAwait(false);
            if (next is null) return;
            FeiNiuPlaybackDelivery result = FeiNiuPlaybackDelivery.Unsent;
            try
            {
                token.ThrowIfCancellationRequested();
                await api.ReportPlaybackAsync(source, identity.AccountKey, next.TrackGuid, next.OccurredAt, token).ConfigureAwait(false);
                result = FeiNiuPlaybackDelivery.Reported;
            }
            catch (FeiNiuSyncException e) when (e.Failure == FeiNiuSyncFailure.UnknownWriteOutcome)
            {
                result = FeiNiuPlaybackDelivery.Uncertain;
                throw;
            }
            catch (FeiNiuSyncException e) when (e.Failure is FeiNiuSyncFailure.Rejected or FeiNiuSyncFailure.NotFound)
            {
                logger.LogDebug("FeiNiu rejected a playback report: {Failure}, {BusinessCode}", e.Failure, e.BusinessCode);
            }
            finally
            {
                await FeiNiuPlaybackStore.FinishAsync(db, next.EventId, result).ConfigureAwait(false);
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
        catch (Exception e) { logger.LogWarning("FeiNiu playback observation failed: {ExceptionType}", e.GetType().Name); }
        finally { _pending.Remove(task); }
    }

    internal Task StopAsync() => _stopping ??= StopCoreAsync();

    private async Task StopCoreAsync()
    {
        Sample();
        _stop.Cancel();
        _timer?.Stop();
        if (_timer is not null) _timer.Tick -= Tick;
        coordinator.TrackStarted -= Selecting;
        coordinator.PlaybackConfirmed -= LocalConfirmed;
        remote.PlaybackStarted -= RemoteConfirmed;
        state.Playback.PropertyChanged -= PlaybackChanged;
        sync.Changed -= SettingsChanged;
        sync.PlaybackDrain -= DrainAsync;
        Task[] pending = [.. _pending];
        try { await Task.WhenAll(pending); }
        catch (Exception) { /* Each operation is observed independently. */ }
        _occurrence = null;
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSync;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed record RemoteSyncPreview(int LocalFavorites, int RemoteFavorites, int LocalPlaylists, int RemotePlaylists);

public sealed partial class RemoteSyncService
{
    private const long FullSyncIntervalMilliseconds = 120_000;
    private readonly MusicDatabaseService _database;
    private readonly WebDavLibraryService _library;
    private readonly IRemoteSyncApi _api;
    private readonly ILogger<RemoteSyncService> _logger;
    private readonly ConcurrentDictionary<int, SourceWorker> _workers = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _accountGates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sourceChanges = new(0, 1);
    private readonly SemaphoreSlim _sourceReadGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lifecycle = new();
    private Task? _sourceLoop;
    private bool _started;

    internal RemoteSyncService(MusicDatabaseService database, WebDavLibraryService library,
        IRemoteSyncApi api, ILogger<RemoteSyncService> logger)
    {
        _database = database;
        _library = library;
        _api = api;
        _logger = logger;
    }

    public IReadOnlyList<RemoteSyncSettings> Connections => _workers.Values.Where(worker => worker.Enabled)
        .Select(worker => worker.Settings).OrderBy(settings => settings.SourceId).ToArray();

    public RemoteSyncSettings GetSettings(int sourceId) =>
        _workers.TryGetValue(sourceId, out var worker) ? worker.Settings : new(SourceId: sourceId);

    internal bool IsPlaybackRouteCurrent(RemoteSyncSettings previous) =>
        _workers.TryGetValue(previous.SourceId, out var worker) && worker.Enabled &&
        worker.Settings is { PlaybackEnabled: true } current && current.PlaybackRevision == previous.PlaybackRevision && current.AccountKey == previous.AccountKey;

    public RemoteSyncStatus GetStatus(int sourceId) =>
        _workers.TryGetValue(sourceId, out var worker) ? worker.Status : new(SourceId: sourceId);

    public event Action<RemoteSyncStatus>? Changed;
    internal event Func<RemoteSyncSettings, WebDavSource, RemoteAccountIdentity, CancellationToken, Task>? PlaybackDrain;

    private SQLiteAsyncConnection Db => _database.GetDbConnection();

    internal async Task StartAsync()
    {
        await _database.WhenInitialized.ConfigureAwait(false);
        lock (_lifecycle)
        {
            if (_started || _stop.IsCancellationRequested) return;
            _started = true;
            _database.RemoteSyncDataChanged += RequestSync;
            _library.SourcesChanged += OnSourcesChanged;
            _sourceLoop = Task.Run(WatchSourcesAsync);
        }
        await RefreshSourcesAsync(_stop.Token).ConfigureAwait(false);
    }

    internal async Task StopAsync()
    {
        Task? sourceLoop;
        lock (_lifecycle)
        {
            _database.RemoteSyncDataChanged -= RequestSync;
            _library.SourcesChanged -= OnSourcesChanged;
            _stop.Cancel();
            sourceLoop = _sourceLoop;
        }
        if (sourceLoop is not null) await sourceLoop.ConfigureAwait(false);
        await _sourceReadGate.WaitAsync().ConfigureAwait(false);
        _sourceReadGate.Release();
        foreach (var worker in _workers.Values)
        {
            if (worker.Loop is not null) await worker.Loop.ConfigureAwait(false);
            await worker.Gate.WaitAsync().ConfigureAwait(false);
            worker.Gate.Release();
        }
    }

    private void RequestSync(int sourceId)
    {
        if (!_stop.IsCancellationRequested && _workers.TryGetValue(sourceId, out var worker)) RequestFullSync(worker);
    }

    internal void RequestSync()
    {
        if (_stop.IsCancellationRequested) return;
        foreach (var worker in _workers.Values)
            if (worker.Enabled && worker.Settings.Enabled) RequestFullSync(worker);
    }

    internal void RequestPlaybackSync(int sourceId)
    {
        if (!_stop.IsCancellationRequested && _workers.TryGetValue(sourceId, out var worker) &&
            worker.Enabled && worker.Settings.PlaybackEnabled)
        {
            Signal(worker.PlaybackWake);
        }
    }

    private static void RequestFullSync(SourceWorker worker) => Signal(worker.Wake);

    private void OnSourcesChanged() => Signal(_sourceChanges);

    private static void Signal(SemaphoreSlim semaphore)
    {
        try { semaphore.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task WatchSourcesAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                bool changed = await _sourceChanges.WaitAsync(TimeSpan.FromMinutes(2), _stop.Token).ConfigureAwait(false);
                try
                {
                    await RefreshSourcesAsync(_stop.Token).ConfigureAwait(false);
                    if (changed) RequestSync();
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _logger.LogWarning("Remote sync sources refresh failed ({ErrorType})", error.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task RefreshSourcesAsync(CancellationToken token)
    {
        await _sourceReadGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Db.RunInTransactionAsync(RemoteSyncStore.EnsureSources).ConfigureAwait(false);
            var rows = await RemoteSyncStore.ReadSourcesAsync(Db).ConfigureAwait(false);
            rows.RemoveAll(row => _api.GetCapabilities(row.SourceKind) is null);
            token.ThrowIfCancellationRequested();
            var live = rows.Select(row => row.SourceId).ToHashSet();
            lock (_lifecycle)
            {
                if (_stop.IsCancellationRequested) return;
                foreach (var worker in _workers.Values)
                {
                    if (live.Contains(worker.Settings.SourceId)) continue;
                    worker.Enabled = false;
                    worker.Removed = true;
                    worker.ActiveRun?.Cancel();
                    worker.ActivePlayback?.Cancel();
                    Signal(worker.PlaybackWake);
                    Signal(worker.Wake);
                    if (worker.Loop is null || worker.Loop.IsCompleted) _workers.TryRemove(worker.Settings.SourceId, out _);
                }
                foreach (var row in rows)
                {
                    var worker = _workers.GetOrAdd(row.SourceId, id => new(id));
                    bool sourceChanged = worker.Enabled != row.SourceEnabled || worker.SourceRevision != row.SourceConfigurationRevision;
                    worker.Enabled = row.SourceEnabled;
                    worker.SourceRevision = row.SourceConfigurationRevision;
                    if (row.Revision >= worker.Settings.Revision) worker.Settings = row.ToSettings();
                    if (sourceChanged)
                    {
                        worker.ActiveRun?.Cancel();
                        worker.ActivePlayback?.Cancel();
                    }
                    if (!_started || worker.Loop is not null || !worker.Enabled) continue;
                    if (row.LastSuccessUnixMs > 0)
                        worker.Status = worker.Status with { LastSuccessUtc = DateTimeOffset.FromUnixTimeMilliseconds(row.LastSuccessUnixMs).UtcDateTime };
                    worker.Loop = Task.Run(() => Task.WhenAll(RunAsync(worker), RunPlaybackAsync(worker)));
                    RequestFullSync(worker);
                }
            }
        }
        finally { _sourceReadGate.Release(); }
    }

    public async Task<IReadOnlyList<RemoteSyncSettings>> GetSettingsForSourcesAsync(CancellationToken token = default)
    {
        await _database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        await RefreshSourcesAsync(linked.Token).ConfigureAwait(false);
        var sources = await RemoteSyncStore.ReadSourcesAsync(Db).ConfigureAwait(false);
        return sources.Where(row => _api.GetCapabilities(row.SourceKind) is not null).Select(row => row.ToSettings()).ToArray();
    }

    public async Task ConfigureAsync(int sourceId, bool favoritesEnabled, bool playlistsEnabled, bool playbackEnabled,
        CancellationToken token = default)
    {
        await _database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        token = linked.Token;
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        lock (_lifecycle)
        {
            worker.ActiveRun?.Cancel();
            if (worker.Settings.PlaybackEnabled != playbackEnabled) worker.ActivePlayback?.Cancel();
        }
        await worker.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            bool changePlayback = worker.Settings.PlaybackEnabled != playbackEnabled;
            if (changePlayback) await worker.PlaybackGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                await Db.ExecuteAsync("""
                    UPDATE RemoteSyncSource SET FavoritesEnabled=?,PlaylistsEnabled=?,PlaybackEnabled=?,Revision=Revision+1,
                        PlaybackRevision=PlaybackRevision+CASE WHEN PlaybackEnabled<>? THEN 1 ELSE 0 END
                    WHERE SourceId=? AND (FavoritesEnabled<>? OR PlaylistsEnabled<>? OR PlaybackEnabled<>?)
                    """, favoritesEnabled, playlistsEnabled, playbackEnabled, playbackEnabled, sourceId, favoritesEnabled, playlistsEnabled, playbackEnabled).ConfigureAwait(false);
                worker.Settings = await RemoteSyncStore.ReadSettingsAsync(Db, sourceId).ConfigureAwait(false);
            }
            finally { if (changePlayback) worker.PlaybackGate.Release(); }
            Publish(worker, status => status with { Problem = null });
        }
        finally { worker.Gate.Release(); }
        RequestFullSync(worker);
    }

    public async Task SyncNowAsync(int sourceId, CancellationToken token = default)
    {
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        await RunOnceAsync(worker, token, isManual: true).ConfigureAwait(false);
    }

    private async Task<SourceWorker> GetWorkerAsync(int sourceId, CancellationToken token)
    {
        await _database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        if (!_workers.TryGetValue(sourceId, out var worker))
        {
            await RefreshSourcesAsync(token).ConfigureAwait(false);
            if (!_workers.TryGetValue(sourceId, out worker)) throw new RemoteSyncException(RemoteSyncFailure.NotFound);
        }
        return worker;
    }

    private async Task RunAsync(SourceWorker worker)
    {
        try
        {
            while (!worker.Removed)
            {
                await worker.Wake.WaitAsync(TimeSpan.FromMilliseconds(FullSyncIntervalMilliseconds), _stop.Token).ConfigureAwait(false);
                if (worker.Enabled && !worker.Removed && worker.Settings.Enabled)
                    await RunOnceAsync(worker, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task RunPlaybackAsync(SourceWorker worker)
    {
        try
        {
            while (!worker.Removed)
            {
                await worker.PlaybackWake.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    try { await DrainPlaybackAsync(worker, _stop.Token).ConfigureAwait(false); }
                    finally
                    {
                        if (!worker.Removed && !_stop.IsCancellationRequested && worker.Settings is { AccountKey.Length: > 0 } settings)
                            await RefreshCountsAsync(worker, settings).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                catch (RemoteSyncException error) { Publish(worker, status => status with { Problem = error.Failure.ToString() }); }
                catch (Exception error) { _logger.LogWarning("Remote playback delivery failed ({ErrorType})", error.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task DrainPlaybackAsync(SourceWorker worker, CancellationToken token,
        WebDavSource? verifiedSource = null, RemoteAccountIdentity? verifiedIdentity = null)
    {
        if (PlaybackDrain is not { } drain) return;
        await worker.PlaybackGate.WaitAsync(token).ConfigureAwait(false);
        using var active = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        try
        {
            lock (_lifecycle) worker.ActivePlayback = active;
            var settings = worker.Settings;
            if (!worker.Enabled || worker.Removed || !settings.PlaybackEnabled || settings.AccountKey.Length == 0) return;
            var source = verifiedSource ?? await GetSourceAsync(settings.SourceId).ConfigureAwait(false);
            var identity = verifiedIdentity ?? await _api.GetIdentityAsync(source, active.Token).ConfigureAwait(false);
            if (identity.Kind != source.Kind || identity.AccountKey != settings.AccountKey)
                throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
            await drain(settings, source, identity, active.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycle) worker.ActivePlayback = null;
            worker.PlaybackGate.Release();
        }
    }

    private async Task RunOnceAsync(SourceWorker worker, CancellationToken token, bool isManual = false)
    {
        CancellationToken playbackToken = token;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        token = linked.Token;
        await worker.Gate.WaitAsync(token).ConfigureAwait(false);
        lock (_lifecycle) worker.ActiveRun = linked;
        SyncRun? run = null;
        SemaphoreSlim? acquiredAccountGate = null;
        try
        {
            var settings = worker.Settings;
            if (!worker.Enabled || !settings.Enabled) return;
            Publish(worker, status => status with { IsBusy = true, Problem = null });
            var source = await GetSourceAsync(settings.SourceId).ConfigureAwait(false);
            var identity = await _api.GetIdentityAsync(source, token).ConfigureAwait(false);
            settings = await VerifyOrEnrollAsync(worker, source, identity, token).ConfigureAwait(false);

            var accountGate = GetAccountGate(settings.AccountKey);
            await accountGate.WaitAsync(token).ConfigureAwait(false);
            acquiredAccountGate = accountGate;
            run = new(settings, source, Capabilities(source.Kind), RemoteSyncStore.Scope(settings), token) { IsManual = isManual };
            RemoteSyncException? featureError = null;
            if (settings.PlaybackEnabled)
            {
                try { await DrainPlaybackAsync(worker, playbackToken, source, identity).ConfigureAwait(false); }
                catch (RemoteSyncException error) when (error.Failure != RemoteSyncFailure.AccountChanged) { featureError = error; }
            }
            if (settings.FavoritesEnabled)
            {
                try { await SyncFavoritesAsync(run).ConfigureAwait(false); }
                catch (RemoteSyncException error) when (error.Failure != RemoteSyncFailure.AccountChanged) { featureError ??= error; }
            }
            if (settings.PlaylistsEnabled) await SyncPlaylistsAsync(run).ConfigureAwait(false);
            if (featureError is not null) throw featureError;
            var completed = DateTimeOffset.UtcNow;
            await InTransactionAsync(run, db => db.Execute("UPDATE RemoteSyncSource SET LastSuccessUnixMs=? WHERE SourceId=?",
                completed.ToUnixTimeMilliseconds(), source.Id)).ConfigureAwait(false);
            Publish(worker, status => status with { LastSuccessUtc = completed.UtcDateTime });
        }
        catch (OperationCanceledException) { }
        catch (RemoteSyncException error)
        {
            Publish(worker, status => status with { Problem = error.Failure.ToString() });
        }
        catch (Exception error)
        {
            _logger.LogWarning("Remote synchronization failed ({ErrorType})", error.GetType().Name);
            Publish(worker, status => status with { Problem = "Storage" });
        }
        finally
        {
            acquiredAccountGate?.Release();
            if (run is not null) await PublishRunChangesAsync(worker, run).ConfigureAwait(false);
            Publish(worker, status => status with { IsBusy = false });
            lock (_lifecycle) worker.ActiveRun = null;
            worker.Gate.Release();
        }
    }

    private async Task PublishRunChangesAsync(SourceWorker worker, SyncRun run)
    {
        try
        {
            worker.NeedsPublication |= run.NeedsPublication;
            if (worker.NeedsPublication && !_stop.IsCancellationRequested)
            {
                await _database.PublishRemoteSyncChangesAsync(run.Token).ConfigureAwait(false);
                if (!run.Token.IsCancellationRequested) worker.NeedsPublication = false;
            }
            await RefreshCountsAsync(worker, run.Settings).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            _logger.LogWarning("Remote synchronization publication failed ({ErrorType})", error.GetType().Name);
        }
    }

    private SemaphoreSlim GetAccountGate(string identity) => _accountGates.GetOrAdd(identity, static _ => new(1, 1));

    private async Task<RemoteSyncSettings> VerifyOrEnrollAsync(SourceWorker worker, WebDavSource source,
        RemoteAccountIdentity identity, CancellationToken token)
    {
        if (identity.Kind != source.Kind) throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
        var settings = worker.Settings;
        if (settings.AccountKey.Length == 0)
        {
            token.ThrowIfCancellationRequested();
            await Db.RunInTransactionAsync(db =>
            {
                token.ThrowIfCancellationRequested();
                RemoteSyncStore.RequireCurrent(db, settings, source.ConfigurationRevision, source.Kind);
                db.Execute("INSERT OR IGNORE INTO RemoteSyncScope(AccountKey,SourceId) VALUES(?,?)", identity.AccountKey, source.Id);
                db.Execute("UPDATE RemoteSyncSource SET AccountKey=?,Revision=Revision+1,PlaybackRevision=PlaybackRevision+1 WHERE SourceId=?", identity.AccountKey, source.Id);
            }).ConfigureAwait(false);
            worker.Settings = settings = await RemoteSyncStore.ReadSettingsAsync(Db, source.Id).ConfigureAwait(false);
            Publish(worker, static status => status);
        }
        if (!string.Equals(settings.AccountKey, identity.AccountKey, StringComparison.Ordinal))
            throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
        return settings;
    }

    private async Task RefreshCountsAsync(SourceWorker worker, RemoteSyncSettings settings)
    {
        string scope = RemoteSyncStore.Scope(settings);
        int pending = await Db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RemoteSyncOperation WHERE AccountKey=? AND Conflict=0 AND Kind<>'TrackChoice'", scope).ConfigureAwait(false);
        int conflicts = await Db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RemoteSyncOperation WHERE AccountKey=? AND Conflict=1 AND Kind<>'TrackChoice'", scope).ConfigureAwait(false);
        int ready = await CountPlaybackAsync(settings.SourceId, settings.AccountKey, RemotePlaybackDelivery.Ready, RemotePlaybackDelivery.Sending).ConfigureAwait(false);
        int uncertain = await CountPlaybackAsync(settings.SourceId, settings.AccountKey, RemotePlaybackDelivery.Uncertain, RemotePlaybackDelivery.Uncertain).ConfigureAwait(false);
        int unsent = await CountPlaybackAsync(settings.SourceId, settings.AccountKey, RemotePlaybackDelivery.Unsent, RemotePlaybackDelivery.Unsent).ConfigureAwait(false);
        Publish(worker, status => status with { Pending = pending, Conflicts = conflicts, PlaybackPending = ready, PlaybackUncertain = uncertain, PlaybackUnsent = unsent });
    }

    private Task<int> CountPlaybackAsync(int sourceId, string account, RemotePlaybackDelivery minimum, RemotePlaybackDelivery maximum) =>
        Db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE SourceId=? AND AccountKey=? AND Delivery BETWEEN ? AND ?",
            sourceId, account, minimum, maximum);

    private async Task<WebDavSource> GetSourceAsync(int sourceId)
    {
        if (await _database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false) is not { Enabled: true } source || _api.GetCapabilities(source.Kind) is null)
            throw new RemoteSyncException(RemoteSyncFailure.NotFound);
        return source;
    }

    private RemoteSyncCapabilities Capabilities(RemoteSourceKind kind) =>
        _api.GetCapabilities(kind) ?? throw new RemoteSyncException(RemoteSyncFailure.Rejected);

    private void Publish(SourceWorker worker, Func<RemoteSyncStatus, RemoteSyncStatus> update)
    {
        RemoteSyncStatus status;
        lock (worker) worker.Status = status = update(worker.Status);
        try { Changed?.Invoke(status); }
        catch (Exception error) { _logger.LogWarning("Remote sync status publication failed ({ErrorType})", error.GetType().Name); }
    }

    private sealed class SourceWorker(int sourceId)
    {
        public volatile RemoteSyncSettings Settings = new(SourceId: sourceId);
        public volatile RemoteSyncStatus Status = new(SourceId: sourceId);
        public volatile bool Enabled;
        public volatile bool Removed;
        public int SourceRevision;
        public SemaphoreSlim PlaybackWake { get; } = new(0, 1);
        public SemaphoreSlim PlaybackGate { get; } = new(1, 1);
        public CancellationTokenSource? ActivePlayback { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public SemaphoreSlim Wake { get; } = new(0, 1);
        public Task? Loop { get; set; }
        public CancellationTokenSource? ActiveRun { get; set; }
        public bool NeedsPublication { get; set; }
    }


    private Task InTransactionAsync(SyncRun run, Action<SQLiteConnection> change) => Db.RunInTransactionAsync(db =>
    {
        run.Token.ThrowIfCancellationRequested();
        RemoteSyncStore.RequireCurrent(db, run.Settings, run.Source.ConfigurationRevision, run.Source.Kind);
        change(db);
    });

    private async Task SaveIssueAsync(SyncRun run, string kind, int localId, string key, string title) =>
        await InTransactionAsync(run, db =>
        {
            db.Execute("""
                INSERT INTO RemoteSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Conflict)
                VALUES(?,?,?,?,?,1)
                ON CONFLICT(AccountKey,Kind,LocalId,ItemKey) DO UPDATE SET Conflict=1,Resolution=0
                """, run.Scope, kind, localId, key, title);
        }).ConfigureAwait(false);

    private async Task<bool> MarkAttemptAsync(SyncRun run, string kind, int localId, string key, string title, string expected, string desired,
        Func<SQLiteConnection, bool>? guard = null, Action<SQLiteConnection>? prepare = null)
    {
        bool ready = false;
        await InTransactionAsync(run, db =>
        {
            if (guard is not null && !guard(db)) return;
            var operation = ReadOperation(db, run.Scope, kind, localId, key);
            if (operation is { Conflict: true, Resolution: 0 }) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (operation is { Attempted: true } && operation.Desired == desired && operation.Expected == expected &&
                now - operation.AttemptedAt is >= 0 and < 5000) return;
            prepare?.Invoke(db);
            db.Execute("""
                INSERT INTO RemoteSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Expected,Desired,Attempted,AttemptedAt)
                VALUES(?,?,?,?,?,?,?,1,?)
                ON CONFLICT(AccountKey,Kind,LocalId,ItemKey) DO UPDATE SET Title=excluded.Title,Expected=excluded.Expected,
                    Desired=excluded.Desired,Attempted=1,AttemptedAt=excluded.AttemptedAt,Conflict=0,Resolution=0,RequestAcknowledged=0
                """, run.Scope, kind, localId, key, title, expected, desired, now);
            ready = true;
        }).ConfigureAwait(false);
        return ready;
    }

    private static RemoteSyncOperation? ReadOperation(SQLiteConnection db, string scope, string kind, int localId, string key) =>
        db.FindWithQuery<RemoteSyncOperation>(
            "SELECT * FROM RemoteSyncOperation WHERE AccountKey=? AND Kind=? AND LocalId=? AND ItemKey=?",
            scope, kind, localId, key);

    private static void DeleteOperation(SQLiteConnection db, string scope, string kind, int localId, string key) =>
        db.Execute("DELETE FROM RemoteSyncOperation WHERE AccountKey=? AND Kind=? AND LocalId=? AND ItemKey=?",
            scope, kind, localId, key);

    public async Task<IReadOnlyList<RemoteSyncIssue>> GetIssuesAsync(int sourceId, CancellationToken token = default)
    {
        var settings = (await GetWorkerAsync(sourceId, token).ConfigureAwait(false)).Settings;
        if (settings.AccountKey.Length == 0) return [];
        var rows = await Db.QueryAsync<RemoteSyncOperation>(
            "SELECT * FROM RemoteSyncOperation WHERE AccountKey=? AND Conflict=1 AND Kind<>'TrackChoice' ORDER BY Id", RemoteSyncStore.Scope(settings))
            .ConfigureAwait(false);
        return rows.Select(row => new RemoteSyncIssue(row.Id, row.Kind, row.Title,
            row.Kind is "Rename" or "Member" or "Create" or "Delete" or "Unavailable" or "Verification",
            row.Kind is "Rename" or "Member",
            row.Kind is "Create" or "Delete" or "Favorite" or "Member",
            row.Kind == "Favorite" ? row.LocalId : 0,
            row.Kind == "Favorite" ? 0 : row.LocalId,
            row.Kind is "Create" or "Delete" or "Unavailable" or "Verification" ? row.ItemKey : null)).ToArray();
    }

    public Task ResolveIssueAsync(int sourceId, long id, RemoteIssueResolution resolution, CancellationToken token = default) =>
        ChangeAccountStateAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            var row = db.FindWithQuery<RemoteSyncOperation>(
                "SELECT * FROM RemoteSyncOperation WHERE AccountKey=? AND Id=? AND Conflict=1", run.Scope, id);
            if (row is null) return;
            if (resolution == RemoteIssueResolution.KeepLocal && row.Kind is "Unavailable" or "Create" or "Delete" or "Verification")
            {
                db.Execute("UPDATE RemoteSyncPlaylistBinding SET Detached=1,DeleteRequested=0 WHERE AccountKey=? AND LocalId=?",
                    run.Scope, row.LocalId);
                db.Execute("DELETE FROM RemoteSyncOperation WHERE AccountKey=? AND LocalId=? AND Kind NOT IN ('TrackChoice','Favorite')",
                    run.Scope, row.LocalId);
            }
            else if (row.Kind is "Rename" or "Member" && resolution is RemoteIssueResolution.KeepLocal or RemoteIssueResolution.UseRemote ||
                row.Kind is "Create" or "Delete" or "Favorite" or "Member" && resolution == RemoteIssueResolution.Retry)
            {
                db.Execute("UPDATE RemoteSyncOperation SET Conflict=0,Resolution=?,Attempted=0 WHERE Id=?", resolution, row.Id);
            }
        }), requireIdentity: false, requirePlaylists: false, token);

    public async Task<IReadOnlyList<RemoteTrackChoice>> GetTrackChoicesAsync(int sourceId, int songId, CancellationToken token = default)
    {
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        var tracks = await RemoteTrackEligibility.ReadSongAsync(Db, worker.Settings.SourceId, songId).ConfigureAwait(false);
        tracks.Sort(RemoteTrackEligibility.CompareQuality);
        return tracks.Select(track => new RemoteTrackChoice(track.TrackGuid, track.Title)).ToArray();
    }

    public Task ChooseTrackAsync(int sourceId, int songId, string guid, CancellationToken token = default) =>
        ChangeAccountStateAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            if (songId <= 0 || !RemoteTrackEligibility.IsEligible(db, run.Source.Id, guid, songId))
                throw new ArgumentException(nameof(guid));
            db.Execute("""
                INSERT INTO RemoteSyncTrackSelection(AccountKey,SongId,TrackGuid) VALUES(?,?,?)
                ON CONFLICT(AccountKey,SongId) DO UPDATE SET TrackGuid=excluded.TrackGuid
                """, run.Scope, songId, guid);
            db.Execute("DELETE FROM RemoteSyncFavoritePair WHERE AccountKey=? AND SongId=? AND TrackGuid<>?", run.Scope, songId, guid);
            db.Execute("DELETE FROM RemoteSyncOperation WHERE AccountKey=? AND Kind IN ('TrackChoice','Favorite') AND LocalId=?",
                run.Scope, songId);
            RemoteSyncStore.AdvanceRevision(db);
        }), requireIdentity: false, requirePlaylists: false, token);

    private sealed record SyncRun(RemoteSyncSettings Settings, WebDavSource Source, RemoteSyncCapabilities Capabilities, string Scope, CancellationToken Token)
    {
        public bool IsManual { get; init; }
        public bool NeedsPublication { get; set; }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.FeiNiuSync;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed record FeiNiuSyncPreview(int LocalFavorites, int RemoteFavorites, int LocalPlaylists, int RemotePlaylists);

public sealed partial class FeiNiuSyncService
{
    private const long FullSyncIntervalMilliseconds = 120_000;
    private readonly MusicDatabaseService _database;
    private readonly WebDavLibraryService _library;
    private readonly IFeiNiuSyncApi _api;
    private readonly ILogger<FeiNiuSyncService> _logger;
    private readonly ConcurrentDictionary<int, SourceWorker> _workers = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _accountGates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sourceChanges = new(0, 1);
    private readonly SemaphoreSlim _sourceReadGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lifecycle = new();
    private Task? _sourceLoop;
    private bool _started;

    internal FeiNiuSyncService(MusicDatabaseService database, WebDavLibraryService library,
        IFeiNiuSyncApi api, ILogger<FeiNiuSyncService> logger)
    {
        _database = database;
        _library = library;
        _api = api;
        _logger = logger;
    }

    public IReadOnlyList<FeiNiuSyncSettings> Connections => _workers.Values.Where(worker => worker.Enabled)
        .Select(worker => worker.Settings).OrderBy(settings => settings.SourceId).ToArray();

    public FeiNiuSyncSettings GetSettings(int sourceId) =>
        _workers.TryGetValue(sourceId, out var worker) ? worker.Settings : new(SourceId: sourceId);

    internal bool IsPlaybackRouteCurrent(FeiNiuSyncSettings previous) =>
        _workers.TryGetValue(previous.SourceId, out var worker) && worker.Enabled &&
        worker.Settings is { PlaybackEnabled: true } current && current.Revision == previous.Revision && current.AccountKey == previous.AccountKey;

    public FeiNiuSyncStatus GetStatus(int sourceId) =>
        _workers.TryGetValue(sourceId, out var worker) ? worker.Status : new(SourceId: sourceId);

    public event Action<FeiNiuSyncStatus>? Changed;
    internal event Func<FeiNiuSyncSettings, WebDavSource, FeiNiuIdentity, CancellationToken, Task>? PlaybackDrain;

    private SQLiteAsyncConnection Db => _database.GetDbConnection();

    internal async Task StartAsync()
    {
        await _database.WhenInitialized.ConfigureAwait(false);
        lock (_lifecycle)
        {
            if (_started || _stop.IsCancellationRequested) return;
            _started = true;
            _database.FeiNiuDataChanged += RequestSync;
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
            _database.FeiNiuDataChanged -= RequestSync;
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
            Interlocked.Exchange(ref worker.PlaybackRequested, 1);
            Signal(worker.Wake);
        }
    }

    private static void RequestFullSync(SourceWorker worker)
    {
        Interlocked.Exchange(ref worker.FullSyncRequested, 1);
        Signal(worker.Wake);
    }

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
                    _logger.LogWarning("FeiNiu sources refresh failed ({ErrorType})", error.GetType().Name);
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
            await Db.RunInTransactionAsync(FeiNiuSyncStore.EnsureSources).ConfigureAwait(false);
            var rows = await FeiNiuSyncStore.ReadSourcesAsync(Db).ConfigureAwait(false);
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
                    if (sourceChanged) worker.ActiveRun?.Cancel();
                    if (!_started || worker.Loop is not null || !worker.Enabled) continue;
                    if (row.LastSuccessUnixMs > 0)
                        worker.Status = worker.Status with { LastSuccessUtc = DateTimeOffset.FromUnixTimeMilliseconds(row.LastSuccessUnixMs).UtcDateTime };
                    worker.Loop = Task.Run(() => RunAsync(worker));
                    RequestFullSync(worker);
                }
            }
        }
        finally { _sourceReadGate.Release(); }
    }

    public async Task<IReadOnlyList<FeiNiuSyncSettings>> GetSettingsForSourcesAsync(CancellationToken token = default)
    {
        await _database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        await RefreshSourcesAsync(linked.Token).ConfigureAwait(false);
        var sources = await FeiNiuSyncStore.ReadSourcesAsync(Db).ConfigureAwait(false);
        return sources.Select(row => row.ToSettings()).ToArray();
    }

    public async Task ConfigureAsync(int sourceId, bool favoritesEnabled, bool playlistsEnabled, bool playbackEnabled,
        CancellationToken token = default)
    {
        await _database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        token = linked.Token;
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        lock (_lifecycle) worker.ActiveRun?.Cancel();
        await worker.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            await Db.ExecuteAsync("""
                UPDATE FeiNiuSyncSource SET FavoritesEnabled=?,PlaylistsEnabled=?,PlaybackEnabled=?,Revision=Revision+1
                WHERE SourceId=? AND (FavoritesEnabled<>? OR PlaylistsEnabled<>? OR PlaybackEnabled<>?)
                """, favoritesEnabled, playlistsEnabled, playbackEnabled, sourceId, favoritesEnabled, playlistsEnabled, playbackEnabled).ConfigureAwait(false);
            worker.Settings = await FeiNiuSyncStore.ReadSettingsAsync(Db, sourceId).ConfigureAwait(false);
            Publish(worker, worker.Status with { Problem = null });
        }
        finally { worker.Gate.Release(); }
        RequestFullSync(worker);
    }

    public async Task SyncNowAsync(int sourceId, CancellationToken token = default)
    {
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        await RunOnceAsync(worker, token).ConfigureAwait(false);
    }

    private async Task<SourceWorker> GetWorkerAsync(int sourceId, CancellationToken token)
    {
        await _database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        if (!_workers.TryGetValue(sourceId, out var worker))
        {
            await RefreshSourcesAsync(token).ConfigureAwait(false);
            if (!_workers.TryGetValue(sourceId, out worker)) throw new FeiNiuSyncException(FeiNiuSyncFailure.NotFound);
        }
        return worker;
    }

    private async Task RunAsync(SourceWorker worker)
    {
        try
        {
            long nextFullSync = Environment.TickCount64 + FullSyncIntervalMilliseconds;
            while (!_stop.IsCancellationRequested && !worker.Removed)
            {
                var wait = TimeSpan.FromMilliseconds(Math.Max(0, nextFullSync - Environment.TickCount64));
                bool woke = await worker.Wake.WaitAsync(wait, _stop.Token).ConfigureAwait(false);
                bool fullSync = Interlocked.Exchange(ref worker.FullSyncRequested, 0) != 0 || !woke ||
                    Environment.TickCount64 >= nextFullSync;
                bool playback = Interlocked.Exchange(ref worker.PlaybackRequested, 0) != 0;
                if ((fullSync || playback) && worker.Enabled && !worker.Removed && worker.Settings.Enabled)
                    await RunOnceAsync(worker, _stop.Token, fullSync).ConfigureAwait(false);
                if (fullSync) nextFullSync = Environment.TickCount64 + FullSyncIntervalMilliseconds;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task RunOnceAsync(SourceWorker worker, CancellationToken token, bool fullSync = true)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        token = linked.Token;
        await worker.Gate.WaitAsync(token).ConfigureAwait(false);
        lock (_lifecycle) worker.ActiveRun = linked;
        SyncRun? run = null;
        SemaphoreSlim? acquiredAccountGate = null;
        try
        {
            var settings = worker.Settings;
            if (!worker.Enabled || !settings.Enabled || !fullSync && !settings.PlaybackEnabled) return;
            Publish(worker, worker.Status with { IsBusy = true, Problem = fullSync ? null : worker.Status.Problem });
            var source = await GetSourceAsync(settings.SourceId).ConfigureAwait(false);
            var identity = await _api.GetIdentityAsync(source, token).ConfigureAwait(false);
            settings = await VerifyOrEnrollAsync(worker, source, identity, token).ConfigureAwait(false);

            var accountGate = GetAccountGate(settings.AccountKey);
            await accountGate.WaitAsync(token).ConfigureAwait(false);
            acquiredAccountGate = accountGate;
            run = new(settings, source, FeiNiuSyncStore.Scope(settings), token);
            FeiNiuSyncException? featureError = null;
            if (settings.PlaybackEnabled && PlaybackDrain is { } drain)
            {
                try { await drain(settings, source, identity, token).ConfigureAwait(false); }
                catch (FeiNiuSyncException error) when (error.Failure != FeiNiuSyncFailure.AccountChanged) { featureError = error; }
            }
            if (fullSync && settings.FavoritesEnabled)
            {
                try { await SyncFavoritesAsync(run).ConfigureAwait(false); }
                catch (FeiNiuSyncException error) when (error.Failure != FeiNiuSyncFailure.AccountChanged) { featureError ??= error; }
            }
            if (fullSync && settings.PlaylistsEnabled) await SyncPlaylistsAsync(run).ConfigureAwait(false);
            if (featureError is not null) throw featureError;
            if (!fullSync) return;
            var completed = DateTimeOffset.UtcNow;
            await InTransactionAsync(run, db => db.Execute("UPDATE FeiNiuSyncSource SET LastSuccessUnixMs=? WHERE SourceId=?",
                completed.ToUnixTimeMilliseconds(), source.Id)).ConfigureAwait(false);
            Publish(worker, worker.Status with { LastSuccessUtc = completed.UtcDateTime });
        }
        catch (OperationCanceledException) { }
        catch (FeiNiuSyncException error)
        {
            Publish(worker, worker.Status with { Problem = error.Failure.ToString() });
        }
        catch (Exception error)
        {
            _logger.LogWarning("FeiNiu synchronization failed ({ErrorType})", error.GetType().Name);
            Publish(worker, worker.Status with { Problem = "Storage" });
        }
        finally
        {
            acquiredAccountGate?.Release();
            try
            {
                if (run is not null)
                {
                    worker.NeedsPublication |= run.NeedsPublication;
                    if (worker.NeedsPublication && !_stop.IsCancellationRequested)
                    {
                        await _database.PublishFeiNiuChangesAsync(token).ConfigureAwait(false);
                        if (!token.IsCancellationRequested) worker.NeedsPublication = false;
                    }
                    int pending = await Db.ExecuteScalarAsync<int>(
                        "SELECT COUNT(*) FROM FeiNiuSyncOperation WHERE AccountKey=? AND Conflict=0", run.Scope).ConfigureAwait(false);
                    int conflicts = await Db.ExecuteScalarAsync<int>(
                        "SELECT COUNT(*) FROM FeiNiuSyncOperation WHERE AccountKey=? AND Conflict=1", run.Scope).ConfigureAwait(false);
                    int sourceId = run.Settings.SourceId;
                    string account = run.Settings.AccountKey;
                    Publish(worker, worker.Status with
                    {
                        Pending = pending, Conflicts = conflicts,
                        PlaybackPending = await CountPlaybackAsync(sourceId, account, FeiNiuPlaybackDelivery.Ready, FeiNiuPlaybackDelivery.Sending).ConfigureAwait(false),
                        PlaybackUncertain = await CountPlaybackAsync(sourceId, account, FeiNiuPlaybackDelivery.Uncertain, FeiNiuPlaybackDelivery.Uncertain).ConfigureAwait(false),
                        PlaybackUnsent = await CountPlaybackAsync(sourceId, account, FeiNiuPlaybackDelivery.Unsent, FeiNiuPlaybackDelivery.Unsent).ConfigureAwait(false)
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                _logger.LogWarning("FeiNiu synchronization publication failed ({ErrorType})", error.GetType().Name);
            }
            Publish(worker, worker.Status with { IsBusy = false });
            lock (_lifecycle) worker.ActiveRun = null;
            worker.Gate.Release();
        }
    }

    private SemaphoreSlim GetAccountGate(string identity) => _accountGates.GetOrAdd(identity, static _ => new(1, 1));

    private async Task<FeiNiuSyncSettings> VerifyOrEnrollAsync(SourceWorker worker, WebDavSource source,
        FeiNiuIdentity identity, CancellationToken token)
    {
        var settings = worker.Settings;
        if (settings.AccountKey.Length == 0)
        {
            token.ThrowIfCancellationRequested();
            await Db.RunInTransactionAsync(db =>
            {
                token.ThrowIfCancellationRequested();
                FeiNiuSyncStore.RequireCurrent(db, settings, source.ConfigurationRevision);
                db.Execute("INSERT OR IGNORE INTO FeiNiuSyncScope(AccountKey,SourceId) VALUES(?,?)", identity.AccountKey, source.Id);
                db.Execute("UPDATE FeiNiuSyncSource SET AccountKey=?,Revision=Revision+1 WHERE SourceId=?", identity.AccountKey, source.Id);
            }).ConfigureAwait(false);
            worker.Settings = settings = await FeiNiuSyncStore.ReadSettingsAsync(Db, source.Id).ConfigureAwait(false);
            Publish(worker, worker.Status);
        }
        if (!string.Equals(settings.AccountKey, identity.AccountKey, StringComparison.Ordinal))
            throw new FeiNiuSyncException(FeiNiuSyncFailure.AccountChanged);
        return settings;
    }

    private Task<int> CountPlaybackAsync(int sourceId, string account, FeiNiuPlaybackDelivery minimum, FeiNiuPlaybackDelivery maximum) =>
        Db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM FeiNiuPlaybackOutbox WHERE SourceId=? AND AccountKey=? AND Delivery BETWEEN ? AND ?",
            sourceId, account, minimum, maximum);

    private async Task<WebDavSource> GetSourceAsync(int sourceId)
    {
        if (await _database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false) is not { Enabled: true, Kind: RemoteSourceKind.FeiNiu } source)
            throw new FeiNiuSyncException(FeiNiuSyncFailure.NotFound);
        return source;
    }

    private void Publish(SourceWorker worker, FeiNiuSyncStatus status)
    {
        worker.Status = status;
        try { Changed?.Invoke(status); }
        catch (Exception error) { _logger.LogWarning("FeiNiu status publication failed ({ErrorType})", error.GetType().Name); }
    }

    private sealed class SourceWorker(int sourceId)
    {
        public volatile FeiNiuSyncSettings Settings = new(SourceId: sourceId);
        public volatile FeiNiuSyncStatus Status = new(SourceId: sourceId);
        public volatile bool Enabled;
        public volatile bool Removed;
        public int SourceRevision;
        public int FullSyncRequested;
        public int PlaybackRequested;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public SemaphoreSlim Wake { get; } = new(0, 1);
        public Task? Loop { get; set; }
        public CancellationTokenSource? ActiveRun { get; set; }
        public bool NeedsPublication { get; set; }
    }


    private Task InTransactionAsync(SyncRun run, Action<SQLiteConnection> change) => Db.RunInTransactionAsync(db =>
    {
        run.Token.ThrowIfCancellationRequested();
        FeiNiuSyncStore.RequireCurrent(db, run.Settings, run.Source.ConfigurationRevision);
        change(db);
    });

    private async Task SaveIssueAsync(SyncRun run, string kind, int localId, string key, string title) =>
        await InTransactionAsync(run, db =>
        {
            db.Execute("""
                INSERT INTO FeiNiuSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Conflict)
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
                INSERT INTO FeiNiuSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Expected,Desired,Attempted,AttemptedAt)
                VALUES(?,?,?,?,?,?,?,1,?)
                ON CONFLICT(AccountKey,Kind,LocalId,ItemKey) DO UPDATE SET Title=excluded.Title,Expected=excluded.Expected,
                    Desired=excluded.Desired,Attempted=1,AttemptedAt=excluded.AttemptedAt,Conflict=0,Resolution=0,RequestAcknowledged=0
                """, run.Scope, kind, localId, key, title, expected, desired, now);
            ready = true;
        }).ConfigureAwait(false);
        return ready;
    }

    private static FeiNiuSyncOperation? ReadOperation(SQLiteConnection db, string scope, string kind, int localId, string key) =>
        db.FindWithQuery<FeiNiuSyncOperation>(
            "SELECT * FROM FeiNiuSyncOperation WHERE AccountKey=? AND Kind=? AND LocalId=? AND ItemKey=?",
            scope, kind, localId, key);

    private static void DeleteOperation(SQLiteConnection db, string scope, string kind, int localId, string key) =>
        db.Execute("DELETE FROM FeiNiuSyncOperation WHERE AccountKey=? AND Kind=? AND LocalId=? AND ItemKey=?",
            scope, kind, localId, key);

    public async Task<IReadOnlyList<FeiNiuSyncIssue>> GetIssuesAsync(int sourceId, CancellationToken token = default)
    {
        var settings = (await GetWorkerAsync(sourceId, token).ConfigureAwait(false)).Settings;
        if (settings.AccountKey.Length == 0) return [];
        var rows = await Db.QueryAsync<FeiNiuSyncOperation>(
            "SELECT * FROM FeiNiuSyncOperation WHERE AccountKey=? AND Conflict=1 ORDER BY Id", FeiNiuSyncStore.Scope(settings))
            .ConfigureAwait(false);
        return rows.Select(row => new FeiNiuSyncIssue(row.Id, row.Kind, row.Title,
            row.Kind is "Rename" or "Member" or "Create" or "Delete" or "Unavailable" or "Verification",
            row.Kind is "Rename" or "Member",
            row.Kind is "Create" or "Delete" or "Favorite" or "Member",
            row.Kind is "TrackChoice" or "Favorite" ? row.LocalId : 0,
            row.Kind is "TrackChoice" or "Favorite" ? 0 : row.LocalId,
            row.Kind is "Create" or "Delete" or "Unavailable" or "Verification" ? row.ItemKey : null)).ToArray();
    }

    public Task ResolveIssueAsync(int sourceId, long id, FeiNiuIssueResolution resolution, CancellationToken token = default) =>
        ChangeAccountStateAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            var row = db.FindWithQuery<FeiNiuSyncOperation>(
                "SELECT * FROM FeiNiuSyncOperation WHERE AccountKey=? AND Id=? AND Conflict=1", run.Scope, id);
            if (row is null) return;
            if (resolution == FeiNiuIssueResolution.KeepLocal && row.Kind is "Unavailable" or "Create" or "Delete" or "Verification")
            {
                db.Execute("UPDATE FeiNiuPlaylistBinding SET Detached=1,DeleteRequested=0 WHERE AccountKey=? AND LocalId=?",
                    run.Scope, row.LocalId);
                db.Execute("DELETE FROM FeiNiuSyncOperation WHERE AccountKey=? AND LocalId=? AND Kind NOT IN ('TrackChoice','Favorite')",
                    run.Scope, row.LocalId);
            }
            else if (row.Kind is "Rename" or "Member" && resolution is FeiNiuIssueResolution.KeepLocal or FeiNiuIssueResolution.UseRemote ||
                row.Kind is "Create" or "Delete" or "Favorite" or "Member" && resolution == FeiNiuIssueResolution.Retry)
            {
                db.Execute("UPDATE FeiNiuSyncOperation SET Conflict=0,Resolution=?,Attempted=0 WHERE Id=?", resolution, row.Id);
            }
        }), requireIdentity: false, requirePlaylists: false, token);

    public async Task<IReadOnlyList<FeiNiuTrackChoice>> GetTrackChoicesAsync(int sourceId, int songId, CancellationToken token = default)
    {
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        var tracks = await FeiNiuTrackEligibility.ReadSongAsync(Db, worker.Settings.SourceId, songId).ConfigureAwait(false);
        return tracks.Select(track => new FeiNiuTrackChoice(track.TrackGuid, track.Title)).ToArray();
    }

    public Task ChooseTrackAsync(int sourceId, int songId, string guid, CancellationToken token = default) =>
        ChangeAccountStateAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            if (songId <= 0 || !FeiNiuTrackEligibility.IsEligible(db, run.Source.Id, guid, songId))
                throw new ArgumentException(nameof(guid));
            db.Execute("""
                INSERT INTO FeiNiuTrackSelection(AccountKey,SongId,TrackGuid) VALUES(?,?,?)
                ON CONFLICT(AccountKey,SongId) DO UPDATE SET TrackGuid=excluded.TrackGuid
                """, run.Scope, songId, guid);
            db.Execute("DELETE FROM FeiNiuFavoritePair WHERE AccountKey=? AND SongId=? AND TrackGuid<>?", run.Scope, songId, guid);
            db.Execute("DELETE FROM FeiNiuSyncOperation WHERE AccountKey=? AND Kind IN ('TrackChoice','Favorite') AND LocalId=?",
                run.Scope, songId);
            FeiNiuSyncStore.AdvanceRevision(db);
        }), requireIdentity: false, requirePlaylists: false, token);

    private sealed record SyncRun(FeiNiuSyncSettings Settings, WebDavSource Source, string Scope, CancellationToken Token)
    {
        public bool NeedsPublication { get; set; }
    }
}

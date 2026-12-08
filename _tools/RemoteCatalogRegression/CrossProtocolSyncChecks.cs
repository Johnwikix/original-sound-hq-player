using System.Collections.Concurrent;
using System.Diagnostics;
using BassPlayerIpc.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.RemoteSync;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.State;
using static LiveRemoteSyncChecks;
using static Program;
using static SyncHttpFixture;

internal static class CrossProtocolSyncChecks
{
    internal static Task RunAsync(CancellationToken token) => TestDispatcher.RunAsync(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("remote-sync-coexist-");
        try
        {
            var db = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, InitializeAsync, _ => { });
            try { await VerifyAsync(db, token); }
            finally { await db.CloseAsync(); }
        }
        finally { directory.Delete(recursive: true); }
    });

    private static async Task VerifyAsync(SQLiteAsyncConnection db, CancellationToken token)
    {
        var database = new MusicDatabaseService(db);
        using var library = new WebDavLibraryService(database);
        using var unusedHttp = new RemoteMediaHttp();
        var fei = new Peer(RemoteSourceKind.FeiNiu, ((IRemoteSyncProvider)new FeiNiuProvider(unusedHttp)).Capabilities);
        var jelly = new Peer(RemoteSourceKind.Jellyfin, new JellyfinProvider(unusedHttp).Capabilities);
        var navi = new Peer(RemoteSourceKind.Navidrome, new NavidromeProvider(unusedHttp).Capabilities);
        Peer[] peers = [fei, jelly, navi];
        foreach (var peer in peers) await AddPeerAsync(peer);

        var song = new SongRecord { Title = "Same recording" };
        await db.InsertAsync(song);
        var localFlac = new Music { SongId = song.Id, Title = song.Title, SourceId = 0, Extension = "flac", Path = "local.flac" };
        await db.InsertAsync(localFlac);
        foreach (var peer in peers) await AddTrackAsync(peer, song.Id, peer.Track);
        var navSecond = await AddSideTrackAsync(navi, "nav-2");
        var navThird = await AddSideTrackAsync(navi, "nav-3");
        var navFourth = await AddSideTrackAsync(navi, "nav-4");

        var api = new RemoteSyncApi(library);
        var engine = new RemoteSyncService(database, library, api, NullLogger<RemoteSyncService>.Instance);
        try
        {
            foreach (var peer in peers)
            {
                await engine.ConfigureAsync(peer.SourceId, true, true, true, RemoteSyncMode.Bidirectional, token);
                await SyncAsync(peer);
            }

            jelly.Favorites.Add(jelly.Track);
            await SyncAsync(jelly);
            foreach (var peer in peers) await SyncAsync(peer);
            Check(await IsLocalFavoriteAsync() && fei.Favorites.Count == 0 && navi.Favorites.Count == 0 &&
                fei.FavoriteWrites + navi.FavoriteWrites == 0, "Jellyfin favorite pull must not transmit to other protocols");
            navi.Favorites.Add(navi.Track);
            await SyncAsync(navi);
            jelly.Favorites.Remove(jelly.Track);
            await SyncAsync(jelly);
            string origin = await db.ExecuteScalarAsync<string>("SELECT AccountKey FROM RemoteSyncFavoriteOrigin");
            Check(await IsLocalFavoriteAsync() && origin == RemoteSyncStore.Scope(engine.GetSettings(navi.SourceId)),
                "Jellyfin unfavorite transfers the local origin to Navidrome");
            await EditFavoriteAsync(db, localFlac, false);
            foreach (var peer in peers) await SyncAsync(peer);
            await EditFavoriteAsync(db, localFlac, true);
            foreach (var peer in peers) await SyncAsync(peer);
            Check(peers.All(peer => peer.Favorites.SetEquals([peer.Track]) && peer.FavoriteWrites > 0),
                "explicit local heart reaches every enabled protocol");

            var authored = new PlayList { Name = "Local cross protocol" };
            await db.InsertAsync(authored);
            foreach (var peer in peers)
            {
                peer.Playlists.Add(peer.Track, peer.Playlist(peer.Track, authored.Name));
                var result = await engine.SyncSameNamePlaylistsAsync(peer.SourceId, token);
                Check(result is { Paired: 1, AwaitingPermission: 0 }, "verified same-name pairing needs no permission probe");
            }
            var bindings = await db.QueryAsync<RemoteSyncPlaylistBinding>("SELECT * FROM RemoteSyncPlaylistBinding WHERE LocalId=?", authored.Id);
            Check(bindings.Count == 3 && bindings.Select(binding => binding.AccountKey).Distinct().Count() == 3 &&
                bindings.All(binding => !binding.VerificationPending && binding.AddPermission == RemoteSyncPlaylistAddPermission.Unverified),
                "one authored local playlist binds in three scopes with no verification state");

            const string mirror = "Cloud-only mirror";
            jelly.Playlists.Add("mirror", jelly.Playlist("mirror", mirror));
            await engine.ImportPlaylistAsync(jelly.SourceId, "mirror", token);
            foreach (var peer in new[] { fei, navi })
            {
                peer.Playlists.Add("mirror", peer.Playlist("mirror", mirror));
                Check((await engine.SyncSameNamePlaylistsAsync(peer.SourceId, token)).Paired == 0,
                    "Jellyfin mirror is excluded from same-name pairs on other protocols");
            }

            var shared = jelly.Playlist("shared", "Editable shared");
            jelly.Playlists.Add("shared", shared with { Playlist = shared.Playlist with { Owned = false, CanDelete = false } });
            jelly.Playlists.Add("mixed", jelly.Playlist("mixed", "Mixed") with { NonAudioEntryCount = 1 });
            foreach (string id in new[] { "shared", "mixed" })
            {
                await engine.ImportPlaylistAsync(jelly.SourceId, id, token);
                var boundList = await db.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name=?", jelly.Playlists[id].Playlist.Name);
                await RejectAsync(() => engine.DeletePlaylistPairAsync(jelly.SourceId, boundList.Id, id, jelly.Identity.AccountKey, token),
                    RemoteSyncFailure.Forbidden);
                Check(await db.FindAsync<PlayList>(boundList.Id) is not null && jelly.Playlists.ContainsKey(id),
                    "pair delete preserves both sides when permission or non-audio guard fails");
            }

            var batch = navi.Playlist("batch", "Index batch", navi.Track, "nav-2", "nav-3", "nav-4");
            navi.Playlists.Add("batch", batch);
            await engine.ImportPlaylistAsync(navi.SourceId, "batch", token);
            await SyncAsync(navi);
            var localBatch = await db.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name='Index batch'");
            await RemoveLocalAsync(db, localBatch.Id, song.Id);
            await RemoveLocalAsync(db, localBatch.Id, navThird.SongId);
            await RemoveLocalAsync(db, localBatch.Id, navFourth.SongId);
            navi.OverrideDetails = (id, read) => id == "batch" && read > 1
                ? navi.Playlist(id, "Index batch", navi.Track, "nav-3", "nav-2", "nav-4") : null;
            await SyncAsync(navi);
            Check(navi.Removals.Count == 0 && navi.Playlists["batch"].Entries.Count == 4,
                "Navidrome same-timestamp drift blocks deletion even when the target index still matches");
            navi.OverrideDetails = (id, _) => id == "batch" && navi.Removals.Count == 1
                ? navi.Playlist(id, "Index batch", "nav-3", "nav-2", "nav-4") : null;
            await SyncAsync(navi);
            Check(navi.Removals.SequenceEqual([0]) && navi.Playlists["batch"].Entries.Count == 3,
                "Navidrome stops the batch when a confirmed deletion is accompanied by a conflicting reorder");
            navi.OverrideDetails = null;
            await SyncAsync(navi);
            Check(navi.Removals.SequenceEqual([0, 1, 1]) && navi.Playlists["batch"].TrackGuids.SequenceEqual(["nav-2"]) && navSecond.SongId > 0,
                "Navidrome manual sync finishes both stable removals using the shifted index from each fresh snapshot");

            await VerifyWindowsAsync(db, engine, peers, localFlac, token);
            foreach (var peer in peers) await engine.ConfigureAsync(peer.SourceId, false, false, true, token);
            await engine.StartAsync();
            await VerifyPlaybackAsync(db, database, engine, api, peers, localFlac, token);
        }
        finally { await engine.StopAsync(); }

        Console.WriteLine("PASS coexistence: three protocols, playlist scopes, local and FeiNiu playback fan-out, independent delivery and missing tracks");

        Task<bool> IsLocalFavoriteAsync() => db.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=?", song.Id);

        async Task SyncAsync(Peer peer)
        {
            await engine.SyncNowAsync(peer.SourceId, token);
            Check(engine.GetStatus(peer.SourceId).Problem is null, $"Unexpected {peer.Kind} engine failure: {engine.GetStatus(peer.SourceId).Problem}");
        }

        async Task AddPeerAsync(Peer peer)
        {
            var source = new WebDavSource { Kind = peer.Kind };
            await db.InsertAsync(source);
            peer.SourceId = source.Id;
            library.Connect(source, peer, new(new("https://coexistence.invalid/"), "fixture", ""));
        }

        async Task<Music> AddTrackAsync(Peer peer, int songId, string track)
        {
            var music = new Music { SourceId = peer.SourceId, Path = $"remote://{peer.SourceId}/{track}", SongId = songId, Title = track };
            await db.InsertAsync(music);
            await db.InsertAsync(new RemoteTrack { MusicId = music.Id, SourceId = peer.SourceId, Href = track });
            return music;
        }

        async Task<Music> AddSideTrackAsync(Peer peer, string track)
        {
            var side = new SongRecord { Title = track };
            await db.InsertAsync(side);
            return await AddTrackAsync(peer, side.Id, track);
        }
    }

    private static async Task VerifyWindowsAsync(SQLiteAsyncConnection db, RemoteSyncService engine, Peer[] peers, Music music, CancellationToken token)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nav = peers.Single(peer => peer.Kind == RemoteSourceKind.Navidrome);
        var navSettings = engine.GetSettings(nav.SourceId);
        await engine.ConfigureAsync(nav.SourceId, false, true, true, token);
        Check(engine.IsPlaybackRouteCurrent(navSettings), "favorite toggle interrupted a listening occurrence");
        foreach (var peer in peers)
        {
            var settings = engine.GetSettings(peer.SourceId);
            foreach (var (key, run, time) in new[]
            {
                ("within-window", "current", now - 45_000), ("expired", "current", now - 45_001),
                ("previous-run", "previous", now - 1_000)
            })
            {
                Check(await RemotePlaybackStore.EnqueueAsync(db, new()
                {
                    EventId = peer.Track + key, RunId = run, SourceId = settings.SourceId, AccountKey = settings.AccountKey,
                    ConfigurationRevision = settings.PlaybackRevision, MusicId = music.Id, TrackGuid = peer.Track,
                    OccurredAt = time, EnqueuedAt = time
                }, token), "playback delivery window fixture could not enqueue");
            }
            var claim = await RemotePlaybackStore.ClaimAsync(db, settings, "current", now, token);
            Check(claim?.EventId == peer.Track + "within-window" && claim.OccurredAt == now - 45_000 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE SourceId=? AND Delivery=?",
                    peer.SourceId, RemotePlaybackDelivery.Unsent) == 2,
                $"{peer.Kind} must honor the 45-second boundary and discard expired or previous-run records");
            await RemotePlaybackStore.FinishAsync(db, claim!.EventId, RemotePlaybackDelivery.Reported);
        }
        await engine.ConfigureAsync(nav.SourceId, false, true, false, token);
        await engine.ConfigureAsync(nav.SourceId, false, true, true, token);
        Check(!engine.IsPlaybackRouteCurrent(navSettings), "disabling and re-enabling playback revived an old occurrence");
        await db.ExecuteAsync("DELETE FROM RemoteSyncPlaybackOutbox");
    }

    private static async Task VerifyPlaybackAsync(SQLiteAsyncConnection db, MusicDatabaseService database, RemoteSyncService engine,
        IRemoteSyncApi api, Peer[] peers, Music local, CancellationToken token)
    {
        var fei = peers.Single(peer => peer.Kind == RemoteSourceKind.FeiNiu);
        var nav = peers.Single(peer => peer.Kind == RemoteSourceKind.Navidrome);
        var jelly = peers.Single(peer => peer.Kind == RemoteSourceKind.Jellyfin);
        var state = new AppState();
        var coordinator = new PlaybackCoordinator();
        var ipc = new IpcService();
        var dispatcher = new DispatcherQueue();
        var logger = new PlaybackLogger();
        var remote = new RemotePlaybackService();
        remote.PlaybackCompleted += _ => ipc.Snapshot = default;
        var bridge = new RemotePlaybackBridge(state, coordinator, remote, ipc, engine, database, api, logger);
        bridge.Start(dispatcher);
        try
        {
            state.Playback.CurrentPlayingMusic = local;
            state.Playback.IsPlaying = true;
            long frequency = Stopwatch.Frequency;
            var sample = new ProgressSnapshot(1, 0, 0, 10_000, frequency, true, PlaybackId: 1);
            ipc.Snapshot = sample;
            coordinator.Confirm(local, sample);
            coordinator.Confirm(local, sample);
            dispatcher.Timer.Advance();
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox") == 0 &&
                peers.All(peer => peer.AttemptedReports == 0), "confirmation without rendered progress sent a playback report");
            var rows = await EventuallyAsync(async () =>
            {
                var reports = await db.QueryAsync<RemotePlaybackEvent>("SELECT * FROM RemoteSyncPlaybackOutbox WHERE Delivery=? ORDER BY SourceId",
                    RemotePlaybackDelivery.Reported);
                return reports.Count == peers.Length ? reports : null;
            }, async () => { Advance(1); await Task.Delay(25, token); },
                "first render interval did not report to all enabled sources", 100);
            Check(rows.Count == 3 && rows.All(row => row.MusicId == local.Id && row.PlayedMs == 1000 && row.PositionMs == 1000) &&
                rows.Select(row => row.TrackGuid).SequenceEqual(peers.Select(peer => peer.Track)) &&
                rows.Select(row => row.OccurredAt).Distinct().Count() == 1 && peers.All(peer => peer.AttemptedReports == 1),
                "all three protocols must report once at the first continuous interval for their own catalog version");
            Advance(2);
            Advance(3);

            fei.IdentityUnavailable = true;
            nav.FailedReport = RemoteSyncFailure.Connection;
            jelly.FailedReport = RemoteSyncFailure.UnknownWriteOutcome;
            coordinator.LocalPlaybackOccurrence = 2;
            sample = sample with { PlaybackId = 2 };
            ipc.Snapshot = sample;
            coordinator.Confirm(local, sample);
            await EventuallyAsync(async () => fei.IdentityFailed &&
                await DeliveryCountAsync(fei.SourceId, RemotePlaybackDelivery.Ready) == 1 &&
                await DeliveryCountAsync(nav.SourceId, RemotePlaybackDelivery.Unsent) == 1 &&
                await DeliveryCountAsync(jelly.SourceId, RemotePlaybackDelivery.Uncertain) == 1 ? fei : null,
                async () => { Advance(1); await Task.Delay(25, token); },
                "preflight, claimed and ambiguous playback failures did not settle as ready, unsent and uncertain", 100);
            Check(fei.AttemptedReports == 1, "failed identity preflight reached a report submission");
            fei.IdentityUnavailable = false;
            nav.FailedReport = null;
            jelly.FailedReport = null;
            engine.RequestPlaybackSync(nav.SourceId);
            engine.RequestPlaybackSync(jelly.SourceId);
            await engine.SyncNowAsync(nav.SourceId, token);
            await engine.SyncNowAsync(jelly.SourceId, token);
            await engine.SyncNowAsync(fei.SourceId, token);
            Check(fei.Reports.Count == 2 && await DeliveryCountAsync(fei.SourceId, RemotePlaybackDelivery.Reported) == 2 &&
                nav.AttemptedReports == 2 && jelly.AttemptedReports == 2 && logger.Warnings == 0,
                "a later wake must deliver a ready record without replaying failed or uncertain submissions");

            jelly.BlockListing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await engine.ConfigureAsync(jelly.SourceId, false, true, true, token);
            await jelly.ListingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var feiMusic = await FindMusicAsync(db, fei.SourceId, fei.Track);
            state.Playback.CurrentPlayingMusic = feiMusic;
            try
            {
                var shortTrack = sample with { Epoch = -2, PlaybackId = 42, TotalMs = 2000 };
                remote.Confirm(feiMusic, shortTrack);
                var end = shortTrack with { Playing = false, CurrentMs = 2000, Timestamp = 3 * frequency };
                ipc.Snapshot = end;
                dispatcher.Timer.Advance(); // EOF clock is already visible before the UI completion callback runs.
                remote.End(end with { PlaybackId = 41 });
                remote.End(end);
                var remoteRows = await EventuallyAsync(async () =>
                {
                    var reports = await db.QueryAsync<RemotePlaybackEvent>(
                        "SELECT * FROM RemoteSyncPlaybackOutbox WHERE MusicId=? AND Delivery=? ORDER BY SourceId",
                        feiMusic.Id, RemotePlaybackDelivery.Reported);
                    return reports.Count == peers.Length ? reports : null;
                }, () => Task.Delay(25, token),
                    "short remote EOF report waited for the blocked Jellyfin reconciliation or lost the final clock");
                Check(remoteRows.Select(row => row.TrackGuid).SequenceEqual(peers.Select(peer => peer.Track)) &&
                    remoteRows.Select(row => row.PlaySessionId).Distinct().Count() == 1 &&
                    remoteRows.All(row => row.PlayedMs == 2000) && peers.All(peer => peer.AttemptedReports == 3) &&
                    fei.Reports.Count == 3 && nav.Reports.Count == 2 && jelly.Reports.Count == 2,
                    "one FeiNiu playback reports once per matching service using each catalog's track and the same occurrence");
            }
            finally { jelly.BlockListing.TrySetResult(); }

            await db.ExecuteAsync("UPDATE RemoteTrack SET Missing=1 WHERE SourceId=? AND Href=?", jelly.SourceId, jelly.Track);
            fei.FailedReport = RemoteSyncFailure.UnknownWriteOutcome;
            sample = sample with { Epoch = -3, PlaybackId = 43 };
            ipc.Snapshot = sample;
            remote.Confirm(feiMusic, sample);
            await EventuallyAsync(async () =>
                await DeliveryCountAsync(fei.SourceId, RemotePlaybackDelivery.Uncertain) == 1 &&
                await DeliveryCountAsync(nav.SourceId, RemotePlaybackDelivery.Reported) == 3 ? nav : null,
                async () => { Advance(1); await Task.Delay(25, token); },
                "Navidrome did not report the FeiNiu playback when the FeiNiu report failed and Jellyfin had no track", 100);
            fei.FailedReport = null;
            await engine.SyncNowAsync(fei.SourceId, token);
            Check(fei.AttemptedReports == 4 && nav.AttemptedReports == 4 && jelly.AttemptedReports == 3 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE MusicId=? AND SourceId=?",
                    feiMusic.Id, jelly.SourceId) == 1,
                "an unavailable version stays out of the outbox and an uncertain write is never sent again");

            void Advance(int seconds)
            {
                ipc.Snapshot = sample with { CurrentMs = seconds * 1000, Timestamp = (seconds + 1) * frequency };
                dispatcher.Timer.Advance();
            }

            Task<int> DeliveryCountAsync(int sourceId, RemotePlaybackDelivery delivery) => db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE SourceId=? AND Delivery=?", sourceId, delivery);

        }
        finally { await bridge.StopAsync(); }
    }

    private sealed class PlaybackLogger : Microsoft.Extensions.Logging.ILogger<RemotePlaybackBridge>
    {
        internal int Warnings { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning) Warnings++;
        }
    }

    private sealed class Peer(RemoteSourceKind kind, RemoteSyncCapabilities capabilities) : IRemoteSyncProvider
    {
        public RemoteSourceKind Kind { get; } = kind;
        public RemoteSyncCapabilities Capabilities { get; } = capabilities;
        internal RemoteAccountIdentity Identity { get; } = new(kind, "same", "account");
        internal string Track => Kind.ToString();
        internal int SourceId { get; set; }
        internal HashSet<string> Favorites { get; } = [];
        internal Dictionary<string, RemotePlaylistSnapshot> Playlists { get; } = [];
        internal Queue<int> Removals { get; } = [];
        internal Func<string, int, RemotePlaylistSnapshot?>? OverrideDetails { get; set; }
        internal ConcurrentQueue<RemotePlaybackReport> Reports { get; } = new();
        internal volatile bool IdentityUnavailable;
        internal volatile bool IdentityFailed;
        internal volatile int AttemptedReports;
        internal int FavoriteWrites { get; private set; }
        internal RemoteSyncFailure? FailedReport;
        internal TaskCompletionSource? BlockListing;
        internal TaskCompletionSource ListingEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _detailReads;

        internal RemotePlaylistSnapshot Playlist(string id, string name, params string[] tracks) =>
            new(new(id, name, true, true, UpdatedAt: 1), tracks.Select((track, i) => new RemotePlaylistTrackEntry(track, Index: i)).ToArray());

        public Task<RemoteAccountIdentity> ReadSyncIdentityAsync(CatalogSession session, CancellationToken token)
        {
            if (!IdentityUnavailable) return Task.FromResult(Identity);
            IdentityFailed = true;
            throw new RemoteSyncException(RemoteSyncFailure.Connection);
        }
        public Task<IReadOnlySet<string>> ReadFavoritesAsync(CatalogSession session, CancellationToken token, string? account = null) =>
            Task.FromResult<IReadOnlySet<string>>(Favorites.ToHashSet());
        public Task SetFavoriteAsync(CatalogSession session, string account, string guid, bool favorite, CancellationToken token)
        {
            FavoriteWrites++;
            if (favorite) Favorites.Add(guid);
            else Favorites.Remove(guid);
            return Task.CompletedTask;
        }

        public async Task<IReadOnlyList<RemotePlaylist>> ReadPlaylistsAsync(CatalogSession session, CancellationToken token, string? account = null)
        {
            _detailReads = 0;
            if (BlockListing is { } block)
            {
                ListingEntered.TrySetResult();
                await block.Task.WaitAsync(token);
            }
            return Playlists.Values.Select(value => value.Playlist).ToArray();
        }

        public Task<RemotePlaylistSnapshot> ReadPlaylistAsync(CatalogSession session, string id, CancellationToken token, string? account = null) =>
            Task.FromResult(OverrideDetails?.Invoke(id, id == "batch" ? ++_detailReads : 0) ?? Playlists[id]);

        public Task SetPlaylistTrackAsync(CatalogSession session, string account, string id, RemotePlaylistTrackMutation mutation, CancellationToken token)
        {
            var snapshot = Playlists[id];
            Check(!mutation.Included && mutation.Index is int i && snapshot.Entries[i].TrackGuid == mutation.TrackGuid,
                "unexpected or stale playlist write in coexistence test");
            Removals.Enqueue(mutation.Index!.Value);
            Playlists[id] = Playlist(id, snapshot.Playlist.Name, snapshot.TrackGuids.Where(track => track != mutation.TrackGuid).ToArray());
            return Task.CompletedTask;
        }

        public Task ReportPlaybackAsync(CatalogSession session, string account, RemotePlaybackReport report, CancellationToken token)
        {
            AttemptedReports++;
            if (FailedReport is { } error) throw new RemoteSyncException(error);
            Reports.Enqueue(report);
            return Task.CompletedTask;
        }

        public RemoteSyncException ClassifyConnectionFailure(WebDavException error) => RemoteSyncHttp.Classify(error);
        public Task<IReadOnlyList<RemotePlayHistoryEntry>> ReadPlayHistoryAsync(CatalogSession session, CancellationToken token, string? account = null) =>
            Task.FromResult<IReadOnlyList<RemotePlayHistoryEntry>>([]);
        public Task<string> CreatePlaylistAsync(CatalogSession session, string account, string name, CancellationToken token) => throw new NotSupportedException();
        public Task RenamePlaylistAsync(CatalogSession session, string account, string id, string name, CancellationToken token, bool proof = false) =>
            throw new NotSupportedException();
        public Task DeletePlaylistAsync(CatalogSession session, string account, string id, string expectedFingerprint, CancellationToken token, bool proof = false) =>
            throw new NotSupportedException();
        public Task<CatalogSession> AuthenticateAsync(Uri root, string user, string password, CancellationToken token, string? device = null) =>
            throw new NotSupportedException();
        public Task ProbeAsync(CatalogSession session, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<CatalogTrack> EnumerateAsync(CatalogSession session, CancellationToken token) => throw new NotSupportedException();
        public Task<WebDavResponse> OpenAudioAsync(CatalogSession session, string id, long? start, long? end, bool foreground, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<WebDavResponse> OpenCoverAsync(CatalogSession session, string id, CancellationToken token) => throw new NotSupportedException();
    }
}

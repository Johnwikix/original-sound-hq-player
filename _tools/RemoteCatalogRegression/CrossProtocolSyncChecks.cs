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

        var api = new RemoteSyncApi(library);
        var engine = new RemoteSyncService(database, library, api, NullLogger<RemoteSyncService>.Instance);
        try
        {
            foreach (var peer in peers)
            {
                await engine.ConfigureAsync(peer.SourceId, true, true, true, token);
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

            var batch = navi.Playlist("batch", "Index batch", navi.Track, "nav-2", "nav-3");
            navi.Playlists.Add("batch", batch);
            await engine.ImportPlaylistAsync(navi.SourceId, "batch", token);
            await SyncAsync(navi);
            var localBatch = await db.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name='Index batch'");
            await RemoveLocalAsync(db, localBatch.Id, song.Id);
            await RemoveLocalAsync(db, localBatch.Id, navThird.SongId);
            navi.OverrideDetails = (id, read) => id == "batch" && read > 1
                ? navi.Playlist(id, "Index batch", navi.Track, "nav-3", "nav-2") : null;
            await SyncAsync(navi);
            Check(navi.Removals.Count == 0 && navi.Playlists["batch"].Entries.Count == 3,
                "Navidrome same-timestamp drift blocks deletion even when the target index still matches");
            navi.OverrideDetails = null;
            await SyncAsync(navi);
            Check(navi.Removals.Count == 1 && navi.Playlists["batch"].Entries.Count == 2,
                "Navidrome reconciliation sends one index delete per snapshot");
            await SyncAsync(navi);
            Check(navi.Removals.Count == 2 && navi.Playlists["batch"].TrackGuids.SequenceEqual(["nav-2"]) && navSecond.SongId > 0,
                "Navidrome next pass deletes using the shifted index from a fresh snapshot");

            await VerifyWindowsAsync(db, engine.GetSettings(navi.SourceId), navi, localFlac, token);
            foreach (var peer in peers) await engine.ConfigureAsync(peer.SourceId, false, false, true, token);
            await engine.StartAsync();
            await VerifyPlaybackAsync(db, database, engine, api, peers, localFlac, token);
        }
        finally { await engine.StopAsync(); }

        Console.WriteLine("PASS coexistence: FLAC plus three protocols, favorite origin and fan-out, playlist scopes, deletion guards, independent playback wakes and historical retry");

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

    private static async Task VerifyWindowsAsync(SQLiteAsyncConnection db, RemoteSyncSettings settings, Peer nav, Music music, CancellationToken token)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long window = nav.Capabilities.PlaybackDispatchWindowMs;
        foreach (var (key, time) in new[] { ("nav-still-valid", now - window), ("nav-expired", now - window - 1) })
            Check(await RemotePlaybackStore.EnqueueAsync(db, new()
            {
                EventId = key, RunId = "previous", SourceId = settings.SourceId, AccountKey = settings.AccountKey,
                ConfigurationRevision = settings.Revision, MusicId = music.Id, TrackGuid = nav.Track,
                OccurredAt = time, EnqueuedAt = time
            }, token), "Navidrome history fixture could not enqueue");
        var claim = await RemotePlaybackStore.ClaimAsync(db, settings, "new", now, nav.Capabilities, token);
        Check(claim is { EventId: "nav-still-valid" } && claim.OccurredAt == now - window &&
            await db.ExecuteScalarAsync<RemotePlaybackDelivery>("SELECT Delivery FROM RemoteSyncPlaybackOutbox WHERE EventId='nav-expired'") ==
                RemotePlaybackDelivery.Unsent, "Navidrome resumes the exact 14-day boundary and drops an older event");
        await RemotePlaybackStore.FinishAsync(db, claim!.EventId, RemotePlaybackDelivery.Reported);
        await db.ExecuteAsync("DELETE FROM RemoteSyncPlaybackOutbox");
    }

    private static async Task VerifyPlaybackAsync(SQLiteAsyncConnection db, MusicDatabaseService database, RemoteSyncService engine,
        IRemoteSyncApi api, Peer[] peers, Music local, CancellationToken token)
    {
        var nav = peers.Single(peer => peer.Kind == RemoteSourceKind.Navidrome);
        var state = new AppState();
        var coordinator = new PlaybackCoordinator();
        var ipc = new IpcService();
        var dispatcher = new DispatcherQueue();
        var logger = new PlaybackLogger();
        var bridge = new RemotePlaybackBridge(state, coordinator, new(), ipc, engine, database, api, logger);
        bridge.Start(dispatcher);
        try
        {
            state.Playback.CurrentPlayingMusic = local;
            state.Playback.IsPlaying = true;
            long frequency = Stopwatch.Frequency;
            var sample = new ProgressSnapshot(1, 0, 0, 10_000, frequency, true, PlaybackId: 1);
            ipc.Snapshot = sample;
            coordinator.Confirm(local, sample);
            await nav.NowPlayingSeen.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            coordinator.Confirm(local, sample);
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox") == 0,
                "now playing creates no outbox record");
            Advance(1);
            await EventuallyAsync(async () => await db.FindWithQueryAsync<RemotePlaybackEvent>(
                "SELECT * FROM RemoteSyncPlaybackOutbox WHERE SourceId=? AND Delivery=?", peers[0].SourceId, RemotePlaybackDelivery.Reported),
                () => Task.Delay(50, token), "FeiNiu first-progress wake did not report", 100);
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox") == 1 &&
                peers[0].Reports.Count == 1 && peers[1].Reports.IsEmpty && nav.Reports.IsEmpty,
                "first render interval reports to FeiNiu alone");

            nav.FailedReport = RemoteSyncFailure.Connection;
            for (int second = 2; second <= 5; second++) Advance(second);
            await EventuallyAsync(async () =>
            {
                var ready = await db.FindWithQueryAsync<RemotePlaybackEvent>(
                    "SELECT * FROM RemoteSyncPlaybackOutbox WHERE SourceId=? AND Delivery=?", nav.SourceId, RemotePlaybackDelivery.Ready);
                return nav.AttemptedReports == 1 && peers[1].Reports.Count == 1 ? ready : null;
            }, () => Task.Delay(50, token), "Navidrome connection failure did not leave a ready row and Jellyfin did not report", 100);
            nav.FailedReport = null;
            engine.RequestPlaybackSync(nav.SourceId);
            await EventuallyAsync(async () => await db.FindWithQueryAsync<RemotePlaybackEvent>(
                "SELECT * FROM RemoteSyncPlaybackOutbox WHERE SourceId=? AND Delivery=?", nav.SourceId, RemotePlaybackDelivery.Reported),
                () => Task.Delay(50, token), "Navidrome next wake did not resend the ready event", 100);
            var rows = await db.QueryAsync<RemotePlaybackEvent>("SELECT * FROM RemoteSyncPlaybackOutbox ORDER BY SourceId");
            Check(rows.Count == 3 && rows.All(row => row.MusicId == local.Id && row.Delivery == RemotePlaybackDelivery.Reported) &&
                rows.Select(row => row.TrackGuid).SequenceEqual(peers.Select(peer => peer.Track)) &&
                rows.Select(row => row.PlayedMs).SequenceEqual([1000L, 5000L, 5000L]) && nav.AttemptedReports == 2 &&
                peers[0].NowPlayingCalls == 0 && peers[1].NowPlayingCalls == 0 && nav.NowPlayingCalls == 1 && logger.Warnings == 0,
                "per-protocol threshold, now-playing capability, silent failure, and exactly one reported event per account");

            void Advance(int seconds)
            {
                ipc.Snapshot = sample with { CurrentMs = seconds * 1000, Timestamp = (seconds + 1) * frequency };
                dispatcher.Timer.Advance();
            }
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
        internal volatile int AttemptedReports;
        internal int FavoriteWrites { get; private set; }
        internal int NowPlayingCalls { get; private set; }
        internal TaskCompletionSource NowPlayingSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal RemoteSyncFailure? FailedReport;
        private int _detailReads;

        internal RemotePlaylistSnapshot Playlist(string id, string name, params string[] tracks) =>
            new(new(id, name, true, true, UpdatedAt: 1), tracks.Select((track, i) => new RemotePlaylistTrackEntry(track, Index: i)).ToArray());

        public Task<RemoteAccountIdentity> ReadSyncIdentityAsync(CatalogSession session, CancellationToken token) => Task.FromResult(Identity);
        public Task<IReadOnlySet<string>> ReadFavoritesAsync(CatalogSession session, CancellationToken token, string? account = null) =>
            Task.FromResult<IReadOnlySet<string>>(Favorites.ToHashSet());
        public Task SetFavoriteAsync(CatalogSession session, string account, string guid, bool favorite, CancellationToken token)
        {
            FavoriteWrites++;
            if (favorite) Favorites.Add(guid);
            else Favorites.Remove(guid);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RemotePlaylist>> ReadPlaylistsAsync(CatalogSession session, CancellationToken token, string? account = null)
        {
            _detailReads = 0;
            return Task.FromResult<IReadOnlyList<RemotePlaylist>>(Playlists.Values.Select(value => value.Playlist).ToArray());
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

        public Task ReportNowPlayingAsync(CatalogSession session, string account, string track, CancellationToken token)
        {
            NowPlayingCalls++;
            NowPlayingSeen.TrySetResult();
            throw new RemoteSyncException(RemoteSyncFailure.Connection);
        }

        public RemoteSyncException ClassifyConnectionFailure(WebDavException error) => RemoteSyncHttp.Classify(error);
        public Task<IReadOnlyList<RemotePlayHistoryEntry>> ReadPlayHistoryAsync(CatalogSession session, CancellationToken token, string? account = null) =>
            Task.FromResult<IReadOnlyList<RemotePlayHistoryEntry>>([]);
        public Task<string> CreatePlaylistAsync(CatalogSession session, string account, string name, CancellationToken token) => throw new NotSupportedException();
        public Task RenamePlaylistAsync(CatalogSession session, string account, string id, string name, CancellationToken token, bool proof = false) =>
            throw new NotSupportedException();
        public Task DeletePlaylistAsync(CatalogSession session, string account, string id, CancellationToken token, bool proof = false) =>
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

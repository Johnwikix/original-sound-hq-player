using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using BassPlayerIpc.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.RemoteSync;
using WinUIMusicPlayer.State;
using static LiveRemoteSyncChecks;
using static Program;
using static SyncHttpFixture;

internal static class RemoteVersionSyncChecks
{
    private const string Best = "z-high-depth";
    private const string Equal = "a-high-depth";
    private const string HighRate = "high-rate";
    private const string Lossless = "lower-rate";
    private const string Lossy = "lossy";
    private const string OlderFavorite = "already-starred";

    internal static Task RunAsync(CancellationToken token, bool includeStorageReport = false) => TestDispatcher.RunAsync(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("remote-version-sync-");
        try
        {
            var db = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, _ => { }, async (database, version) =>
            {
                await database.CreateTableAsync<Music>();
                await database.CreateTableAsync<PlayList>();
                await database.CreateTableAsync<PlayListMusic>();
                await database.CreateTableAsync<MusicLyrics>();
                await MusicDatabaseService.EnsureRemoteCatalogSchemaAsync(database, version);
                await RemoteSyncStore.InitializeAsync(database, version);
                await new SongVersionStore(database).InitializeAsync();
                await new WinUIMusicPlayer.Services.Lyrics.LyricsRepository(database, new()).InitializeAsync();
            });
            try { await VerifyAsync(db, token, includeStorageReport); }
            finally { await db.CloseAsync(); }
        }
        finally { directory.Delete(recursive: true); }
    });

    private static async Task VerifyAsync(SQLiteAsyncConnection db, CancellationToken token, bool includeStorageReport)
    {
        var fixture = new NavidromeFixture();
        using var http = new RemoteMediaHttp(new SyncHttpFixture(fixture.RespondAsync));
        var provider = new NavidromeProvider(http);
        var session = await provider.AuthenticateAsync(new("https://version-fixture.invalid/"), "listener", "fixture", token);
        var database = new MusicDatabaseService(db);
        using var library = new WebDavLibraryService(database);
        var source = new WebDavSource { Kind = RemoteSourceKind.Navidrome };
        await db.InsertAsync(source);
        library.Connect(source, provider, session);

        Dictionary<string, string> payloads = new()
        {
            ["MusicLyricsV2"] = "Lyrics TranslatedLyrics PronunciationLyrics",
            ["AutomaticLyrics"] = "Lyrics TranslatedLyrics PronunciationLyrics",
            ["SongLyrics"] = "Lyrics TranslatedLyrics PronunciationLyrics",
            ["VersionLyricsOverride"] = "Lyrics TranslatedLyrics PronunciationLyrics",
            ["SongVersionOperation"] = "BeforeJson AfterJson SnapshotData",
            ["RemoteSyncFavoritePair"] = "TrackGuid",
            ["RemoteSyncPlaylistBinding"] = "RemoteGuid BaseName DesiredName",
            ["RemoteSyncOperation"] = "ItemKey Title Desired Expected",
            ["RemoteSyncPlaybackOutbox"] = "EventId AccountKey TrackGuid PlaySessionId"
        };
        Check(await ScanCatalogAsync("scan-01") == 9, "first catalog scan persisted all fixture tracks");
        var catalogIds = await ReadCatalogIdsAsync();
        var catalogBefore = await DatabaseFootprint.ReadAsync(db, payloads);
        Check(await ScanCatalogAsync("scan-02") == 0 && catalogIds.SequenceEqual(await ReadCatalogIdsAsync()),
            "equivalent catalog scan preserves Music and Song identities and revisions");
        var catalogAfter = await DatabaseFootprint.ReadAsync(db, payloads);
        catalogBefore.CheckStable(catalogAfter, "equivalent remote catalog scan");
        var local = await AddLocalMusicAsync("Multiple versions");
        var formerlyStarred = await AddLocalMusicAsync("Previously starred");
        foreach (var track in await db.QueryAsync<Music>("SELECT * FROM Music WHERE SourceId=?", source.Id))
        {
            // Establish the matched song as input to sync. Song matching has its own regression project.
            await db.ExecuteAsync("UPDATE Music SET SongId=? WHERE Id=?", track.Title == local.Title ? local.SongId : formerlyStarred.SongId, track.Id);
        }
        await db.ExecuteAsync("UPDATE RemoteTrack SET Missing=1 WHERE Href='missing-highest'");
        await db.ExecuteAsync("UPDATE Music SET IsDetached=1 WHERE Id=(SELECT MusicId FROM RemoteTrack WHERE Href='detached-highest')");
        var best = await FindMusicAsync(db, source.Id, Best);
        var lossy = await FindMusicAsync(db, source.Id, Lossy);
        Check(best is { Extension: "flac", SampleRate: 96_000, BitDepth: 24, Channel: 2 } &&
            lossy is { Extension: "m4a", SampleRate: 96_000, BitDepth: 0 },
            "Navidrome suffix, samplingRate, channelCount and bitDepth survive catalog writes");

        var api = new RemoteSyncApi(library);
        var engine = new RemoteSyncService(database, library, api, NullLogger<RemoteSyncService>.Instance);
        try
        {
            await engine.ConfigureAsync(source.Id, true, true, true, RemoteSyncMode.Bidirectional, token);
            await SyncAsync();
            string scope = RemoteSyncStore.Scope(engine.GetSettings(source.Id));
            Check(await db.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=?", formerlyStarred.SongId) &&
                fixture.Favorites.SetEquals([OlderFavorite]) && fixture.FavoriteWrites.Count == 0,
                "remote favorite pull preserves the version already starred on the server");

            await db.ExecuteAsync("""
                INSERT INTO RemoteSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Conflict)
                VALUES(?,'TrackChoice',?,'','Previously unresolved versions',1)
                """, scope, local.SongId);
            await EditFavoriteAsync(db, local, true);
            await AddPairAsync("automatic", lossy, requested: null);
            await AddPairAsync("pinned", lossy, requested: lossy.Id);
            // The first sync writes local changes to the server. The next reads those results back and records the pairing.
            await SyncAsync();
            await SyncAsync();
            var syncBefore = await DatabaseFootprint.ReadAsync(db, payloads);
            await SyncAsync();
            var syncAfter = await DatabaseFootprint.ReadAsync(db, payloads);
            syncBefore.CheckStable(syncAfter, "equivalent favorite and playlist sync");
            Check(fixture.Favorites.SetEquals([OlderFavorite, Best]) && fixture.FavoriteWrites.SequenceEqual([(Best, true)]),
                "local favorite automatically writes the highest-quality eligible version only once");
            Check(fixture.Playlists["automatic"].SequenceEqual([Best]) && fixture.Playlists["pinned"].SequenceEqual([Lossy]),
                "an unpinned playlist entry ranks the song's versions while an explicit pin keeps the lower-quality version");
            Check(!(await engine.GetIssuesAsync(source.Id, token)).Any(issue => issue.Kind == "TrackChoice") &&
                engine.GetStatus(source.Id).Conflicts == 0,
                "historical version-choice conflict clears while favorite and playlist reconciliation proceed");

            await engine.ConfigureAsync(source.Id, false, false, true, token);
            await engine.StartAsync();
            await VerifyClaimWaitAsync(db, engine.GetSettings(source.Id), lossy, token);
            await VerifyPlaybackAsync(db, engine, database, api, fixture, local, lossy, source.Id, token);

            if (includeStorageReport)
            {
                var report = new RemoteStorageReport(1, catalogBefore, catalogAfter, syncBefore, syncAfter);
                Console.WriteLine("REMOTE_CATALOG_STORAGE_GATE_JSON " + JsonSerializer.Serialize(report, RemoteStorageJson.Default.RemoteStorageReport));
            }
        }
        finally { await engine.StopAsync(); }
        Console.WriteLine("PASS Navidrome version ranking: catalog metadata, eligible fallbacks, legacy pending items, favorite, playlist and playback targets");

        async Task<int> ScanCatalogAsync(string run)
        {
            var catalog = new List<CatalogTrack>();
            await foreach (var track in provider.EnumerateAsync(session, token)) catalog.Add(track);
            var changed = await database.CommitCatalogTracksAsync(source, run, catalog, token);
            Check(await database.CompleteCatalogSyncAsync(source, run, token) == 0 &&
                await db.ExecuteScalarAsync<int>("SELECT count(*) FROM RemoteTrack WHERE SeenRun=? AND Missing=0", run) == catalog.Count,
                "each catalog scan persists its own marker and keeps every track present");
            return changed.Count;
        }

        Task<List<string>> ReadCatalogIdsAsync() => db.QueryScalarsAsync<string>("""
            SELECT printf('%d:%d:%d:%s',m.Id,m.SongId,m.MetadataRevision,r.Href) FROM Music m
            JOIN RemoteTrack r ON r.MusicId=m.Id WHERE m.IsDetached=0 AND m.IsMissing=0 ORDER BY m.Id
            """);

        async Task<Music> AddLocalMusicAsync(string title)
        {
            var song = new SongRecord { Title = title };
            await db.InsertAsync(song);
            var music = new Music { SongId = song.Id, Title = title, Extension = "flac", Path = $"local-{song.Id}.flac" };
            await db.InsertAsync(music);
            return music;
        }

        async Task AddPairAsync(string name, Music representative, int? requested)
        {
            var playlist = new PlayList { Name = name };
            await db.InsertAsync(playlist);
            await db.RunInTransactionAsync(sql =>
            {
                sql.Insert(new PlayListMusic
                {
                    PlayListId = playlist.Id, MusicId = representative.Id, SongId = representative.SongId, RequestedMusicId = requested
                });
                RemoteSyncStore.AdvanceRevision(sql);
            });
            await engine.BindPlaylistAsync(source.Id, playlist.Id, name, name, token);
        }

        async Task SyncAsync()
        {
            await engine.SyncNowAsync(source.Id, token);
            Check(engine.GetStatus(source.Id).Problem is null, $"Navidrome version fixture failed: {engine.GetStatus(source.Id).Problem}");
        }
    }

    private static async Task VerifyClaimWaitAsync(SQLiteAsyncConnection db, RemoteSyncSettings settings, Music music,
        CancellationToken token)
    {
        // The dispatch worker can queue its claim while the database still has a writer.
        const string runId = "claim-clock";
        const string eventId = "just-enqueued-during-claim";
        Task<RemotePlaybackEvent?> claim;
        var connection = db.GetConnection();
        bool skipLock = connection.SkipLock;
        RemotePlaybackEvent? result;
        connection.SkipLock = false;
        try
        {
            using (connection.Lock())
            {
                long beforeClaim = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                claim = RemotePlaybackStore.ClaimAsync(db, settings, runId, token);
                long enqueuedAt;
                long started = Stopwatch.GetTimestamp();
                do
                {
                    Thread.Sleep(1);
                    enqueuedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                } while (enqueuedAt <= beforeClaim && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1));
                Check(enqueuedAt > beforeClaim, "fixture clock did not advance during the queued claim");
                connection.Execute("""
                    INSERT INTO RemoteSyncPlaybackOutbox(EventId,RunId,SourceId,AccountKey,ConfigurationRevision,
                        MusicId,TrackGuid,OccurredAt,EnqueuedAt,Delivery)
                    VALUES(?,?,?,?,?,?,?,?,?,?)
                    """, eventId, runId, settings.SourceId, settings.AccountKey, settings.PlaybackRevision,
                    music.Id, Lossy, beforeClaim, enqueuedAt, RemotePlaybackDelivery.Ready);
            }
            result = await claim;
        }
        finally { connection.SkipLock = skipLock; }
        int delivery = await db.ExecuteScalarAsync<int>("SELECT Delivery FROM RemoteSyncPlaybackOutbox WHERE EventId=?", eventId);
        Check(result?.EventId == eventId, $"fresh outbox work queued during claim must send, delivery was {(RemotePlaybackDelivery)delivery}");
        await db.ExecuteAsync("DELETE FROM RemoteSyncPlaybackOutbox WHERE EventId=?", eventId);
        Console.WriteLine("PASS SQLite dispatch claim preserves events inserted while waiting for the transaction");
    }

    private static async Task VerifyPlaybackAsync(SQLiteAsyncConnection db, RemoteSyncService engine, MusicDatabaseService database,
        IRemoteSyncApi api, NavidromeFixture fixture, Music local, Music lossy, int sourceId, CancellationToken token)
    {
        var state = new AppState();
        var coordinator = new PlaybackCoordinator();
        var ipc = new IpcService();
        var dispatcher = new DispatcherQueue();
        var remote = new RemotePlaybackService();
        var bridge = new RemotePlaybackBridge(state, coordinator, remote, ipc, engine, database, api, NullLogger<RemotePlaybackBridge>.Instance);
        bridge.Start(dispatcher);
        try
        {
            await PlayAsync(local, Best, 1);
            await engine.ChooseTrackAsync(sourceId, local.SongId, Lossy, token);
            await PlayAsync(local, Lossy, 2);
            await PlayAsync(await FindMusicAsync(db, sourceId, HighRate), HighRate, 3);

            // Remove the saved version and successive automatic winners to exercise each ordering rule.
            await SetMissingAsync(Lossy, true);
            Check(await ResolveAsync() == Best, "an unavailable explicit choice falls back to the best eligible version");
            await SetMissingAsync(Best, true);
            Check(await ResolveAsync() == Equal, "same-quality tracks use stable catalog ordering");
            await SetMissingAsync(Equal, true);
            Check(await ResolveAsync() == HighRate, "higher sampling rate ranks ahead of bit depth");
            await SetMissingAsync(HighRate, true);
            await SetMissingAsync(Lossy, false);
            await db.ExecuteAsync("DELETE FROM RemoteSyncTrackSelection WHERE SongId=?", local.SongId);
            Check(await ResolveAsync() == Lossless, "lossless quality outranks a higher-rate lossy file");
            await SetMissingAsync(Lossless, true);
            Check(await ResolveAsync() == Lossy, "the best eligible lossy file remains usable without lossless candidates");
            await SetMissingAsync(Lossy, true);
            Check(await ResolveAsync() is null, "playback skips this account when no candidate is eligible");
        }
        finally { await bridge.StopAsync(); }

        Task SetMissingAsync(string id, bool missing) => db.ExecuteAsync("UPDATE RemoteTrack SET Missing=? WHERE Href=?", missing, id);

        Task<string?> ResolveAsync() => RemoteTrackEligibility.ResolveMusicAsync(db, sourceId, local.Id, true, token);

        async Task PlayAsync(Music music, string expected, int occurrence)
        {
            state.Playback.CurrentPlayingMusic = music;
            state.Playback.IsPlaying = true;
            coordinator.LocalPlaybackOccurrence = occurrence;
            long frequency = Stopwatch.Frequency;
            int epoch = music.SourceId == 0 ? occurrence : -occurrence;
            var sample = new ProgressSnapshot(1, epoch, 0, 10_000, frequency, true, PlaybackId: occurrence);
            ipc.Snapshot = sample;
            if (music.SourceId == 0)
            {
                coordinator.Select(music);
                coordinator.Confirm(music, sample);
            }
            else remote.Confirm(music, sample);
            RemotePlaybackEvent report;
            try
            {
                report = await EventuallyAsync(async () => await db.FindWithQueryAsync<RemotePlaybackEvent>(
                    "SELECT * FROM RemoteSyncPlaybackOutbox WHERE MusicId=? AND TrackGuid=? AND Delivery=?",
                    music.Id, expected, RemotePlaybackDelivery.Reported), async () =>
                {
                    ipc.Snapshot = sample with { CurrentMs = 1000, Timestamp = 2 * frequency };
                    dispatcher.Timer.Advance();
                    await Task.Delay(25, token);
                }, $"Navidrome version playback #{occurrence} for {expected} did not settle", 200);
            }
            catch (CheckException error)
            {
                var outbox = await db.QueryAsync<RemotePlaybackEvent>(
                    "SELECT * FROM RemoteSyncPlaybackOutbox WHERE SourceId=? ORDER BY EnqueuedAt, EventId", sourceId);
                var status = engine.GetStatus(sourceId);
                string deliveries = string.Join(", ", outbox.Select(row => $"{row.TrackGuid}/{row.Delivery}/{row.OccurredAt}/{row.EnqueuedAt}"));
                throw new CheckException($"{error.Message}; outbox [{deliveries}], problem {status.Problem ?? "none"}");
            }
            Check(fixture.Reports.Count == occurrence && fixture.Reports.Last() == expected &&
                report.TrackGuid == expected && report.PlayedMs == 1000, "durable delivery and the first scrobble must use the same selected version");
        }
    }

    private sealed class NavidromeFixture
    {
        internal HashSet<string> Favorites { get; } = [OlderFavorite];
        internal List<(string Id, bool Loved)> FavoriteWrites { get; } = [];
        internal Dictionary<string, List<string>> Playlists { get; } = new() { ["automatic"] = [], ["pinned"] = [] };
        internal ConcurrentQueue<string> Reports { get; } = new();

        internal Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken token)
        {
            string id = Query(request, "id") ?? "";
            string method = Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath);
            string payload = method switch
            {
                "ping" => "",
                "getUser" => ""","user":{"username":"listener"}""",
                "getAlbumList2" => ""","albumList2":{"album":[{"id":"recording"}]}""",
                "getAlbum" => Album(),
                "getStarred2" => $$""","starred2":{"song":[{{Entries(Favorites)}}]}""",
                "getPlaylists" => $$""","playlists":{"playlist":[{{string.Join(',', Playlists.Keys.Select(Playlist))}}]}""",
                "getPlaylist" => ",\"playlist\":" + Playlist(id),
                "star" or "unstar" => Favorite(id, method == "star"),
                "updatePlaylist" => AddPlaylistTrack(Query(request, "playlistId")!, Query(request, "songIdToAdd")!),
                "scrobble" => Scrobble(id, Query(request, "submission") == "true"),
                _ => throw new CheckException($"Unexpected version fixture endpoint {method}")
            };
            return Task.FromResult(Json("{\"subsonic-response\":{\"status\":\"ok\"" + payload + "}}"));
        }

        private static string Album() => ",\"album\":{\"id\":\"recording\",\"songCount\":9,\"song\":[" + string.Join(',', new[]
        {
            Track(Lossy, "Multiple versions", "m4a", 96_000, 0),
            Track(HighRate, "Multiple versions", "flac", 96_000, 16),
            Track(Lossless, "Multiple versions", "flac", 48_000, 32),
            Track(Best, "Multiple versions", "flac", 96_000, 24),
            Track(Equal, "Multiple versions", "flac", 96_000, 24),
            Track("missing-highest", "Multiple versions", "flac", 192_000, 24),
            Track("detached-highest", "Multiple versions", "flac", 384_000, 24),
            Track("higher-quality-starred-alternative", "Previously starred", "flac", 96_000, 24),
            Track(OlderFavorite, "Previously starred", "mp3", 44_100, 0)
        }) + "]}";

        private static string Track(string id, string name, string suffix, int rate, int depth) =>
            $$"""{"id":"{{id}}","title":"{{name}}","suffix":"{{suffix}}","samplingRate":{{rate}},"bitDepth":{{depth}},"channelCount":2,"duration":10}""";

        private string Playlist(string name) =>
            $$"""{"id":"{{name}}","name":"{{name}}","owner":"listener","changed":"2026-11-30T10:00:00Z","songCount":{{Playlists[name].Count}},"entry":[{{Entries(Playlists[name])}}]}""";

        private static string Entries(IEnumerable<string> ids) => string.Join(',', ids.Select(id => $$"""{"id":"{{id}}"}"""));

        private string Favorite(string id, bool loved)
        {
            FavoriteWrites.Add((id, loved));
            if (loved) Favorites.Add(id);
            else Favorites.Remove(id);
            return "";
        }

        private string AddPlaylistTrack(string playlist, string track)
        {
            Check(!string.IsNullOrEmpty(track), "unexpected Navidrome playlist deletion or rename in version fixture");
            Playlists[playlist].Add(track);
            return "";
        }

        private string Scrobble(string id, bool submission)
        {
            Check(submission, "application sent an extra Navidrome now-playing notification");
            Reports.Enqueue(id);
            return "";
        }
    }
}

internal sealed record RemoteStorageReport(int SchemaVersion, DatabaseFootprint CatalogBefore, DatabaseFootprint CatalogAfter,
    DatabaseFootprint SyncBefore, DatabaseFootprint SyncAfter);

[JsonSerializable(typeof(RemoteStorageReport))]
internal sealed partial class RemoteStorageJson : JsonSerializerContext;

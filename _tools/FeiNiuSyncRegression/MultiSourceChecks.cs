using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;

internal static class MultiSourceChecks
{
    internal static async Task RunAsync(string root, Func<SQLiteAsyncConnection, bool, Task> initialize)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "multi-source")).FullName;
        string path = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        using (var previous = new SQLiteConnection(path))
        {
            previous.Execute("PRAGMA user_version=10");
            previous.CreateTable<WebDavSource>();
            previous.Insert(new WebDavSource { Kind = RemoteSourceKind.FeiNiu });
            previous.Insert(new WebDavSource { Kind = RemoteSourceKind.FeiNiu });
            previous.Insert(new WebDavSource { Kind = RemoteSourceKind.FeiNiu });
            previous.Insert(new WebDavSource { Kind = RemoteSourceKind.WebDav });
            previous.Insert(new WebDavSource { Kind = RemoteSourceKind.FeiNiu });
            previous.Execute("""
                CREATE TABLE FeiNiuSyncConfiguration(Id INTEGER PRIMARY KEY,SourceId INTEGER,AccountKey TEXT,
                    FavoritesEnabled INTEGER,PlaylistsEnabled INTEGER,PlaybackEnabled INTEGER,Revision INTEGER,
                    LibraryRevision INTEGER,LastSuccessUnixMs INTEGER)
                """);
            previous.Execute("INSERT INTO FeiNiuSyncConfiguration VALUES(1,5,?,0,1,0,7,12,123)",
                "6:legacysame");
        }
        string? backup = null;
        var database = await LibraryDatabaseMigration.OpenAsync(directory, directory, initialize, file => backup = file);
        try
        {
            Check(backup is not null, "v10 backup was created");
            using (var original = new SQLiteConnection(backup!, SQLiteOpenFlags.ReadOnly))
                Check(original.ExecuteScalar<int>("PRAGMA user_version") == 10, "v10 backup opens independently");
            var rows = await RemoteSyncStore.ReadSourcesAsync(database);
            Check(rows.Select(row => row.SourceId).SequenceEqual([1, 2, 3, 5]), "only FeiNiu sources get rows");
            Check(rows.Take(3).All(row => row.FavoritesEnabled && row.PlaylistsEnabled && row.PlaybackEnabled &&
                row.SyncMode == RemoteSyncMode.PullOnly),
                "previously unconfigured sources opt in to pull-only sync with all capabilities");
            Check(rows[^1].ToSettings() == new RemoteSyncSettings(5, new RemoteAccountIdentity(RemoteSourceKind.FeiNiu, "legacy", "same").AccountKey, false, true, false, 7, DataScopeId: 5, PlaybackRevision: 7),
                "explicit existing choices, identity and revision survive migration");

            await database.ExecuteAsync("INSERT INTO Song(Id,Title,IsFavorite) VALUES(1,'shared',0)");
            await database.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Title) VALUES(1,1,0,'flac'),(11,1,1,'a'),(12,1,2,'b')");
            await database.InsertAsync(new RemoteTrack { MusicId = 11, SourceId = 1, Href = "a" });
            await database.InsertAsync(new RemoteTrack { MusicId = 12, SourceId = 2, Href = "b" });
            var api = new MultiRemote();
            api.A.Favorites.Add("a");
            api.A.Playlists.Add("a-existing", new(new("a-existing", "A existing", true, true), [new("a")]));

            var library = new WebDavLibraryService();
            var databaseService = new MusicDatabaseService(database);
            var worker = new RemoteSyncService(databaseService, library, api, NullLogger<RemoteSyncService>.Instance);
            await worker.StartAsync();
            try
            {
                await api.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await WaitUntilAsync(() => worker.GetStatus(1).LastSuccessUtc is not null && worker.GetStatus(2).LastSuccessUtc is not null);
                Check(await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=1"), "A boot worker imports favorite");
                Check(api.B.FavoriteWrites == 0 && api.B.Favorites.Count == 0, "A favorite never pushes to B on cold start");
                await VerifyPlaybackWakeAsync(worker, databaseService, api.A, api.B);
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    await worker.ConfigureAsync(3, false, false, false, timeout.Token);
                Check(!worker.GetSettings(3).Enabled && worker.GetSettings(2).Enabled,
                    "turning off an inflight connection cancels only that worker");
                await worker.ImportPlaylistAsync(1, "a-existing");
                await worker.SyncNowAsync(2);
                Check(api.B.Playlists.Count == 0, "A playlist import never creates a B playlist");

                var imported = await database.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name='A existing'");
                api.B.Playlists.Add("b-existing", new(new("b-existing", "B existing", true, true), []));
                await worker.BindPlaylistAsync(2, imported.Id, "b-existing", "B existing");
                await worker.SyncNowAsync(2);
                Check(api.B.Playlists["b-existing"].Entries.Count == 0, "foreign imported member never pushes even in a paired playlist");

                var authored = new PlayList { Name = "authored across accounts" };
                await database.InsertAsync(authored);
                api.A.Playlists.Add("a-same", new(new("a-same", authored.Name, true, true), []));
                api.B.Playlists.Add("b-same", new(new("b-same", authored.Name, true, true), []));
                var twoBindings = await Task.WhenAll(worker.SyncSameNamePlaylistsAsync(1), worker.SyncSameNamePlaylistsAsync(2));
                Check(twoBindings.All(result => result.Paired == 1), "different accounts each pair the same local authored playlist");
                var linked = await database.QueryAsync<RemoteSyncPlaylistBinding>(
                    "SELECT * FROM RemoteSyncPlaylistBinding WHERE LocalId=? ORDER BY RemoteGuid", authored.Id);
                Check(linked.Select(binding => binding.RemoteGuid).SequenceEqual(["a-same", "b-same"]) &&
                    linked.Select(binding => binding.AccountKey).Distinct().Count() == 2, "each cloud GUID is recorded in its verified account scope");

                // Independent remote favorites share the local heart until the last remote favorite is removed.
                api.B.Favorites.Add("b");
                await worker.SyncNowAsync(2);
                api.A.Favorites.Remove("a");
                await worker.SyncNowAsync(1);
                Check(await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=1"), "B's confirmed favorite preserves local state");
                api.B.Favorites.Remove("b");
                await worker.SyncNowAsync(2);
                Check(!await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=1"), "last inbound removal clears local heart");

                await EditAsync(database, loved: true);
                await Task.WhenAll(worker.SyncNowAsync(1), worker.SyncNowAsync(2));
                Check(!api.A.Favorites.Contains("a") && !api.B.Favorites.Contains("b"),
                    "pull-only sources do not auto-push an explicit local click");
                await worker.ConfigureAsync(1, true, true, true, RemoteSyncMode.Bidirectional);
                await worker.ConfigureAsync(2, true, true, true, RemoteSyncMode.Bidirectional);
                await Task.WhenAll(worker.SyncNowAsync(1), worker.SyncNowAsync(2));
                Check(api.A.Favorites.Contains("a") && api.B.Favorites.Contains("b"), "explicit local click reaches both eligible connections");
                await worker.ConfigureAsync(2, false, false, false);
                int writesB = api.B.FavoriteWrites;
                await EditAsync(database, loved: false);
                databaseService.PublishLocalEdit();
                await worker.SyncNowAsync(1);
                Check(!api.A.Favorites.Contains("a") && api.B.Favorites.Contains("b") && api.B.FavoriteWrites == writesB,
                    "off source is isolated while active source still writes");
            }
            finally { await worker.StopAsync(); }

            var restarted = new RemoteSyncService(databaseService, library, api, NullLogger<RemoteSyncService>.Instance);
            int aliasId = 0;
            await restarted.StartAsync();
            try
            {
                Check(restarted.GetSettings(1).Enabled && !restarted.GetSettings(2).Enabled, "explicit off survives service restart");
                var newSource = new WebDavSource { Kind = RemoteSourceKind.FeiNiu };
                await database.InsertAsync(newSource);
                aliasId = newSource.Id;
                library.PublishSourcesChanged();
                await WaitUntilAsync(() => restarted.GetStatus(newSource.Id).LastSuccessUtc is not null);
                var seeded = restarted.GetSettings(newSource.Id);
                Check(seeded is { FavoritesEnabled: true, PlaylistsEnabled: true, PlaybackEnabled: true, SyncMode: RemoteSyncMode.PullOnly },
                    "new connection starts pull-only with switches enabled without user action");
                Check(seeded.AccountKey == restarted.GetSettings(1).AccountKey && seeded.DataScopeId == restarted.GetSettings(1).DataScopeId,
                    "two connections to the same account share the persisted reconciliation scope");
                await database.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Title) VALUES(16,1,?,'alias')", newSource.Id);
                await database.InsertAsync(new RemoteTrack { MusicId = 16, SourceId = newSource.Id, Href = "a" });
                var duplicatedRoute = new PlayList { Name = "single create across aliases" };
                await database.RunInTransactionAsync(db =>
                {
                    db.Insert(duplicatedRoute);
                    RemoteSyncStore.RecordPlaylistInsert(db, duplicatedRoute);
                });
                await restarted.ConfigureAsync(newSource.Id, true, true, true, RemoteSyncMode.Bidirectional);
                int createCalls = api.A.CreateCalls;
                await Task.WhenAll(restarted.SyncNowAsync(1), restarted.SyncNowAsync(newSource.Id));
                Check(api.A.CreateCalls == createCalls + 1 &&
                    await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistBinding WHERE LocalId=? AND AccountKey=?",
                        duplicatedRoute.Id, RemoteSyncStore.Scope(seeded)) == 1, "aliases cannot duplicate playlist creation or bindings");
                await restarted.ConfigureAsync(1, false, false, false);
                await EditAsync(database, loved: true);
                await restarted.SyncNowAsync(newSource.Id);
                Check(api.A.Favorites.Contains("a"), "remaining alias keeps the same account synchronized when preferred connection is off");
            }
            finally { await restarted.StopAsync(); }

            var aliasReview = new RemoteSyncService(databaseService, library, api, NullLogger<RemoteSyncService>.Instance);
            try
            {
                await aliasReview.ConfigureAsync(1, true, false, false);
                await aliasReview.ConfigureAsync(2, true, false, false);
                await VerifyAliasCommandGateAsync(aliasReview, aliasId, api.A);
                await VerifyAliasFavoriteOriginAsync(database, aliasReview, aliasId, api);
            }
            finally { await aliasReview.StopAsync(); }
        }
        finally { await database.CloseAsync(); }
        Console.WriteLine("PASS FeiNiu multiple sources: v10 preference migration, independent startup, cross-account reception, local propagation and persisted opt-out");
    }

    private static async Task VerifyAliasCommandGateAsync(RemoteSyncService service, int aliasId, RemoteFixture api)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.BeforeFavoritesRead = token =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(token);
        };
        var active = service.SyncNowAsync(1);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            try
            {
                await service.ChooseTrackAsync(aliasId, 1, "a", timeout.Token);
                throw new InvalidOperationException("a conflicting alias command bypassed the active account gate");
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
        finally
        {
            release.TrySetResult();
            await active;
        }
        await service.ChooseTrackAsync(aliasId, 1, "a");
    }

    private static async Task VerifyAliasFavoriteOriginAsync(SQLiteAsyncConnection database, RemoteSyncService service,
        int aliasId, MultiRemote api)
    {
        await database.RunInTransactionAsync(db =>
        {
            db.Execute("INSERT INTO Song(Id,Title) VALUES(100,'across aliases')");
            foreach (int id in new[] { 1, 2, aliasId })
            {
                int musicId = 100 + id;
                db.Execute("INSERT INTO Music(Id,SourceId,SongId,Title) VALUES(?,?,100,'across aliases')", musicId, id);
                db.Insert(new RemoteTrack { MusicId = musicId, SourceId = id, Href = id == 2 ? "peer-transfer" : "alias-transfer" });
            }
        });
        api.A.Favorites.Add("alias-transfer");
        api.B.Favorites.Add("peer-transfer");
        await service.SyncNowAsync(1);
        await service.SyncNowAsync(2);
        Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncFavoriteOrigin WHERE MusicId=101") == 1,
            "the originating alias stores the remote heart on its own version");
        api.A.Favorites.Remove("alias-transfer");
        await service.SyncNowAsync(aliasId);
        Check(await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=100"),
            "the peer account still holds the local favorite after another alias observes removal");
        api.B.Favorites.Remove("peer-transfer");
        await service.SyncNowAsync(2);
        Check(!await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=100"),
            "last remote favorite clears the heart across a change of aliases");
    }

    private static async Task VerifyPlaybackWakeAsync(RemoteSyncService worker, MusicDatabaseService database,
        RemoteFixture target, RemoteFixture other)
    {
        await WaitUntilAsync(() => !worker.GetStatus(1).IsBusy && !worker.GetStatus(2).IsBusy);
        int targetFavorites = target.FavoriteReads;
        int targetPlaylists = target.PlaylistListReads;
        int otherFavorites = other.FavoriteReads;
        int otherPlaylists = other.PlaylistListReads;
        var fullCompleted = worker.GetStatus(1).LastSuccessUtc;
        var delivered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task RecordDrain(RemoteSyncSettings settings, WebDavSource _, RemoteAccountIdentity __, CancellationToken ___)
        {
            delivered.TrySetResult(settings.SourceId);
            return Task.CompletedTask;
        }
        worker.PlaybackDrain += RecordDrain;
        try
        {
            worker.RequestPlaybackSync(1);
            Check(await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5)) == 1, "playback wakes its exact source worker");
            await WaitUntilAsync(() => !worker.GetStatus(1).IsBusy);
            Check(target.FavoriteReads == targetFavorites && target.PlaylistListReads == targetPlaylists &&
                other.FavoriteReads == otherFavorites && other.PlaylistListReads == otherPlaylists,
                "playback delivery avoids full list snapshots for every source");
            Check(worker.GetStatus(1).LastSuccessUtc == fullCompleted, "playback delivery does not set the library reconciliation timestamp");
        }
        finally { worker.PlaybackDrain -= RecordDrain; }
        database.PublishLocalEdit();
        await WaitUntilAsync(() => target.FavoriteReads > targetFavorites && target.PlaylistListReads > targetPlaylists &&
            other.FavoriteReads > otherFavorites && other.PlaylistListReads > otherPlaylists &&
            !worker.GetStatus(1).IsBusy && !worker.GetStatus(2).IsBusy);
    }

    private static Task EditAsync(SQLiteAsyncConnection database, bool loved) => database.RunInTransactionAsync(db =>
    {
        db.Execute("UPDATE Song SET IsFavorite=? WHERE Id=1", loved);
        db.Execute("UPDATE Music SET IsFavorite=? WHERE SongId=1", loved);
        RemoteSyncStore.RecordFavoriteEdit(db, 1, loved);
    });

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private static void Check(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException(text);
    }

    private sealed class MultiRemote : IRemoteSyncApi
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, RemoteFixture> _sources = new();

        internal RemoteFixture A => For(1);
        internal RemoteFixture B => For(2);
        internal TaskCompletionSource BlockedStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private RemoteFixture For(int sourceId) => _sources.GetOrAdd(sourceId == 6 ? 1 : sourceId,
            id => new() { Identity = id == 5 ? new(RemoteSourceKind.FeiNiu, "legacy", "same") : new(RemoteSourceKind.FeiNiu, "server", "account-" + id) });

        public RemoteSyncCapabilities? GetCapabilities(RemoteSourceKind kind) => A.GetCapabilities(kind);

        public async Task<RemoteAccountIdentity> GetIdentityAsync(WebDavSource source, CancellationToken token)
        {
            if (source.Id == 3)
            {
                BlockedStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return await For(source.Id).GetIdentityAsync(source, token);
        }

        public Task<IReadOnlySet<string>> GetFavoritesAsync(WebDavSource source, CancellationToken token, string? account = null) =>
            For(source.Id).GetFavoritesAsync(source, token, account);
        public Task SetFavoriteAsync(WebDavSource source, string account, string guid, bool favorite, CancellationToken token) =>
            For(source.Id).SetFavoriteAsync(source, account, guid, favorite, token);
        public Task<IReadOnlyList<RemotePlaylist>> GetPlaylistsAsync(WebDavSource source, CancellationToken token, string? account = null) =>
            For(source.Id).GetPlaylistsAsync(source, token, account);
        public Task<RemotePlaylistSnapshot> GetPlaylistAsync(WebDavSource source, string guid, CancellationToken token, string? account = null) =>
            For(source.Id).GetPlaylistAsync(source, guid, token, account);
        public Task<string> CreatePlaylistAsync(WebDavSource source, string account, string name, CancellationToken token) =>
            For(source.Id).CreatePlaylistAsync(source, account, name, token);
        public Task RenamePlaylistAsync(WebDavSource source, string account, string guid, string name, CancellationToken token, bool proof = false) =>
            For(source.Id).RenamePlaylistAsync(source, account, guid, name, token, proof);
        public Task SetPlaylistTrackAsync(WebDavSource source, string account, string playlist, RemotePlaylistTrackMutation mutation, CancellationToken token) =>
            For(source.Id).SetPlaylistTrackAsync(source, account, playlist, mutation, token);
        public Task DeletePlaylistAsync(WebDavSource source, string account, string guid, string expectedFingerprint, CancellationToken token, bool proof = false) =>
            For(source.Id).DeletePlaylistAsync(source, account, guid, expectedFingerprint, token, proof);
        public Task<IReadOnlyList<RemotePlayHistoryEntry>> GetPlayHistoryAsync(WebDavSource source, CancellationToken token, string? account = null) =>
            For(source.Id).GetPlayHistoryAsync(source, token, account);
        public Task ReportPlaybackAsync(WebDavSource source, string account, RemotePlaybackReport report, CancellationToken token) =>
            For(source.Id).ReportPlaybackAsync(source, account, report, token);
    }
}

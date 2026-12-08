using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSync;
using WinUIMusicPlayer.Services.RemoteSources;

if (args is ["--favorite-m3u8-scale", var scaleOutput])
{
    await FavoriteM3u8Regression.RunScaleAsync(scaleOutput);
    return;
}

if (args is ["--favorite-m3u8"] or ["--favorite-m3u8", _])
{
    await FavoriteM3u8Regression.RunAsync(args.Length == 2 ? args[1] : Path.GetTempPath());
    return;
}

string directory = args.Length == 0 ? Directory.CreateTempSubdirectory("feiniu-sync-regression-").FullName :
    Directory.CreateDirectory(Path.Combine(Path.GetFullPath(args[0]), "feiniu-db-" + Guid.NewGuid().ToString("N"))).FullName;
SQLiteAsyncConnection? database = null;
try
{
    string file = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
    using (var old = new SQLiteConnection(file))
    {
        old.Execute("PRAGMA user_version=9");
        old.Execute("CREATE TABLE PlayList(Id INTEGER PRIMARY KEY, Name TEXT, SortOrder INTEGER)");
        old.Execute("INSERT INTO PlayList VALUES(10,'existing local',1)");
    }

    string? backup = null;
    int interrupted = 0;
    async Task Initialize(SQLiteAsyncConnection sql, bool upgrading)
    {
        await sql.CreateTableAsync<PlayList>();
        await sql.CreateTableAsync<PlayListMusic>();
        await sql.CreateTableAsync<WebDavSource>();
        await sql.CreateTableAsync<RemoteTrack>();
        await sql.ExecuteAsync("CREATE UNIQUE INDEX IF NOT EXISTS RemoteTrackSource ON RemoteTrack(SourceId,Href)");
        await sql.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS Music(Id INTEGER PRIMARY KEY,SongId INTEGER,SourceId INTEGER,Title TEXT,
                IsMissing INTEGER NOT NULL DEFAULT 0,IsDetached INTEGER NOT NULL DEFAULT 0,
                Extension TEXT NOT NULL DEFAULT '',CodecId TEXT NOT NULL DEFAULT '',EncodingKind INTEGER NOT NULL DEFAULT 0,
                SampleRate INTEGER NOT NULL DEFAULT 0,BitDepth INTEGER NOT NULL DEFAULT 0,
                IsFavorite INTEGER NOT NULL DEFAULT 0,[Order] INTEGER NOT NULL DEFAULT 0)
            """);
        await sql.CreateTableAsync<SongRecord>();
        await RemoteSyncStore.InitializeAsync(sql, upgrading);
        if (interrupted++ == 0) throw new InvalidOperationException("injected startup interruption");
    }
    try
    {
        await LibraryDatabaseMigration.OpenAsync(directory, directory, Initialize, path => backup = path);
        throw new Exception("Migration completed after the injected interruption");
    }
    catch (InvalidOperationException error) when (error.Message == "injected startup interruption") { }
    Check(backup is not null, "backup was created");
    using (var copy = new SQLiteConnection(backup!, SQLiteOpenFlags.ReadOnly))
    {
        Check(copy.ExecuteScalar<int>("PRAGMA user_version") == 9, "backup remains version 9");
        Check(copy.ExecuteScalar<string>("SELECT Name FROM PlayList WHERE Id=10") == "existing local", "backup opens independently");
    }
    database = await LibraryDatabaseMigration.OpenAsync(directory, directory, Initialize,
        path => Check(path == backup, "interrupted upgrade reuses same backup"));
    Check(await database.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion, "upgrade committed version");
    await database.CloseAsync();
    database = await LibraryDatabaseMigration.OpenAsync(directory, directory, Initialize,
        _ => throw new Exception("Same-version restart produced a backup"));
    Check(Directory.GetFiles(Path.GetDirectoryName(backup!)!, "*.db").Length == 1, "one backup survives retries");
    await VerifyReadOnlyImportMigrationAsync(Path.Combine(directory, "v13-import"), Initialize);
    var legacy = await database.FindAsync<PlayList>(10);
    Check(legacy.CreationOrigin == PlaylistCreationOrigin.Local, "existing playlist defaults Local");

    await database.InsertAsync(new WebDavSource { Id = 1, Kind = RemoteSourceKind.FeiNiu });
    await database.InsertAsync(new WebDavSource { Id = 2, Kind = RemoteSourceKind.WebDav });
    await database.ExecuteAsync("INSERT INTO Song(Id,Title,IsFavorite) VALUES(1,'shared',1),(2,'local only',1),(3,'remote only',0)");
    await database.ExecuteAsync("""
        INSERT INTO Music(Id,SongId,SourceId,Title) VALUES
            (1,1,0,'shared local FLAC'),(11,1,1,'shared FeiNiu'),
            (2,2,0,'shared FeiNiu'),(12,2,2,'unrelated WebDAV'),
            (13,3,1,'remote favorite')
        """);
    await database.InsertAsync(new RemoteTrack { MusicId = 11, SourceId = 1, Href = "shared" });
    await database.InsertAsync(new RemoteTrack { MusicId = 12, SourceId = 2, Href = "not-feiniu" });
    await database.InsertAsync(new RemoteTrack { MusicId = 13, SourceId = 1, Href = "cloud-loved" });
    var api = new RemoteFixture();
    api.Favorites.Add("cloud-loved");
    api.Playlists.Add("existing-cloud", new(new("existing-cloud", "Cloud", true, true), [new("cloud-loved"), new("uncataloged")]));
    var service = new RemoteSyncService(new(database), new(), api, NullLogger<RemoteSyncService>.Instance);
    await service.ConfigureAsync(1, true, true, false);
    Check(service.GetSettings(1).SyncMode == RemoteSyncMode.PullOnly, "new sync source defaults to pull-only");
    await service.SyncNowAsync(1);
    Check(service.GetStatus(1).Problem is null && api.FavoriteWrites == 0 && api.CreateCalls == 0 &&
        api.Favorites.SetEquals(["cloud-loved"]) &&
        await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=1") &&
        await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=3") &&
        await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList") == 1,
        "pull-only imports remote favorite while leaving local heart and playlist unpushed");

    await service.ConfigureAsync(1, true, true, false, RemoteSyncMode.Bidirectional);
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    Check(service.GetStatus(1).Problem is null, "first sync succeeded");
    Check(api.Favorites.SetEquals(["shared", "cloud-loved"]), "first favorites uses union of eligible songs");
    Check(await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=3"), "remote favorite joined local state");
    Check(await RemoteTrackEligibility.ResolveMusicAsync(database, 1, 1, true, default) == "shared", "local FLAC resolves same group");
    Check(await RemoteTrackEligibility.ResolveMusicAsync(database, 1, 2, true, default) is null, "identical labels and WebDAV do not qualify without the same Song and source");
    Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList") == 1, "first discovery keeps existing list unselected");

    api.Favorites.Remove("shared");
    api.AlternateFavorites = true;
    await service.SyncNowAsync(1);
    Check(await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=1"), "unstable remote snapshot preserves local favorite");
    api.AlternateFavorites = false;
    await service.SyncNowAsync(1);
    Check(!await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=1"), "remote removal propagates after complete read");

    await database.InsertAsync(new PlayListMusic { PlayListId = 10, MusicId = 1, SongId = 1, Order = 10 });
    await database.InsertAsync(new PlayListMusic { PlayListId = 10, MusicId = 2, SongId = 2, Order = 9 });
    await service.PublishPlaylistAsync(1, 10);
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    Check(api.CreateCalls == 1 && api.Playlists["created-1"].TrackGuids.SequenceEqual(["shared"]), "local publish excludes ineligible track");
    await database.ExecuteAsync("UPDATE RemoteTrack SET Missing=1 WHERE Href='shared'");
    await service.SyncNowAsync(1);
    Check(api.RemoveCalls == 0 && api.Playlists["created-1"].TrackGuids.Contains("shared"), "missing remote version never removes member");
    await database.ExecuteAsync("UPDATE RemoteTrack SET Missing=0 WHERE Href='shared'");
    await database.RunInTransactionAsync(db =>
    {
        int entry = db.ExecuteScalar<int>("SELECT Id FROM PlayListMusic WHERE PlayListId=10 AND SongId=1");
        RemoteSyncStore.RecordPlaylistRemoval(db, 10, entry);
        db.Execute("DELETE FROM PlayListMusic WHERE Id=?", entry);
        RemoteSyncStore.AdvanceRevision(db);
    });
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    Check(api.RemoveCalls == 1 && api.Playlists["created-1"].Entries.Count == 0, "confirmed actual member removal propagates");
    Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=10") == 1, "local-only entry retained");

    await database.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Title) VALUES(14,2,1,'newly indexed same Song')");
    await database.InsertAsync(new RemoteTrack { MusicId = 14, SourceId = 1, Href = "arrived-later" });
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    Check(api.Favorites.Contains("arrived-later") && api.Playlists["created-1"].TrackGuids.SequenceEqual(["arrived-later"]),
        "new source version synchronizes current library favorite and present occurrence");
    Check(api.Playlists["created-1"].TrackGuids.All(guid => guid != "shared"), "old removed entry never returns");

    var concurrentEntry = new PlayListMusic { PlayListId = 10, MusicId = 1, SongId = 1, Order = 7 };
    await database.InsertAsync(concurrentEntry);
    api.AfterTrackWrite = () => database.RunInTransactionAsync(db =>
    {
        RemoteSyncStore.RecordPlaylistRemoval(db, 10, concurrentEntry.Id);
        db.Execute("DELETE FROM PlayListMusic WHERE Id=?", concurrentEntry.Id);
        RemoteSyncStore.AdvanceRevision(db);
    });
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    Check(api.RemoveCalls == 2 && api.Playlists["created-1"].TrackGuids.SequenceEqual(["arrived-later"]),
        "user removal while an add was in-flight is retained through remote readback");

    await database.RunInTransactionAsync(db =>
    {
        int entry = db.ExecuteScalar<int>("SELECT Id FROM PlayListMusic WHERE PlayListId=10 AND SongId=2");
        RemoteSyncStore.RecordPlaylistRemoval(db, 10, entry);
        db.Execute("DELETE FROM PlayListMusic WHERE Id=?", entry);
        RemoteSyncStore.AdvanceRevision(db);
    });
    api.AfterTrackWrite = () => database.RunInTransactionAsync(db =>
    {
        db.Insert(new PlayListMusic { PlayListId = 10, MusicId = 14, SongId = 2, Order = 6 });
        RemoteSyncStore.AdvanceRevision(db);
    });
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    Check(api.Playlists["created-1"].TrackGuids.SequenceEqual(["arrived-later"]),
        "re-add after an in-flight logical removal is reconciled to the latest local intent");

    await service.ImportPlaylistAsync(1, "existing-cloud");
    var cloud = await database.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name='Cloud'");
    Check(cloud.CreationOrigin == PlaylistCreationOrigin.FeiNiu, "cloud import persists creation origin");
    var placeholder = await database.FindWithQueryAsync<PlayListMusic>(
        "SELECT * FROM PlayListMusic WHERE PlayListId=? AND RemoteTrackGuid='uncataloged'", cloud.Id);
    Check(placeholder.MusicId == 0 && placeholder.RemoteSourceId == 1, "unavailable occurrence preserves source and position");
    var cloudSnapshot = api.Playlists["existing-cloud"];
    api.Playlists.Remove("existing-cloud");
    await service.SyncNowAsync(1);
    var unavailable = (await service.GetIssuesAsync(1)).Single(issue => issue.Kind == "Unavailable" && issue.LocalPlaylistId == cloud.Id);
    Check(!unavailable.CanUseRemote, "visibility is not a local deletion command");
    await service.ResolveIssueAsync(1, unavailable.Id, RemoteIssueResolution.UseRemote);
    Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", cloud.Id) == 2,
        "invisible remote playlist preserves local members even if an invalid resolution is requested");
    api.Playlists["existing-cloud"] = cloudSnapshot;
    await service.DetachPlaylistAsync(1, cloud.Id, false);
    await service.SyncNowAsync(1);
    Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList WHERE Name='Cloud'") == 1, "detached list not recreated");

    var unknown = new PlayList { Name = "uncertain create" };
    await database.InsertAsync(unknown);
    await service.PublishPlaylistAsync(1, unknown.Id);
    api.LoseCreateResponse = true;
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    Check(api.CreateCalls == 2, "lost creation response never duplicated");
    Check((await service.GetIssuesAsync(1)).Any(issue => issue.Kind == "Create" && issue.LocalPlaylistId == unknown.Id), "lost creation visible for resolution");
    await service.BindPlaylistAsync(1, unknown.Id, "created-2", unknown.Name);
    await service.SyncNowAsync(1);
    Check(!(await service.GetIssuesAsync(1)).Any(issue => issue.Kind == "Create"), "manual verified binding resolves uncertain create");

    var delayedEntry = new PlayListMusic { PlayListId = 10, MusicId = 13, SongId = 3, Order = 5 };
    await database.InsertAsync(delayedEntry);
    int previousWrites = api.TrackWriteCalls;
    api.LoseTrackResponseWithStaleRead = true;
    await service.SyncNowAsync(1);
    await service.SyncNowAsync(1);
    Check(api.TrackWriteCalls == previousWrites + 1 && (await service.GetIssuesAsync(1)).Any(issue => issue.Kind == "Member"),
        "stale membership read after an ambiguous POST never triggers non-idempotent auto replay");
    api.Playlists["created-1"] = api.Playlists["created-1"] with { Entries = [new("arrived-later"), new("cloud-loved")] };
    await service.SyncNowAsync(1);
    Check(api.TrackWriteCalls == previousWrites + 1 && !(await service.GetIssuesAsync(1)).Any(issue => issue.Kind == "Member"),
        "late confirmed state settles the durable attempted member");

    var sameScope = new PlayListMusic { PlayListId = cloud.Id, Order = 3, RemoteTrackGuid = "shared", RemoteSourceId = 1, RemoteAccountKey = service.GetSettings(1).AccountKey };
    var wrongSource = new PlayListMusic { PlayListId = cloud.Id, Order = 2, RemoteTrackGuid = "shared", RemoteSourceId = 2, RemoteAccountKey = service.GetSettings(1).AccountKey };
    var wrongOwner = new PlayListMusic { PlayListId = cloud.Id, Order = 1, RemoteTrackGuid = "shared", RemoteSourceId = 1, RemoteAccountKey = "other-account" };
    await database.InsertAsync(sameScope);
    await database.InsertAsync(wrongSource);
    await database.InsertAsync(wrongOwner);
    await service.SyncNowAsync(1);
    Check((await database.FindAsync<PlayListMusic>(sameScope.Id)).MusicId == 11, "same source and account hydrate known slot");
    Check((await database.FindAsync<PlayListMusic>(wrongSource.Id)).MusicId == 0 &&
        (await database.FindAsync<PlayListMusic>(wrongOwner.Id)).MusicId == 0, "same GUID on wrong source or account does not hydrate");

    var ownedBeforeDenial = api.Playlists["created-1"];
    api.Playlists["created-1"] = ownedBeforeDenial with
    {
        Playlist = ownedBeforeDenial.Playlist with { Owned = false, CanEdit = false, WriteDenied = true },
        Entries = []
    };
    await service.SyncNowAsync(1);
    Check((await database.FindAsync<PlayListMusic>(delayedEntry.Id)) is not null && api.TrackWriteCalls == previousWrites + 1,
        "explicit denial freezes local mutation even with stored creation proof");
    api.Playlists["created-1"] = ownedBeforeDenial;

    await service.DetachPlaylistAsync(1, 10, false);
    api.Playlists["rebound-cloud"] = new(new("rebound-cloud", "Rebound", true, true), []);
    await service.BindPlaylistAsync(1, 10, "rebound-cloud", "Rebound");
    Check(await database.ExecuteScalarAsync<int>("SELECT CreatedRemotely FROM RemoteSyncPlaylistBinding WHERE LocalId=10") == 0,
        "rebinding to different GUID clears creation evidence");
    api.Playlists["rebound-cloud"] = new(new("rebound-cloud", "Rebound", false, false), []);
    await service.SyncNowAsync(1);
    Check(api.Playlists["rebound-cloud"].Entries.Count == 0, "rebound unknown ACL cannot inherit previous write rights");

    await SameNameChecks.RunAsync(database, service, api);
    await MultiSourceChecks.RunAsync(directory, Initialize);
    await PlaybackChecks.RunAsync(database, service);
    await DeleteConfirmationChecksAsync(database, service, api);
    await MissingFavoriteDoesNotBlockOthersAsync(database, service, api);
    await PullOnlyPlaylistAndPushChecksAsync(Path.Combine(directory, "pull-only"), Initialize);
    await DeleteAuthorizationChecksAsync(Path.Combine(directory, "delete-authorization"), Initialize);
    await VerificationPushResultChecksAsync(Path.Combine(directory, "verification-push"), Initialize);

    int existingWrites = api.FavoriteWrites;
    api.Identity = new(RemoteSourceKind.FeiNiu, "server", "other-user");
    await service.SyncNowAsync(1);
    Check(service.GetStatus(1).Problem == "AccountChanged" && api.FavoriteWrites == existingWrites, "account change fences writes");
    await service.StopAsync();
    Console.WriteLine("FeiNiu sync regression passed");
}
finally
{
    if (database is not null) await database.CloseAsync();
    Directory.Delete(directory, recursive: true);
}

static async Task VerifyReadOnlyImportMigrationAsync(string directory, Func<SQLiteAsyncConnection, bool, Task> initialize)
{
    Directory.CreateDirectory(directory);
    string path = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
    using (var old = new SQLiteConnection(path))
    {
        old.Execute("CREATE TABLE RemoteSyncPlaylistKnown(AccountKey TEXT NOT NULL, RemoteGuid TEXT NOT NULL, PRIMARY KEY(AccountKey,RemoteGuid))");
        old.Execute("INSERT INTO RemoteSyncPlaylistKnown VALUES('scope','preexisting')");
        old.Execute("PRAGMA user_version=13");
    }

    string? backup = null;
    try
    {
        await LibraryDatabaseMigration.OpenAsync(directory, directory, async (db, upgrading) =>
        {
            await initialize(db, upgrading);
            throw new InvalidOperationException("interrupted after adding import receipt");
        }, path => backup = path);
        throw new InvalidOperationException("v13 upgrade succeeded despite the interruption");
    }
    catch (InvalidOperationException error) when (error.Message == "interrupted after adding import receipt") { }

    Check(backup is not null, "v13 backup was created");
    using (var restored = new SQLiteConnection(backup!, SQLiteOpenFlags.ReadOnly))
    {
        Check(restored.ExecuteScalar<int>("PRAGMA user_version") == 13 &&
            restored.ExecuteScalar<string>("SELECT RemoteGuid FROM RemoteSyncPlaylistKnown") == "preexisting" &&
            restored.GetTableInfo("RemoteSyncPlaylistKnown").All(column => column.Name != "ImportedCopyId"),
            "the standalone v13 backup retains the old schema and playlist inventory");
    }

    var database = await LibraryDatabaseMigration.OpenAsync(directory, directory, initialize,
        path => Check(path == backup, "v13 restart reuses the same backup"));
    Check(await database.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion &&
        await database.ExecuteScalarAsync<string>("SELECT RemoteGuid FROM RemoteSyncPlaylistKnown WHERE ImportedCopyId IS NULL") == "preexisting",
        "the v13 retry preserves discovered playlists and commits the import receipt schema");
    await database.CloseAsync();
    database = await LibraryDatabaseMigration.OpenAsync(directory, directory, initialize,
        _ => throw new InvalidOperationException("Same-version import schema produced another backup"));
    await database.CloseAsync();
}

static async Task DeleteConfirmationChecksAsync(SQLiteAsyncConnection database, RemoteSyncService service, RemoteFixture api)
{
    var local = new PlayList { Name = "confirmed target" };
    await database.InsertAsync(local);
    api.Playlists.Add("original-target", new(new("original-target", local.Name, true, true), []));
    api.Playlists.Add("new-target", new(new("new-target", local.Name, true, true), []));
    await service.BindPlaylistAsync(1, local.Id, "original-target", null);
    var initial = await service.GetPlaylistsAsync(1);
    Check(initial.AccountKey == api.Identity.AccountKey && initial.Local.Single(item => item.Id == local.Id).RemoteGuid == "original-target",
        "the confirmation snapshot contains the verified identity and bound remote id");

    await service.DetachPlaylistAsync(1, local.Id, false);
    await service.BindPlaylistAsync(1, local.Id, "new-target", null);
    await service.SyncNowAsync(1);
    try
    {
        await service.DeletePlaylistPairAsync(1, local.Id, "original-target", initial.AccountKey);
        throw new InvalidOperationException("A stale dialog accepted deletion after rebinding");
    }
    catch (RemoteSyncException error) when (error.Failure == RemoteSyncFailure.NotFound) { }
    try
    {
        await service.DeletePlaylistPairAsync(1, local.Id, "new-target", new RemoteAccountIdentity(RemoteSourceKind.FeiNiu, "server", "another-user").AccountKey);
        throw new InvalidOperationException("A stale dialog accepted deletion with another account");
    }
    catch (RemoteSyncException error) when (error.Failure == RemoteSyncFailure.AccountChanged) { }
    await service.SyncNowAsync(1);
    Check(api.Playlists.ContainsKey("original-target") && api.Playlists.ContainsKey("new-target") &&
        await database.FindAsync<PlayList>(local.Id) is not null, "stale confirmation leaves both remote tracks and the local playlist untouched");

    await service.DeletePlaylistPairAsync(1, local.Id, "new-target", initial.AccountKey);
    await service.SyncNowAsync(1);
    Check(api.Playlists.ContainsKey("original-target") && !api.Playlists.ContainsKey("new-target") &&
        await database.FindAsync<PlayList>(local.Id) is null, "unchanged explicit confirmation deletes only the confirmed pair");
}

static async Task MissingFavoriteDoesNotBlockOthersAsync(SQLiteAsyncConnection database, RemoteSyncService service, RemoteFixture api)
{
    await database.RunInTransactionAsync(db =>
    {
        db.Execute("INSERT INTO Song(Id,Title,IsFavorite) VALUES(2001,'missing remote',1),(2002,'second write',1)");
        db.Execute("INSERT INTO Music(Id,SongId,SourceId,Title,IsFavorite) VALUES(2001,2001,1,'missing remote',1),(2002,2002,1,'second write',1)");
        db.Insert(new RemoteTrack { MusicId = 2001, SourceId = 1, Href = "first-missing" });
        db.Insert(new RemoteTrack { MusicId = 2002, SourceId = 1, Href = "second-valid" });
    });
    api.MissingFavoriteTarget = "first-missing";
    await service.SyncNowAsync(1);
    Check(!api.Favorites.Contains("first-missing") && api.Favorites.Contains("second-valid"), "one stale favorite GUID does not block eligible songs");
    var issue = (await service.GetIssuesAsync(1)).Single(item => item.Kind == "Favorite" && item.SongId == 2001);
    Check(issue.CanRetry && await database.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=2001"),
        "a favorite whose remote track is missing remains locally liked with explicit retry");
    api.MissingFavoriteTarget = null;
    await service.ResolveIssueAsync(1, issue.Id, RemoteIssueResolution.Retry);
    await service.SyncNowAsync(1);
    Check(api.Favorites.Contains("first-missing"), "the durable favorite can be retried after catalog recovery");
}

static async Task PullOnlyPlaylistAndPushChecksAsync(string directory, Func<SQLiteAsyncConnection, bool, Task> initialize)
{
    Directory.CreateDirectory(directory);
    var database = await LibraryDatabaseMigration.OpenAsync(directory, directory, initialize, _ => { });
    try
    {
        await database.InsertAsync(new WebDavSource { Id = 1, Kind = RemoteSourceKind.FeiNiu });
        await database.ExecuteAsync("INSERT INTO Song(Id,Title,IsFavorite) VALUES(1,'local liked',1),(2,'remote track',0),(3,'local extra',0)");
        await database.ExecuteAsync("""
            INSERT INTO Music(Id,SongId,SourceId,Title,IsFavorite) VALUES
                (11,1,1,'local liked',1),
                (12,2,1,'remote track',0),
                (13,3,1,'local extra',0)
            """);
        await database.InsertAsync(new RemoteTrack { MusicId = 11, SourceId = 1, Href = "track-1" });
        await database.InsertAsync(new RemoteTrack { MusicId = 12, SourceId = 1, Href = "track-2" });
        await database.InsertAsync(new RemoteTrack { MusicId = 13, SourceId = 1, Href = "track-3" });

        var bound = new PlayList { Name = "Paired List" };
        var sameName = new PlayList { Name = "Shared Name" };
        var queuedPublish = new PlayList { Name = "Queued Publish" };
        var deleteTarget = new PlayList { Name = "Delete Target" };
        var editedDeleteTarget = new PlayList { Name = "Edited Delete Target" };
        var unverifiedSame = new PlayList { Name = "Unverified Same" };
        await database.InsertAsync(bound);
        await database.InsertAsync(sameName);
        await database.InsertAsync(queuedPublish);
        await database.InsertAsync(deleteTarget);
        await database.InsertAsync(editedDeleteTarget);
        await database.InsertAsync(unverifiedSame);
        await database.InsertAsync(new PlayListMusic { PlayListId = sameName.Id, MusicId = 11, SongId = 1, Order = 2 });
        await database.InsertAsync(new PlayListMusic { PlayListId = queuedPublish.Id, MusicId = 11, SongId = 1, Order = 2 });
        await database.InsertAsync(new PlayListMusic { PlayListId = unverifiedSame.Id, MusicId = 11, SongId = 1, Order = 2 });

        var api = new RemoteFixture();
        api.Playlists.Add("cloud-paired", new(new("cloud-paired", "Paired List", true, true), [new("track-2")]));
        api.Playlists.Add("cloud-same", new(new("cloud-same", "Shared Name", true, true), [new("track-2")]));
        api.Playlists.Add("cloud-delete", new(new("cloud-delete", "Delete Target", true, true), []));
        api.Playlists.Add("cloud-edited-delete", new(new("cloud-edited-delete", "Edited Delete Target", true, true), []));
        api.Playlists.Add("cloud-unverified", new(new("cloud-unverified", "Unverified Same", false, false), [new("track-2")]));

        var service = new RemoteSyncService(new(database), new(), api, NullLogger<RemoteSyncService>.Instance);
        await service.ConfigureAsync(1, true, true, false);
        Check(service.GetSettings(1).SyncMode == RemoteSyncMode.PullOnly, "pull-only scenario starts in PullOnly");

        await service.BindPlaylistAsync(1, bound.Id, "cloud-paired", bound.Name);
        await service.BindPlaylistAsync(1, deleteTarget.Id, "cloud-delete", deleteTarget.Name);
        await service.BindPlaylistAsync(1, editedDeleteTarget.Id, "cloud-edited-delete", editedDeleteTarget.Name);
        await service.SyncNowAsync(1);
        Check(api.FavoriteWrites == 0 && api.CreateCalls == 0 && api.RenameCalls == 0 && api.TrackWriteCalls == 0 && api.DeleteCalls == 0,
            "pull-only baseline sync performs zero server writes");
        Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", bound.Id) == 1,
            "pull-only imports remote playlist member");

        // Remote add, remove and rename are pulled; local edits stay unpushed.
        api.Playlists["cloud-paired"] = new(new("cloud-paired", "Server Renamed", true, true), [new("track-2"), new("track-3")]);
        await service.SyncNowAsync(1);
        Check((await database.FindAsync<PlayList>(bound.Id)).Name == "Server Renamed" &&
            await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", bound.Id) == 2,
            "pull-only pulls remote playlist rename and added track");

        api.Playlists["cloud-paired"] = new(new("cloud-paired", "Server Renamed", true, true), [new("track-2")]);
        await service.SyncNowAsync(1);
        Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", bound.Id) == 1,
            "pull-only pulls remote playlist track removal");

        await database.RunInTransactionAsync(db =>
        {
            db.Execute("UPDATE PlayList SET Name='Local Renamed' WHERE Id=?", bound.Id);
            db.Insert(new PlayListMusic { PlayListId = bound.Id, MusicId = 11, SongId = 1, Order = 10 });
            int track2Entry = db.ExecuteScalar<int>("SELECT Id FROM PlayListMusic WHERE PlayListId=? AND SongId=2", bound.Id);
            RemoteSyncStore.RecordPlaylistRemoval(db, bound.Id, track2Entry);
            db.Execute("DELETE FROM PlayListMusic WHERE Id=?", track2Entry);
            var createdLocally = new PlayList { Name = "Inserted In PullOnly" };
            db.Insert(createdLocally);
            RemoteSyncStore.RecordPlaylistInsert(db, createdLocally);
            db.Insert(new PlayListMusic { PlayListId = createdLocally.Id, MusicId = 11, SongId = 1, Order = 1 });
            RemoteSyncStore.AdvanceRevision(db);
        });
        await service.PublishPlaylistAsync(1, queuedPublish.Id);
        var settings1 = service.GetSettings(1);
        await service.DeletePlaylistPairAsync(1, deleteTarget.Id, "cloud-delete", settings1.AccountKey);
        await service.DeletePlaylistPairAsync(1, editedDeleteTarget.Id, "cloud-edited-delete", settings1.AccountKey);
        await database.RunInTransactionAsync(db =>
        {
            db.Insert(new PlayListMusic { PlayListId = editedDeleteTarget.Id, MusicId = 11, SongId = 1, Order = 1 });
            RemoteSyncStore.AdvanceRevision(db);
        });
        var sameResult = await service.SyncSameNamePlaylistsAsync(1);
        Check(sameResult is { Paired: 2, AwaitingPermission: 1 }, "pull-only same-name pairs eligible lists");
        await service.SyncNowAsync(1);
        await service.SyncNowAsync(1);
        Check(api.FavoriteWrites == 0 && api.CreateCalls == 0 && api.RenameCalls == 0 && api.TrackWriteCalls == 0 && api.DeleteCalls == 0,
            "pull-only sync, same-name sync, publish queue and pair delete perform zero server writes");
        Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistBinding WHERE AccountKey=? AND RemoteGuid=''",
            RemoteSyncStore.Scope(settings1)) == 1,
            "pull-only does not promote RecordPlaylistInsert intents into pending bindings");
        Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", sameName.Id) == 2 &&
            await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", unverifiedSame.Id) == 2,
            "pull-only same-name sync pulls remote members without pushing local tracks");
        Check((await database.FindAsync<PlayList>(bound.Id)).Name == "Local Renamed" &&
            await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", bound.Id) == 1,
            "pull-only preserves local playlist edits without overwriting them");

        // Conflict resolution UseRemote works in PullOnly without auto-push.
        api.Playlists["cloud-paired"] = api.Playlists["cloud-paired"] with
        {
            Playlist = api.Playlists["cloud-paired"].Playlist with { Name = "Concurrent Cloud Name" }
        };
        await service.SyncNowAsync(1);
        var renameIssue = (await service.GetIssuesAsync(1)).Single(issue => issue.Kind == "Rename" && issue.LocalPlaylistId == bound.Id);
        await service.ResolveIssueAsync(1, renameIssue.Id, RemoteIssueResolution.UseRemote);
        await service.SyncNowAsync(1);
        Check((await database.FindAsync<PlayList>(bound.Id)).Name == "Concurrent Cloud Name" && api.RenameCalls == 0,
            "UseRemote conflict resolution pulls the server name in pull-only mode");

        // Manual PushNowAsync sends queued local favorites, playlist changes, queued publish, unverified add and delete.
        await service.PushNowAsync(1);
        await service.SyncNowAsync(1);
        Check(api.Favorites.SetEquals(["track-1"]), "manual push uploads pending local favorite");
        Check(api.Playlists["cloud-paired"].TrackGuids.SequenceEqual(["track-1"]),
            "manual push uploads local playlist member addition and removal");
        Check(api.Playlists["cloud-same"].TrackGuids.ToHashSet().SetEquals(["track-1", "track-2"]),
            "manual push uploads local tracks for paired same-name playlist");
        Check(api.Playlists["cloud-unverified"].TrackGuids.ToHashSet().SetEquals(["track-1", "track-2"]),
            "manual push performs user-approved unverified add");
        Check(!api.Playlists.ContainsKey("cloud-delete") && await database.FindAsync<PlayList>(deleteTarget.Id) is null,
            "manual push executes queued two-sided playlist deletion");
        Check(api.Playlists.ContainsKey("cloud-edited-delete") && await database.FindAsync<PlayList>(editedDeleteTarget.Id) is not null &&
            (await service.GetIssuesAsync(1)).Any(issue => issue.Kind == "Delete" && issue.LocalPlaylistId == editedDeleteTarget.Id),
            "manual push rejects queued deletion when that playlist was locally modified");
        Check(api.Playlists.Values.Any(item => item.Playlist.Name == "Queued Publish" && item.TrackGuids.SequenceEqual(["track-1"])) &&
            api.Playlists.Values.Any(item => item.Playlist.Name == "Inserted In PullOnly" && item.TrackGuids.SequenceEqual(["track-1"])),
            "manual push creates both explicitly queued and locally inserted playlists with eligible members");
        Check(service.GetStatus(1).Pending == 0, "readback after manual push settles all pending operations");
    }
    finally
    {
        await database.CloseAsync();
    }
}

static async Task DeleteAuthorizationChecksAsync(string directory, Func<SQLiteAsyncConnection, bool, Task> initialize)
{
    var database = await LibraryDatabaseMigration.OpenAsync(null, directory, initialize, _ => { });
    var api = new RemoteFixture();
    string account = api.Identity.AccountKey;
    var first = new RemoteSyncService(new(database), new(), api, NullLogger<RemoteSyncService>.Instance);
    PlayList local;
    PlayList changedRemote;
    PlayList racedRemote;
    PlayList racedLocal;
    PlayList legacy;
    try
    {
        await database.InsertAsync(new WebDavSource { Id = 1, Kind = RemoteSourceKind.FeiNiu });
        await database.InsertAsync(new WebDavSource { Id = 2, Kind = RemoteSourceKind.FeiNiu });
        await first.ConfigureAsync(1, false, true, false, RemoteSyncMode.PullOnly);
        await first.ConfigureAsync(2, false, true, false, RemoteSyncMode.Bidirectional);
        local = await BindAsync("confirmed-delete");
        changedRemote = await BindAsync("changed-delete");
        racedRemote = await BindAsync("changed-during-delete");
        racedLocal = await BindAsync("local-edit-during-push");
        legacy = await BindAsync("legacy-delete");
        await first.SyncNowAsync(1);
        await first.DeletePlaylistPairAsync(1, local.Id, local.Name, account);
        await first.DeletePlaylistPairAsync(1, changedRemote.Id, changedRemote.Name, account);
        await first.DeletePlaylistPairAsync(1, racedRemote.Id, racedRemote.Name, account);
        await first.DeletePlaylistPairAsync(1, racedLocal.Id, racedLocal.Name, account);
        Check((await first.PushNowAsync(2)).Outcome == RemoteSyncOutcome.NoChanges,
            "pending deletes owned by the first source do not make the other source's push partial");
        await database.ExecuteAsync("UPDATE RemoteSyncPlaylistBinding SET DeleteRequested=1,DeleteSnapshot='from-v21' WHERE LocalId=?", legacy.Id);
        await first.SyncNowAsync(2);
        Check(api.DeleteCalls == 0 && await database.FindAsync<PlayList>(local.Id) is not null,
            "a bidirectional alias cannot consume PullOnly deletion");
        await first.PushNowAsync(2);
        Check(api.DeleteCalls == 0 && api.Playlists.ContainsKey(local.Name),
            "explicit push on another connection cannot consume PullOnly deletion");
    }
    finally
    {
        await first.StopAsync();
        await database.CloseAsync();
    }

    var reopened = await LibraryDatabaseMigration.OpenAsync(null, directory, initialize,
        _ => throw new InvalidOperationException("same-generation authorization reopen created a backup"));
    var next = new RemoteSyncService(new(reopened), new(), api, NullLogger<RemoteSyncService>.Instance);
    try
    {
        int baselineReads = api.PlaylistListReads;
        await next.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (api.PlaylistListReads < baselineReads + 2) await Task.Delay(20, timeout.Token);
        await next.ConfigureAsync(1, false, true, false, RemoteSyncMode.Bidirectional);
        await next.SyncNowAsync(1);
        await next.SyncNowAsync(2);
        Check(api.DeleteCalls == 0 && await reopened.FindAsync<PlayList>(local.Id) is not null,
            "restart and a mode change do not convert recorded PullOnly intent to automatic consent");

        await next.StopAsync();
        next = new RemoteSyncService(new(reopened), new(), api, NullLogger<RemoteSyncService>.Instance);
        // Adding a second occurrence leaves the old set-based sync baseline unchanged.
        api.Playlists[changedRemote.Name] = api.Playlists[changedRemote.Name] with { Entries = [new("track"), new("track")] };
        await next.PushNowAsync(2);
        Check(api.DeleteCalls == 0, "the alias still cannot consume persisted consent after a restart and mode change");
        // Change the provider's view after the sync service has accepted its earlier snapshot.
        api.BeforePlaylistDelete = id =>
        {
            if (id == racedRemote.Name)
                api.Playlists[id] = api.Playlists[id] with { Entries = [new("track"), new("track")] };
        };
        api.AfterPlaylistRead = async id =>
        {
            if (id != racedLocal.Name) return;
            api.AfterPlaylistRead = null;
            await reopened.RunInTransactionAsync(db =>
            {
                db.Execute("UPDATE PlayList SET Name='edited while checking the remote snapshot' WHERE Id=?", racedLocal.Id);
                RemoteSyncStore.AdvanceRevision(db);
            });
        };
        var result = await next.PushNowAsync(1);
        Check(result.Outcome == RemoteSyncOutcome.Partial && api.DeleteCalls == 1 &&
            !api.Playlists.ContainsKey(local.Name) && await reopened.FindAsync<PlayList>(local.Id) is null &&
            api.Playlists.ContainsKey(changedRemote.Name) && await reopened.FindAsync<PlayList>(changedRemote.Id) is not null &&
            api.Playlists.ContainsKey(legacy.Name) && await reopened.FindAsync<PlayList>(legacy.Id) is not null,
            "original source push deletes only the unchanged pair and keeps ambiguous or remotely edited requests pending");
        Check(api.Playlists[racedRemote.Name].Entries.Count == 2 && await reopened.FindAsync<PlayList>(racedRemote.Id) is not null &&
            (await next.GetIssuesAsync(1)).Any(issue => issue.Kind == "Delete" && issue.LocalPlaylistId == racedRemote.Id) &&
            await reopened.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncOperation WHERE Kind='Delete' AND LocalId=? AND Conflict=1 AND Attempted=0",
                racedRemote.Id) == 1,
            "the final provider snapshot rejects a duplicate added after the service check without deleting either copy or recording an uncertain write");
        var ownerIssues = await next.GetIssuesAsync(1);
        Check(api.Playlists.ContainsKey(racedLocal.Name) &&
            (await reopened.FindAsync<PlayList>(racedLocal.Id))?.Name == "edited while checking the remote snapshot" &&
            await reopened.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncOperation WHERE Kind='Delete' AND LocalId=? AND Conflict=1 AND Attempted=0",
                racedLocal.Id) == 1 && ownerIssues.Any(issue => issue.Kind == "Delete" && issue.LocalPlaylistId == racedLocal.Id),
            "a local edit during push preserves both copies and records an unresolved delete before any attempt");
        await next.SyncNowAsync(2);
        var aliasIssues = await next.GetIssuesAsync(2);
        Check(next.GetStatus(1) is { Pending: 0, Conflicts: 4 } && ownerIssues.Count == 4 &&
            next.GetStatus(2) is { Pending: 0, Conflicts: 1 } && aliasIssues.Single().LocalPlaylistId == legacy.Id,
            "badges include the same delete conflicts as the source-specific issue enumeration");
        Check(aliasIssues.Single() is { CanRetry: false, CanKeepLocal: true } &&
            ownerIssues.Single(issue => issue.LocalPlaylistId == racedLocal.Id).CanRetry,
            "legacy deletion offers recovery without advertising a retry that has no authorization");

        var ownerIssue = ownerIssues.Single(issue => issue.LocalPlaylistId == racedLocal.Id);
        await next.ResolveIssueAsync(1, ownerIssue.Id, RemoteIssueResolution.Retry);
        await next.ResolveIssueAsync(2, ownerIssue.Id, RemoteIssueResolution.KeepLocal);
        await next.SyncNowAsync(2);
        var ownerResult = await next.SyncNowAsync(1);
        Check(next.GetStatus(1) is { Pending: 1, Conflicts: 3 } && ownerResult.Outcome == RemoteSyncOutcome.Partial &&
            next.GetStatus(2) is { Pending: 0, Conflicts: 1 } &&
            (await next.GetIssuesAsync(2)).Single().LocalPlaylistId == legacy.Id && api.DeleteCalls == 1,
            "retry and a stale issue ID leave the other source's pending badge, issue list and write permissions unchanged");
        var legacyIssue = aliasIssues.Single();
        try
        {
            await next.ResolveIssueAsync(2, legacyIssue.Id, RemoteIssueResolution.Retry);
            throw new InvalidOperationException("a legacy retry must still be rejected at execution");
        }
        catch (RemoteSyncException error) when (error.Failure == RemoteSyncFailure.Forbidden) { }
        await next.ResolveIssueAsync(2, legacyIssue.Id, RemoteIssueResolution.KeepLocal);
        await next.PushNowAsync(2);
        Check(await reopened.FindAsync<PlayList>(legacy.Id) is not null && api.Playlists.ContainsKey(legacy.Name) &&
            !(await next.GetIssuesAsync(2)).Any(issue => issue.LocalPlaylistId == legacy.Id) && api.DeleteCalls == 1,
            "keeping the local legacy playlist clears its deletion request and preserves both copies");
        Console.WriteLine("PASS delete authorization: account aliases, restart, mode change, local and remote snapshot races, and source-scoped status");
    }
    finally
    {
        await next.StopAsync();
        await reopened.CloseAsync();
    }

    async Task<PlayList> BindAsync(string name)
    {
        var playlist = new PlayList { Name = name };
        await database.InsertAsync(playlist);
        api.Playlists.Add(name, new(new(name, name, true, true), name is "changed-delete" or "changed-during-delete" ? [new("track")] : []));
        await first.BindPlaylistAsync(1, playlist.Id, name, null);
        return playlist;
    }
}

static async Task VerificationPushResultChecksAsync(string directory, Func<SQLiteAsyncConnection, bool, Task> initialize)
{
    var database = await LibraryDatabaseMigration.OpenAsync(null, directory, initialize, _ => { });
    var api = new RemoteFixture();
    var sync = new RemoteSyncService(new(database), new(), api, NullLogger<RemoteSyncService>.Instance);
    try
    {
        await database.InsertAsync(new WebDavSource { Id = 1, Kind = RemoteSourceKind.FeiNiu });
        await sync.ConfigureAsync(1, false, true, false);
        for (int i = 1; i <= 3; i++)
        {
            await database.ExecuteAsync("INSERT INTO Song(Id,Title) VALUES(?,?)", i, "track-" + i);
            await database.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Title) VALUES(?,?,1,?)", i, i, "track-" + i);
            await database.InsertAsync(new RemoteTrack { MusicId = i, SourceId = 1, Href = "track-" + i });
        }

        var empty = await sync.PushNowAsync(1);
        Check(empty.Outcome == RemoteSyncOutcome.NoChanges, "an idle manual push reports no changes");
        var completed = await BindAsync("completed");
        var pushed = await sync.PushNowAsync(1);
        Check(pushed.Outcome == RemoteSyncOutcome.Succeeded && api.UnverifiedWriteCalls == 3 &&
            api.Playlists[completed.Name].TrackGuids.SequenceEqual(["track-1", "track-2", "track-3"]),
            "manual push confirms each eligible add in one unverified playlist");
        Check((await sync.PushNowAsync(1)).Outcome == RemoteSyncOutcome.NoChanges && api.UnverifiedWriteCalls == 3,
            "pushing again after readback is idle");

        var uncertain = await BindAsync("unknown-write");
        api.AmbiguousVerificationTarget = uncertain.Name;
        var partial = await sync.PushNowAsync(1);
        Check(partial == new RemoteSyncOperationResult(RemoteSyncOutcome.Partial, nameof(RemoteSyncFailure.UnknownWriteOutcome)) &&
            api.UnverifiedWriteCalls == 4, "unknown first add reports partial without sending later items");
        api.AmbiguousVerificationTarget = null;
        Check((await sync.PushNowAsync(1)).Outcome == RemoteSyncOutcome.Partial && api.UnverifiedWriteCalls == 4,
            "a new push cannot retry an unconfirmed write");
        await sync.DetachPlaylistAsync(1, uncertain.Id, false);

        var cancelled = await BindAsync("cancelled-after-write");
        using var cancellation = new CancellationTokenSource();
        api.AfterTrackWrite = () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };
        var interrupted = await sync.PushNowAsync(1, cancellation.Token);
        Check(interrupted.Outcome == RemoteSyncOutcome.Cancelled && api.Playlists[cancelled.Name].TrackGuids.Count() == 1 &&
            api.UnverifiedWriteCalls == 5, "cancelling in flight stops subsequent writes and reports cancellation");
        await sync.PushNowAsync(1);
        Check(api.UnverifiedWriteCalls == 5, "readback after cancellation never repeats an attempted add or assumes its permission");
        await sync.DetachPlaylistAsync(1, cancelled.Id, false);

        var edited = await BindAsync("local-edit-after-write");
        api.AfterTrackWrite = async () =>
        {
            await database.RunInTransactionAsync(db =>
            {
                db.Execute("DELETE FROM PlayListMusic WHERE PlayListId=? AND SongId=2", edited.Id);
                RemoteSyncStore.AdvanceRevision(db);
            });
        };
        Check((await sync.PushNowAsync(1)).Outcome == RemoteSyncOutcome.Partial &&
            api.Playlists[edited.Name].TrackGuids.SequenceEqual(["track-1"]) && api.UnverifiedWriteCalls == 6,
            "a concurrent local edit prevents the next verified add in the same confirmation");

        api.Identity = new(RemoteSourceKind.FeiNiu, "server", "other-user");
        var failed = await sync.PushNowAsync(1);
        Check(failed == new RemoteSyncOperationResult(RemoteSyncOutcome.Failed, nameof(RemoteSyncFailure.AccountChanged)) &&
            api.UnverifiedWriteCalls == 6, "account mismatch reports failure and performs no writes");
        Console.WriteLine("PASS manual outcomes and VerificationAdd: all members, idle, unknown response, cancellation, concurrent edits and account mismatch");
    }
    finally
    {
        await sync.StopAsync();
        await database.CloseAsync();
    }

    async Task<PlayList> BindAsync(string name)
    {
        var list = new PlayList { Name = name };
        await database.InsertAsync(list);
        for (int i = 1; i <= 3; i++)
            await database.InsertAsync(new PlayListMusic { PlayListId = list.Id, MusicId = i, SongId = i, Order = 4 - i });
        api.Playlists.Add(name, new(new(name, name, false, false), []));
        await sync.BindPlaylistAsync(1, list.Id, name, null);
        return list;
    }
}

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}

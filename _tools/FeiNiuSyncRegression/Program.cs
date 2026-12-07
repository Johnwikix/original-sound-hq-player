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
        await sql.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS Song(Id INTEGER PRIMARY KEY,Title TEXT,MergedIntoSongId INTEGER,IsFavorite INTEGER NOT NULL DEFAULT 0,
                FavoriteOrder INTEGER NOT NULL DEFAULT 0,Revision INTEGER NOT NULL DEFAULT 0)
            """);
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

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}

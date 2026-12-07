using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;

internal static class MigrationBackupChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string local = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
        string docs = Path.Combine(root, "documents");
        string legacy = Path.Combine(local, LibraryDatabaseMigration.LegacyFile);
        using (var writer = new SQLiteConnection(legacy))
        {
            writer.EnableWriteAheadLogging();
            writer.ExecuteScalar<int>("PRAGMA wal_autocheckpoint=0");
            writer.Execute("CREATE TABLE Music(Id INTEGER PRIMARY KEY, Title TEXT)");
            writer.ExecuteScalar<int>("PRAGMA wal_checkpoint(TRUNCATE)");
            writer.Execute("INSERT INTO Music VALUES(41,'before')");
            writer.BeginTransaction();
            writer.Execute("INSERT INTO Music VALUES(42,'uncommitted')");
            check(new FileInfo(legacy + "-wal").Length > 0, "legacy fixture has uncheckpointed WAL frames");
            string backup = "";
            var migrated = await LibraryDatabaseMigration.OpenAsync(docs, local, async (db, upgrading) =>
            {
                using var saved = new SQLiteConnection(backup, SQLiteOpenFlags.ReadOnly);
                check(upgrading && saved.ExecuteScalar<string>("SELECT Title FROM Music") == "before" &&
                    saved.ExecuteScalar<int>("SELECT COUNT(*) FROM Music") == 1, "backup precedes first write and includes only committed WAL data");
                await db.ExecuteAsync("ALTER TABLE Music ADD COLUMN SongId INTEGER");
                await db.ExecuteAsync("UPDATE Music SET Title='after'");
            }, path => backup = path);
            await migrated.CloseAsync();
            writer.Rollback();
            check(writer.ExecuteScalar<string>("SELECT Title FROM Music") == "before" &&
                writer.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('Music') WHERE name='SongId'") == 0,
                "package legacy database retains its original rows and schema");
            var current = await LibraryDatabaseMigration.OpenAsync(docs, local, (db, upgrading) =>
            {
                check(!upgrading, "current generation reopens without migration");
                return Task.CompletedTask;
            }, _ => throw new Exception("Unexpected additional backup"));
            check(await current.ExecuteScalarAsync<string>("SELECT Title FROM Music") == "after", "active database wins over older source on restart");
            await current.CloseAsync();

            // 实际按恢复说明将单文件快照放进一个独立目录，再从正常入口升级。
            string restore = Directory.CreateDirectory(Path.Combine(root, "restore")).FullName;
            File.Copy(backup, Path.Combine(restore, LibraryDatabaseMigration.ActiveFile));
            var restored = await LibraryDatabaseMigration.OpenAsync(null, restore, async (db, upgrading) =>
            {
                check(upgrading && await db.ExecuteScalarAsync<string>("SELECT Title FROM Music") == "before" &&
                    await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pragma_table_info('Music') WHERE name='SongId'") == 0,
                    "standalone backup restores pre-upgrade rows and columns without WAL sidecars");
            }, _ => { });
            await restored.CloseAsync();
        }

        foreach (int songVersion in new[] { 1, 2, 3 })
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, "song-v" + songVersion)).FullName;
            string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
            using (var source = new SQLiteConnection(active))
            {
                source.Execute("CREATE TABLE SongVersionSchema(Id INTEGER PRIMARY KEY, Version INTEGER)");
                source.Execute("INSERT INTO SongVersionSchema VALUES(1,?)", songVersion);
            }
            string? snapshot = null;
            try
            {
                await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, _) =>
                {
                    await db.ExecuteAsync("CREATE TABLE FirstCommittedStep(Id INTEGER)");
                    throw new InvalidOperationException("injected migration failure");
                }, path => snapshot = path);
                throw new Exception("Expected migration failure");
            }
            catch (InvalidOperationException ex) when (ex.Message == "injected migration failure") { }
            check(snapshot is not null, $"song v{songVersion} has a baseline before schema changes");
            using (var saved = new SQLiteConnection(snapshot!, SQLiteOpenFlags.ReadOnly))
                check(saved.ExecuteScalar<int>("SELECT Version FROM SongVersionSchema") == songVersion &&
                    saved.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='FirstCommittedStep'") == 0,
                    $"song v{songVersion} snapshot retains the original schema after failure");
            if (songVersion == 1)
            {
                File.Move(snapshot!, snapshot + ".hold");
                await ExpectFailureAsync(directory, check, "interrupted migration stops if its original backup is missing");
                using (var replacement = new SQLiteConnection(snapshot!))
                    replacement.Execute("CREATE TABLE Unrelated(Id INTEGER PRIMARY KEY)");
                await ExpectFailureAsync(directory, check, "retry rejects a valid but unrelated database under the checkpoint filename");
                File.Delete(snapshot!);
                File.Move(snapshot + ".hold", snapshot!);
            }
            var retried = await LibraryDatabaseMigration.OpenAsync(Path.Combine(directory, "preferred"), directory, async (db, upgrading) =>
            {
                check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 0, "failed migration never commits the generation");
            }, path => check(path == snapshot, "retry validates and reuses the original checkpoint"));
            check(retried.DatabasePath == active && await retried.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion &&
                Directory.GetFiles(Path.Combine(directory, "Backups")).Length == 1, "retry completes on authoritative database with one backup");
            await retried.CloseAsync();
        }

        string blocked = Directory.CreateDirectory(Path.Combine(root, "blocked")).FullName;
        string blockedActive = Path.Combine(blocked, LibraryDatabaseMigration.ActiveFile);
        using (var db = new SQLiteConnection(blockedActive)) db.Execute("CREATE TABLE Music(Id INTEGER)");
        File.WriteAllText(Path.Combine(blocked, "Backups"), "backup directory unavailable");
        await ExpectFailureAsync(blocked, check, "unwritable backup destination prevents the migration callback");
        using (var db = new SQLiteConnection(blockedActive))
        {
            check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master") == 1 && db.ExecuteScalar<int>("PRAGMA user_version") == 0,
                "backup failure leaves schema and version intact");
            db.Execute("PRAGMA user_version=500");
        }
        await ExpectFailureAsync(blocked, check, "future global generation is rejected before any write", future: true);
        using (var db = new SQLiteConnection(blockedActive))
        {
            db.Execute("PRAGMA user_version=0");
            db.Execute("CREATE TABLE SongVersionSchema(Id INTEGER PRIMARY KEY,Version INTEGER)");
            db.Execute("INSERT INTO SongVersionSchema VALUES(1,500)");
        }
        await ExpectFailureAsync(blocked, check, "future song schema is rejected before any write", future: true);

        string fresh = Path.Combine(root, "fresh");
        var empty = await LibraryDatabaseMigration.OpenAsync(null, fresh, (db, _) => db.ExecuteAsync("CREATE TABLE Music(Id INTEGER)"),
            _ => throw new Exception("Unexpected first-install backup"));
        check(!Directory.Exists(Path.Combine(fresh, "Backups")) &&
            await empty.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion, "fresh install records current version without backup");
        await empty.CloseAsync();

        string interruptedInstall = Directory.CreateDirectory(Path.Combine(root, "empty-install")).FullName;
        File.WriteAllBytes(Path.Combine(interruptedInstall, LibraryDatabaseMigration.ActiveFile), []);
        var resumed = await LibraryDatabaseMigration.OpenAsync(null, interruptedInstall, (db, _) => db.ExecuteAsync("CREATE TABLE Music(Id INTEGER)"),
            _ => throw new Exception("Unexpected empty database backup"));
        check(await resumed.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion,
            "startup recovers a zero-length database left by an interrupted first install");
        await resumed.CloseAsync();
        await CheckBackupRetentionAsync(root, check);
        await CheckCueUpgradeAsync(root, check);
        await CheckRetainedV8Async(root, check);
        await CheckRemovedLyricsBadgeAsync(root, check);
    }

    private static async Task CheckBackupRetentionAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "retention")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        string backups = Directory.CreateDirectory(Path.Combine(directory, "Backups")).FullName;
        DateTime start = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var history = new List<string>();
        for (int version = 1; version <= 7; version++)
        {
            string seed = Path.Combine(directory, "seed.db");
            using (var db = new SQLiteConnection(seed))
            {
                db.Execute("CREATE TABLE Track(Id INTEGER PRIMARY KEY)");
                db.Execute($"PRAGMA user_version={version}");
            }
            string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(seed)));
            string file = Path.Combine(backups, $"MusicDatabase.v{version}-to-v{version + 1}.{digest}.db");
            File.Move(seed, file);
            File.SetLastWriteTimeUtc(file, start.AddDays(version));
            history.Add(file);
        }

        string manual = Path.Combine(backups, "MusicDatabase.v1-to-v2.manual.db");
        File.WriteAllText(manual, "manual backup");
        using (var db = new SQLiteConnection(active))
        {
            db.Execute("CREATE TABLE Track(Id INTEGER PRIMARY KEY)");
            db.Execute("INSERT INTO Track VALUES(42)");
            db.Execute($"PRAGMA user_version={LibraryDatabaseMigration.CurrentVersion}");
        }
        string archived = Path.Combine(directory, "archived.db");
        File.Copy(history[0], archived);
        int warnings = 0;
        using (File.Open(history[0], FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var locked = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask,
                _ => throw new Exception("Unexpected same-version backup"), _ => warnings++);
            await locked.CloseAsync();
        }
        check(warnings == 1 && File.Exists(history[0]) && !File.Exists(history[1]),
            "a locked old backup warns without blocking startup or cleanup of another expired backup");
        var same = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask,
            _ => throw new Exception("Unexpected same-version backup"));
        await same.CloseAsync();
        check(history.Take(2).All(path => !File.Exists(path)) && history.Skip(2).All(File.Exists) && File.Exists(manual),
            "current-generation startup keeps the newest five managed backups and preserves manual files");

        using (var db = new SQLiteConnection(active)) db.Execute("PRAGMA user_version=8");
        string snapshot = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => throw new InvalidOperationException("stop migration"),
                path => snapshot = path);
            throw new Exception("Expected migration failure");
        }
        catch (InvalidOperationException ex) when (ex.Message == "stop migration") { }
        check(File.Exists(snapshot), "failed upgrade retains its verified checkpoint");
        // A restored timestamp must not make the checkpoint the next deletion candidate.
        File.SetLastWriteTimeUtc(snapshot, start);
        File.Copy(archived, history[0]);
        File.SetLastWriteTimeUtc(history[0], start.AddHours(1));
        var retry = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask,
            path => check(path == snapshot, "retry verifies the same recovery point during rotation"));
        await retry.CloseAsync();
        check(Directory.GetFiles(backups, "*.db").Length == 6 && history.Take(3).All(path => !File.Exists(path)) &&
            history.Skip(3).All(File.Exists) && File.Exists(manual), "verified checkpoint takes one of the five slots on retry");
        File.Copy(snapshot, Path.Combine(directory, "restored.db"));
        using var restored = new SQLiteConnection(Path.Combine(directory, "restored.db"), SQLiteOpenFlags.ReadOnly);
        check(restored.ExecuteScalar<int>("SELECT Id FROM Track") == 42 && restored.ExecuteScalar<int>("PRAGMA user_version") == 8,
            "retained snapshot restores independently after rotation");
    }

    private static async Task CheckRemovedLyricsBadgeAsync(string root, Action<bool, string> check)
    {
        foreach (int version in new[] { 15, 16 })
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, $"lyrics-badge-v{version}")).FullName;
            string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
            using (var source = new SQLiteConnection(active))
            {
                source.CreateTable<Music>();
                source.CreateTable<MusicLyrics>();
                source.Insert(new Music { Id = 1, Title = "Original track" });
                source.Insert(new MusicLyrics { MusicId = 1, Lyrics = "[00:01.000]Original lyrics" });
                if (version == 16)
                {
                    source.Execute("ALTER TABLE Music ADD COLUMN EmbeddedLyricsStatus INTEGER");
                    source.Execute("UPDATE Music SET EmbeddedLyricsStatus=3 WHERE Id=1");
                }
                source.Execute($"PRAGMA main.user_version={version}");
            }
            var backups = new List<string>();
            var database = await LibraryDatabaseMigration.OpenAsync(null, directory, (db, upgrading) =>
            {
                check(upgrading == (version < LibraryDatabaseMigration.CurrentVersion), $"v{version} requests the expected migration");
                return db.CreateTableAsync<Music>();
            }, backups.Add);
            try
            {
                var song = await database.FindAsync<Music>(1);
                check(song.Title == "Original track" &&
                    (await database.FindAsync<MusicLyrics>(1)).Lyrics == "[00:01.000]Original lyrics" &&
                    await database.ExecuteScalarAsync<int>("PRAGMA main.user_version") == LibraryDatabaseMigration.CurrentVersion,
                    $"v{version} opens at the current generation and preserves existing tracks and lyrics");
                song.Title = "Updated track";
                await database.UpdateAsync(song);
                check(version == 16
                        ? await database.ExecuteScalarAsync<int>("SELECT EmbeddedLyricsStatus FROM Music WHERE Id=1") == 3
                        : await database.ExecuteScalarAsync<int>("SELECT count(*) FROM pragma_table_info('Music') WHERE name='EmbeddedLyricsStatus'") == 0,
                    version == 16 ? "obsolete badge column is retained during normal updates" : "v15 upgrade does not add the obsolete badge column");
            }
            finally { await database.CloseAsync(); }

            if (version < LibraryDatabaseMigration.CurrentVersion)
            {
                using var snapshot = new SQLiteConnection(backups.Single(), SQLiteOpenFlags.ReadOnly);
                check(snapshot.ExecuteScalar<int>("PRAGMA main.user_version") == version &&
                    snapshot.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
                    snapshot.Find<Music>(1).Title == "Original track",
                    $"v{version} backup independently restores pre-upgrade data");
            }
            else check(backups.Count == 0, "the current generation does not create a backup");

            var reopened = await LibraryDatabaseMigration.OpenAsync(null, directory, (db, upgrading) =>
            {
                check(!upgrading, $"v{version} fixture reopens at the same generation");
                return db.CreateTableAsync<Music>();
            }, _ => throw new Exception("Unexpected badge compatibility backup"));
            await reopened.CloseAsync();
        }
    }

    private static async Task CheckRetainedV8Async(string root, Action<bool, string> check)
    {
        int current = LibraryDatabaseMigration.CurrentVersion;
        int futureVersion = current + 1;
        string fromV7 = Directory.CreateDirectory(Path.Combine(root, "library-v7")).FullName;
        await SeedLibraryAsync(fromV7, 7);
        string backup = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, fromV7, async (db, upgrading) =>
            {
                check(upgrading, "v7 still uses the versioned backup path");
                await InitializeLibraryAsync(db);
                await db.ExecuteAsync("CREATE TABLE InterruptedFixtureStep(Id INTEGER)");
                throw new InvalidOperationException("Interrupted library upgrade");
            }, path => backup = path);
            throw new Exception("Expected migration interruption");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Interrupted library upgrade") { }

        check(Path.GetFileName(backup).StartsWith($"MusicDatabase.v7-to-v{current}.", StringComparison.Ordinal), "v7 snapshot records original and target generations");
        string backupCopy = Path.Combine(fromV7, "restored-v7.db");
        File.Copy(backup, backupCopy);
        using (var restored = new SQLiteConnection(backupCopy, SQLiteOpenFlags.ReadOnly))
        {
            check(restored.ExecuteScalar<int>("PRAGMA user_version") == 7 && restored.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
                restored.Find<Music>(1).Title == "Preserved song" && restored.Find<PlayListMusic>(1).Order == 17 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='InterruptedFixtureStep'") == 0,
                "standalone v7 snapshot restores user data from before migration");
        }

        var upgraded = await LibraryDatabaseMigration.OpenAsync(null, fromV7, async (db, upgrading) =>
        {
            check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 7, "partial upgrade leaves v7 until retry succeeds");
            await InitializeLibraryAsync(db);
        }, path => check(path == backup, "v7 retry validates and reuses the original snapshot"));
        try
        {
            check(await upgraded.ExecuteScalarAsync<int>("PRAGMA user_version") == current &&
                await upgraded.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='PlaybackStartHistory'") == 0 &&
                (await upgraded.FindAsync<Music>(1)).Title == "Preserved song", "v7 advances to the current generation and retains songs without adding a playback history table");
        }
        finally { await upgraded.CloseAsync(); }

        var reopened = await LibraryDatabaseMigration.OpenAsync(null, fromV7, (db, upgrading) =>
        {
            check(!upgrading && Directory.GetFiles(Path.Combine(fromV7, "Backups")).Length == 1, "same-version reopen creates no additional snapshot");
            return InitializeLibraryAsync(db);
        }, _ => throw new Exception("Unexpected same-generation snapshot"));
        await reopened.CloseAsync();

        string existingV8 = Directory.CreateDirectory(Path.Combine(root, "library-existing-v8")).FullName;
        await SeedLibraryAsync(existingV8, 8);
        string existingPath = Path.Combine(existingV8, LibraryDatabaseMigration.ActiveFile);
        using (var existing = new SQLiteConnection(existingPath))
        {
            existing.Execute("""
                CREATE TABLE PlaybackStartHistory (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT, MusicId INTEGER NOT NULL, SongIdAtPlay INTEGER NOT NULL,
                    Title TEXT NOT NULL, Author TEXT NOT NULL, Album TEXT NOT NULL, StartedAt INTEGER NOT NULL
                )
                """);
            existing.Execute("CREATE INDEX IX_PlaybackStartHistory_StartedAt ON PlaybackStartHistory(StartedAt)");
            existing.Execute("INSERT INTO PlaybackStartHistory VALUES(11,1,1,'Historical song','Artist','Album',15)");
        }
        string v8Backup = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, existingV8, async (db, upgrading) =>
            {
                check(upgrading, "the existing v8 database takes a pre-upgrade snapshot");
                await InitializeLibraryAsync(db);
                throw new InvalidOperationException("Interrupted automatic lyrics migration");
            }, path => v8Backup = path);
            throw new Exception("Expected the v8 upgrade to fail once");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Interrupted automatic lyrics migration") { }

        var restoredV8 = Path.Combine(existingV8, "restored-v8.db");
        File.Copy(v8Backup, restoredV8);
        using (var backupDb = new SQLiteConnection(restoredV8, SQLiteOpenFlags.ReadOnly))
            check(backupDb.ExecuteScalar<int>("PRAGMA user_version") == 8 && backupDb.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
                backupDb.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='AutomaticLyrics'") == 0 &&
                backupDb.Find<PlayListMusic>(1).Order == 17, "the v8 backup opens independently at the original generation");

        var retained = await LibraryDatabaseMigration.OpenAsync(null, existingV8, async (db, upgrading) =>
        {
            check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 8, "retry keeps v8 until migration completes");
            await InitializeLibraryAsync(db);
        }, path => check(path == v8Backup, "v8 retry reuses the verified snapshot"));
        try
        {
            var lyrics = new LyricsRepository(retained, new LyricsParser());
            await lyrics.InitializeAsync();
            check(await retained.ExecuteScalarAsync<int>("PRAGMA user_version") == current &&
                await retained.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='AutomaticLyrics'") == 1 &&
                (await retained.FindAsync<Music>(1)).Title == "Preserved song" && (await retained.FindAsync<PlayListMusic>(1)).Order == 17 &&
                (await lyrics.GetAsync(1)).Document.Original.Content.Contains("Preserved lyrics", StringComparison.Ordinal),
                "the existing v8 database preserves songs, playlists and lyrics");
            check(await retained.ExecuteScalarAsync<string>("SELECT Title FROM PlaybackStartHistory WHERE Id=11 AND StartedAt=15") == "Historical song" &&
                await retained.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='IX_PlaybackStartHistory_StartedAt'") == 1,
                "the unused history table retains its rows and index");
        }
        finally { await retained.CloseAsync(); }

        var latest = await LibraryDatabaseMigration.OpenAsync(null, existingV8, (db, upgrading) =>
        {
            check(!upgrading && Directory.GetFiles(Path.Combine(existingV8, "Backups")).Length == 1,
                "reopening upgraded v8 does not create another backup");
            return InitializeLibraryAsync(db);
        }, _ => throw new Exception("Unexpected same-generation snapshot"));
        await latest.CloseAsync();

        using (var future = new SQLiteConnection(existingPath)) future.Execute($"PRAGMA user_version={futureVersion}");
        await ExpectFailureAsync(existingV8, check, "the next unreleased database generation is rejected", future: true);
        using (var future = new SQLiteConnection(existingPath, SQLiteOpenFlags.ReadOnly))
            check(future.ExecuteScalar<int>("PRAGMA user_version") == futureVersion && future.ExecuteScalar<int>("SELECT COUNT(*) FROM PlaybackStartHistory") == 1,
                "rejecting a future generation leaves the newer source untouched");

        static async Task SeedLibraryAsync(string directory, int version)
        {
            var db = new SQLiteAsyncConnection(Path.Combine(directory, LibraryDatabaseMigration.ActiveFile));
            try
            {
                await InitializeLibraryAsync(db);
                var song = new Music { Title = "Preserved song", Path = "preserved.flac" };
                await db.InsertAsync(song);
                await db.InsertAsync(new PlayListMusic { PlayListId = 1, MusicId = song.Id, Order = 17 });
                await db.InsertAsync(new MusicLyrics { MusicId = song.Id, Lyrics = "[00:01.000]Preserved lyrics" });
                await new SongVersionStore(db).InitializeAsync();
                await db.ExecuteAsync("DROP TABLE AutomaticLyrics");
                await db.ExecuteAsync($"PRAGMA user_version={version}");
            }
            finally { await db.CloseAsync(); }
        }

        static async Task InitializeLibraryAsync(SQLiteAsyncConnection db)
        {
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<PlayListMusic>();
            await db.CreateTableAsync<MusicLyrics>();
            await new SongVersionStore(db).InitializeAsync();
            await new LyricsRepository(db, new LyricsParser()).InitializeAsync();
        }
    }

    private static async Task CheckCueUpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "cue-v4")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        using (var v4 = new SQLiteConnection(active))
        {
            v4.Execute("CREATE TABLE Music(Id INTEGER PRIMARY KEY,Path TEXT,SourceId INTEGER,SongId INTEGER)");
            v4.Execute("INSERT INTO Music VALUES(17,'X:/offline/local.flac',0,61),(18,'remote.flac',4,62)");
            v4.Execute("PRAGMA user_version=4");
        }
        string backup = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, _) =>
            {
                await CreateCueSchemaAsync(db);
                throw new InvalidOperationException("Interrupted CUE upgrade");
            }, path => backup = path);
            throw new Exception("Expected interrupted CUE upgrade");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Interrupted CUE upgrade") { }
        string restoredPath = Path.Combine(directory, "independent-v4.db");
        File.Copy(backup, restoredPath);
        using (var restored = new SQLiteConnection(restoredPath, SQLiteOpenFlags.ReadOnly))
            check(restored.ExecuteScalar<int>("PRAGMA user_version") == 4 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM Music WHERE Id IN (17,18)") == 2 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='CueSheet'") == 0,
                "the isolated v4 backup independently restores original local and remote identities");
        var migrated = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
        {
            check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 4, "interrupted CUE upgrade leaves the global version uncommitted");
            await CreateCueSchemaAsync(db);
        }, path => check(path == backup, "CUE migration reuses the original v4 backup"));
        var rows = await migrated.QueryAsync<Music>("SELECT * FROM Music ORDER BY Id");
        check(rows.Count == 2 && rows[0].Id == 17 && rows[0].SongId == 61 && rows[1].Id == 18 && rows[1].SourceId == 4 &&
            rows.All(row => !row.IsCueTrack && !row.IsCueContainer) &&
            await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='IX_Music_CurrentCueTrack' AND sql LIKE '%WHERE CueMappingActive=1%'") == 1,
            "v4 upgrades without mounting the source and preserves old rows with active-only track uniqueness");
        await migrated.CloseAsync();
        var reopened = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
        {
            check(!upgrading, "same-generation CUE schema reopens without a backup");
            await CreateCueSchemaAsync(db);
        }, _ => throw new Exception("Unexpected v5 backup"));
        await reopened.CloseAsync();

        static async Task CreateCueSchemaAsync(SQLiteAsyncConnection database)
        {
            await database.CreateTableAsync<Music>();
            await CueLibrarySchema.InitializeAsync(database);
            await CueMetadataOverrides.EnsureSchemaAsync(database);
        }
    }

    private static async Task ExpectFailureAsync(string directory, Action<bool, string> check, string message, bool future = false)
    {
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => throw new Exception("Migration must not run"), _ => { });
        }
        catch (Exception ex) when (future ? ex is InvalidDataException : ex is IOException)
        {
            check(true, message);
            return;
        }
        throw new Exception(message);
    }
}

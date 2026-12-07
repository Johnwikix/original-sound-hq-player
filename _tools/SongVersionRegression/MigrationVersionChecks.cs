using SQLite;
using WinUIMusicPlayer.Services;

internal static class MigrationVersionChecks
{
    private const int NextVersion = 21;
    private const string IndexExists = "SELECT COUNT(*) FROM sqlite_master WHERE name='Music_SongId'";
    private static readonly LibraryDatabaseMigration.StorageMigration[] StorageV20 =
        [LibraryDatabaseMigration.StorageMigrations.Single(step => step.Version == 20)];

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        await CheckNextVersionAsync(root, check);
        await CheckInterruptedUpgradeAsync(root, check);
        await CheckIntegrityBeforeCommitAsync(root, check);
    }

    private static async Task CheckNextVersionAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "version-20-to-next")).FullName;
        using (var source = new SQLiteConnection(Path.Combine(directory, LibraryDatabaseMigration.ActiveFile)))
        {
            CreateMusic(source);
            source.Execute("PRAGMA user_version=20");
        }

        LibraryDatabaseMigration.StorageMigration[] steps =
        [
            ..StorageV20,
            new(NextVersion, db =>
            {
                if (db.ExecuteScalar<int>(IndexExists) != 1)
                    throw new InvalidOperationException("The v20 cleanup ran during a later upgrade.");
                db.Execute("CREATE TABLE LaterStep(Id INTEGER PRIMARY KEY)");
            }),
            new(NextVersion + 1, _ => throw new InvalidOperationException("Ran a step after the target version."))
        ];
        var migrated = await LibraryDatabaseMigration.OpenAsync(null, directory, NextVersion, steps,
            (_, version) =>
            {
                check(version is { SourceVersion: 20, TargetVersion: NextVersion }, "schema initialization sees the original and target versions");
                return Task.CompletedTask;
            }, _ => { });
        try
        {
            check(await migrated.ExecuteScalarAsync<int>("PRAGMA user_version") == NextVersion &&
                await migrated.ExecuteScalarAsync<int>(IndexExists) == 1 &&
                await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='LaterStep'") == 1,
                "a v20 database runs only the later step and skips the old storage work");
        }
        finally { await migrated.CloseAsync(); }

        string fresh = Path.Combine(root, "fresh-next-version");
        var created = await LibraryDatabaseMigration.OpenAsync(null, fresh, NextVersion, steps, async (db, version) =>
        {
            check(version is { SourceVersion: null, TargetVersion: NextVersion }, "new library is distinguished from an unversioned old library");
            await db.RunInTransactionAsync(CreateMusic);
        }, _ => throw new InvalidOperationException("New database made a backup."));
        try
        {
            check(await created.ExecuteScalarAsync<int>("PRAGMA user_version") == NextVersion &&
                await created.ExecuteScalarAsync<int>(IndexExists) == 1 &&
                await created.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='LaterStep'") == 0,
                "new database initializes the current schema without replaying any legacy steps");
        }
        finally { await created.CloseAsync(); }
    }

    private static async Task CheckInterruptedUpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "version-16-interrupted")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        using (var source = new SQLiteConnection(active))
        {
            CreateMusic(source);
            source.Execute("PRAGMA user_version=16");
        }

        string backup = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, 20, StorageV20, async (db, _) =>
            {
                await db.ExecuteAsync("CREATE TABLE FirstAttempt(Id INTEGER PRIMARY KEY)");
                throw new InvalidOperationException("Interrupted v20 initialization");
            }, path => backup = path);
            throw new InvalidOperationException("Expected interruption during v20 initialization.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Interrupted v20 initialization") { }

        check(Path.GetFileName(backup).StartsWith("MusicDatabase.v16-to-v20.", StringComparison.Ordinal),
            "the original backup name records v16 and the first attempted version");
        string backupDirectory = Path.GetDirectoryName(backup)!;
        File.SetLastWriteTimeUtc(backup, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        for (int i = 1; i <= 5; i++)
        {
            string name = $"MusicDatabase.v{i}-to-v{i + 1}.{new string('A', 64)}.db";
            File.Copy(backup, Path.Combine(backupDirectory, name));
            File.SetLastWriteTimeUtc(Path.Combine(backupDirectory, name), DateTime.UtcNow);
        }

        bool fail = true;
        LibraryDatabaseMigration.StorageMigration[] steps =
        [
            new(NextVersion, db =>
            {
                if (db.ExecuteScalar<int>(IndexExists) != 0 || db.ExecuteScalar<int>("PRAGMA user_version") != 16)
                    throw new InvalidOperationException("v20 must finish before the next step and the version commits last.");
                db.Execute("CREATE TABLE LaterStep(Id INTEGER PRIMARY KEY)");
                if (fail) throw new InvalidOperationException("Interrupted later migration step");
            }),
            ..StorageV20
        ];
        Task<SQLiteAsyncConnection> OpenNextAsync() => LibraryDatabaseMigration.OpenAsync(null, directory, NextVersion, steps,
            (_, _) => Task.CompletedTask, path => check(path == backup, "newer upgrade attempt uses the original v16 recovery point"));
        try
        {
            await OpenNextAsync();
            throw new InvalidOperationException("Expected interruption in the later migration step.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Interrupted later migration step") { }

        using (var failed = new SQLiteConnection(active, SQLiteOpenFlags.ReadOnly))
            check(failed.ExecuteScalar<int>("PRAGMA user_version") == 16 && failed.ExecuteScalar<int>(IndexExists) == 0 &&
                failed.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='LaterStep'") == 0,
                "after the later step fails, v20 remains restartable and the version is unchanged");
        check(File.Exists(backup) && Directory.GetFiles(backupDirectory, "*.db").Length == 5,
            "backup rotation retains the original recovery point across target changes");

        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, 20, StorageV20,
                (_, _) => throw new InvalidOperationException("A newer pending upgrade must be rejected before writes."), _ => { });
            throw new InvalidOperationException("Expected an unsupported pending target to be rejected.");
        }
        catch (InvalidDataException)
        {
            check(true, "a v20 build rejects an unfinished upgrade from a newer build");
        }

        string restoredFile = Path.Combine(directory, "independent-v16.db");
        File.Copy(backup, restoredFile);
        using (var restored = new SQLiteConnection(restoredFile, SQLiteOpenFlags.ReadOnly))
            check(restored.ExecuteScalar<string>("PRAGMA quick_check") == "ok" && restored.ExecuteScalar<int>("PRAGMA user_version") == 16 &&
                restored.ExecuteScalar<int>(IndexExists) == 1 && restored.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=42") == 17 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='FirstAttempt'") == 0,
                "original v16 backup restores independently after both interrupted upgrades");

        fail = false;
        var migrated = await OpenNextAsync();
        try
        {
            check(await migrated.ExecuteScalarAsync<int>("PRAGMA user_version") == NextVersion &&
                await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LibraryMigrationCheckpoint") == 0 &&
                await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='LaterStep'") == 1,
                "cross-generation retry commits the target only after both steps finish");
        }
        finally { await migrated.CloseAsync(); }
    }

    private static void CreateMusic(SQLiteConnection db)
    {
        db.Execute("CREATE TABLE Music(Id INTEGER PRIMARY KEY,SongId INTEGER)");
        db.Execute("INSERT INTO Music VALUES(42,17)");
        db.Execute("CREATE INDEX Music_SongId ON Music(SongId)");
    }

    private static async Task CheckIntegrityBeforeCommitAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "version-integrity-failure")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        using (var source = new SQLiteConnection(active))
        {
            CreateMusic(source);
            source.Execute("PRAGMA user_version=20");
        }

        LibraryDatabaseMigration.StorageMigration[] steps = [new(NextVersion, db =>
        {
            db.Execute("CREATE TABLE IntegrityFixture(Id INTEGER CHECK(Id>0))");
            db.Execute("PRAGMA ignore_check_constraints=ON");
            try { db.Execute("INSERT INTO IntegrityFixture VALUES(-1)"); }
            finally { db.Execute("PRAGMA ignore_check_constraints=OFF"); }
        })];
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, NextVersion, steps, (_, _) => Task.CompletedTask, _ => { });
            throw new InvalidOperationException("Expected integrity validation to reject the migration result.");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("IntegrityFixture", StringComparison.Ordinal))
        {
            using var failed = new SQLiteConnection(active, SQLiteOpenFlags.ReadOnly);
            check(failed.ExecuteScalar<int>("PRAGMA user_version") == 20 &&
                failed.ExecuteScalar<int>("SELECT COUNT(*) FROM LibraryMigrationCheckpoint WHERE TargetVersion=?", NextVersion) == 1,
                "failed integrity validation preserves the source version and the recovery checkpoint");
        }
    }
}

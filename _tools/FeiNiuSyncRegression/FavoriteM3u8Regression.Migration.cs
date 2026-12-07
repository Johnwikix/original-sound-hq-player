using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

internal static partial class FavoriteM3u8Regression
{
    private static async Task CheckLocatorMigrationAsync(string directory)
    {
        string path = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        string media = Path.Combine(directory, "Bücher", "track.wav");
        string cue = Path.Combine(directory, "Bücher", "Album.cue");
        using (var old = new SQLiteConnection(path))
        {
            old.CreateTable<Music>();
            old.CreateTable<WebDavSource>();
            old.CreateTable<RemoteTrack>();
            old.CreateTable<SongRecord>();
            old.Execute("ALTER TABLE Music DROP COLUMN LocalLocatorKey");
            old.Execute("ALTER TABLE Music DROP COLUMN CueLocatorKey");
            old.Execute("ALTER TABLE RemoteTrack DROP COLUMN LocatorHrefHash");
            old.Execute("INSERT INTO Song(Id,Title,Revision) VALUES(1,'v18 input',1)");
            old.Execute("INSERT INTO Music(Id,Path,CuePath,CueTrackNo,CueMappingActive,SourceId,SongId,IsDetached) VALUES(1,?,?,1,1,0,1,0)",
                @"\\?\" + media, cue);
            old.Execute("INSERT INTO RemoteTrack(MusicId,SourceId,Href) VALUES(2,3,'/private/song?access=sample')");
            old.Execute("PRAGMA main.user_version=18");
        }

        string? backup = null;
        await ThrowsAsync<InvalidOperationException>(() => LibraryDatabaseMigration.OpenAsync(directory, directory,
            async (db, upgrading) =>
            {
                Check(upgrading, "the v18 database requests migration");
                await AddLocatorSchemaAsync(db);
                throw new InvalidOperationException("Failed after v19 locator backfill");
            }, file => backup = file), "interrupted locator initialization leaves the v18 database recoverable");
        Check(backup is not null && File.Exists(backup), "the upgrade creates an independent v18 backup");
        using (var snapshot = new SQLiteConnection(backup!, SQLiteOpenFlags.ReadOnly))
        {
            Check(snapshot.ExecuteScalar<int>("PRAGMA user_version") == 18 &&
                snapshot.ExecuteScalar<string>("SELECT Path FROM Music WHERE Id=1") == @"\\?\" + media &&
                snapshot.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('Music') WHERE name='LocalLocatorKey'") == 0 &&
                snapshot.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('RemoteTrack') WHERE name='LocatorHrefHash'") == 0,
                "the backup opens as v18 with the original locators and no v19 columns");
        }
        using (var interrupted = new SQLiteConnection(path))
            Check(interrupted.ExecuteScalar<int>("PRAGMA user_version") == 18 &&
                interrupted.ExecuteScalar<string>("SELECT LocalLocatorKey FROM Music WHERE Id=1") == Music.GetLocalLocatorKey(media),
                "interruption preserves the old version while the committed, idempotent lookup backfill remains usable");

        var db = await LibraryDatabaseMigration.OpenAsync(directory, directory, async (store, upgrading) =>
        {
            Check(upgrading, "a restart retries the interrupted upgrade");
            await AddLocatorSchemaAsync(store);
        }, file => Check(string.Equals(file, backup, StringComparison.OrdinalIgnoreCase), "retry reuses the original backup"));
        try
        {
            string remoteHash = await db.ExecuteScalarAsync<string>("SELECT LocatorHrefHash FROM RemoteTrack WHERE MusicId=2");
            Check(await db.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion &&
                await db.ExecuteScalarAsync<string>("SELECT CueLocatorKey FROM Music WHERE Id=1") == Music.GetLocalLocatorKey(cue) &&
                remoteHash == new RemoteTrack { Href = "/private/song?access=sample" }.LocatorHrefHash &&
                remoteHash.Length == 64 && !remoteHash.Contains("private", StringComparison.Ordinal),
                "the resumed upgrade commits the current generation, CUE and Unicode keys, and the existing portable remote digest");
        }
        finally { await db.CloseAsync(); }

        var same = await LibraryDatabaseMigration.OpenAsync(directory, directory, async (store, upgrading) =>
        {
            Check(!upgrading, "the current generation opens without a migration");
            await AddLocatorSchemaAsync(store);
        }, _ => throw new InvalidOperationException("A current database should not create another backup."));
        try
        {
            Check(Directory.GetFiles(Path.Combine(directory, "Backups"), "*.db") is [var original] &&
                string.Equals(original, backup, StringComparison.OrdinalIgnoreCase),
                "same-generation reopen keeps the original backup as its only backup");
            var row = await same.GetAsync<Music>(1);
            row.Path = Path.Combine(directory, "Renamed.wav");
            row.CuePath = "renamed.cue";
            await same.UpdateAsync(row);
            var remote = await same.GetAsync<RemoteTrack>(2);
            remote.Href = "/new/resource";
            await same.UpdateAsync(remote);
            Check(await same.ExecuteScalarAsync<string>("SELECT LocalLocatorKey FROM Music WHERE Id=1") == Music.GetLocalLocatorKey(row.Path) &&
                await same.ExecuteScalarAsync<string>("SELECT CueLocatorKey FROM Music WHERE Id=1") == Music.GetLocalLocatorKey(Path.Combine(directory, row.CuePath)) &&
                await same.ExecuteScalarAsync<string>("SELECT LocatorHrefHash FROM RemoteTrack WHERE MusicId=2") == remote.LocatorHrefHash &&
                remote.LocatorHrefHash != new RemoteTrack { Href = "/private/song?access=sample" }.LocatorHrefHash,
                "ORM writes update all affected lookup keys when locators change");
        }
        finally { await same.CloseAsync(); }
    }

    private static async Task AddLocatorSchemaAsync(SQLiteAsyncConnection db)
    {
        await db.CreateTableAsync<Music>();
        await db.CreateTableAsync<RemoteTrack>();
        await FavoriteLocatorSchema.InitializeAsync(db);
    }
}

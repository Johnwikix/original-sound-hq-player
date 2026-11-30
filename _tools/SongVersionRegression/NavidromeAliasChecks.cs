using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;

internal static class NavidromeAliasChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "navidrome-alias-v14")).FullName;
        string path = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        var legacy = new SQLiteAsyncConnection(path);
        Music local;
        Music remote;
        Music wrongSize;
        Music live;
        Music split;
        Music ambiguous;
        try
        {
            await legacy.CreateTableAsync<Music>();
            await legacy.CreateTableAsync<PlayListMusic>();
            await legacy.CreateTableAsync<MusicLyrics>();
            var store = new SongVersionStore(legacy);
            await store.InitializeAsync();
            await legacy.CreateTableAsync<WebDavSource>();
            await legacy.CreateTableAsync<RemoteTrack>();
            await legacy.ExecuteAsync("INSERT INTO WebDavSource(Id,Kind,Enabled) VALUES(10,?,1)", RemoteSourceKind.Navidrome);
            local = await AddAsync(legacy, directory, "Recording");
            await legacy.ExecuteAsync("UPDATE Music SET IsCueContainer=NULL WHERE Id=?", local.Id);
            remote = await AddAsync(legacy, directory, "Recording (radio.example)", 10);
            await AddAsync(legacy, directory, "Wrong size");
            wrongSize = await AddAsync(legacy, directory, "Wrong size (radio.example)", 10, length: 65);
            await AddAsync(legacy, directory, "Live song");
            live = await AddAsync(legacy, directory, "Live song (Live)", 10);
            await AddAsync(legacy, directory, "Split song");
            split = await AddAsync(legacy, directory, "Split song (radio.example)", 10);
            await AddAsync(legacy, directory, "Ambiguous");
            ambiguous = await AddAsync(legacy, directory, "Ambiguous (radio.example)", 10);
            await AddAsync(legacy, directory, "Ambiguous (other.example)", 10);
            var lyrics = new LyricsRepository(legacy, new());
            await lyrics.InitializeAsync();
            await store.ApplyAutomaticLinksAsync(lyrics);
            await legacy.ExecuteAsync("UPDATE SongAutoLink SET IsExcluded=1 WHERE SongId=?", split.SongId);
            await legacy.ExecuteAsync("UPDATE SongVersionSchema SET Version=5");
            await legacy.ExecuteAsync("PRAGMA user_version=14");
        }
        finally { await legacy.CloseAsync(); }

        string backup = "";
        bool failed = false;
        try
        {
            var unexpected = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
            {
                check(upgrading, "v14 queues migration of only eligible Navidrome aliases");
                await db.ExecuteAsync("""
                    CREATE TRIGGER InvalidNavidromeMerge BEFORE UPDATE OF SongId ON Music
                    WHEN OLD.SongId<>NEW.SongId BEGIN SELECT RAISE(ABORT,'fixture failure'); END
                    """);
                await InitializeAsync(db);
            }, path => backup = path);
            await unexpected.CloseAsync();
        }
        catch (SQLiteException) { failed = true; }
        check(failed && backup.Length > 0, "v15 takes an independent backup before attempting the alias merge");

        using (var saved = new SQLiteConnection(backup, SQLiteOpenFlags.ReadOnly))
            check(saved.ExecuteScalar<int>("PRAGMA user_version") == 14 &&
                  saved.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=?", remote.Id) == remote.SongId &&
                  saved.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='RemoteVersionAlias'") == 0,
                "standalone v14 backup retains the original groups and schema after failure");

        var reopened = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
        {
            check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 14 &&
                  await SongIdAsync(db, remote) == remote.SongId, "failed v15 merge does not advance the database generation");
            await db.ExecuteAsync("DROP TRIGGER InvalidNavidromeMerge");
            await InitializeAsync(db);
        }, path => check(path == backup, "v15 retry reuses and verifies the original backup"));

        try
        {
            check(await SongIdAsync(reopened, remote) == local.SongId &&
                  (await reopened.FindAsync<Music>(remote.Id)).Title == remote.Title,
                "exact title alias, album slot, length and duration share the ordinary SongId while preserving the Navidrome title");
            check(await SongIdAsync(reopened, wrongSize) == wrongSize.SongId &&
                  await SongIdAsync(reopened, live) == live.SongId &&
                  await SongIdAsync(reopened, ambiguous) == ambiguous.SongId &&
                  await SongIdAsync(reopened, split) == split.SongId,
                "different file length, live recordings, ambiguous targets and excluded groups stay separate");

            var incremental = await AddAsync(reopened, directory, "Later (radio.example)", 10);
            await InitializeAsync(reopened);
            var later = await AddAsync(reopened, directory, "Later");
            await InitializeAsync(reopened);
            check(await SongIdAsync(reopened, incremental) == later.SongId || await SongIdAsync(reopened, later) == incremental.SongId,
                "a later local scan consumes the indexed Navidrome candidate");

            var versionStore = new SongVersionStore(reopened);
            var operation = await versionStore.GetLastOperationAsync(local.SongId);
            await versionStore.UndoAsync(operation!.Id);
            await InitializeAsync(reopened);
            check(await SongIdAsync(reopened, remote) == remote.SongId,
                "undo excludes the restored pair from automatic alias matching");
        }
        finally { await reopened.CloseAsync(); }

        var current = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
        {
            check(!upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion,
                "the same v15 generation restarts without migration or an additional backup");
            await InitializeAsync(db);
        }, _ => throw new InvalidOperationException("Unexpected same-generation backup"));
        await current.CloseAsync();
        check(Directory.GetFiles(Path.Combine(directory, "Backups")).Length == 1, "only the original v14 snapshot remains");
    }

    private static async Task InitializeAsync(SQLiteAsyncConnection db)
    {
        var store = new SongVersionStore(db);
        await store.InitializeAsync();
        var lyrics = new LyricsRepository(db, new());
        await lyrics.InitializeAsync();
        await store.ApplyAutomaticLinksAsync(lyrics);
    }

    private static Task<int> SongIdAsync(SQLiteAsyncConnection db, Music music) =>
        db.ExecuteScalarAsync<int>("SELECT SongId FROM Music WHERE Id=?", music.Id);

    private static async Task<Music> AddAsync(SQLiteAsyncConnection db, string root, string title, int sourceId = 0, int length = 64)
    {
        var music = new Music
        {
            SourceId = sourceId,
            Path = Path.Combine(root, title + ".flac"),
            Title = title,
            Author = "Artist",
            Album = "Album",
            Extension = "flac",
            TrackNumber = 1,
            DiskNumber = 1,
            Duration = TimeSpan.FromMilliseconds(sourceId == 0 ? 190_546 : 190_000)
        };
        if (sourceId == 0) await File.WriteAllBytesAsync(music.Path, new byte[length]);
        await db.RunInTransactionAsync(sql =>
        {
            sql.Insert(music);
            SongVersionStore.AttachInTransaction(sql, music);
            if (sourceId > 0) sql.Insert(new RemoteTrack { SourceId = sourceId, MusicId = music.Id, Length = length, Href = $"track-{music.Id}" });
        });
        return music;
    }
}

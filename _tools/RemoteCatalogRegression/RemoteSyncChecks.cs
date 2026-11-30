using BassPlayerIpc.Shared;
using SQLite;
using System.Diagnostics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.RemoteSync;

internal static class RemoteSyncChecks
{
    private const string LegacyAccount = "6:serveruser";
    private const string Account = "feiniu:" + LegacyAccount;
    private const string LegacyScope = "1/" + LegacyAccount;
    private const string Scope = "1/" + Account;

    internal static async Task RunAsync(CancellationToken token)
    {
        CheckProgress();
        var directory = Directory.CreateTempSubdirectory("remote-sync-v11-");
        SQLiteAsyncConnection? database = null;
        try
        {
            string path = Path.Combine(directory.FullName, LibraryDatabaseMigration.ActiveFile);
            SeedV11(path);
            string? backup = null;
            string restorePath = Path.Combine(directory.FullName, "restored.db");
            void ObserveBackup(string file)
            {
                if (backup is null)
                {
                    backup = file;
                    File.Copy(file, restorePath);
                }
                else Program.Check(file == backup, "retry created a different backup");
            }

            // Force a SQLite error after the table renames and before schema transaction commit.
            try
            {
                await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, Initialize, ObserveBackup);
                Program.Check(false, "v12 schema transaction unexpectedly committed");
            }
            catch (SQLiteException e) when (e.Message.Contains("v12 injected", StringComparison.Ordinal)) { }
            using (var active = new SQLiteConnection(path))
            {
                AssertOriginal(active);
                active.Execute("DROP TRIGGER InterruptV12");
            }
            using (var restored = new SQLiteConnection(restorePath, SQLiteOpenFlags.ReadOnly))
                AssertOriginal(restored);

            // Force a separate failure after schema commit, before the main user_version is published.
            try
            {
                await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, async (db, upgrade) =>
                {
                    await Initialize(db, upgrade);
                    throw new InvalidOperationException("v12 interrupted after commit");
                }, ObserveBackup);
                Program.Check(false, "interrupted v12 startup completed");
            }
            catch (InvalidOperationException e) when (e.Message == "v12 interrupted after commit") { }

            using (var active = new SQLiteConnection(path, SQLiteOpenFlags.ReadOnly))
            {
                Program.Check(active.ExecuteScalar<int>("PRAGMA main.user_version") == 11, "schema commit advanced user_version early");
                AssertMigrated(active);
            }
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, Initialize, ObserveBackup);
            Program.Check(await database.ExecuteScalarAsync<int>("PRAGMA main.user_version") == 12, "v12 version not committed");
            await database.CloseAsync();
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, Initialize,
                _ => Program.Check(false, "same-version startup generated a backup"));
            Program.Check(Directory.GetFiles(Path.Combine(directory.FullName, "Backups"), "*.db").Length == 1,
                "expected one v11 migration backup");
            using (var active = new SQLiteConnection(path, SQLiteOpenFlags.ReadOnly))
                AssertMigrated(active);

            await CheckSourceRemovalAndPlaybackAsync(database, token);
            Console.WriteLine("PASS v11 -> v12 remote sync: independent backup, both interruption points, namespaced baselines, defaults and deletion boundaries");
        }
        finally
        {
            if (database is not null) await database.CloseAsync();
            directory.Delete(recursive: true);
        }
    }

    private static Task Initialize(SQLiteAsyncConnection db, bool upgrading) => RemoteSyncStore.InitializeAsync(db, upgrading);

    private static void CheckProgress()
    {
        long clock = Stopwatch.Frequency;
        var sample = new ProgressSnapshot(1, -1, 0, 60_000, clock, true, PlaybackId: 1);
        var progress = new RemotePlaybackProgress(sample);
        sample = sample with { CurrentMs = 1000, Timestamp = 2 * clock };
        progress.Advance(sample);
        Program.Check(progress.IsQualified(RemotePlaybackTriggerMode.FirstProgress) &&
            !progress.IsQualified(RemotePlaybackTriggerMode.ListeningThreshold), "first interval must only satisfy FirstProgress");

        sample = sample with { CurrentMs = 30_000, Timestamp = 3 * clock, SeekId = 1 };
        Program.Check(!progress.Advance(sample) && progress.ListenedMs == 1000, "seek inflated the threshold clock");
        for (int i = 0; i < 28; i++)
        {
            sample = sample with { CurrentMs = sample.CurrentMs + 1000, Timestamp = sample.Timestamp + clock };
            progress.Advance(sample);
        }
        Program.Check(progress.ListenedMs == 29_000 && !progress.ThresholdReached, "threshold qualified too early");
        progress.Advance(sample with { CurrentMs = sample.CurrentMs + 1000, Timestamp = sample.Timestamp + clock });
        Program.Check(progress.IsQualified(RemotePlaybackTriggerMode.ListeningThreshold), "30 seconds qualify a 60-second track");

        sample = new(1, -1, 0, 3000, clock, true, PlaybackId: 1);
        var shortTrack = new RemotePlaybackProgress(sample);
        shortTrack.CompleteNaturally();
        Program.Check(!shortTrack.ThresholdReached, "empty natural end qualified");
        shortTrack.Advance(sample with { CurrentMs = 1000, Timestamp = 2 * clock });
        Program.Check(!shortTrack.ThresholdReached, "short track bypassed five-second floor");
        shortTrack.CompleteNaturally();
        Program.Check(shortTrack.ThresholdReached, "short track's natural end did not qualify");

        var seekToEnd = new RemotePlaybackProgress(sample);
        seekToEnd.Advance(sample with { CurrentMs = 2000, Timestamp = 2 * clock, SeekId = 1 });
        seekToEnd.Advance(sample with { CurrentMs = 2800, Timestamp = 3 * clock, SeekId = 1 });
        seekToEnd.CompleteNaturally();
        Program.Check(seekToEnd.HasFirstProgress && !seekToEnd.ThresholdReached, "seeking to the end bypassed the listening threshold");

        var fastTrack = new RemotePlaybackProgress(sample with { TotalMs = 10_000, PlaybackRate = 2 });
        fastTrack.Advance(sample with { CurrentMs = 2000, TotalMs = 10_000, Timestamp = 2 * clock, PlaybackRate = 2 });
        Program.Check(fastTrack.ListenedMs == 1000, "playback at 2x must use actual listening time");
        Program.Check(!fastTrack.Advance(sample with { CurrentMs = 3000, Timestamp = 3 * clock, PlaybackId = 2 }),
            "a new playback ID must rebase the rendered clock");
        Console.WriteLine("PASS RemotePlaybackProgress FirstProgress, ListeningThreshold, seek, natural completion and render rate");
    }

    private static void SeedV11(string path)
    {
        using var db = new SQLiteConnection(path);
        db.Execute("PRAGMA main.user_version=11");
        db.CreateTable<Music>();
        db.CreateTable<WebDavSource>();
        db.CreateTable<RemoteTrack>();
        db.CreateTable<PlayListMusic>();
        db.Insert(new WebDavSource { Id = 1, Kind = RemoteSourceKind.FeiNiu });
        db.Insert(new WebDavSource { Id = 2, Kind = RemoteSourceKind.FeiNiu });
        db.Insert(new WebDavSource { Id = 3, Kind = RemoteSourceKind.Jellyfin });
        db.Insert(new WebDavSource { Id = 4, Kind = RemoteSourceKind.Navidrome });
        db.Execute("INSERT INTO Music(Id,SourceId) VALUES(10,1)");
        db.Insert(new RemoteTrack { MusicId = 10, SourceId = 1, Href = "original-track" });
        db.Execute("""
            INSERT INTO PlayListMusic(Id,PlayListId,MusicId,RemoteSourceId,RemoteTrackGuid,RemoteAccountKey)
            VALUES(21,42,0,1,'missing',?),(22,42,0,2,'prefixed',?)
            """, LegacyAccount, Account);
        db.Execute("""
            CREATE TABLE FeiNiuSyncConfiguration(Id INTEGER PRIMARY KEY, SourceId INTEGER, AccountKey TEXT,
                FavoritesEnabled INTEGER, PlaylistsEnabled INTEGER, PlaybackEnabled INTEGER, Revision INTEGER,
                LibraryRevision INTEGER, LastSuccessUnixMs INTEGER)
            """);
        db.Execute("INSERT INTO FeiNiuSyncConfiguration VALUES(1,1,?,1,0,1,8,19,600)", LegacyAccount);
        db.Execute("""
            CREATE TABLE FeiNiuSyncSource(SourceId INTEGER PRIMARY KEY, AccountKey TEXT NOT NULL DEFAULT '',
                FavoritesEnabled INTEGER NOT NULL DEFAULT 1, PlaylistsEnabled INTEGER NOT NULL DEFAULT 1,
                PlaybackEnabled INTEGER NOT NULL DEFAULT 1, Revision INTEGER NOT NULL DEFAULT 0,
                LastSuccessUnixMs INTEGER NOT NULL DEFAULT 0)
            """);
        db.Execute("INSERT INTO FeiNiuSyncSource VALUES(1,?,1,0,1,8,600),(2,?,0,1,0,9,700)", LegacyAccount, Account);
        db.Execute("CREATE TABLE FeiNiuSyncScope(AccountKey TEXT PRIMARY KEY, SourceId INTEGER NOT NULL)");
        db.Execute("INSERT INTO FeiNiuSyncScope VALUES(?,1)", LegacyAccount);
        db.Execute("""
            CREATE TABLE FeiNiuPlaylistBinding(AccountKey TEXT NOT NULL, LocalId INTEGER NOT NULL,
                RemoteGuid TEXT NOT NULL DEFAULT '', BaseName TEXT, DesiredName TEXT, Detached INTEGER NOT NULL DEFAULT 0,
                DeleteRequested INTEGER NOT NULL DEFAULT 0, DeleteRevision INTEGER NOT NULL DEFAULT 0,
                CreatedRemotely INTEGER NOT NULL DEFAULT 0, VerificationPending INTEGER NOT NULL DEFAULT 0,
                AddPermission INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(AccountKey,LocalId))
            """);
        db.Execute("CREATE UNIQUE INDEX IX_FeiNiuPlaylistBinding_Remote ON FeiNiuPlaylistBinding(AccountKey,RemoteGuid) WHERE RemoteGuid<>'' AND Detached=0");
        db.Execute("INSERT INTO FeiNiuPlaylistBinding(AccountKey,LocalId,RemoteGuid,BaseName,AddPermission) VALUES(?,42,'cloud-list','baseline',3)", LegacyScope);
        db.Execute("""
            CREATE TABLE FeiNiuPlaylistMember(AccountKey TEXT NOT NULL,LocalId INTEGER NOT NULL,TrackGuid TEXT NOT NULL,
                PRIMARY KEY(AccountKey,LocalId,TrackGuid))
            """);
        db.Execute("INSERT INTO FeiNiuPlaylistMember VALUES(?,42,'missing')", LegacyScope);
        db.Execute("""
            CREATE TABLE FeiNiuFavoritePair(AccountKey TEXT NOT NULL,SongId INTEGER NOT NULL,TrackGuid TEXT NOT NULL,
                Loved INTEGER NOT NULL,LocalRevision INTEGER NOT NULL,PRIMARY KEY(AccountKey,SongId),UNIQUE(AccountKey,TrackGuid))
            """);
        db.Execute("INSERT INTO FeiNiuFavoritePair VALUES(?,7,'original-track',1,15)", LegacyScope);
        db.Execute("CREATE TABLE FeiNiuPlaylistCreateIntent(SourceId INTEGER,LocalId INTEGER,AccountKey TEXT,PRIMARY KEY(SourceId,LocalId))");
        db.Execute("INSERT INTO FeiNiuPlaylistCreateIntent VALUES(1,43,?),(2,44,?)", LegacyAccount, Account);
        db.Execute("""
            CREATE TABLE FeiNiuPlaybackOutbox(EventId TEXT PRIMARY KEY,RunId TEXT NOT NULL,SourceId INTEGER NOT NULL,
                AccountKey TEXT NOT NULL,ConfigurationRevision INTEGER NOT NULL,MusicId INTEGER NOT NULL,TrackGuid TEXT NOT NULL,
                OccurredAt INTEGER NOT NULL,EnqueuedAt INTEGER NOT NULL,Delivery INTEGER NOT NULL)
            """);
        db.Execute("CREATE INDEX IX_FeiNiuPlaybackOutbox_Account ON FeiNiuPlaybackOutbox(SourceId,AccountKey,Delivery,EnqueuedAt)");
        foreach (var (id, source, delivery) in new[] { ("ready", 1, 0), ("sending", 1, 1), ("uncertain", 1, 2),
            ("reported", 1, 3), ("unsent", 1, 4), ("alias", 2, 0) })
            db.Execute("INSERT INTO FeiNiuPlaybackOutbox VALUES(?,'v11',?,?,8,10,'original-track',600,650,?)", id, source, LegacyAccount, delivery);
        db.Execute("""
            CREATE TRIGGER InterruptV12 BEFORE UPDATE OF RemoteAccountKey ON PlayListMusic
            BEGIN SELECT RAISE(ABORT, 'v12 injected'); END
            """);
    }

    private static void AssertOriginal(SQLiteConnection db)
    {
        Program.Check(db.ExecuteScalar<int>("PRAGMA main.user_version") == 11 &&
            db.ExecuteScalar<string>("PRAGMA quick_check(1)") == "ok", "backup or rollback is not an intact v11 database");
        Program.Check(db.ExecuteScalar<string>("SELECT AccountKey FROM FeiNiuPlaylistBinding") == LegacyScope &&
            db.ExecuteScalar<string>("SELECT RemoteAccountKey FROM PlayListMusic WHERE Id=21") == LegacyAccount &&
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM FeiNiuPlaybackOutbox") == 6, "v11 baseline was modified");
    }

    private static void AssertMigrated(SQLiteConnection db)
    {
        Program.Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'FeiNiu%' OR name LIKE 'IX_FeiNiu%'") == 0,
            "obsolete tables or indexes survived");
        Program.Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncSource WHERE AccountKey=? AND " +
            "((SourceId=1 AND FavoritesEnabled=1 AND PlaylistsEnabled=0 AND PlaybackEnabled=1 AND Revision=8) OR " +
            "(SourceId=2 AND FavoritesEnabled=0 AND PlaylistsEnabled=1 AND PlaybackEnabled=0 AND Revision=9))", Account) == 2,
            "FeiNiu source account, switches or revision changed");
        Program.Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncSource WHERE SourceId IN (3,4) AND AccountKey='' " +
            "AND FavoritesEnabled=0 AND PlaylistsEnabled=0 AND PlaybackEnabled=0") == 2, "new protocols were opted in");
        Program.Check(db.ExecuteScalar<int>("SELECT LibraryRevision FROM RemoteSyncConfiguration") == 19 &&
            db.ExecuteScalar<int>("SELECT SourceId FROM RemoteSyncScope WHERE AccountKey=?", Account) == 1,
            "library revision or stable scope was lost");
        Program.Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistBinding WHERE AccountKey=? AND LocalId=42 " +
            "AND RemoteGuid='cloud-list' AND BaseName='baseline' AND AddPermission=3", Scope) == 1 &&
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistMember WHERE AccountKey=? AND LocalId=42 AND TrackGuid='missing'", Scope) == 1 &&
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncFavoritePair WHERE AccountKey=? AND SongId=7 AND Loved=1 AND LocalRevision=15", Scope) == 1,
            "pairs, playback permission or baselines were lost");
        Program.Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=42 AND MusicId=0 AND RemoteAccountKey=?", Account) == 2 &&
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE AccountKey=?", Account) == 2 &&
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE AccountKey=? AND DurationMs=0 AND PlayedMs=0 " +
                "AND PositionMs=0 AND PlaySessionId=''", Account) == 6, "placeholder, intent or migrated outbox data was lost");
    }

    private static async Task CheckSourceRemovalAndPlaybackAsync(SQLiteAsyncConnection db, CancellationToken token)
    {
        var store = new MusicDatabaseService(db);
        foreach (var kind in new[] { RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome })
        {
            var source = new WebDavSource { Kind = kind };
            await store.SaveWebDavSourceAsync(source);
            await db.RunInTransactionAsync(RemoteSyncStore.EnsureSources);
            var settings = await RemoteSyncStore.ReadSettingsAsync(db, source.Id);
            Program.Check(settings.Kind == kind && !settings.Enabled, "new Jellyfin/Navidrome source must start with all switches off");
        }

        try
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER InterruptRemoval BEFORE DELETE ON WebDavSource
                BEGIN SELECT RAISE(ABORT, 'v12 injected removal'); END
                """);
            await store.RemoveWebDavSourceAsync(1);
            Program.Check(false, "source deletion did not roll back");
        }
        catch (SQLiteException e) when (e.Message.Contains("v12 injected removal", StringComparison.Ordinal)) { }
        finally { await db.ExecuteAsync("DROP TRIGGER InterruptRemoval"); }
        Program.Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE SourceId=1") == 5,
            "source cleanup was outside the source removal transaction");

        await store.RemoveWebDavSourceAsync(1);
        Program.Check(await store.GetRemoteSourceAsync(1) is null &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteTrack WHERE SourceId=1") == 0 &&
            await db.ExecuteScalarAsync<int>("SELECT IsDetached FROM Music WHERE Id=10") == 1 &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncSource WHERE SourceId=1") == 0 &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE SourceId=1") == 0 &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE SourceId=1 AND Delivery<3") == 0,
            "removed source left live catalog or unfinished sync rows");
        var alias = await RemoteSyncStore.ReadSettingsAsync(db, 2);
        Program.Check(RemoteSyncStore.Scope(alias) == Scope &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistBinding WHERE AccountKey=?", Scope) == 1 &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE SourceId=2") == 1 &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox") == 3,
            "source deletion affected its alias, the shared scope, or completed playback history");

        await db.CreateTableAsync<SongRecord>();
        var track = new Music { SourceId = 4, Title = "Navidrome sample" };
        await db.InsertAsync(track);
        await db.RunInTransactionAsync(conn => MusicMetadataStorage.AttachSong(conn, track));
        await db.InsertAsync(new RemoteTrack { MusicId = track.Id, SourceId = 4, Href = "nav-track" });
        string account = new RemoteAccountIdentity(RemoteSourceKind.Navidrome, "normalized-root", "user").AccountKey;
        await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey=?,PlaybackEnabled=1 WHERE SourceId=4", account);
        var settings4 = await RemoteSyncStore.ReadSettingsAsync(db, 4);
        var history = new RemoteSyncCapabilities(255, false, false, RemotePlaylistRemoveMode.ByIndex,
            RemotePlaybackTriggerMode.ListeningThreshold, 14L * 86_400_000, true, true);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var report = new RemotePlaybackEvent
        {
            EventId = "historical", RunId = "previous-run", SourceId = 4, AccountKey = account, MusicId = track.Id,
            TrackGuid = "nav-track", OccurredAt = now - 3_600_000, EnqueuedAt = now - 3_500_000,
            DurationMs = 60_000, PlayedMs = 30_000, PositionMs = 32_000, PlaySessionId = "fixture-session"
        };
        Program.Check(await RemotePlaybackStore.EnqueueAsync(db, report, token), "historical report did not enqueue");
        var claimed = await RemotePlaybackStore.ClaimAsync(db, settings4, "next-run", now, history, token);
        Program.Check(claimed is { DurationMs: 60_000, PlayedMs: 30_000, PositionMs: 32_000, PlaySessionId: "fixture-session" },
            "eligible historical report or its timing fields were lost");
        Program.Check(await RemotePlaybackStore.ClaimAsync(db, settings4, "restart-after-send", now, history, token) is null &&
            await db.ExecuteScalarAsync<int>("SELECT Delivery FROM RemoteSyncPlaybackOutbox WHERE EventId='historical'") == (int)RemotePlaybackDelivery.Uncertain,
            "a historical report with uncertain delivery was retried");
    }
}

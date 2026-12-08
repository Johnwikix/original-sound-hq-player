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
        await CheckProgressAsync(token);
        await CheckNewSourceDefaultsAsync(token);
        await CheckNavidromeMigrationAsync();
        await CheckV20ToV21SyncModeMigrationAsync();
        await CheckV21DeleteAuthorizationMigrationAsync();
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
            Program.Check(await database.ExecuteScalarAsync<int>("PRAGMA main.user_version") == LibraryDatabaseMigration.CurrentVersion, "upgraded version not committed");
            await database.CloseAsync();
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, Initialize,
                _ => Program.Check(false, "same-version startup generated a backup"));
            Program.Check(Directory.GetFiles(Path.Combine(directory.FullName, "Backups"), "*.db").Length == 1,
                "expected one v11 migration backup");
            using (var active = new SQLiteConnection(path, SQLiteOpenFlags.ReadOnly))
                AssertMigrated(active);

            await CheckSourceRemovalAndPlaybackAsync(database, token);
            Console.WriteLine("PASS v11 -> current remote sync: independent backup, both interruption points, namespaced baselines, defaults and deletion boundaries");
        }
        finally
        {
            if (database is not null) await database.CloseAsync();
            directory.Delete(recursive: true);
        }
    }

    private static async Task CheckNewSourceDefaultsAsync(CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("remote-sync-source-defaults-");
        SQLiteAsyncConnection? db = null;
        try
        {
            db = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, LiveRemoteSyncChecks.InitializeAsync, _ => { });
            await CreatePlaylistAsync("Before adding sources");
            var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = new MusicDatabaseService(db, initialized.Task);
            var jellyfin = new WebDavSource { Kind = RemoteSourceKind.Jellyfin, Name = "Jellyfin" };
            Task saving = store.SaveWebDavSourceAsync(jellyfin);
            Program.Check(!saving.IsCompleted && jellyfin.Id == 0, "source insertion ran before database initialization completed");
            initialized.SetResult();
            await saving.WaitAsync(token);

            var feiniu = new WebDavSource { Kind = RemoteSourceKind.FeiNiu, Name = "FeiNiu" };
            var navidrome = new WebDavSource { Kind = RemoteSourceKind.Navidrome, Name = "Navidrome" };
            var webdav = new WebDavSource { Kind = RemoteSourceKind.WebDav, Name = "DAV", BaseUri = "https://dav.test/music/" };
            await store.SaveWebDavSourceAsync(feiniu);
            await store.SaveWebDavSourceAsync(webdav);
            await db.ExecuteAsync("""
                CREATE TRIGGER RejectDefaultRegistration BEFORE INSERT ON RemoteSyncSource
                BEGIN SELECT RAISE(ABORT,'sync registration interrupted'); END
                """);
            try
            {
                await store.SaveWebDavSourceAsync(navidrome);
                throw new CheckException("sync enrollment failure did not abort source creation");
            }
            catch (SQLiteException error) when (error.Message.Contains("sync registration interrupted", StringComparison.Ordinal)) { }
            finally { await db.ExecuteAsync("DROP TRIGGER RejectDefaultRegistration"); }
            Program.Check(navidrome.Id == 0 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM WebDavSource WHERE Kind=?", RemoteSourceKind.Navidrome) == 0,
                "sync enrollment rollback left a source or a stale ID");
            await store.SaveWebDavSourceAsync(navidrome);

            foreach (var source in new[] { feiniu, jellyfin, navidrome })
            {
                var settings = await RemoteSyncStore.ReadSettingsAsync(db, source.Id);
                Program.Check(settings is { FavoritesEnabled: true, PlaylistsEnabled: true, PlaybackEnabled: true, AccountKey: "", SyncMode: RemoteSyncMode.PullOnly } &&
                    settings.Kind == source.Kind, $"{source.Kind} must start in PullOnly mode with all sync switches on");
            }
            Program.Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncSource") == 3,
                "plain WebDAV should not have a sync settings row");
            Program.Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent") == 0,
                "adding sources queued playlists that were already present");
            await CreatePlaylistAsync("After adding sources");
            Program.Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent") == 3,
                "a new playlist did not register intents for all newly added sync sources");

            await db.ExecuteAsync("""
                UPDATE RemoteSyncSource SET FavoritesEnabled=0,PlaylistsEnabled=0,PlaybackEnabled=0,SyncMode=1,Revision=17,PlaybackRevision=5
                WHERE SourceId=?
                """, jellyfin.Id);
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET PlaylistsEnabled=0,SyncMode=1 WHERE SourceId=?", navidrome.Id);
            int jellyfinId = jellyfin.Id;
            jellyfin.Name = "Renamed Jellyfin";
            await db.ExecuteAsync("""
                CREATE TRIGGER RejectSourceEdit BEFORE UPDATE ON WebDavSource
                BEGIN SELECT RAISE(ABORT,'source edit interrupted'); END
                """);
            try
            {
                await store.SaveWebDavSourceAsync(jellyfin);
                throw new CheckException("source update failure did not abort editing");
            }
            catch (SQLiteException error) when (error.Message.Contains("source edit interrupted", StringComparison.Ordinal)) { }
            finally { await db.ExecuteAsync("DROP TRIGGER RejectSourceEdit"); }
            Program.Check(jellyfin.Id == jellyfinId && (await store.GetRemoteSourceAsync(jellyfinId))?.Name == "Jellyfin",
                "failed source update changed the stored name or lost the source ID");
            await store.SaveWebDavSourceAsync(jellyfin);
            await db.RunInTransactionAsync(RemoteSyncStore.EnsureSources);
            await db.CloseAsync();
            db = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, LiveRemoteSyncChecks.InitializeAsync,
                _ => throw new CheckException("same-version source defaults reopened with a backup"));
            var disabled = await RemoteSyncStore.ReadSettingsAsync(db, jellyfinId);
            var partial = await RemoteSyncStore.ReadSettingsAsync(db, navidrome.Id);
            Program.Check(disabled is { Enabled: false, Revision: 17, PlaybackRevision: 5, SyncMode: RemoteSyncMode.Bidirectional } &&
                partial is { FavoritesEnabled: true, PlaylistsEnabled: false, PlaybackEnabled: true, SyncMode: RemoteSyncMode.Bidirectional },
                "saving a source or restarting replaced its explicit sync preferences");
            Console.WriteLine("PASS new-source sync defaults: FeiNiu, Jellyfin, Navidrome, WebDAV exclusion, rollback and retry, playlist scope and retained settings");

            Task CreatePlaylistAsync(string name) => db.RunInTransactionAsync(sql =>
            {
                var playlist = new PlayList { Name = name };
                sql.Insert(playlist);
                RemoteSyncStore.RecordPlaylistInsert(sql, playlist);
            });
        }
        finally
        {
            if (db is not null) await db.CloseAsync();
            directory.Delete(true);
        }
    }

    private static async Task CheckNavidromeMigrationAsync()
    {
        var directory = Directory.CreateTempSubdirectory("remote-sync-v12-");
        SQLiteAsyncConnection? database = null;
        const string root = "https://nas.test/Music";
        const string folded = "https://nas.test/music";
        string oldKey = $"navidrome:{folded.Length}:{folded}Listener";
        string newKey = new RemoteAccountIdentity(RemoteSourceKind.Navidrome, root, "Listener").AccountKey;
        string ambiguous = oldKey.Replace("Listener", "Other", StringComparison.Ordinal);
        try
        {
            string file = Path.Combine(directory.FullName, LibraryDatabaseMigration.ActiveFile);
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, LiveRemoteSyncChecks.InitializeAsync, _ => { });
            await database.RunInTransactionAsync(db =>
            {
                db.Execute("ALTER TABLE RemoteSyncSource DROP COLUMN PlaybackRevision");
                db.Execute("ALTER TABLE RemoteSyncSource DROP COLUMN SyncMode");
                db.Execute("ALTER TABLE RemoteSyncPlaylistKnown DROP COLUMN ImportedCopyId");
                db.Execute("PRAGMA user_version=12");
                foreach (var (id, uri, key) in new[] { (1, root, oldKey), (2, folded, ambiguous), (3, root, ambiguous) })
                {
                    db.Insert(new WebDavSource { Id = id, Kind = RemoteSourceKind.Navidrome, BaseUri = uri + "/" });
                    db.Execute("INSERT INTO RemoteSyncSource(SourceId,AccountKey,PlaybackEnabled,Revision) VALUES(?,?,1,7)", id, key);
                    db.Execute("INSERT OR IGNORE INTO RemoteSyncScope(AccountKey,SourceId) VALUES(?,?)", key, id);
                    db.Execute("INSERT INTO RemoteSyncPlaylistCreateIntent VALUES(?,11,?)", id, key);
                    db.Execute("""
                        INSERT INTO RemoteSyncPlaybackOutbox(EventId,RunId,SourceId,AccountKey,ConfigurationRevision,MusicId,TrackGuid,OccurredAt,EnqueuedAt,Delivery)
                        VALUES(?,'old-run',?,?,7,13,'track',100,100,?)
                        """, id.ToString(), id, key, id == 3 ? RemotePlaybackDelivery.Sending : RemotePlaybackDelivery.Ready);
                }
                db.Execute("INSERT INTO RemoteSyncPlaylistKnown VALUES(?,'playlist')", "1/" + oldKey);
                db.Execute("INSERT INTO PlayListMusic(PlayListId,MusicId,RemoteAccountKey) VALUES(11,0,?)", oldKey);
                db.Execute("CREATE TRIGGER interrupt_v13 BEFORE UPDATE ON RemoteSyncPlaylistKnown BEGIN SELECT RAISE(ABORT,'interrupt v13'); END");
            });
            await database.CloseAsync();
            string? backup = null;
            try
            {
                database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, Initialize, file => backup = file);
                throw new CheckException("v13 test interruption did not abort migration");
            }
            catch (SQLiteException error) when (error.Message.Contains("interrupt v13", StringComparison.Ordinal)) { }
            using (var restored = new SQLiteConnection(backup!, SQLiteOpenFlags.ReadOnly))
                Program.Check(restored.ExecuteScalar<int>("PRAGMA user_version") == 12 &&
                    restored.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncSource WHERE AccountKey=?", ambiguous) == 2,
                    "v12 backup cannot restore both original enrollments");
            using (var active = new SQLiteConnection(file))
            {
                Program.Check(!active.GetTableInfo("RemoteSyncSource").Any(c => c.Name == "PlaybackRevision"), "v13 partial schema survived rollback");
                active.Execute("DROP TRIGGER interrupt_v13");
            }
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, Initialize,
                path => Program.Check(path == backup, "v13 retry replaced its restore point"));
            var settings = await RemoteSyncStore.ReadSettingsAsync(database, 1);
            Program.Check(settings is { PlaybackEnabled: true, PlaybackRevision: 7, DataScopeId: 1, SyncMode: RemoteSyncMode.PullOnly } && settings.AccountKey == newKey &&
                await database.ExecuteScalarAsync<string>("SELECT AccountKey FROM RemoteSyncPlaylistKnown") == "1/" + newKey &&
                await database.ExecuteScalarAsync<string>("SELECT RemoteAccountKey FROM PlayListMusic") == newKey &&
                await database.ExecuteScalarAsync<string>("SELECT AccountKey FROM RemoteSyncPlaylistCreateIntent") == newKey &&
                await database.ExecuteScalarAsync<string>("SELECT AccountKey FROM RemoteSyncPlaybackOutbox WHERE SourceId=1 AND Delivery=?",
                    RemotePlaybackDelivery.Ready) == newKey, "v13 unique endpoint lost its account, queue or playlist baselines");
            Program.Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncSource WHERE SourceId IN (2,3) AND AccountKey='' AND PlaybackEnabled=0") == 2 &&
                await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE SourceId IN (2,3)") == 0 &&
                await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE (SourceId=2 AND Delivery=?) OR (SourceId=3 AND Delivery=?)",
                    RemotePlaybackDelivery.Unsent, RemotePlaybackDelivery.Uncertain) == 2, "v13 ambiguous endpoints retained executable writes");
            await database.CloseAsync();
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, Initialize,
                _ => throw new CheckException("v13 restart backed up again"));
            Program.Check(await RemotePlaybackStore.ClaimAsync(database, settings, "new-run", 101, CancellationToken.None) is null &&
                await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE SourceId=1 AND Delivery=?",
                    RemotePlaybackDelivery.Unsent) == 1, "previous-run Navidrome report remained eligible after upgrading");
            Console.WriteLine("PASS v12 -> v13: case-sensitive Navidrome account migration, ambiguous aliases, playback revisions, restorable backup and retry");
        }
        finally
        {
            if (database is not null) await database.CloseAsync();
            directory.Delete(true);
        }
    }

    private static Task Initialize(SQLiteAsyncConnection db, bool upgrading) => RemoteSyncStore.InitializeAsync(db, upgrading);

    private static Task CheckProgressAsync(CancellationToken _)
    {
        CheckProgress();
        return Task.CompletedTask;
    }

    private static async Task CheckV21DeleteAuthorizationMigrationAsync()
    {
        var directory = Directory.CreateTempSubdirectory("remote-sync-v21-");
        SQLiteAsyncConnection? database = null;
        try
        {
            string active = Path.Combine(directory.FullName, LibraryDatabaseMigration.ActiveFile);
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, LiveRemoteSyncChecks.InitializeAsync, _ => { });
            await database.CloseAsync();
            database = null;
            using (var previous = new SQLiteConnection(active))
            {
                foreach (string name in new[] { "DeleteSourceId", "DeleteSourceRevision", "DeleteAutoRevision", "DeleteRemoteSnapshot" })
                    previous.Execute($"ALTER TABLE RemoteSyncPlaylistBinding DROP COLUMN {name}");
                previous.Execute("""
                    INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId,RemoteGuid,DeleteRequested,DeleteSnapshot)
                    VALUES(?1,51,'legacy-target',1,'preserved-local-snapshot')
                    """, Scope);
                previous.Insert(new WebDavSource { Id = 1, Kind = RemoteSourceKind.FeiNiu });
                previous.Execute("""
                    INSERT INTO RemoteSyncSource(SourceId,AccountKey,FavoritesEnabled,PlaylistsEnabled,PlaybackEnabled,SyncMode,Revision)
                    VALUES(1,?,1,1,1,1,9)
                    """, Account);
                previous.Execute("PRAGMA main.user_version=21");
            }
            string? backup = null;
            try
            {
                await LibraryDatabaseMigration.OpenAsync(null, directory.FullName,
                    path => backup = path, async (db, version) =>
                    {
                        Program.Check(version.Includes(22), "v22 authorization schema is selected for v21");
                        await RemoteSyncStore.InitializeAsync(db, version);
                        throw new CheckException("interrupted before v22 generation commit");
                    });
                throw new InvalidOperationException("v22 migration unexpectedly completed");
            }
            catch (CheckException error) when (error.Message == "interrupted before v22 generation commit") { }

            using (var old = new SQLiteConnection(backup!, SQLiteOpenFlags.ReadOnly))
                Program.Check(old.ExecuteScalar<int>("PRAGMA main.user_version") == 21 &&
                    old.GetTableInfo("RemoteSyncPlaylistBinding").All(column => column.Name != "DeleteSourceId") &&
                    old.ExecuteScalar<int>("SELECT SyncMode FROM RemoteSyncSource WHERE SourceId=1") == 1 &&
                    old.ExecuteScalar<string>("SELECT RemoteGuid FROM RemoteSyncPlaylistBinding WHERE LocalId=51") == "legacy-target",
                    "the independent v21 backup retains the original queued delete and sync mode");
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName,
                path => Program.Check(path == backup, "v22 retry reused the original backup"),
                (db, version) => RemoteSyncStore.InitializeAsync(db, version));
            Program.Check(await database.ExecuteScalarAsync<int>("PRAGMA main.user_version") == LibraryDatabaseMigration.CurrentVersion &&
                await database.ExecuteScalarAsync<int>("""
                    SELECT COUNT(*) FROM RemoteSyncPlaylistBinding WHERE AccountKey=? AND LocalId=51 AND RemoteGuid='legacy-target'
                        AND DeleteRequested=1 AND DeleteSnapshot='preserved-local-snapshot' AND DeleteSourceId=0
                        AND DeleteAutoRevision=-1 AND DeleteRemoteSnapshot=''
                    """, Scope) == 1, "v22 preserves v21 playlist identity and intent without granting delete authority");
            await database.CloseAsync();
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName,
                _ => throw new CheckException("v22 same-generation reopen created another backup"),
                (db, version) => RemoteSyncStore.InitializeAsync(db, version));
            Program.Check(await RemoteSyncStore.ReadSettingsAsync(database, 1) is
                { SyncMode: RemoteSyncMode.Bidirectional, FavoritesEnabled: true, PlaylistsEnabled: true, PlaybackEnabled: true, Revision: 9 },
                "upgrading from v21 and reopening v22 preserve the selected mode and feature settings");
            Console.WriteLine("PASS v21 -> v22: legacy delete safety, existing sync mode, independent backup, interrupted retry and same-generation reopen");
        }
        finally
        {
            if (database is not null) await database.CloseAsync();
            directory.Delete(true);
        }
    }

    private static async Task CheckV20ToV21SyncModeMigrationAsync()
    {
        var directory = Directory.CreateTempSubdirectory("remote-sync-v20-");
        SQLiteAsyncConnection? database = null;
        try
        {
            string file = Path.Combine(directory.FullName, LibraryDatabaseMigration.ActiveFile);
            using (var old = new SQLiteConnection(file))
            {
                old.Execute("PRAGMA main.user_version=20");
                old.CreateTable<WebDavSource>();
                old.Insert(new WebDavSource { Id = 1, Kind = RemoteSourceKind.FeiNiu, Name = "FeiNiu" });
                old.Insert(new WebDavSource { Id = 2, Kind = RemoteSourceKind.Navidrome, Name = "Navidrome" });
                old.Execute("""
                    CREATE TABLE RemoteSyncConfiguration(
                        Id INTEGER PRIMARY KEY CHECK(Id=1), SourceId INTEGER NOT NULL DEFAULT 0,
                        AccountKey TEXT NOT NULL DEFAULT '', FavoritesEnabled INTEGER NOT NULL DEFAULT 0,
                        PlaylistsEnabled INTEGER NOT NULL DEFAULT 0, PlaybackEnabled INTEGER NOT NULL DEFAULT 0,
                        Revision INTEGER NOT NULL DEFAULT 0, LibraryRevision INTEGER NOT NULL DEFAULT 0,
                        LastSuccessUnixMs INTEGER NOT NULL DEFAULT 0)
                    """);
                old.Execute("INSERT INTO RemoteSyncConfiguration(Id,LibraryRevision) VALUES(1,42)");
                old.Execute("""
                    CREATE TABLE RemoteSyncSource(
                        SourceId INTEGER PRIMARY KEY, AccountKey TEXT NOT NULL DEFAULT '',
                        FavoritesEnabled INTEGER NOT NULL DEFAULT 0, PlaylistsEnabled INTEGER NOT NULL DEFAULT 0,
                        PlaybackEnabled INTEGER NOT NULL DEFAULT 0, Revision INTEGER NOT NULL DEFAULT 0,
                        LastSuccessUnixMs INTEGER NOT NULL DEFAULT 0, PlaybackRevision INTEGER NOT NULL DEFAULT 0)
                    """);
                old.Execute("INSERT INTO RemoteSyncSource VALUES(1,'feiniu:key',1,1,1,9,1000,9),(2,'navidrome:key',1,0,0,4,2000,3)");
                old.Execute("""
                    CREATE TABLE RemoteSyncPlaylistBinding(
                        AccountKey TEXT NOT NULL, LocalId INTEGER NOT NULL, RemoteGuid TEXT NOT NULL DEFAULT '',
                        BaseName TEXT, DesiredName TEXT, Detached INTEGER NOT NULL DEFAULT 0,
                        DeleteRequested INTEGER NOT NULL DEFAULT 0, DeleteRevision INTEGER NOT NULL DEFAULT 0, CreatedRemotely INTEGER NOT NULL DEFAULT 0,
                        VerificationPending INTEGER NOT NULL DEFAULT 0, AddPermission INTEGER NOT NULL DEFAULT 0,
                        PRIMARY KEY(AccountKey, LocalId))
                    """);
                old.Execute("INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId,RemoteGuid,BaseName) VALUES('1/feiniu:key',7,'cloud-7','List 7')");
            }

            string? backup = null;
            try
            {
                database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName,
                    path => backup = path,
                    async (db, version) =>
                    {
                        await RemoteSyncStore.InitializeAsync(db, version);
                        throw new InvalidOperationException("v21 interrupted before version commit");
                    });
                throw new CheckException("interrupted v20 upgrade completed");
            }
            catch (InvalidOperationException error) when (error.Message == "v21 interrupted before version commit") { }

            Program.Check(backup is not null, "v20 -> v21 created a backup");
            using (var restored = new SQLiteConnection(backup!, SQLiteOpenFlags.ReadOnly))
            {
                Program.Check(restored.ExecuteScalar<int>("PRAGMA main.user_version") == 20 &&
                    restored.GetTableInfo("RemoteSyncSource").All(col => col.Name != nameof(RemoteSyncSettings.SyncMode)) &&
                    restored.GetTableInfo("RemoteSyncPlaylistBinding").All(col => col.Name != "DeleteSnapshot"),
                    "v20 backup stays at v20 without SyncMode or DeleteSnapshot");
            }

            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName,
                path => Program.Check(path == backup, "v20 retry reused its backup"),
                (db, version) => RemoteSyncStore.InitializeAsync(db, version));
            Program.Check(await database.ExecuteScalarAsync<int>("PRAGMA main.user_version") == LibraryDatabaseMigration.CurrentVersion,
                "v21 migration committed the current generation");
            var feiniu = await RemoteSyncStore.ReadSettingsAsync(database, 1);
            var navidrome = await RemoteSyncStore.ReadSettingsAsync(database, 2);
            Program.Check(feiniu is { FavoritesEnabled: true, PlaylistsEnabled: true, PlaybackEnabled: true, Revision: 9, PlaybackRevision: 9, SyncMode: RemoteSyncMode.PullOnly } &&
                navidrome is { FavoritesEnabled: true, PlaylistsEnabled: false, PlaybackEnabled: false, Revision: 4, PlaybackRevision: 3, SyncMode: RemoteSyncMode.PullOnly } &&
                await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pragma_table_info('RemoteSyncPlaylistBinding') WHERE name='DeleteSnapshot'") == 1 &&
                await database.ExecuteScalarAsync<string>("SELECT DeleteSnapshot FROM RemoteSyncPlaylistBinding WHERE AccountKey='1/feiniu:key' AND LocalId=7") == "",
                "v21 migration defaults existing sources to PullOnly while preserving prior switches, revisions and playlist bindings");
            await database.CloseAsync();

            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName,
                _ => throw new CheckException("same-generation v21 restart created a backup"),
                (db, version) => RemoteSyncStore.InitializeAsync(db, version));
            Console.WriteLine("PASS v20 -> v21: SyncMode default, restorable backup, interrupted retry and same-generation reopen");
        }
        finally
        {
            if (database is not null) await database.CloseAsync();
            directory.Delete(true);
        }
    }

    private static void CheckProgress()
    {
        long clock = Stopwatch.Frequency;
        var initial = new ProgressSnapshot(1, -1, 0, 60_000, clock, true, PlaybackId: 1, PlaybackRate: 2);
        var progress = new RemotePlaybackProgress(initial);
        var seek = initial with { CurrentMs = 30_000, Timestamp = 2 * clock, SeekId = 1 };
        Program.Check(!progress.Advance(initial) && !progress.Advance(seek) && !progress.HasFirstProgress,
            "a repeated clock sample or a seek qualified without rendering");
        var playing = seek with { CurrentMs = 32_000, Timestamp = 3 * clock };
        Program.Check(progress.Advance(playing) && progress.HasFirstProgress &&
            progress.ListenedMs == 1000 && progress.PositionMs == 32_000 && progress.DurationMs == 60_000,
            "the first eligible 2x render interval must count one second of actual listening");
        Program.Check(!progress.Advance(playing with { CurrentMs = 33_000, Timestamp = 4 * clock, PlaybackId = 2 }),
            "a new playback ID must rebase the rendered clock");
        Console.WriteLine("PASS RemotePlaybackProgress: first continuous rendered interval, seek, repeated clock, playback ID and render rate");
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
            "AND FavoritesEnabled=0 AND PlaylistsEnabled=0 AND PlaybackEnabled=0") == 2, "older Jellyfin/Navidrome sources were opted in during upgrade");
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
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var report = new RemotePlaybackEvent
        {
            EventId = "live", RunId = "previous-run", SourceId = 4, AccountKey = account, MusicId = track.Id,
            TrackGuid = "nav-track", OccurredAt = now - 2_000, EnqueuedAt = now - 1_000,
            DurationMs = 60_000, PlayedMs = 1000, PositionMs = 2000, PlaySessionId = "fixture-session"
        };
        Program.Check(await RemotePlaybackStore.EnqueueAsync(db, report, token), "live report did not enqueue");
        var claimed = await RemotePlaybackStore.ClaimAsync(db, settings4, "previous-run", now, token);
        Program.Check(claimed is { DurationMs: 60_000, PlayedMs: 1000, PositionMs: 2000, PlaySessionId: "fixture-session" },
            "eligible live report or its timing fields were lost");
        Program.Check(await RemotePlaybackStore.ClaimAsync(db, settings4, "restart-after-send", now, token) is null &&
            await db.ExecuteScalarAsync<int>("SELECT Delivery FROM RemoteSyncPlaybackOutbox WHERE EventId='live'") == (int)RemotePlaybackDelivery.Uncertain,
            "a report with uncertain delivery was retried after restart");
    }
}

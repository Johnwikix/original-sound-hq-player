using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

internal static partial class M3u8Regression
{
    private static async Task CheckTransactionalFailuresAsync(MusicDatabaseService service, SQLiteAsyncConnection db,
        string source, int playlistId, string path, int previousMusic)
    {
        var before = await ReadSourceAsync(db, source);
        File.WriteAllText(source, $"#EXTM3U\n{path}\n");
        await db.ExecuteAsync($"CREATE TRIGGER TestM3u8Failure BEFORE INSERT ON PlayListMusic WHEN NEW.PlayListId={playlistId} BEGIN SELECT RAISE(ABORT,'test transaction'); END");
        var failed = (await service.ImportM3u8FilesAsync([source], (_, _) => Task.FromResult(true))).Single();
        Check(failed.Status == M3u8ImportStatus.Failed &&
            (await ReadSourceAsync(db, source)).Version == before.Version &&
            (await MembersAsync(db, playlistId)).All(row => row.RequestedMusicId == previousMusic),
            "SQLite insertion failure rolls back member removal and the source fingerprint together");
        await db.ExecuteAsync("DROP TRIGGER TestM3u8Failure");

        var concurrent = (await service.ImportM3u8FilesAsync([source], async (_, _) =>
        {
            await db.ExecuteAsync("UPDATE PlayListMusic SET [Order]=[Order]+1 WHERE PlayListId=?", playlistId);
            return true;
        })).Single();
        Check(concurrent.Status == M3u8ImportStatus.Conflict && concurrent.ConflictReason == M3u8ImportConflictReason.ChangedDuringImport &&
            (await ReadSourceAsync(db, source)).Version.FileHash == before.Version.FileHash,
            "a concurrent manual edit during confirmation protects the current playlist");

        await db.ExecuteAsync("INSERT INTO RemoteSyncPlaylistBinding(LocalId,Detached,DeleteRequested,RemoteGuid,AddPermission) VALUES(?,0,0,'remote-guid',?)",
            playlistId, (int)RemoteSyncPlaylistAddPermission.Denied);
        var bound = (await service.ImportM3u8FilesAsync([source], UnexpectedConfirmation)).Single();
        Check(bound.Status == M3u8ImportStatus.Conflict && bound.ConflictReason == M3u8ImportConflictReason.RemoteUnavailable,
            "a read-only remote pairing is protected from source replacement");
        await db.ExecuteAsync("DELETE FROM RemoteSyncPlaylistBinding WHERE LocalId=?", playlistId);

        using var cancel = new CancellationTokenSource();
        try
        {
            await service.ImportM3u8FilesAsync([source], (_, _) =>
            {
                cancel.Cancel();
                return Task.FromResult(true);
            }, cancel.Token);
            throw new InvalidOperationException("Cancellation did not interrupt the change.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check((await ReadSourceAsync(db, source)).Version.FileHash == before.Version.FileHash,
            "cancellation after showing confirmation leaves the prior source in place");

        await db.ExecuteAsync("INSERT INTO RemoteSyncPlaylistCreateIntent VALUES(?)", playlistId);
        var pendingCreate = (await service.ImportM3u8FilesAsync([source], (_, _) => Task.FromResult(true))).Single();
        Check(pendingCreate.Status == M3u8ImportStatus.Updated &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE LocalId=?", playlistId) == 1,
            "a queued remote create allows confirmed local replacement and preserves its sync intent");
        await db.ExecuteAsync("DELETE FROM RemoteSyncPlaylistCreateIntent WHERE LocalId=?", playlistId);

        await db.ExecuteAsync("DELETE FROM PlayList WHERE Id=?", playlistId);
        var recreated = (await service.ImportM3u8FilesAsync([source], UnexpectedConfirmation)).Single();
        Check(recreated.Status == M3u8ImportStatus.Imported &&
            (await ReadSourceAsync(db, source)).Version.PlaylistId != playlistId,
            "deleting an imported playlist frees its source for a later import");
    }

    private static async Task CheckCueAsync(MusicDatabaseService service, SQLiteAsyncConnection db, string root)
    {
        string cueDir = Directory.CreateDirectory(Path.Combine(root, "real-cue")).FullName;
        ToolUtils.ScanCueSources = true;
        string neighborWave = Path.Combine(cueDir, "neighbor.wav");
        string neighborCue = Path.Combine(cueDir, "neighbor.cue");
        CueFolderChecks.WriteWave(neighborWave, 144_000);
        CueFolderChecks.WriteSheet(neighborCue, Path.GetFileName(neighborWave), "Unrelated original", "Unrelated second", "00:01:00");
        var neighbor = (await service.ImportCueAsync(neighborCue))[0];
        CueFolderChecks.WriteSheet(neighborCue, Path.GetFileName(neighborWave), "Unrelated edited", "Unrelated second", "00:01:00");

        string wave = Path.Combine(cueDir, "image.wav");
        string cue = Path.Combine(cueDir, "disc.cue");
        CueFolderChecks.WriteWave(wave, 144_000);
        CueFolderChecks.WriteSheet(cue, Path.GetFileName(wave), "First", "Second", "00:01:00");
        string file = Path.Combine(cueDir, "blocks.m3u8");
        File.WriteAllText(file, """
            #EXTM3U
            #OSP-CUE:2|disc.cue
            image.wav
            #OSP-CUE:1|disc.cue
            image.wav
            #OSP-CUE:2|disc.cue
            image.wav
            """);
        var result = (await service.ImportM3u8FilesAsync([file], UnexpectedConfirmation)).Single();
        int playlistId = (await ReadSourceAsync(db, file)).Version.PlaylistId;
        var rows = await MembersAsync(db, playlistId);
        var tracks = (await service.GetMusicByPhysicalPathAsync(wave)).Where(track => track.IsCueTrack).OrderBy(track => track.CueTrackNo).ToArray();
        Check(result.Status == M3u8ImportStatus.Imported && result.UnavailableCount == 0 && tracks.Length == 2 &&
            tracks[0].EndSample == 48_000 && tracks[1].StartSample == 48_000 && tracks[1].EndSample == 144_000 &&
            rows.Select(row => row.RequestedMusicId).SequenceEqual([tracks[1].Id, tracks[0].Id, tracks[1].Id]),
            "unindexed CUE occurrence imports and pins the exact sample ranges in M3U8 order");
        var unrelated = await service.FindCueTrackAsync(neighborCue, 1);
        Check(unrelated?.Id == neighbor.Id && unrelated.SongId == neighbor.SongId && unrelated.Title == neighbor.Title,
            "an unrelated existing CUE in the same directory keeps its song identity and metadata");
        await CheckCueConflictAndCancellationAsync(service, db, file, playlistId, cueDir);
    }

    private static async Task CheckCueConflictAndCancellationAsync(MusicDatabaseService service, SQLiteAsyncConnection db,
        string file, int playlistId, string cueDir)
    {
        string conflictedWave = Path.Combine(cueDir, "conflict.wav");
        string conflictedCue = Path.Combine(cueDir, "conflict.cue");
        CueFolderChecks.WriteWave(conflictedWave, 144_000);
        CueFolderChecks.WriteSheet(conflictedCue, Path.GetFileName(conflictedWave), "Conflicting first", "Conflicting second", "00:01:00");
        File.WriteAllText(file, "#EXTM3U\n#OSP-CUE:1|conflict.cue\nconflict.wav\n");
        var before = await ReadSourceAsync(db, file);
        var conflict = (await service.ImportM3u8FilesAsync([file], async (_, _) =>
        {
            await db.ExecuteAsync("UPDATE PlayListMusic SET [Order]=[Order]+1 WHERE PlayListId=?", playlistId);
            return true;
        })).Single();
        Check(conflict.Status == M3u8ImportStatus.Conflict &&
            (await service.GetMusicByPhysicalPathAsync(conflictedWave)).Count == 0 &&
            (await ReadSourceAsync(db, file)).Version.FileHash == before.Version.FileHash,
            "concurrent manual edits prevent any CUE entries or source revision from being written");

        string canceledWave = Path.Combine(cueDir, "slow.wav");
        string canceledCue = Path.Combine(cueDir, "slow.cue");
        CueFolderChecks.WriteWave(canceledWave, 144_000);
        CueFolderChecks.WriteSheet(canceledCue, Path.GetFileName(canceledWave), "Canceled first", "Canceled second", "00:01:00");
        File.WriteAllText(file, "#EXTM3U\n#OSP-CUE:1|slow.cue\nslow.wav\n");
        using var cancel = new CancellationTokenSource();
        var importing = service.ImportM3u8FilesAsync([file], (_, _) => Task.FromResult(true), cancel.Token);
        try
        {
            await ToolUtils.SlowFileEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
        }
        finally
        {
            ToolUtils.SlowFile.TrySetResult();
        }
        try
        {
            await importing;
            throw new InvalidOperationException("CUE import did not observe cancellation.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check((await service.GetMusicByPhysicalPathAsync(canceledWave)).Count == 0 &&
            (await ReadSourceAsync(db, file)).Version.FileHash == before.Version.FileHash,
            "cancellation while reading an approved update leaves CUE membership and original source intact");
    }

    private static async Task CheckMigrationAsync(string root)
    {
        string migrationDir = Directory.CreateDirectory(Path.Combine(root, "migration")).FullName;
        string databasePath = Path.Combine(migrationDir, LibraryDatabaseMigration.ActiveFile);
        const int priorVersion = 16;
        using (var legacy = new SQLiteConnection(databasePath))
        {
            legacy.Execute("CREATE TABLE PlayList(Id INTEGER PRIMARY KEY,Name TEXT,SortOrder INTEGER,CreationOrigin INTEGER)");
            legacy.Execute("INSERT INTO PlayList VALUES(9,'old playlist',2,0)");
            legacy.Execute("CREATE TABLE PlayListMusic(Id INTEGER PRIMARY KEY,PlayListId INTEGER,MusicId INTEGER,[Order] INTEGER)");
            legacy.Execute("INSERT INTO PlayListMusic VALUES(12,9,32,7)");
            legacy.Execute($"PRAGMA main.user_version={priorVersion}");
        }

        var backups = new List<string>();
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, migrationDir, async (db, upgrading) =>
            {
                Check(upgrading, "the v16 playlist enters the versioned migration");
                await InitializePlaylistsAsync(db);
                throw new IOException("forced migration interruption");
            }, backups.Add);
            throw new InvalidOperationException("Migration unexpectedly completed.");
        }
        catch (IOException ex) when (ex.Message == "forced migration interruption") { }

        string restoredPath = Path.Combine(migrationDir, "restored.db");
        File.Copy(backups.Single(), restoredPath);
        using (var restored = new SQLiteConnection(restoredPath, SQLiteOpenFlags.ReadOnly))
        {
            Check(restored.ExecuteScalar<int>("PRAGMA main.user_version") == priorVersion &&
                restored.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
                restored.ExecuteScalar<int>("SELECT MusicId FROM PlayListMusic WHERE Id=12") == 32 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='M3u8ImportSource'") == 0,
                "an independent migration backup restores the unmodified v16 playlist");
        }

        async Task InitializeAsync(SQLiteAsyncConnection db, bool upgrading)
        {
            if (upgrading) Check(await db.ExecuteScalarAsync<int>("PRAGMA main.user_version") == priorVersion,
                "interrupted migration leaves user_version at v16 until schema validation succeeds");
            await InitializePlaylistsAsync(db);
        }

        var resumed = await LibraryDatabaseMigration.OpenAsync(null, migrationDir, InitializeAsync, backups.Add);
        try
        {
            var row = await resumed.FindAsync<PlayListMusic>(12);
            Check(backups.Count == 2 && backups[0] == backups[1] &&
                await resumed.ExecuteScalarAsync<int>("PRAGMA main.user_version") == LibraryDatabaseMigration.CurrentVersion &&
                row.MusicId == 32 && row.Order == 7 && row.M3u8Path is null,
                "restart reuses the original backup and preserves the old manual playlist");
        }
        finally { await resumed.CloseAsync(); }

        var current = await LibraryDatabaseMigration.OpenAsync(null, migrationDir, InitializeAsync,
            _ => throw new InvalidOperationException("The current generation attempted a new backup."));
        await current.CloseAsync();
        Check(Directory.GetFiles(Path.Combine(migrationDir, "Backups"), "*.db").Length == 1,
            "same-generation restart creates no further backup");
    }
}

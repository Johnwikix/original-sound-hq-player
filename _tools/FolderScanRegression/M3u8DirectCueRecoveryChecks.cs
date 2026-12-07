using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

internal static partial class M3u8Regression
{
    private static async Task CheckDirectCueRecoveryAsync(string root)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "recover-direct")).FullName;
        string unavailable = Path.Combine(directory, "absent.cue");
        string malformed = Path.Combine(directory, "unreadable.cue");
        string ordinary = Path.Combine(directory, "plain.mp3");
        File.WriteAllText(malformed, "Invalid CUE sheet");
        File.WriteAllText(ordinary, "already available");
        string list = Path.Combine(directory, "recover.m3u8");
        WritePlaylist(list, ordinary, "#EXTINF:1,Missing cue sheet", unavailable, ordinary, malformed, ordinary);

        var service = await OpenDirectCueFixtureAsync(Path.Combine(root, "direct-cue-recovery.db"));
        var db = service.Connection;
        try
        {
            var imported = (await service.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
            int id = (await ReadSourceAsync(db, list)).Version.PlaylistId;
            var original = await MembersAsync(db, id);
            Check(imported is { EntryCount: 5, UnavailableCount: 2 } &&
                original[1].M3u8Path == unavailable && original[3].M3u8Path == malformed &&
                original[1].RequestedMusicId is null && original[3].RequestedMusicId is null,
                "missing and malformed direct CUE references each preserve one unresolved source row");
            string output = Path.Combine(Path.GetDirectoryName(directory)!, "offline-copy.m3u8");
            await WriteExportAsync(db, id, output);
            var entries = MusicPlaylistFile.Parse(File.ReadAllText(output), output);
            Check(entries[1].Path == unavailable && entries[1].ExtInfo == "1,Missing cue sheet" && entries[3].Path == malformed,
                "offline export preserves both direct CUE locations and original EXTINF");

            await db.ExecuteAsync("DELETE FROM PlayListMusic WHERE Id=?", original[0].Id);
            await db.ExecuteAsync("UPDATE PlayListMusic SET [Order]=[Order]+20 WHERE Id=?", original[1].Id);
            await db.ExecuteAsync("UPDATE PlayList SET Name='User renamed' WHERE Id=?", id);
            string manualAudio = Path.Combine(directory, "manual.mp3");
            var manual = new Music { Path = manualAudio, Title = "Manual addition" };
            await db.InsertAsync(manual);
            await db.InsertAsync(new PlayListMusic { PlayListId = id, MusicId = manual.Id, RequestedMusicId = manual.Id, Order = 0 });
            var retainedManual = (await MembersAsync(db, id))[^1];

            string absentWave = Path.Combine(directory, "restored-a.wav");
            string malformedWave = Path.Combine(directory, "restored-b.wav");
            CueFolderChecks.WriteWave(absentWave, 144_000);
            CueFolderChecks.WriteWave(malformedWave, 144_000);
            CueFolderChecks.WriteSheet(unavailable, Path.GetFileName(absentWave), "Recovered A1", "Recovered A2", "00:01:00");
            CueFolderChecks.WriteSheet(malformed, Path.GetFileName(malformedWave), "Recovered B1", "Recovered B2", "00:01:00");

            var recovered = (await service.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
            var healedRows = await MembersAsync(db, id);
            Check(recovered is { Status: M3u8ImportStatus.Updated, EntryCount: 7, UnavailableCount: 0 } &&
                healedRows.Select(row => row.M3u8Path).SequenceEqual([absentWave, absentWave, ordinary, malformedWave, malformedWave, ordinary, null]) &&
                healedRows[2].Id == original[2].Id && healedRows[5].Id == original[4].Id &&
                healedRows[6].Id == retainedManual.Id && healedRows.All(row => row.Id != original[0].Id) &&
                (await db.GetAsync<PlayList>(id)).Name == "User renamed",
                "unchanged M3U8 expands restored and repaired CUEs at their current positions while retaining user edits");
            var updated = await ReadSourceAsync(db, list);
            Check(updated.Version.ImportedMembers != updated.Version.CurrentMembers,
                "healing the direct CUE placeholders does not clear existing local edits");
            var same = (await service.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
            Check(same.Status == M3u8ImportStatus.Unchanged &&
                (await MembersAsync(db, id)).Select(row => row.Id).SequenceEqual(healedRows.Select(row => row.Id)),
                "subsequent imports keep recovered occurrence IDs and skip unchanged M3U8");
            await CheckDirectCuePartialAsync(service, directory);
            foreach (bool cueFirst in new[] { true, false })
            {
                await CheckDirectCueWholeRecoveredAsync(service, directory, cueFirst, wasPinned: false);
                await CheckDirectCueWholeRecoveredAsync(service, directory, cueFirst, wasPinned: true);
            }
            await CheckDirectCueChangeRaceAsync(service, directory, list, id);
        }
        finally
        {
            await db.CloseAsync();
        }
    }

    private static async Task CheckDirectCuePartialAsync(MusicDatabaseService service, string directory)
    {
        string first = Path.Combine(directory, "on.wav");
        string second = Path.Combine(directory, "off.wav");
        CueFolderChecks.WriteWave(first, 96_000);
        string cue = Path.Combine(directory, "partial.cue");
        File.WriteAllText(cue, """
            FILE "on.wav" WAVE
              TRACK 01 AUDIO
                INDEX 01 00:00:00
            FILE "off.wav" WAVE
              TRACK 02 AUDIO
                INDEX 01 00:00:00
            """);
        string list = Path.Combine(directory, "partial.m3u8");
        WritePlaylist(list, cue);
        var result = (await service.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
        var db = service.Connection;
        int id = (await ReadSourceAsync(db, list)).Version.PlaylistId;
        var rows = await MembersAsync(db, id);
        Check(result is { EntryCount: 2, UnavailableCount: 1 } && rows[0].RequestedMusicId > 0 && rows[1].RequestedMusicId is null &&
            rows[1].M3u8Path == second && MusicPlaylistFile.Entry.From(rows[1]).TryGetCue(out int number, out _) && number == 2,
            "a two-FILE sheet expands its playable source and persists the absent source as an exact track placeholder");

        string output = Path.Combine(directory, "export-partial.m3u8");
        await WriteExportAsync(db, id, output);
        var exported = MusicPlaylistFile.Parse(File.ReadAllText(output), output);
        Check(exported[1].Path == second && exported[1].Cue == rows[1].M3u8Cue,
            "export of a partially available sheet keeps the missing audio path and explicit track tag");
        CueFolderChecks.WriteWave(second, 144_000);
        var restored = (await service.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
        var after = await MembersAsync(db, id);
        Check(restored is { Status: M3u8ImportStatus.Updated, EntryCount: 2, UnavailableCount: 0 } &&
            after[0].Id == rows[0].Id && after[1].Id == rows[1].Id && after[1].RequestedMusicId > 0,
            "unchanged source pins the reappeared FILE at its original track occurrence");
    }

    private static async Task CheckDirectCueWholeRecoveredAsync(MusicDatabaseService service, string directory, bool cueFirst, bool wasPinned)
    {
        string scenario = $"cue-first-{cueFirst}-previously-pinned-{wasPinned}";
        string folder = Directory.CreateDirectory(Path.Combine(directory, scenario)).FullName;
        string wave = Path.Combine(folder, "image.wav");
        string cue = Path.Combine(folder, "disc.cue");
        string list = Path.Combine(folder, "whole-recovery.m3u8");
        WritePlaylist(list, cueFirst ? [cue, wave] : [wave, cue]);
        if (wasPinned) CueFolderChecks.WriteWave(wave, 144_000);

        var db = service.Connection;
        var initial = (await service.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
        int playlistId = (await ReadSourceAsync(db, list)).Version.PlaylistId;
        var oldRows = await MembersAsync(db, playlistId);
        int cuePosition = cueFirst ? 0 : 1;
        int wholePosition = 1 - cuePosition;
        int? oldWholePin = oldRows[wholePosition].RequestedMusicId;
        Check(initial.EntryCount == 2 && initial.UnavailableCount == (wasPinned ? 1 : 2) &&
            oldRows[cuePosition].RequestedMusicId is null && wasPinned == oldWholePin.HasValue,
            "fixture keeps both direct CUE and whole-file occurrences before recovery");
        if (oldWholePin is int oldMusicId)
        {
            File.Delete(wave);
            await db.ExecuteAsync("UPDATE Music SET IsMissing=1 WHERE Id=?", oldMusicId);
        }

        CueFolderChecks.WriteWave(wave, 144_000);
        CueFolderChecks.WriteSheet(cue, Path.GetFileName(wave), "First", "Second", "00:01:00");
        var restored = (await service.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
        var rows = await MembersAsync(db, playlistId);
        Check(restored is { Status: M3u8ImportStatus.Updated, EntryCount: 3, UnavailableCount: 0 },
            $"direct CUE and its whole file recover together ({scenario})");

        int restoredWholePosition = cueFirst ? 2 : 0;
        var fixedMusic = await service.GetMusicByPhysicalPathAsync(wave);
        var fixedTracks = rows.Select(row => fixedMusic.Single(music => music.Id == row.RequestedMusicId)).ToArray();
        int[] trackNumbers = cueFirst ? [1, 2, 0] : [0, 1, 2];
        Check(fixedTracks.Select(music => music.CueTrackNo).SequenceEqual(trackNumbers) &&
            rows[cuePosition].Id == oldRows[cuePosition].Id && rows[restoredWholePosition].Id == oldRows[wholePosition].Id &&
            fixedTracks[restoredWholePosition] is { IsCueContainer: false, IsMissing: false, IsDetached: false } &&
            (oldWholePin is null || rows[restoredWholePosition].RequestedMusicId == oldWholePin),
            $"restored CUE and whole-file relations retain order and requested version identity ({scenario})");

        var retry = (await service.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
        Check(retry is { Status: M3u8ImportStatus.Unchanged, EntryCount: 3, UnavailableCount: 0 } &&
            (await MembersAsync(db, playlistId)).Select(row => (row.Id, row.RequestedMusicId, row.Order))
                .SequenceEqual(rows.Select(row => (row.Id, row.RequestedMusicId, row.Order))),
            $"the next unchanged import retains the recovered relation IDs, pins and order ({scenario})");
    }

    private static async Task CheckDirectCueV17Async(string root)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "direct-v17")).FullName;
        string path = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        string existing = Path.Combine(directory, "old.cue");
        string existingAudio = Path.Combine(directory, "old.wav");
        string offline = Path.Combine(directory, "offline.cue");
        string offlineAudio = Path.Combine(directory, "offline.wav");
        string list = Path.Combine(directory, "v17-list.m3u8");
        CueFolderChecks.WriteWave(existingAudio, 96_000);
        CueFolderChecks.WriteSheet(existing, "old.wav", "Existing 1", "Existing 2", "00:01:00");
        WritePlaylist(list, offline);

        var previous = await OpenDirectCueFixtureAsync(path);
        int playlistId, existingId;
        string sourceHash;
        try
        {
            var initial = (await previous.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
            Check(initial is { EntryCount: 1, UnavailableCount: 1 }, "v17 fixture starts with an unresolved direct CUE row");
            var snapshot = await ReadSourceAsync(previous.Connection, list);
            playlistId = snapshot.Version.PlaylistId;
            sourceHash = snapshot.Version.FileHash;
            existingId = (await previous.ImportCueAsync(existing))[0].Id;
            await previous.Connection.ExecuteAsync("ALTER TABLE CueSource DROP COLUMN PreserveWholeVersion");
            await previous.Connection.ExecuteAsync("PRAGMA main.user_version=17");
        }
        finally
        {
            await previous.Connection.CloseAsync();
        }

        var backups = new List<string>();
        var upgraded = await LibraryDatabaseMigration.OpenAsync(null, directory, (db, upgrading) =>
        {
            Check(upgrading, "v17 direct CUE library enters the versioned upgrade");
            return CueLibrarySchema.InitializeAsync(db);
        }, backups.Add);
        try
        {
            Check(await upgraded.ExecuteScalarAsync<int>("PRAGMA main.user_version") == LibraryDatabaseMigration.CurrentVersion &&
                await upgraded.ExecuteScalarAsync<int>("SELECT PreserveWholeVersion FROM CueSource WHERE Path=?", existingAudio) == 0 &&
                (await ReadSourceAsync(upgraded, list)).Version.FileHash == sourceHash,
                "v18 upgrade leaves existing CUE mapping policy and M3U8 source fingerprint intact");
        }
        finally
        {
            await upgraded.CloseAsync();
        }

        using (var backup = new SQLiteConnection(backups.Single(), SQLiteOpenFlags.ReadOnly))
        {
            Check(backup.ExecuteScalar<int>("PRAGMA user_version") == 17 &&
                backup.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
                backup.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('CueSource') WHERE name='PreserveWholeVersion'") == 0 &&
                backup.Find<Music>(existingId).CueMappingActive,
                "the standalone v17 backup opens with its original CUE schema and active history");
        }

        var same = await LibraryDatabaseMigration.OpenAsync(null, directory, (db, upgrading) =>
        {
            Check(!upgrading, "v18 reopens in the same generation");
            return CueLibrarySchema.InitializeAsync(db);
        }, _ => throw new InvalidOperationException("Same-generation CUE library must not create another backup."));
        await same.CloseAsync();

        CueFolderChecks.WriteWave(offlineAudio, 144_000);
        CueFolderChecks.WriteSheet(offline, "offline.wav", "Reappeared 1", "Reappeared 2", "00:01:00");
        var reopened = new MusicDatabaseService(path);
        try
        {
            await reopened.Lyrics.InitializeAsync();
            reopened.Versions = new(reopened.Connection);
            await reopened.Versions.InitializeAsync();
            reopened.EnablePlaylistPublication();
            var recovered = (await reopened.ImportM3u8FilesAsync([list], UnexpectedConfirmation)).Single();
            Check(recovered is { Status: M3u8ImportStatus.Updated, EntryCount: 2, UnavailableCount: 0 } &&
                (await ReadSourceAsync(reopened.Connection, list)).Version.PlaylistId == playlistId &&
                (await reopened.FindCueTrackAsync(existing, 1))?.Id == existingId,
                "an unchanged v17 placeholder expands after the original CUE returns, retaining existing CUE identity");
        }
        finally
        {
            await reopened.Connection.CloseAsync();
        }
    }

    private static async Task CheckDirectCueChangeRaceAsync(MusicDatabaseService service, string directory, string list, int id)
    {
        var db = service.Connection;
        var before = await ReadSourceAsync(db, list);
        var initial = await MembersAsync(db, id);
        string wave = Path.Combine(directory, "slow-direct.wav");
        string cue = Path.Combine(directory, "after-confirmation.cue");
        CueFolderChecks.WriteWave(wave, 144_000);
        CueFolderChecks.WriteSheet(cue, Path.GetFileName(wave), "Deferred first", "Deferred second", "00:01:00");
        WritePlaylist(list, cue);

        var conflicted = (await service.ImportM3u8FilesAsync([list], async (_, _) =>
        {
            await db.ExecuteAsync("UPDATE PlayListMusic SET [Order]=[Order]+1 WHERE PlayListId=?", id);
            return true;
        })).Single();
        Check(conflicted is { Status: M3u8ImportStatus.Conflict, ConflictReason: M3u8ImportConflictReason.ChangedDuringImport } &&
            (await service.GetMusicByPhysicalPathAsync(wave)).Count == 0 &&
            (await ReadSourceAsync(db, list)).Version.FileHash == before.Version.FileHash,
            "a concurrent edit during confirmation prevents the direct CUE and playlist change from committing");

        ToolUtils.SlowFile = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ToolUtils.SlowFileEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var importing = service.ImportM3u8FilesAsync([list], (_, _) => Task.FromResult(true), cancellation.Token);
        bool readStarted = await Task.WhenAny(ToolUtils.SlowFileEntered.Task, Task.Delay(TimeSpan.FromSeconds(5))) ==
            ToolUtils.SlowFileEntered.Task;
        cancellation.Cancel();
        ToolUtils.SlowFile.TrySetResult();
        try
        {
            await importing;
            throw new InvalidOperationException("Direct CUE import unexpectedly completed after cancellation.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        Check(readStarted && (await service.GetMusicByPhysicalPathAsync(wave)).Count == 0 &&
            (await ReadSourceAsync(db, list)).Version.FileHash == before.Version.FileHash &&
            (await MembersAsync(db, id)).Select(row => (row.Id, row.Order))
                .SequenceEqual(initial.Select(row => (row.Id, row.Order + 1))),
            "cancellation while reading a confirmed direct CUE retains the intervening edit and makes no new library writes");
    }
}

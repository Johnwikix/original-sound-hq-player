using System.Text;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using Windows.Storage;

internal static partial class M3u8Regression
{
    private static async Task<int> CheckDirectCueExpansionAsync(string root)
    {
        string album = Directory.CreateDirectory(Path.Combine(root, "direct-cue")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(album, "second source")).FullName;
        string playlistDirectory = Directory.CreateDirectory(Path.Combine(root, "direct-list")).FullName;
        string exportDirectory = Directory.CreateDirectory(Path.Combine(root, "direct-export")).FullName;
        string firstFile = Path.Combine(album, "side-a.wav");
        string secondFile = Path.Combine(nested, "side-b.wav");
        string thirdFile = Path.Combine(album, "side-c.wav");
        CueFolderChecks.WriteWave(firstFile, 96_000);
        CueFolderChecks.WriteWave(secondFile, 120_000);
        CueFolderChecks.WriteWave(thirdFile, 144_000);

        string cue = Path.Combine(album, "Album.cue");
        File.WriteAllText(cue, """
            TITLE "Direct import"
            FILE "side-a.wav" WAVE
              TRACK 01 AUDIO
                TITLE "A1"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "A2"
                INDEX 01 00:01:00
            FILE "second source/side-b.wav" WAVE
              TRACK 03 AUDIO
                TITLE "B3"
                INDEX 01 00:00:25
            FILE "side-c.wav" WAVE
              TRACK 04 AUDIO
                TITLE "C4"
                INDEX 01 00:00:00
              TRACK 05 AUDIO
                TITLE "C5"
                INDEX 01 00:02:00
            """);
        string ordinary = Path.Combine(playlistDirectory, "ordinary.mp3");
        File.WriteAllText(ordinary, "ordinary");
        string list = Path.Combine(playlistDirectory, "mixed.m3u8");
        WritePlaylist(list, ordinary, Path.GetRelativePath(playlistDirectory, cue), ordinary,
            "#OSP-CUE:2|Album.cue", firstFile, cue, ordinary);
        string repeated = Path.Combine(playlistDirectory, "repeat.m3u8");
        WritePlaylist(repeated, cue, cue);

        ToolUtils.ScanCueSources = true;
        var service = await OpenDirectCueFixtureAsync(Path.Combine(root, "direct-cue.db"));
        var db = service.Connection;
        try
        {
            int reads = ToolUtils.Reads;
            var imported = await service.ImportM3u8FilesAsync([list, repeated], UnexpectedConfirmation);
            Check(imported[0] is { Status: M3u8ImportStatus.Imported, EntryCount: 14, UnavailableCount: 0 } &&
                imported[1] is { Status: M3u8ImportStatus.Imported, EntryCount: 10, UnavailableCount: 0 },
                "direct local CUE paths expand between ordinary rows, including repeated relative and absolute occurrences");
            int batchReads = ToolUtils.Reads - reads;
            Check(service.PlaylistPublication.PlaylistRefreshes == 1,
                "multiple imported direct CUE playlists publish to the UI together");
            int playlistId = (await ReadSourceAsync(db, list)).Version.PlaylistId;
            var rows = await MembersAsync(db, playlistId);
            var allTracks = await service.GetMusicListAsync();
            var tracks = rows.Select(row => allTracks.Single(track => track.Id == row.RequestedMusicId)).ToArray();
            int[] numbers = [0, 1, 2, 3, 4, 5, 0, 2, 1, 2, 3, 4, 5, 0];
            Check(tracks.Select(track => track.CueTrackNo).SequenceEqual(numbers) &&
                rows.Select(row => row.Id).Distinct().Count() == 14 &&
                tracks[2].Id == tracks[7].Id && tracks[2].Id == tracks[9].Id,
                "multi-FILE declarations retain source order and the legacy explicit marker adds exactly one pinned track");
            var positions = tracks.Skip(1).Take(5).Select(track => (
                track.Path, track.StartSample, track.EndSample, track.SampleRate));
            Check(positions.SequenceEqual([
                (firstFile, 0L, 48_000L, 48_000), (firstFile, 48_000L, 96_000L, 48_000),
                (secondFile, 16_000L, 120_000L, 48_000),
                (thirdFile, 0L, 96_000L, 48_000), (thirdFile, 96_000L, 144_000L, 48_000)]) &&
                tracks.Skip(1).Take(5).All(track => track.CueMappingActive && track.CuePath == cue),
                "each fixed version holds its physical source and exact CUE sample range");

            await db.ExecuteAsync("UPDATE Music SET Title='Existing user title' WHERE Id=?", tracks[3].Id);
            string activeList = Path.Combine(playlistDirectory, "active.m3u8");
            WritePlaylist(activeList, cue);
            var active = (await service.ImportM3u8FilesAsync([activeList], UnexpectedConfirmation)).Single();
            var activeRows = await MembersAsync(db, (await ReadSourceAsync(db, activeList)).Version.PlaylistId);
            Check(active.UnavailableCount == 0 &&
                activeRows.Select(row => row.MusicId).SequenceEqual(tracks.Skip(1).Take(5).Select(track => track.Id)) &&
                (await db.GetAsync<Music>(tracks[3].Id)).Title == "Existing user title",
                "an existing active CUE mapping keeps all track identities and user metadata");

            string output = Path.Combine(exportDirectory, "mixed.m3u8");
            string decoyCue = Path.Combine(exportDirectory, "Album.cue");
            CueFolderChecks.WriteWave(Path.Combine(exportDirectory, "side-a.wav"), 144_000);
            CueFolderChecks.WriteSheet(decoyCue, "side-a.wav", "wrong disc", "wrong disc", "00:01:00");
            await WriteExportAsync(db, playlistId, output);
            var emptyDestination = await OpenDirectCueFixtureAsync(Path.Combine(root, "direct-export.db"));
            try
            {
                var roundTrip = (await emptyDestination.ImportM3u8FilesAsync([output], UnexpectedConfirmation)).Single();
                var restored = await MembersAsync(emptyDestination.Connection,
                    (await ReadSourceAsync(emptyDestination.Connection, output)).Version.PlaylistId);
                var restoredMusic = await emptyDestination.GetMusicListAsync();
                var roundTripTracks = restored.Select(row => restoredMusic.Single(track => track.Id == row.RequestedMusicId)).ToArray();
                Check(roundTrip is { EntryCount: 14, UnavailableCount: 0 } && roundTripTracks.Select(track =>
                    (track.Path, track.CuePath, track.CueTrackNo, track.StartSample, track.EndSample, track.SampleRate)).SequenceEqual(
                    tracks.Select(track => (track.Path, track.CuePath, track.CueTrackNo, track.StartSample, track.EndSample, track.SampleRate))),
                    "export round-trip into a fresh library keeps all ranges, including nested FILE beside a same-named decoy");
            }
            finally
            {
                await emptyDestination.Connection.CloseAsync();
            }

            await CheckDirectCueWholeProtectionAsync(service, root, split: true);
            await CheckDirectCueWholeProtectionAsync(service, root, split: false);
            await CheckOrdinaryCueScanRecoveryAsync(service, root);
            return batchReads;
        }
        finally
        {
            await db.CloseAsync();
        }
    }

    private static async Task CheckDirectCueWholeProtectionAsync(MusicDatabaseService service, string root, bool split)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, split ? "direct-whole-split" : "direct-whole-single")).FullName;
        string wave = Path.Combine(directory, "whole.wav");
        CueFolderChecks.WriteWave(wave, 144_000);
        await service.CheckFolderBeforeAdd(new StorageFolder(directory));
        var whole = (await service.GetMusicByPhysicalPathAsync(wave)).Single();
        var db = service.Connection;
        var manual = new PlayList { Name = "Whole file playlist" };
        await db.InsertAsync(manual);
        await db.InsertAsync(new PlayListMusic { PlayListId = manual.Id, MusicId = whole.Id, RequestedMusicId = whole.Id, Order = 1 });

        string cue = Path.Combine(directory, "Whole.cue");
        if (split)
            CueFolderChecks.WriteSheet(cue, Path.GetFileName(wave), "Split 1", "Split 2", "00:01:00");
        else
            File.WriteAllText(cue, "FILE \"whole.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00\n");
        int trackCount = split ? 2 : 1;
        string source = Path.Combine(directory, "whole.m3u8");
        WritePlaylist(source, wave, cue);
        var imported = (await service.ImportM3u8FilesAsync([source], UnexpectedConfirmation)).Single();
        var playlist = await MembersAsync(db, (await ReadSourceAsync(db, source)).Version.PlaylistId);
        Check(imported.EntryCount == trackCount + 1 && imported.UnavailableCount == 0 && playlist[0].RequestedMusicId == whole.Id &&
            (await service.GetMusicByPhysicalPathAsync(wave)).Count == trackCount + 1,
            $"direct CUE adds fixed ranges alongside a previously imported whole-file version (tracks: {trackCount})");
        var idBeforeRescan = playlist.Select(row => row.RequestedMusicId).ToArray();
        await service.ScanChangedFolderAsync(directory);
        var retainedWhole = await db.GetAsync<Music>(whole.Id);
        var retainedChildren = (await service.GetMusicByPhysicalPathAsync(wave)).Where(track => track.IsCueTrack).ToArray();
        Check(retainedWhole is { IsCueTrack: false, IsCueContainer: false, IsMissing: false, IsDetached: false } &&
            (await MembersAsync(db, manual.Id)).Single().RequestedMusicId == whole.Id &&
            retainedChildren.All(track => track.CueMappingActive) && retainedChildren.Select(track => (int?)track.Id).ToHashSet().SetEquals(idBeforeRescan.Skip(1)),
            $"normal rescan preserves the whole file and playlist pin (fixed CUE tracks: {trackCount})");

        File.Delete(wave);
        await service.ScanChangedFolderAsync(directory);
        var missingWhole = await db.GetAsync<Music>(whole.Id);
        var missingChildren = (await service.GetMusicByPhysicalPathAsync(wave)).Where(track => track.IsCueTrack).ToArray();
        Check(missingWhole.IsMissing && missingChildren.Length == trackCount && missingChildren.All(track => track.IsMissing),
            $"regular scan marks both the whole file and its coexisting CUE ranges missing (tracks: {trackCount})");

        CueFolderChecks.WriteWave(wave, 144_000);
        File.SetLastWriteTimeUtc(wave, DateTime.UtcNow.AddMinutes(-5));
        await service.ScanChangedFolderAsync(directory);
        var restored = await db.GetAsync<Music>(whole.Id);
        var restoredChildren = (await service.GetMusicByPhysicalPathAsync(wave)).Where(track => track.IsCueTrack).ToArray();
        var fixedMembers = await MembersAsync(db, (await ReadSourceAsync(db, source)).Version.PlaylistId);
        Check(restored is { IsCueTrack: false, IsCueContainer: false, IsMissing: false, IsDetached: false } &&
            restored.UpdateTime == File.GetLastWriteTime(wave) &&
            (await MembersAsync(db, manual.Id)).Single().RequestedMusicId == whole.Id &&
            fixedMembers.Select(row => row.RequestedMusicId).SequenceEqual(idBeforeRescan) &&
            restoredChildren.All(track => track is { CueMappingActive: true, IsMissing: false, IsDetached: false }) &&
            restoredChildren.Select(track => (int?)track.Id).ToHashSet().SetEquals(idBeforeRescan.Skip(1)),
            $"regular scan restores metadata and the same playable whole-file and CUE pins (tracks: {trackCount})");
    }

    private static async Task CheckOrdinaryCueScanRecoveryAsync(MusicDatabaseService service, string root)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "ordinary-cue-scan")).FullName;
        string wave = Path.Combine(directory, "whole.wav");
        string cue = Path.Combine(directory, "Normal.cue");
        CueFolderChecks.WriteWave(wave, 144_000);
        await service.CheckFolderBeforeAdd(new StorageFolder(directory));
        int originalId = (await service.GetMusicByPhysicalPathAsync(wave)).Single().Id;
        CueFolderChecks.WriteSheet(cue, Path.GetFileName(wave), "First", "Second", "00:01:00");
        await service.ScanChangedFolderAsync(directory);
        var beforeDeletion = (await service.GetMusicByPhysicalPathAsync(wave)).Where(track => track.CueMappingActive)
            .Select(track => track.Id).ToHashSet();
        Check(beforeDeletion.Count == 2 && (await service.Connection.GetAsync<Music>(originalId)).IsCueContainer,
            "a normally scanned multi-track CUE still hides the prior physical container");
        File.Delete(wave);
        await service.ScanChangedFolderAsync(directory);
        CueFolderChecks.WriteWave(wave, 144_000);
        await service.ScanChangedFolderAsync(directory);
        var tracks = await service.GetMusicByPhysicalPathAsync(wave);
        Check(tracks.Single(track => track.Id == originalId).IsCueContainer &&
            tracks.Where(track => track is { CueMappingActive: true, IsMissing: false, IsDetached: false })
                .Select(track => track.Id).ToHashSet().SetEquals(beforeDeletion) &&
            tracks.All(track => track.IsCueTrack || track.IsCueContainer || track.IsMissing || track.IsDetached),
            "ordinary CUE recovery restores the same ranges without introducing a new playable whole-file version");
    }

    private static async Task<MusicDatabaseService> OpenDirectCueFixtureAsync(string path)
    {
        var service = new MusicDatabaseService(path);
        await service.InitializeAsync();
        await InitializePlaylistsAsync(service.Connection);
        service.Versions = new(service.Connection);
        await service.Versions.InitializeAsync();
        service.EnablePlaylistPublication();
        return service;
    }

    private static void WritePlaylist(string file, params string[] entries) =>
        File.WriteAllText(file, "#EXTM3U\n" + string.Join('\n', entries) + "\n");

    private static async Task WriteExportAsync(SQLiteAsyncConnection db, int playlistId, string path)
    {
        var export = new StringBuilder().AppendLine("#EXTM3U");
        foreach (var row in await MembersAsync(db, playlistId))
        {
            var music = row.RequestedMusicId is int id ? await db.FindAsync<Music>(id) : null;
            MusicPlaylistFile.WriteEntry(export, new PlayListMusicItem
            {
                M3u8Relation = row, Music = music ?? new(), IsUnavailable = music is null
            });
        }
        File.WriteAllText(path, export.ToString());
    }
}

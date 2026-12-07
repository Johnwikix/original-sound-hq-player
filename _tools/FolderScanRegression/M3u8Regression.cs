using System.Text;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using Windows.Storage;

internal static partial class M3u8Regression
{
    internal static async Task RunAsync()
    {
        var fixture = Directory.CreateTempSubdirectory("m3u8-regression-");
        try
        {
            await CheckMigrationAsync(fixture.FullName);
            await CheckImportAsync(fixture.FullName);
            int batchReads = await CheckDirectCueExpansionAsync(fixture.FullName);
            await CheckDirectCueRecoveryAsync(fixture.FullName);
            await CheckDirectCueV17Async(fixture.FullName);
            await CheckExplicitCueRangesAsync(fixture.FullName, alreadyIndexed: false);
            await CheckExplicitCueRangesAsync(fixture.FullName, alreadyIndexed: true);
            await CheckRemoteCacheAsync(fixture.FullName);
            Check(batchReads == 4,
                $"three distinct audio sources and one ordinary file are read once across the batch (observed {batchReads} reads)");
        }
        finally
        {
            SQLiteAsyncConnection.ResetPool();
            fixture.Delete(recursive: true);
        }
    }

    private static async Task CheckImportAsync(string root)
    {
        var service = new MusicDatabaseService(Path.Combine(root, "m3u8.db"));
        await service.InitializeAsync();
        var db = service.Connection;
        try
        {
            await InitializePlaylistsAsync(db);
            service.Versions = new(db);
            await service.Versions.InitializeAsync();
            service.EnablePlaylistPublication();
            var publication = service.PlaylistPublication;

            string importDir = Directory.CreateDirectory(Path.Combine(root, "playlists")).FullName;
            string otherDir = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
            string scanDir = Directory.CreateDirectory(Path.Combine(root, "scan")).FullName;
            string knownDir = Directory.CreateDirectory(Path.Combine(root, "known")).FullName;
            string newDir = Directory.CreateDirectory(Path.Combine(root, "new")).FullName;
            string missingDir = Directory.CreateDirectory(Path.Combine(root, "missing")).FullName;
            string knownPath = Path.Combine(knownDir, "同名.mp3");
            string newPath = Path.Combine(newDir, "同名.mp3");
            string missingPath = Path.Combine(missingDir, "同名.mp3");
            File.WriteAllText(knownPath, "already scanned");
            File.WriteAllText(newPath, "outside scan");
            await service.CheckFolderBeforeAdd(new StorageFolder(knownDir));
            var known = (await service.GetMusicListAsync()).Single();
            var manual = new PlayList { Name = "mix" };
            await db.InsertAsync(manual);
            await db.InsertAsync(new PlayListMusic { PlayListId = manual.Id, MusicId = known.Id, SongId = known.SongId, Order = 5 });

            string first = Path.Combine(importDir, "mix.m3u8");
            string second = Path.Combine(otherDir, "mix.m3u8");
            string bad = Path.Combine(importDir, "invalid.m3u8");
            string winUnc = @"\\offline-fixture.invalid\share\track.flac";
            string missingCue = Path.Combine(missingDir, "image.wav");
            File.WriteAllText(first, $$"""
                #EXTM3U
                #EXTINF:2,Exact known
                {{Path.GetRelativePath(importDir, knownPath)}}
                {{newPath}}
                {{Path.GetRelativePath(importDir, knownPath)}}
                #EXTINF:1,Offline CUE title
                #OSP-CUE:3|image.cue
                #EXTVLCOPT:start-time=2
                #EXTVLCOPT:stop-time=3
                {{missingCue}}
                {{Path.GetRelativePath(importDir, missingPath)}}
                """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(second, $"#EXTM3U\n{newPath}\n");
            File.WriteAllText(bad, "not a playlist");
            int readCount = ToolUtils.Reads;
            var results = await service.ImportM3u8FilesAsync([first, bad, second], UnexpectedConfirmation);
            Check(results.Select(result => result.Status).SequenceEqual([M3u8ImportStatus.Imported, M3u8ImportStatus.Failed, M3u8ImportStatus.Imported]),
                "batch isolates a bad file and preserves per-source results");
            Check(ToolUtils.Reads == readCount + 1 && publication.PlaylistRefreshes == 1 && publication.AllPlayList.Count == 3,
                "batch reads each missing supported file once and refreshes the playlist UI once");

            var firstSource = await ReadSourceAsync(db, first);
            var secondSource = await ReadSourceAsync(db, second);
            int firstId = firstSource.Version.PlaylistId;
            int secondId = secondSource.Version.PlaylistId;
            Check(firstId != secondId && firstId != manual.Id && secondId != manual.Id,
                "same-name playlist files and a manual playlist retain independent identities");
            var imported = await MembersAsync(db, firstId);
            var secondRows = await MembersAsync(db, secondId);
            var newlyIndexed = (await service.GetMusicListAsync()).Single(track => track.Path == newPath);
            Check(imported.Select(row => row.Id).Distinct().Count() == 5 &&
                imported.Select(row => row.RequestedMusicId).SequenceEqual([known.Id, newlyIndexed.Id, known.Id, null, null]) &&
                secondRows.Single().RequestedMusicId == newlyIndexed.Id &&
                results[0].EntryCount == 5 && results[0].UnavailableCount == 2,
                "import preserves occurrences, row order, exact version pins and two offline rows");
            Check(imported[4].MusicId == 0 && imported[4].M3u8Path == missingPath &&
                (await MembersAsync(db, manual.Id)).Single().RequestedMusicId is null,
                "same-name missing files stay offline and manual membership follows song version policy");
            Check((await service.GetFolders()).Count(folder => folder.IsExternalImport) == 1 &&
                (await service.Lyrics.GetAsync(newlyIndexed.Id)).Document.Original.Content.Contains("lyrics"),
                "new file enters external imports with scan metadata and lyrics");

            var uncEntry = MusicPlaylistFile.Parse($"#EXTM3U\n{winUnc}\n", first).Single();
            Check(uncEntry.Path == winUnc, "UNC path remains fully qualified");
            var exported = new StringBuilder().AppendLine("#EXTM3U");
            foreach (var row in imported)
            {
                var music = await db.FindAsync<Music>(row.MusicId);
                MusicPlaylistFile.WriteEntry(exported, new PlayListMusicItem
                {
                    M3u8Relation = row, Music = music ?? new(), IsUnavailable = music is null
                });
            }
            string destination = Path.Combine(otherDir, "export.m3u8");
            File.WriteAllText(destination, exported.ToString());
            var reopened = MusicPlaylistFile.Parse(File.ReadAllText(destination), destination);
            Check(reopened.Select(row => row.Path).SequenceEqual([knownPath, newPath, knownPath, missingCue, missingPath]) &&
                reopened[3] == MusicPlaylistFile.Entry.From(imported[3]) &&
                MusicPlaylistFile.DisplayTitle(reopened[3]) == "Offline CUE title",
                "export round-trips offline paths and the original CUE directives, including duplicate occurrences");

            await db.ExecuteAsync("DELETE FROM PlayListMusic WHERE Id=?", imported[0].Id);
            await db.ExecuteAsync("UPDATE PlayListMusic SET [Order]=9 WHERE Id=?", imported[4].Id);
            File.WriteAllText(missingPath, "now available");
            var healed = (await service.ImportM3u8FilesAsync([first], UnexpectedConfirmation)).Single();
            var afterHeal = await MembersAsync(db, firstId);
            Check(healed.Status == M3u8ImportStatus.Updated && healed.UnavailableCount == 1 &&
                afterHeal[0].Id == imported[4].Id && afterHeal[0].Order == 9 && afterHeal[0].MusicId > 0 &&
                afterHeal[0].RequestedMusicId == afterHeal[0].MusicId && afterHeal.All(row => row.Id != imported[0].Id),
                "unchanged source heals a reappeared file in place while preserving local removal and order");
            int refreshes = publication.PlaylistRefreshes;
            var unchanged = (await service.ImportM3u8FilesAsync([first], UnexpectedConfirmation)).Single();
            Check(unchanged.Status == M3u8ImportStatus.Unchanged && publication.PlaylistRefreshes == refreshes,
                "still-offline rows retain membership and unchanged reimports skip publication");

            File.WriteAllText(first, $"#EXTM3U\n{newPath}\n{newPath}\n");
            int confirmations = 0;
            Task<bool> Confirm(M3u8ImportConflict conflict, CancellationToken _)
            {
                confirmations++;
                Check(conflict.SourcePath == first && conflict.PlaylistName == "mix" && conflict.HasLocalChanges,
                    "changed source identifies the imported playlist and later manual changes");
                return Task.FromResult(confirmations > 1);
            }
            var declined = (await service.ImportM3u8FilesAsync([first], Confirm)).Single();
            Check(declined.Status == M3u8ImportStatus.Declined &&
                (await MembersAsync(db, firstId)).Select(row => row.Id).SequenceEqual(afterHeal.Select(row => row.Id)),
                "rejecting an update preserves every old row");
            var updated = (await service.ImportM3u8FilesAsync([first], Confirm)).Single();
            Check(updated.Status == M3u8ImportStatus.Updated && updated.EntryCount == 2 &&
                (await MembersAsync(db, firstId)).All(row => row.RequestedMusicId == newlyIndexed.Id) &&
                (await ReadSourceAsync(db, first)).Version.PlaylistId == firstId,
                "confirmed update replaces the original playlist once with the new occurrences");

            File.WriteAllText(Path.Combine(scanDir, "folder-scan.mp3"), "scan audio");
            File.WriteAllText(Path.Combine(scanDir, "ignored.m3u8"), $"#EXTM3U\n{knownPath}\n");
            int count = await db.Table<PlayList>().CountAsync();
            await service.CheckFolderBeforeAdd(new StorageFolder(scanDir));
            Check(await db.Table<PlayList>().CountAsync() == count &&
                (await service.GetMusicListAsync()).Any(track => Path.GetFileName(track.Path) == "folder-scan.mp3"),
                "normal folder scan loads audio without importing neighboring M3U8 files");

            await CheckTransactionalFailuresAsync(service, db, first, firstId, knownPath, newlyIndexed.Id);
            await CheckPublicationFailureAsync(service, db, importDir, knownPath);
            await CheckCueAsync(service, db, root);
            await CheckDistinctWhitespacePathsAsync(service, db, root);
        }
        finally
        {
            await db.CloseAsync();
        }
    }

    private static async Task CheckPublicationFailureAsync(MusicDatabaseService service, SQLiteAsyncConnection db,
        string directory, string trackPath)
    {
        string file = Path.Combine(directory, "dispatch-failure.m3u8");
        File.WriteAllText(file, $"#EXTM3U\n{trackPath}\n");
        const string failure = "Injected library dispatch rejection";
        WinUIMusicPlayer.App.MainWindow.DispatcherQueue.BeforeNextEnqueue = () => throw new IOException(failure);
        try
        {
            await service.ImportM3u8FilesAsync([file], UnexpectedConfirmation);
            throw new InvalidOperationException("Expected the committed import's UI dispatch to fail.");
        }
        catch (IOException ex) when (ex.Message == failure) { }
        int playlist = (await ReadSourceAsync(db, file)).Version.PlaylistId;
        Check(service.PlaylistPublication.AllPlayList.All(row => row.Id != playlist) &&
            (await MembersAsync(db, playlist)).Count == 1, "failed dispatch leaves the committed playlist available for retry");

        var retry = (await service.ImportM3u8FilesAsync([file], UnexpectedConfirmation)).Single();
        Check(retry.Status == M3u8ImportStatus.Unchanged &&
            service.PlaylistPublication.AllPlayList.Any(row => row.Id == playlist) &&
            AppData.AllPlayListMusics.Any(row => row.PlayListId == playlist),
            "retry of unchanged input restores the committed playlist header and entry after a failed dispatch");
    }

    private static async Task CheckDistinctWhitespacePathsAsync(MusicDatabaseService service, SQLiteAsyncConnection db, string root)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "whitespace")).FullName;
        string spaced = Path.Combine(dir, " track.mp3");
        string plain = Path.Combine(dir, "track.mp3");
        File.WriteAllText(spaced, "first");
        File.WriteAllText(plain, "second");
        string file = Path.Combine(dir, "exact.m3u8");
        File.WriteAllText(file, "#EXTM3U\n track.mp3\ntrack.mp3\n");
        var imported = (await service.ImportM3u8FilesAsync([file], UnexpectedConfirmation)).Single();
        var rows = await MembersAsync(db, (await ReadSourceAsync(db, file)).Version.PlaylistId);
        Check(imported.Status == M3u8ImportStatus.Imported && imported.UnavailableCount == 0 &&
            rows.Select(row => row.M3u8Path).SequenceEqual([spaced, plain]) &&
            rows.All(row => row.RequestedMusicId is > 0) && rows[0].RequestedMusicId != rows[1].RequestedMusicId,
            "leading whitespace in a filename distinguishes it from the unspaced version");
    }

    private static Task<bool> UnexpectedConfirmation(M3u8ImportConflict conflict, CancellationToken _)
        => throw new InvalidOperationException("Unexpected confirmation for " + conflict.SourcePath);

    private static async Task<M3u8ImportStore.Snapshot> ReadSourceAsync(SQLiteAsyncConnection db, string path) =>
        await M3u8ImportStore.ReadAsync(db, MusicPlaylistFile.NormalizeSourcePath(path).ToUpperInvariant())
        ?? throw new InvalidOperationException("Missing imported source: " + path);

    private static Task<List<PlayListMusic>> MembersAsync(SQLiteAsyncConnection db, int id) =>
        db.QueryAsync<PlayListMusic>("SELECT * FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id", id);

    private static async Task InitializePlaylistsAsync(SQLiteAsyncConnection db)
    {
        await db.CreateTableAsync<PlayList>();
        await db.CreateTableAsync<PlayListMusic>();
        await RemoteSyncStore.CreateFixtureTablesAsync(db);
        await M3u8ImportStore.InitializeAsync(db);
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
}

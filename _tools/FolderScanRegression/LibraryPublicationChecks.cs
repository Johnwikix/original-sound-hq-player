using System.Diagnostics;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.State;

internal static class LibraryPublicationChecks
{
    private sealed class QueryPlan
    {
        public string Detail { get; set; } = "";
    }

    internal static async Task<object> MeasureGateReadsAsync(SQLiteAsyncConnection database, int[] trackIds)
    {
        await database.CloseAsync();
        var startup = await LibraryStorageGate.MeasureAsync(ReadSnapshotAsync);
        var warmSnapshot = await LibraryStorageGate.SampleAsync(ReadSnapshotAsync);
        var oneTrack = await LibraryStorageGate.SampleAsync(() => ReadDeltaAsync(1), () => ChangeTracksAsync(1));
        const int smallBatch = 16;
        var batch = await LibraryStorageGate.SampleAsync(() => ReadDeltaAsync(smallBatch), () => ChangeTracksAsync(smallBatch));
        Check(oneTrack.MedianManagedBytes < warmSnapshot.MedianManagedBytes / 2 && batch.MedianManagedBytes < warmSnapshot.MedianManagedBytes / 2,
            "both small deltas allocate less than half of a full projection on the same library");

        List<string> statements = [];
        var native = database.GetConnection();
        native.Tracer = statements.Add;
        native.Trace = true;
        string deltaSelect;
        try
        {
            await ReadSnapshotAsync();
            await ChangeTracksAsync(smallBatch);
            await ReadDeltaAsync(smallBatch);
            var projections = statements.Where(sql => sql.Contains("FROM Music WHERE IsDetached", StringComparison.OrdinalIgnoreCase) ||
                sql.Contains("CROSS JOIN Music AS m", StringComparison.OrdinalIgnoreCase) && sql.Contains("SELECT m.", StringComparison.OrdinalIgnoreCase)).ToArray();
            Check(projections.Length == 2 && projections.All(sql => !sql.Contains("SELECT *", StringComparison.OrdinalIgnoreCase) &&
                !sql.Contains("LocalLocatorKey", StringComparison.OrdinalIgnoreCase) && !sql.Contains("CueLocatorKey", StringComparison.OrdinalIgnoreCase)),
                "library reads omit persistent locator columns");
            string deltaStatement = projections.Single(sql => sql.Contains("LibraryChangedMusic", StringComparison.OrdinalIgnoreCase));
            deltaSelect = deltaStatement[deltaStatement.IndexOf("SELECT ", StringComparison.OrdinalIgnoreCase)..];
        }
        finally
        {
            native.Trace = false;
            native.Tracer = null;
        }

        var plan = (await database.QueryAsync<QueryPlan>("EXPLAIN QUERY PLAN " + deltaSelect)).Select(step => step.Detail).ToArray();
        Check(plan.Any(step => step.Contains("SEARCH m USING INTEGER PRIMARY KEY", StringComparison.OrdinalIgnoreCase)),
            "delta plan seeks into Music by its primary key");
        return new { Rows = trackIds.Length, Startup = startup, WarmSnapshot = warmSnapshot, OneTrack = oneTrack, SmallBatch = batch, SmallBatchRows = smallBatch, DeltaQueryPlan = plan };

        async Task ReadSnapshotAsync()
        {
            var snapshot = await LibraryChanges.ReadSnapshotAsync(database, includePlaylists: true);
            Check(snapshot.Music.Count == trackIds.Length && snapshot.Entries.Count == 1 && snapshot.Playlists?.Count == 1,
                "startup projection returns the complete library and its playlist");
        }

        Task ChangeTracksAsync(int count) => database.ExecuteAsync($"UPDATE Music SET PlayCount=PlayCount+1 WHERE Id IN ({string.Join(',', trackIds.Take(count))})");

        async Task ReadDeltaAsync(int count)
        {
            var delta = await LibraryChanges.ReadAsync(database);
            Check(delta is not null && delta.TrackIds.Count == count && delta.Tracks.Count == count &&
                delta.EntryIds.Count == 0 && delta.TrackIds.Order().SequenceEqual(trackIds.Take(count)), "delta returns exactly the committed IDs");
        }
    }

    internal static async Task RunAsync(string fixture)
    {
        string path = Path.Combine(fixture, "publication.db");
        var database = new SQLiteAsyncConnection(path);
        try
        {
            await database.CreateTableAsync<Music>();
            await database.CreateTableAsync<PlayListMusic>();
            await database.ExecuteAsync(LocalFolderQuery.CreateIndexSql);
            await new SongVersionStore(database).InitializeAsync();
            await CheckPublicationAsync(database);
            await CheckDirectoriesAsync(database);
        }
        finally { await database.CloseAsync(); }
        Console.WriteLine("PASS: transaction-scoped library changes, shared state, ordered playlist entries, other connection and reconnect, indexed Windows folder boundaries.");
    }

    private static async Task CheckPublicationAsync(SQLiteAsyncConnection database)
    {
        Check(await LibraryChanges.ReadAsync(database) is null, "an unloaded library requires a snapshot");
        Music first = new() { Path = @"D:\first.mp3", Title = "First" };
        Music second = new() { Path = @"D:\second.mp3", Title = "Second" };
        Music unchanged = new() { Path = @"D:\unchanged.mp3", Title = "Unchanged" };
        PlayListMusic kept = new() { PlayListId = 7, Order = 3 };
        PlayListMusic removed = new() { PlayListId = 7, Order = 8 };
        await database.RunInTransactionAsync(db =>
        {
            foreach (var row in new[] { first, second, unchanged })
            {
                db.Insert(row);
                SongVersionStore.AttachInTransaction(db, row);
            }
            kept.MusicId = first.Id;
            kept.SongId = first.SongId;
            removed.MusicId = second.Id;
            removed.SongId = second.SongId;
            db.Insert(kept);
            db.Insert(removed);
        });
        var library = await LibraryChanges.ReadSnapshotAsync(database);
        Check(library.Music.Count == 3 && library.Entries.Count == 2, "snapshot contains committed initial data");
        var empty = await LibraryChanges.ReadAsync(database);
        Check(empty is { TrackIds.Count: 0, EntryIds.Count: 0 }, "snapshot acknowledges earlier changes");

        try
        {
            await database.RunInTransactionAsync(db =>
            {
                db.Execute("UPDATE Music SET Title='Rolled back' WHERE Id=?", unchanged.Id);
                db.Delete(kept);
                throw new OperationCanceledException();
            });
            throw new InvalidOperationException("Expected cancellation from the transaction.");
        }
        catch (OperationCanceledException) { }
        Check(await LibraryChanges.ReadAsync(database) is { TrackIds.Count: 0, EntryIds.Count: 0 },
            "transaction rollback also rolls back recorded changes");

        await database.RunInTransactionAsync(db =>
        {
            db.Execute("UPDATE Music SET SongId=?,Title='Edited' WHERE Id=?", first.SongId, second.Id);
            db.Execute("UPDATE Song SET IsFavorite=1,FavoriteOrder=11,PreferredMusicId=? WHERE Id=?", second.Id, first.SongId);
            db.Insert(new VersionLyricsOverrideRecord { MusicId = second.Id, Lyrics = "[00:00]test" });
            db.Execute("UPDATE PlayListMusic SET SongId=?, [Order]=2 WHERE Id=?", first.SongId, kept.Id);
            db.Delete(removed);
        });
        var delta = await LibraryChanges.ReadAsync(database) ?? throw new InvalidOperationException("Missing delta.");
        Check(delta.TrackIds.ToHashSet().SetEquals([first.Id, second.Id]) && delta.Tracks.Count == 2 &&
            delta.Tracks.All(track => track.SongId == first.SongId && track.IsFavorite &&
                track.Order == 11 && track.SongPreferredMusicId == second.Id) &&
            delta.Tracks.Single(track => track.Id == second.Id) is { Title: "Edited", HasVersionLyrics: true },
            "ownership changes decorate both the edited file and the existing target group's file");
        Check(delta.EntryIds.ToHashSet().SetEquals([kept.Id, removed.Id]) && delta.Entries.Single() is { Order: 2 },
            "updated order and deleted mappings are represented by the same committed delta");

        var unaffected = library.Music.Single(row => row.Id == unchanged.Id);
        LibraryState.ApplyChangedRows(library.Music, delta.TrackIds, delta.Tracks, static row => row.Id);
        LibraryState.ApplyChangedRows(library.Entries, delta.EntryIds, delta.Entries, static row => row.Id);
        Check(ReferenceEquals(library.Music.Single(row => row.Id == unchanged.Id), unaffected) &&
            library.Music.Count == 3 && library.Entries.Single().Order == 2,
            "published changes leave unrelated live rows in place and apply entry order and deletion");

        await database.ExecuteAsync("UPDATE Music SET IsDetached=1 WHERE Id=?", second.Id);
        var next = await LibraryChanges.ReadAsync(database);
        Check(next is { Tracks.Count: 0, EntryIds.Count: 0 } && next.TrackIds.SequenceEqual([second.Id]),
            "a commit after the read remains pending and a detach removes the visible row");

        using (var writer = new SQLiteConnection(database.DatabasePath))
            writer.Execute("UPDATE Music SET Title='Outside' WHERE Id=?", unchanged.Id);
        Check(await LibraryChanges.ReadAsync(database) is null, "a write outside the tracked connection requires a fresh snapshot");
        Check((await LibraryChanges.ReadSnapshotAsync(database)).Music.Any(row => row.Title == "Outside"),
            "the fallback snapshot includes externally committed data");
        await database.CloseAsync();
        Check(await LibraryChanges.ReadAsync(database) is null, "closing the SQLite pool invalidates connection-local triggers");
        await LibraryChanges.ReadSnapshotAsync(database);
        await database.ExecuteAsync("UPDATE Music SET Title='After reconnect' WHERE Id=?", unchanged.Id);
        Check((await LibraryChanges.ReadAsync(database))?.Tracks.Single().Title == "After reconnect",
            "reinitialization on the new connection restores change tracking");
    }

    private static async Task CheckDirectoriesAsync(SQLiteAsyncConnection database)
    {
        var folders = new[]
        {
            (@"D:\", "root", 0), (@"d:/Music%_['", "literal", 0),
            (@"D:\MUSIC%_['\Child", "child", 0), (@"D:\Music%_['sibling", "sibling", 0),
            (@"D:\MUSIC%_['", "foreign", 17), (@"\\Server\Share\", "unc-root", 0),
            (@"//server/share/Child", "unc-child", 0), (@"\\Server\Shares", "unc-sibling", 0),
            ("D:\\musicz\u00C9dition", "unicode", 0), ("D:\\MUSICZ\u00C9DITION\\Disk", "unicode-child", 0),
            ("D:\\musicz\u00C9ditions", "unicode-sibling", 0),
        };
        await database.RunInTransactionAsync(db =>
        {
            foreach (var (folder, title, sourceId) in folders)
                db.Insert(new Music { FolderPath = folder, Title = title, SourceId = sourceId });
        });
        await VerifyAsync(@"D:\Music%_['", false, "literal");
        await VerifyAsync(@"D:\Music%_['\", true, "literal", "child");
        await VerifyAsync(@"D:\", false, "root");
        await VerifyAsync(@"D:\", true, "root", "literal", "child", "sibling", "unicode", "unicode-child", "unicode-sibling");
        await VerifyAsync(@"\\SERVER\SHARE", false, "unc-root");
        await VerifyAsync(@"\\SERVER\SHARE", true, "unc-root", "unc-child");
        await VerifyAsync("D:\\musicz\u00E9dition", false, "unicode");
        await VerifyAsync("D:\\musicz\u00E9dition", true, "unicode", "unicode-child");

        async Task VerifyAsync(string directory, bool recursive, params string[] expected)
        {
            var query = new LocalFolderQuery(directory, recursive);
            var rows = await query.ReadAsync(database);
            Check(rows.Select(row => row.Title).ToHashSet().SetEquals(expected), $"folder membership for {directory}, recursive {recursive}");
            Check(await query.CountAsync(database) == expected.Length, $"count matches folder rows for {directory}");
            var (sql, args, _) = query.Select("Id", LocalFolderQuery.VisibleFilter);
            var plan = await database.QueryAsync<QueryPlan>("EXPLAIN QUERY PLAN " + sql, args);
            Check(plan.Any(step => step.Detail.Contains("SEARCH Music USING INDEX IX_Music_LocalFolderPath", StringComparison.Ordinal)) &&
                plan.All(step => !step.Detail.Contains("SCAN Music", StringComparison.Ordinal)), $"folder query seeks into the local index ({directory})");
        }
    }

    internal static async Task BenchmarkAsync(string copyPath)
    {
        var database = new SQLiteAsyncConnection(copyPath, SQLiteOpenFlags.ReadOnly);
        try
        {
            var baseline = await LibraryChanges.ReadSnapshotAsync(database);
            int[] musicIds = baseline.Music.Take(16).Select(row => row.Id).ToArray();
            await MeasureAsync("whole library", 1, async () => (await LibraryChanges.ReadSnapshotAsync(database)).Music.Count);
            await MeasureAsync("one changed track", 1, async () => (await LibraryChanges.ReadAsync(database))!.Tracks.Count);
            await MeasureAsync("sixteen changed tracks", 16, async () => (await LibraryChanges.ReadAsync(database))!.Tracks.Count);

            async Task MarkAsync(int count)
            {
                await database.RunInTransactionAsync(db =>
                {
                    for (int i = 0; i < count; i++)
                        db.Execute("INSERT INTO temp.LibraryChangedMusic VALUES (?)", musicIds[i]);
                });
            }

            async Task MeasureAsync(string label, int count, Func<Task<int>> read)
            {
                await MarkAsync(count);
                await read();
                const int runs = 16;
                long allocated = 0;
                TimeSpan elapsed = default;
                int rows = 0;
                for (int i = 0; i < runs; i++)
                {
                    await MarkAsync(count);
                    long before = GC.GetTotalAllocatedBytes(precise: true);
                    var started = Stopwatch.GetTimestamp();
                    rows = await read();
                    elapsed += Stopwatch.GetElapsedTime(started);
                    allocated += GC.GetTotalAllocatedBytes(precise: true) - before;
                }
                Console.WriteLine($"{label}: {rows} rows, {elapsed.TotalMilliseconds / runs:F2} ms, {allocated / (double)runs / 1024:F1} KiB allocated per read");
            }
        }
        finally { await database.CloseAsync(); }
    }

    private static void Check(bool condition, string context)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + context);
    }
}

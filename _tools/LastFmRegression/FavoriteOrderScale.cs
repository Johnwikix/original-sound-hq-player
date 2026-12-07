using System.Diagnostics;
using SQLite;
using WinUIMusicPlayer.Services.LastFm;

internal static class FavoriteOrderScale
{
    internal static async Task RunAsync(string root)
    {
        Directory.CreateDirectory(root);
        foreach (int count in new[] { 40, 4_096 })
        {
            var orders = Enumerable.Range(1, count).Select(id => new LastFmFavoriteOrder(id,
                id == 2 ? (count - 3) * 2 : id == 3 ? (count - 2) * 2 : (count - id) * 2)).ToArray();
            var baseline = await MeasureAsync(Path.Combine(root, $"old-{count}.db"), count, orders, baseline: true);
            var moved = orders.Where(row => row.Order != (count - row.MusicId) * 2).ToArray();
            var updated = await MeasureAsync(Path.Combine(root, $"new-{count}.db"), count, moved, baseline: false);
            Console.WriteLine($"Favorites {count:N0} songs × 3 versions: previous {baseline.ms:F2} ms / {baseline.rows:N0} changed rows, " +
                $"batch {updated.ms:F2} ms / {updated.rows:N0} changed rows, excluding fixture setup.");
            Check(updated.rows == 8, "only the two moved songs and their six files are written");
        }
    }

    private static async Task<(double ms, int rows)> MeasureAsync(string path, int count,
        IReadOnlyList<LastFmFavoriteOrder> orders, bool baseline)
    {
        var db = new SQLiteAsyncConnection(path);
        try
        {
            await db.ExecuteAsync("CREATE TABLE Song(Id INTEGER PRIMARY KEY, IsFavorite INTEGER NOT NULL, FavoriteOrder INTEGER NOT NULL, Revision INTEGER NOT NULL)");
            await db.ExecuteAsync("CREATE TABLE Music(Id INTEGER PRIMARY KEY, SongId INTEGER, IsFavorite INTEGER NOT NULL, [Order] INTEGER NOT NULL)");
            await db.ExecuteAsync("CREATE INDEX IF NOT EXISTS IX_Music_SongId ON Music(SongId)");
            await db.RunInTransactionAsync(tx =>
            {
                for (int id = 1; id <= count; id++)
                {
                    int order = (count - id) * 2;
                    tx.Execute("INSERT INTO Song VALUES(?,1,?,1)", id, order);
                    for (int version = 0; version < 3; version++)
                        tx.Execute("INSERT INTO Music VALUES(?,?,1,?)", id + version * count, id, order);
                }
            });
            var store = new LastFmFavoriteStore(() => db);
            await store.ReadPendingCountAsync();
            int before = await db.ExecuteScalarAsync<int>("SELECT total_changes()");
            long start = Stopwatch.GetTimestamp();
            if (baseline)
            {
                await db.RunInTransactionAsync(tx =>
                {
                    foreach (var item in orders)
                    {
                        tx.Execute("UPDATE Music SET [Order]=? WHERE Id=? AND IsFavorite=1", item.Order, item.MusicId);
                        int songId = tx.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=?", item.MusicId);
                        tx.Execute("UPDATE Song SET FavoriteOrder=?,Revision=Revision+1 WHERE Id=? AND IsFavorite=1", item.Order, songId);
                        tx.Execute("UPDATE Music SET [Order]=? WHERE SongId=? AND IsFavorite=1", item.Order, songId);
                    }
                });
            }
            else await store.SaveOrderAsync(orders);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            int changed = await db.ExecuteScalarAsync<int>("SELECT total_changes()") - before;
            Check((await db.QueryAsync<MusicOrder>("SELECT Id,[Order] FROM Music WHERE SongId=2 ORDER BY Id")).All(row => row.Order == (count - 3) * 2),
                "all versions keep the rank of the visible moved song");
            Check(await db.ExecuteScalarAsync<int>("SELECT FavoriteOrder FROM Song WHERE Id=3") == (count - 2) * 2,
                "the song moved past the other item");
            if (!baseline)
            {
                await db.ExecuteAsync("UPDATE Song SET IsFavorite=0,FavoriteOrder=0 WHERE Id=4");
                await db.ExecuteAsync("UPDATE Music SET IsFavorite=0,[Order]=0 WHERE SongId=4");
                await store.SaveOrderAsync([new(2, 310), new(2 + count, 311), new(4, 500)]);
                Check(await db.ExecuteScalarAsync<int>("SELECT FavoriteOrder FROM Song WHERE Id=2") == 311 &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM Music WHERE SongId=4 AND (IsFavorite<>0 OR [Order]<>0)") == 0,
                    "new order preserves the latest duplicate version and cannot revive a song unfavorited before commit");
                Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM LastFmFavoriteOutbox") == 0,
                    "local order edits do not enqueue remote love or unlove");
            }
            return (elapsed, changed);
        }
        finally { await db.CloseAsync(); }
    }

    private sealed class MusicOrder
    {
        public int Id { get; set; }
        public int Order { get; set; }
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}

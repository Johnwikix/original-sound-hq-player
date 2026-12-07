using SQLite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.LastFm;

/// <summary>An immutable UI snapshot; later clicks must not mutate an earlier database write.</summary>
public sealed record LastFmFavoriteChange(int MusicId, LastFmTrack Track, bool Loved, int Order);
public sealed record LastFmFavoriteImportResult(int Queued, int Ineligible, bool Canceled = false);
public sealed record LastFmFavoriteIntent(string Key, string Version, LastFmTrack Track, bool Loved, bool Attempted);
public readonly record struct LastFmFavoriteOrder(int MusicId, int Order);
public sealed record LastFmFavoriteImportBatch(int LastId, int Scanned, int Queued, int Ineligible, int Added);

/// <summary>Borrows the library connection. Local changes and their outbox entry share one transaction.</summary>
public sealed class LastFmFavoriteStore(Func<SQLiteAsyncConnection> connection, HashSet<string>? unknownArtists = null,
    Action<SQLiteConnection, LastFmFavoriteChange>? observeLocalEdit = null,
    Action<SQLiteConnection, IReadOnlyList<LastFmFavoriteChange>>? observeLocalBatch = null)
{
    internal const int ImportBatchSize = 512;
    // Schema initialization is lazy: the library must already be initialized. Never close its connection.
    private Task? _schema;
    private readonly object _schemaGate = new();
    private Task InitializeAsync()
    {
        lock (_schemaGate)
        {
            if (_schema?.IsFaulted == true) _schema = null;
            return _schema ??= connection().CreateTableAsync<FavoriteRow>();
        }
    }

    public async Task<int> RetainAsync(string? apiKey, string? account)
    {
        await InitializeAsync().ConfigureAwait(false);
        var db = connection();
        await db.ExecuteAsync("DELETE FROM LastFmFavoriteOutbox WHERE ApiKey <> ? OR Account <> ?",
            apiKey ?? "", AccountKey(account)).ConfigureAwait(false);
        return await CountAsync().ConfigureAwait(false);
    }

    public async Task<int> SaveLocalAsync(LastFmFavoriteChange change, string? apiKey, string? account)
    {
        await InitializeAsync().ConfigureAwait(false);
        var db = connection();
        await db.RunInTransactionAsync(tx =>
        {
            int changed = tx.Execute("UPDATE Music SET IsFavorite = ?, [Order] = ? WHERE Id = ?", change.Loved, change.Order, change.MusicId);
            if (changed != 0 && tx.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Song'") != 0)
            {
                int songId = tx.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=?", change.MusicId);
                tx.Execute("UPDATE Song SET IsFavorite=?,FavoriteOrder=?,Revision=Revision+1 WHERE Id=?", change.Loved, change.Order, songId);
                tx.Execute("UPDATE Music SET IsFavorite=?,[Order]=? WHERE SongId=?", change.Loved, change.Order, songId);
            }
            if (changed != 0) observeLocalEdit?.Invoke(tx, change);
            if (changed != 0 && !string.IsNullOrEmpty(account) && !string.IsNullOrEmpty(apiKey) && Eligible(change.Track))
                Put(tx, apiKey, account, change.Track, change.Loved, out _);
        }).ConfigureAwait(false);
        return await CountAsync().ConfigureAwait(false);
    }

    internal async Task<(int Pending, IReadOnlyList<LastFmFavoriteChange> Changes, T Result)> SaveLocalBatchAsync<T>(
        Func<SQLiteConnection, (IReadOnlyList<LastFmFavoriteChange> Changes, T Result)> apply,
        string? apiKey, string? account, CancellationToken token)
    {
        await InitializeAsync().ConfigureAwait(false);
        (int Pending, IReadOnlyList<LastFmFavoriteChange> Changes, T Result) committed = default;
        await connection().RunInTransactionAsync(tx =>
        {
            token.ThrowIfCancellationRequested();
            var (changes, result) = apply(tx);
            if (changes.Count > 0)
            {
                if (observeLocalBatch is not null) observeLocalBatch(tx, changes);
                else foreach (var change in changes) observeLocalEdit?.Invoke(tx, change);
                if (!string.IsNullOrEmpty(apiKey) && !string.IsNullOrEmpty(account))
                    PutBatch(tx, apiKey, AccountKey(account), changes, token);
            }
            token.ThrowIfCancellationRequested();
            committed = (tx.ExecuteScalar<int>("SELECT COUNT(*) FROM LastFmFavoriteOutbox"), changes, result);
        }).ConfigureAwait(false);
        return committed;
    }

    private void PutBatch(SQLiteConnection tx, string apiKey, string account,
        IReadOnlyList<LastFmFavoriteChange> changes, CancellationToken token)
    {
        const int parametersPerRow = 6;
        const int batchSize = 128;
        HashSet<string> keys = new(StringComparer.Ordinal);
        var args = new List<object>(batchSize * parametersPerRow);
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            if (EligibleTrackKey(change.Track) is not { } trackKey || !keys.Add(trackKey)) continue;
            args.Add(apiKey + ":" + account + ":" + trackKey);
            args.Add(apiKey);
            args.Add(account);
            args.Add(Guid.NewGuid().ToString("N"));
            args.Add(JsonSerializer.Serialize(change.Track, LastFmJsonContext.Default.LastFmTrack));
            args.Add(change.Loved);
            if (args.Count == batchSize * parametersPerRow) Flush();
        }
        if (args.Count > 0) Flush();

        void Flush()
        {
            string values = string.Join(',', Enumerable.Repeat("(?,?,?,?,?,?,0)", args.Count / parametersPerRow));
            tx.Execute($"""
                INSERT INTO LastFmFavoriteOutbox([Key],ApiKey,Account,Version,TrackJson,Loved,Attempted)
                VALUES {values} ON CONFLICT([Key]) DO UPDATE SET Version=excluded.Version,TrackJson=excluded.TrackJson,
                    Loved=excluded.Loved,Attempted=0 WHERE LastFmFavoriteOutbox.Loved IS NOT excluded.Loved
                """, args.ToArray());
            args.Clear();
        }
    }

    public async Task SaveOrderAsync(IReadOnlyList<LastFmFavoriteOrder> orders)
    {
        if (orders.Count == 0) return;
        await InitializeAsync().ConfigureAwait(false);
        await connection().RunInTransactionAsync(tx =>
        {
            bool grouped = tx.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='Song')") != 0;
            const int batchSize = 128;
            for (int start = 0; start < orders.Count; start += batchSize)
            {
                int count = Math.Min(orders.Count - start, batchSize);
                var args = new object[count * 3];
                for (int i = 0; i < count; i++)
                {
                    var order = orders[start + i];
                    args[i * 3] = order.MusicId;
                    args[i * 3 + 1] = order.Order;
                    args[i * 3 + 2] = i;
                }
                string input = "WITH Input(MusicId,NewOrder,Ordinal) AS (VALUES " +
                    string.Join(',', Enumerable.Repeat("(?,?,?)", count)) + "), ";
                if (grouped)
                {
                    const string songOrders = """
                        Ranked AS (
                            SELECT m.SongId,i.NewOrder,ROW_NUMBER() OVER (PARTITION BY m.SongId ORDER BY i.Ordinal DESC) AS Rank
                            FROM Input i JOIN Music m ON m.Id=i.MusicId JOIN Song s ON s.Id=m.SongId
                            WHERE m.IsFavorite=1 AND s.IsFavorite=1
                        ), Desired AS (SELECT SongId,NewOrder FROM Ranked WHERE Rank=1)
                        """;
                    tx.Execute(input + songOrders + """
                        UPDATE Song SET FavoriteOrder=d.NewOrder,Revision=Revision+1
                        FROM Desired d WHERE Song.Id=d.SongId AND Song.FavoriteOrder IS NOT d.NewOrder
                        """, args);
                    tx.Execute(input + songOrders + """
                        UPDATE Music SET [Order]=d.NewOrder FROM Desired d
                        WHERE Music.SongId=d.SongId AND Music.IsFavorite=1 AND Music.[Order] IS NOT d.NewOrder
                        """, args);
                }
                string ungrouped = grouped ? " AND COALESCE(Music.SongId,0)<=0" : "";
                tx.Execute(input + """
                    Ranked AS (
                        SELECT MusicId,NewOrder,ROW_NUMBER() OVER (PARTITION BY MusicId ORDER BY Ordinal DESC) AS Rank FROM Input
                    )
                    UPDATE Music SET [Order]=d.NewOrder FROM Ranked d
                    WHERE d.Rank=1 AND Music.Id=d.MusicId AND Music.IsFavorite=1 AND Music.[Order] IS NOT d.NewOrder
                    """ + ungrouped, args);
            }
        }).ConfigureAwait(false);
    }

    public async Task<int> ReadImportEndAsync()
    {
        await InitializeAsync().ConfigureAwait(false);
        return await connection().ExecuteScalarAsync<int>("SELECT COALESCE(MAX(Id), 0) FROM Music").ConfigureAwait(false);
    }

    public async Task<LastFmFavoriteImportBatch> ImportBatchAsync(string apiKey, string account, int afterId, int endId,
        IReadOnlySet<string>? changedTracks = null, CancellationToken cancellation = default)
    {
        await InitializeAsync().ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        int queued = 0, ineligible = 0, added = 0, lastId = afterId, scanned = 0;
        // Read membership and stage this bounded page in the same transaction. The service yields
        // its gate between pages; tracks edited since import began must also stay protected after
        // an unlove has been acknowledged/deleted, including duplicate files on later pages.
        await connection().RunInTransactionAsync(tx =>
        {
            cancellation.ThrowIfCancellationRequested();
            var page = tx.Query<FavoriteMusicRow>(
                "SELECT Id, Title, Author FROM Music WHERE IsFavorite = 1 AND Id > ? AND Id <= ? ORDER BY Id LIMIT ?",
                afterId, endId, ImportBatchSize);
            foreach (var music in page)
            {
                cancellation.ThrowIfCancellationRequested();
                var track = new LastFmTrack(music.Title?.Trim() ?? "", music.Author?.Trim() ?? "", "", 0);
                if (!Eligible(track)) { ineligible++; continue; }
                string? trackKey = changedTracks is { Count: > 0 } ? LastFmHistory.TrackKey(track.Title, track.Artist) : null;
                if (trackKey is not null && changedTracks!.Contains(trackKey)) continue;
                if (Put(tx, apiKey, account, track, true, out bool newEntry, trackKey)) queued++;
                if (newEntry) added++;
            }
            scanned = page.Count;
            if (scanned != 0) lastId = page[^1].Id;
            cancellation.ThrowIfCancellationRequested();
        }).ConfigureAwait(false);
        return new(lastId, scanned, queued, ineligible, added);
    }

    public async Task<(int Pending, LastFmFavoriteImportResult Result)> ImportAsync(string apiKey, string account,
        CancellationToken cancellation = default)
    {
        int endId = await ReadImportEndAsync().ConfigureAwait(false);
        int afterId = 0, queued = 0, ineligible = 0;
        while (true)
        {
            var batch = await ImportBatchAsync(apiKey, account, afterId, endId, cancellation: cancellation).ConfigureAwait(false);
            queued += batch.Queued;
            ineligible += batch.Ineligible;
            if (batch.Scanned < ImportBatchSize || batch.LastId >= endId)
                return (await CountAsync().ConfigureAwait(false), new(queued, ineligible));
            afterId = batch.LastId;
            await Task.Yield();
        }
    }

    public async Task<LastFmFavoriteIntent?> PeekAsync(string apiKey, string account)
    {
        await InitializeAsync().ConfigureAwait(false);
        var rows = await connection().QueryAsync<FavoriteRow>(
            "SELECT * FROM LastFmFavoriteOutbox WHERE ApiKey = ? AND Account = ? ORDER BY rowid LIMIT 1", apiKey, AccountKey(account)).ConfigureAwait(false);
        if (rows.Count == 0) return null;
        var row = rows[0];
        var track = JsonSerializer.Deserialize(row.TrackJson, LastFmJsonContext.Default.LastFmTrack) ?? throw new JsonException();
        return new(row.Key, row.Version, track, row.Loved, row.Attempted);
    }

    public async Task<bool> MarkAttemptedAsync(LastFmFavoriteIntent intent)
        => await connection().ExecuteAsync("UPDATE LastFmFavoriteOutbox SET Attempted = 1 WHERE [Key] = ? AND Version = ?",
            intent.Key, intent.Version).ConfigureAwait(false) != 0;

    public async Task<int> CompleteAsync(LastFmFavoriteIntent intent)
    {
        await connection().ExecuteAsync("DELETE FROM LastFmFavoriteOutbox WHERE [Key] = ? AND Version = ?", intent.Key, intent.Version).ConfigureAwait(false);
        return await CountAsync().ConfigureAwait(false);
    }

    private Task<int> CountAsync() => connection().ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LastFmFavoriteOutbox");
    public async Task<int> ReadPendingCountAsync()
    {
        await InitializeAsync().ConfigureAwait(false);
        return await CountAsync().ConfigureAwait(false);
    }
    private bool Eligible(LastFmTrack track) => track.Title.Length is > 0 and <= 512 && track.Artist.Length is > 0 and <= 512
        && !(unknownArtists?.Contains(track.Artist) ?? false);
    internal string? EligibleTrackKey(LastFmTrack track) => Eligible(track) ? LastFmHistory.TrackKey(track.Title, track.Artist) : null;
    private static string AccountKey(string? account) => account?.ToUpperInvariant() ?? "";
    private static bool Put(SQLiteConnection tx, string apiKey, string account, LastFmTrack track, bool loved,
        out bool added, string? trackKey = null)
    {
        string key = apiKey + ":" + AccountKey(account) + ":" + (trackKey ?? LastFmHistory.TrackKey(track.Title, track.Artist));
        var existing = tx.Find<FavoriteRow>(key);
        added = existing is null;
        if (existing?.Loved == loved) return false;
        tx.InsertOrReplace(new FavoriteRow
        {
            Key = key, ApiKey = apiKey, Account = AccountKey(account),
            Version = Guid.NewGuid().ToString("N"), TrackJson = JsonSerializer.Serialize(track, LastFmJsonContext.Default.LastFmTrack), Loved = loved
        }, typeof(FavoriteRow));
        return true;
    }

    [Table("LastFmFavoriteOutbox")]
    public sealed class FavoriteRow
    {
        public FavoriteRow() { }
        [PrimaryKey] public string Key { get; set; } = "";
        [Indexed] public string ApiKey { get; set; } = "";
        public string Account { get; set; } = "";
        public string Version { get; set; } = "";
        public string TrackJson { get; set; } = "";
        public bool Loved { get; set; }
        public bool Attempted { get; set; }
    }

    public sealed class FavoriteMusicRow
    {
        public FavoriteMusicRow() { }
        public int Id { get; set; }
        public string? Title { get; set; }
        public string? Author { get; set; }
    }
}

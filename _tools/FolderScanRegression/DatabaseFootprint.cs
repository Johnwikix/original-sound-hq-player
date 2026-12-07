using SQLite;

internal sealed record TableFootprint(long Rows, long PayloadBytes);

internal sealed record DatabaseFootprint(string JournalMode, long PageSize, long PageCount, long FreePages,
    long MainBytes, long WalBytes, long MainBytesBeforeCheckpoint, long WalBytesBeforeCheckpoint,
    SortedDictionary<string, TableFootprint> Tables)
{
    private sealed class CheckpointResult
    {
        public int Busy { get; set; }
    }

    internal static async Task<DatabaseFootprint> ReadAsync(SQLiteAsyncConnection database,
        IReadOnlyDictionary<string, string> payloadColumns)
    {
        string mode = await database.ExecuteScalarAsync<string>("PRAGMA main.journal_mode");
        string path = database.DatabasePath;
        long mainBefore = Size(path);
        long walBefore = Size(path + "-wal");
        if (mode == "wal" && (await database.QueryAsync<CheckpointResult>("PRAGMA main.wal_checkpoint(TRUNCATE)")).Single().Busy != 0)
            throw new InvalidOperationException("Unexpected reader blocked the isolated fixture's WAL checkpoint.");

        var tables = new SortedDictionary<string, TableFootprint>(StringComparer.Ordinal);
        long size = 0, pages = 0, free = 0;
        await database.RunInTransactionAsync(db =>
        {
            size = db.ExecuteScalar<long>("PRAGMA main.page_size");
            pages = db.ExecuteScalar<long>("PRAGMA main.page_count");
            free = db.ExecuteScalar<long>("PRAGMA main.freelist_count");
            foreach (string name in db.QueryScalars<string>("SELECT name FROM main.sqlite_schema WHERE type='table' AND substr(name,1,7)<>'sqlite_'"))
            {
                string table = Quote(name);
                long rows = db.ExecuteScalar<long>($"SELECT count(*) FROM main.{table}");
                long bytes = 0;
                if (payloadColumns.TryGetValue(name, out string? columns))
                {
                    string sum = string.Join(" + ", columns.Split(' ').Select(column => $"coalesce(length(CAST(data.{Quote(column)} AS BLOB)),0)"));
                    bytes = db.ExecuteScalar<long>($"SELECT coalesce(sum({sum}),0) FROM main.{table} AS data");
                }
                tables.Add(name, new(rows, bytes));
            }
        });
        foreach (string table in payloadColumns.Keys)
            if (!tables.ContainsKey(table)) throw new InvalidOperationException($"Missing fixture table {table}.");
        return new(mode, size, pages, free, Size(path), Size(path + "-wal"), mainBefore, walBefore, tables);
    }

    internal void CheckStable(DatabaseFootprint repeated, string scenario)
    {
        foreach (string table in Tables.Keys.Union(repeated.Tables.Keys, StringComparer.Ordinal))
        {
            Tables.TryGetValue(table, out var first);
            repeated.Tables.TryGetValue(table, out var second);
            if (first != second)
                throw new InvalidOperationException($"{scenario}: {table} changed from {first} to {second}.");
        }

        if (JournalMode != repeated.JournalMode || PageSize != repeated.PageSize ||
            repeated.MainBytes > MainBytes || repeated.WalBytes > WalBytes || repeated.PageCount > PageCount ||
            repeated.PageCount - repeated.FreePages > PageCount - FreePages)
            throw new InvalidOperationException($"{scenario}: retained database grew from {MainBytes} main bytes, {WalBytes} WAL bytes and " +
                $"{PageCount - FreePages} used pages to {repeated.MainBytes} main bytes, {repeated.WalBytes} WAL bytes and {repeated.PageCount - repeated.FreePages} used pages.");
    }

    private static long Size(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}

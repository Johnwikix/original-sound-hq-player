using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>Queries a local directory by equality and a bounded, separator-delimited prefix.</summary>
internal sealed class LocalFolderQuery(string directory, bool recursive)
{
    internal const string FolderKey = "rtrim(replace(FolderPath,'/',char(92)),char(92)) COLLATE NOCASE";
    internal const string CreateIndexSql = "CREATE INDEX IF NOT EXISTS IX_Music_LocalFolderPath ON Music(" + FolderKey + ") WHERE SourceId=0";
    internal const string VisibleFilter = "AND IsDetached=0 AND IsMissing=0 AND COALESCE(IsCueContainer,0)=0";

    private readonly string _root = Path.GetFullPath(directory).TrimEnd('\\');

    private static string NormalizeStoredPath(string path) => path.Replace('/', '\\').TrimEnd('\\');

    private bool Matches(string path)
    {
        string normalized = NormalizeStoredPath(path);
        return normalized.Equals(_root, StringComparison.OrdinalIgnoreCase) ||
            recursive && normalized.Length > _root.Length && normalized[_root.Length] == '\\' &&
            normalized.StartsWith(_root, StringComparison.OrdinalIgnoreCase);
    }

    internal (string Sql, object[] Args, bool CheckUnicode) Select(string projection, string filter = "")
    {
        string select = $"SELECT {projection} FROM Music WHERE SourceId=0 {filter} AND ";
        int asciiLength = 0;
        while (asciiLength < _root.Length && char.IsAscii(_root[asciiLength])) asciiLength++;
        if (asciiLength < _root.Length)
        {
            // SQLite NOCASE only folds ASCII. Fetch candidates using the indexed ASCII path
            // prefix, then match the complete directory with Windows ordinal case comparison.
            if (asciiLength == 0) return (select + "1", [], true);
            string prefix = _root[..asciiLength];
            return (select + Range, [prefix, UpperBound(prefix)], true);
        }

        string exact = select + FolderKey + "=?";
        if (!recursive) return (exact, [_root], false);
        string childPrefix = _root + '\\';
        // These branches are disjoint. SQLite can seek into each branch independently.
        return (exact + " UNION ALL " + select + Range, [_root, childPrefix, UpperBound(childPrefix)], false);
    }

    private const string Range = FolderKey + ">=? AND " + FolderKey + "<?";
    private static string UpperBound(string prefix)
        => prefix[..^1] + (char)(char.ToLowerInvariant(prefix[^1]) + 1);

    internal async Task<List<Music>> ReadAsync(SQLiteAsyncConnection db, string projection = "*", string filter = "")
    {
        var (sql, args, checkUnicode) = Select(projection, filter);
        var rows = await db.QueryAsync<Music>(sql, args).ConfigureAwait(false);
        if (checkUnicode) rows.RemoveAll(row => !Matches(row.FolderPath));
        return rows;
    }

    internal List<int> ReadIds(SQLiteConnection db, string filter)
    {
        var (sql, args, checkUnicode) = Select("Id", filter);
        if (!checkUnicode) return db.QueryScalars<int>(sql, args);
        (sql, args, _) = Select("Id,FolderPath", filter);
        var candidates = db.Query<Music>(sql, args);
        var ids = new List<int>();
        foreach (var candidate in candidates)
            if (Matches(candidate.FolderPath)) ids.Add(candidate.Id);
        return ids;
    }

    internal async Task<int> CountAsync(SQLiteAsyncConnection db)
    {
        var (sql, args, checkUnicode) = Select("COUNT(*) AS RowCount", VisibleFilter);
        if (!checkUnicode)
            return await db.ExecuteScalarAsync<int>($"SELECT SUM(RowCount) FROM ({sql})", args).ConfigureAwait(false);
        (sql, args, _) = Select("FolderPath", VisibleFilter);
        var candidates = await db.QueryScalarsAsync<string>(sql, args).ConfigureAwait(false);
        int count = 0;
        foreach (string candidate in candidates)
            if (Matches(candidate)) count++;
        return count;
    }
}

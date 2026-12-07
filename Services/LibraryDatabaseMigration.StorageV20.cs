using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    private static void MigrateStorageV20(SQLiteConnection db)
    {
        // Music is now mapped to the canonical IX_Music_SongId index.
        db.Execute("DROP INDEX IF EXISTS main.Music_SongId");
        ArchiveLegacyLyrics(db);

        var orphanedEntries = FindOrphanedPlaylistEntries(db);
        if (HasTable(db, "SongVersionOperation")) SongVersionStore.MigrateOperationSnapshots(db, orphanedEntries);
        foreach (int[] ids in orphanedEntries.Chunk(128))
            db.Execute($"DELETE FROM PlayListMusic WHERE Id IN ({string.Join(',', ids)})");
    }

    private static HashSet<int> FindOrphanedPlaylistEntries(SQLiteConnection db)
    {
        if (!HasTable(db, "PlayListMusic") || !HasTable(db, "Music") || !HasTable(db, "Song")) return [];
        string remoteEntry = HasTable(db, "RemoteSyncPlaylistEntry")
            ? "AND p.Id NOT IN (SELECT EntryId FROM RemoteSyncPlaylistEntry WHERE EntryId IS NOT NULL)"
            : "";
        string m3u8Source = HasTable(db, "M3u8ImportSource")
            ? "AND NOT EXISTS(SELECT 1 FROM M3u8ImportSource s WHERE s.PlaylistId=p.PlayListId)"
            : "";
        string remoteTrack = HasTable(db, "RemoteTrack")
            ? "AND NOT EXISTS(SELECT 1 FROM RemoteTrack r WHERE r.MusicId=p.MusicId)"
            : "";
        return new(db.QueryScalars<int>($"""
            SELECT p.Id FROM PlayListMusic p
            WHERE p.MusicId>0 AND COALESCE(p.SongId,0)=0 AND p.RequestedMusicId IS NULL
                AND COALESCE(p.RemoteSourceId,0)=0 AND COALESCE(p.RemoteTrackGuid,'')='' AND COALESCE(p.RemoteAccountKey,'')=''
                AND p.M3u8Path IS NULL AND p.M3u8ExtInfo IS NULL AND p.M3u8Cue IS NULL
                AND p.M3u8CueStart IS NULL AND p.M3u8CueStop IS NULL
                AND NOT EXISTS(SELECT 1 FROM Music m WHERE m.Id=p.MusicId)
                AND NOT EXISTS(SELECT 1 FROM Song s WHERE s.LyricsSourceMusicId=p.MusicId OR s.PreferredMusicId=p.MusicId)
                {remoteEntry} {m3u8Source} {remoteTrack}
            """));
    }

    private static void ArchiveLegacyLyrics(SQLiteConnection db)
    {
        if (!HasTable(db, "Music")) return;
        var musicColumns = db.GetTableInfo("Music").Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lyricsColumns = db.GetTableInfo("MusicLyrics");
        var lyricsColumnNames = lyricsColumns.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        const string createArchive = """
            CREATE TABLE IF NOT EXISTS LegacyMusicLyricsArchive(
                SourceTable TEXT NOT NULL, MusicId INTEGER NOT NULL, Field TEXT NOT NULL, Value BLOB,
                PRIMARY KEY(SourceTable, MusicId, Field)) WITHOUT ROWID
            """;
        foreach (string field in new[] { "Lyrics", "TranslatedLyrics", "TranslatdeLyrics", "Krc", "TKrc" })
        {
            if (!musicColumns.Contains(field)) continue;
            string column = QuoteIdentifier(field);
            string legacyField = field == "TranslatdeLyrics" ? "TranslatedLyrics" : field;
            string isDuplicate = lyricsColumnNames.Contains(legacyField)
                ? $"EXISTS(SELECT 1 FROM MusicLyrics l WHERE l.MusicId=m.Id AND CAST(l.{QuoteIdentifier(legacyField)} AS BLOB)=CAST(m.{column} AS BLOB))"
                : "0";
            db.Execute(createArchive);
            db.Execute($"""
                INSERT OR IGNORE INTO LegacyMusicLyricsArchive(SourceTable, MusicId, Field, Value)
                SELECT 'Music',m.Id,?,m.{column} FROM Music m
                WHERE length(CAST(m.{column} AS BLOB))>0 AND NOT ({isDuplicate})
                """, field);
            db.Execute($"""
                UPDATE Music AS m SET {column}=NULL WHERE length(CAST(m.{column} AS BLOB))>0 AND (
                    {isDuplicate} OR EXISTS(SELECT 1 FROM LegacyMusicLyricsArchive a
                        WHERE a.SourceTable='Music' AND a.MusicId=m.Id AND a.Field=? AND a.Value IS m.{column}))
                """, field);
        }

        if (!lyricsColumnNames.Contains("MusicId")) return;
        string songSource = HasTable(db, "Song")
            ? "AND NOT EXISTS(SELECT 1 FROM Song s WHERE s.LyricsSourceMusicId=l.MusicId)"
            : "";
        string remoteTrack = HasTable(db, "RemoteTrack")
            ? "AND NOT EXISTS(SELECT 1 FROM RemoteTrack r WHERE r.MusicId=l.MusicId)"
            : "";
        string orphan = $"NOT EXISTS(SELECT 1 FROM Music m WHERE m.Id=l.MusicId) {songSource} {remoteTrack}";
        if (db.ExecuteScalar<int>($"SELECT EXISTS(SELECT 1 FROM MusicLyrics l WHERE {orphan})") == 0) return;

        db.Execute(createArchive);
        // Archive every original column, including fields no longer mapped by the app.
        foreach (var field in lyricsColumns)
            db.Execute($"""
                INSERT INTO LegacyMusicLyricsArchive(SourceTable, MusicId, Field, Value)
                SELECT 'MusicLyrics',l.MusicId,?,l.{QuoteIdentifier(field.Name)} FROM MusicLyrics l WHERE {orphan}
                """, field.Name);
        db.Execute($"DELETE FROM MusicLyrics AS l WHERE {orphan}");
    }

    private static string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static async Task ReclaimMigrationFreePagesAsync(SQLiteAsyncConnection database, Action<Exception>? maintenanceWarning)
    {
        int freePages = await database.ExecuteScalarAsync<int>("PRAGMA main.freelist_count").ConfigureAwait(false);
        int pageSize = await database.ExecuteScalarAsync<int>("PRAGMA main.page_size").ConfigureAwait(false);
        if ((long)freePages * pageSize < 4 * 1024 * 1024) return;
        int totalPages = await database.ExecuteScalarAsync<int>("PRAGMA main.page_count").ConfigureAwait(false);
        if ((long)freePages * 10 < totalPages) return;

        try
        {
            await database.ExecuteAsync("VACUUM").ConfigureAwait(false);
            if (await database.ExecuteScalarAsync<string>("PRAGMA main.journal_mode").ConfigureAwait(false) == "wal")
                await database.ExecuteScalarAsync<int>("PRAGMA main.wal_checkpoint(TRUNCATE)").ConfigureAwait(false);
        }
        catch (SQLiteException ex) when (ex.Result is SQLite3.Result.Busy or SQLite3.Result.Locked or
            SQLite3.Result.Full or SQLite3.Result.IOError or SQLite3.Result.ReadOnly)
        {
            // The logical migration has committed. SQLite can reuse these pages if compaction cannot run now.
            maintenanceWarning?.Invoke(ex);
        }
    }
}

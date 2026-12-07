using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>Coalesces committed changes on the library's shared SQLite write connection.</summary>
internal static class LibraryChanges
{
    internal sealed record Snapshot(List<Music> Music, List<PlayListMusic> Entries, List<PlayList>? Playlists);
    internal sealed record Delta(List<int> TrackIds, List<Music> Tracks, List<int> EntryIds, List<PlayListMusic> Entries);

    internal static async Task<Delta?> ReadAsync(SQLiteAsyncConnection database)
    {
        Delta? changes = null;
        await database.RunInTransactionAsync(db =>
        {
            // data_version advances for writes made on another connection. A recycled pool
            // connection also loses its TEMP triggers. In either case the caller reads a snapshot.
            if (!IsTracking(db) ||
                db.ExecuteScalar<long>("SELECT DataVersion FROM temp.LibraryPublicationState") != DataVersion(db))
                return;

            var trackIds = db.QueryScalars<int>("SELECT Id FROM temp.LibraryChangedMusic");
            var entryIds = db.QueryScalars<int>("SELECT Id FROM temp.LibraryChangedEntry");
            List<Music> tracks = [];
            List<PlayListMusic> entries = [];
            if (trackIds.Count > 0)
            {
                tracks = db.Query<Music>($"""
                    SELECT {SongVersionStore.GetLibraryMusicProjection(db, "m")}
                    FROM temp.LibraryChangedMusic AS pending CROSS JOIN Music AS m
                    WHERE m.Id=pending.Id AND m.IsDetached=0
                    """);
                var songs = db.Query<SongRecord>("""
                    SELECT DISTINCT s.Id,s.IsFavorite,s.FavoriteOrder,s.PreferredMusicId
                    FROM temp.LibraryChangedMusic AS pending CROSS JOIN Music AS m CROSS JOIN Song AS s
                    WHERE m.Id=pending.Id AND m.IsDetached=0 AND s.Id=m.SongId AND s.MergedIntoSongId IS NULL
                    """);
                var overrides = db.QueryScalars<int>("""
                    SELECT v.MusicId FROM temp.LibraryChangedMusic AS pending CROSS JOIN VersionLyricsOverride AS v
                    WHERE v.MusicId=pending.Id
                    """);
                SongVersionStore.ApplySongState(tracks, songs, overrides);
            }
            if (entryIds.Count > 0)
                entries = db.Query<PlayListMusic>("""
                    SELECT e.* FROM temp.LibraryChangedEntry AS pending CROSS JOIN PlayListMusic AS e
                    WHERE e.Id=pending.Id
                    """);
            changes = new(trackIds, tracks, entryIds, entries);
            Clear(db);
        }).ConfigureAwait(false);
        return changes;
    }

    internal static async Task<Snapshot> ReadSnapshotAsync(SQLiteAsyncConnection database, bool includePlaylists = false)
    {
        Snapshot? snapshot = null;
        await database.RunInTransactionAsync(db =>
        {
            if (!IsTracking(db)) Install(db);
            long version = DataVersion(db);
            var (tracks, entries) = SongVersionStore.ReadLibrary(db, includePlaylists: true);
            snapshot = new(tracks, entries,
                includePlaylists ? db.Query<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id") : null);
            Clear(db);
            db.Execute("UPDATE temp.LibraryPublicationState SET DataVersion=?", version);
        }).ConfigureAwait(false);
        return snapshot!;
    }

    private static long DataVersion(SQLiteConnection db) => db.ExecuteScalar<long>("PRAGMA main.data_version");

    private static bool IsTracking(SQLiteConnection db) => db.ExecuteScalar<int>(
        "SELECT EXISTS(SELECT 1 FROM sqlite_temp_master WHERE type='table' AND name='LibraryPublicationState')") != 0;

    private static void Clear(SQLiteConnection db)
    {
        db.Execute("DELETE FROM temp.LibraryChangedMusic");
        db.Execute("DELETE FROM temp.LibraryChangedEntry");
    }

    private static void Install(SQLiteConnection db)
    {
        db.Execute("CREATE TEMP TABLE LibraryPublicationState (DataVersion INTEGER NOT NULL)");
        db.Execute("INSERT INTO temp.LibraryPublicationState VALUES (0)");
        db.Execute("CREATE TEMP TABLE LibraryChangedMusic (Id INTEGER PRIMARY KEY)");
        db.Execute("CREATE TEMP TABLE LibraryChangedEntry (Id INTEGER PRIMARY KEY)");
        TrackRows(db, "Music", "LibraryChangedMusic", "Id");
        TrackRows(db, "PlayListMusic", "LibraryChangedEntry", "Id");
        TrackRows(db, "VersionLyricsOverride", "LibraryChangedMusic", "MusicId");
        TrackSongMembers(db, "Insert", "INSERT ON main.Song", "NEW");
        TrackSongMembers(db, "Delete", "DELETE ON main.Song", "OLD");
        TrackSongMembers(db, "Update", """
            UPDATE OF IsFavorite,FavoriteOrder,PreferredMusicId,MergedIntoSongId
            ON main.Song WHEN OLD.IsFavorite IS NOT NEW.IsFavorite OR OLD.FavoriteOrder IS NOT NEW.FavoriteOrder
                OR OLD.PreferredMusicId IS NOT NEW.PreferredMusicId OR OLD.MergedIntoSongId IS NOT NEW.MergedIntoSongId
            """, "NEW");
    }

    private static void TrackSongMembers(SQLiteConnection db, string operation, string clause, string value) => db.Execute($"""
        CREATE TEMP TRIGGER LibraryTrack_Song_{operation} AFTER {clause}
        BEGIN
            INSERT INTO LibraryChangedMusic SELECT Id FROM Music WHERE SongId={value}.Id ON CONFLICT DO NOTHING;
        END
        """);

    private static void TrackRows(SQLiteConnection db, string source, string pending, string key)
    {
        db.Execute($"""
            CREATE TEMP TRIGGER LibraryTrack_{source}_Insert AFTER INSERT ON main.{source}
            BEGIN INSERT INTO {pending} VALUES (NEW.{key}) ON CONFLICT DO NOTHING; END
            """);
        db.Execute($"""
            CREATE TEMP TRIGGER LibraryTrack_{source}_Update AFTER UPDATE ON main.{source}
            BEGIN
                INSERT INTO {pending} VALUES (NEW.{key}) ON CONFLICT DO NOTHING;
                INSERT INTO {pending} SELECT OLD.{key} WHERE OLD.{key}<>NEW.{key} ON CONFLICT DO NOTHING;
            END
            """);
        db.Execute($"""
            CREATE TEMP TRIGGER LibraryTrack_{source}_Delete AFTER DELETE ON main.{source}
            BEGIN INSERT INTO {pending} VALUES (OLD.{key}) ON CONFLICT DO NOTHING; END
            """);
    }
}

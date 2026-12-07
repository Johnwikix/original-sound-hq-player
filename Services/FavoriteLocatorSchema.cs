using SQLite;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

internal static class FavoriteLocatorSchema
{
    private const int PageSize = 512;

    internal static Task InitializeAsync(SQLiteAsyncConnection connection) => connection.RunInTransactionAsync(db =>
    {
        if (!HasIndex(db, "IX_Music_LocalLocatorKey") || !HasIndex(db, "IX_Music_CueLocatorKey"))
        {
            int after = 0;
            while (true)
            {
                var page = db.Query<Music>(
                    "SELECT Id,Path,CuePath FROM Music WHERE Id>? AND SourceId=0 ORDER BY Id LIMIT ?", after, PageSize);
                if (page.Count == 0) break;
                foreach (var row in page)
                    db.Execute("UPDATE Music SET LocalLocatorKey=?,CueLocatorKey=? WHERE Id=?",
                        row.LocalLocatorKey, row.CueLocatorKey, row.Id);
                after = page[^1].Id;
            }

            db.Execute("CREATE INDEX IF NOT EXISTS IX_Music_LocalLocatorKey ON Music(LocalLocatorKey) WHERE LocalLocatorKey IS NOT NULL");
            db.Execute("CREATE INDEX IF NOT EXISTS IX_Music_CueLocatorKey ON Music(CueLocatorKey,CueTrackNo) WHERE CueLocatorKey IS NOT NULL");
        }

        if (!HasIndex(db, "IX_RemoteTrack_LocatorHrefHash"))
        {
            int after = 0;
            while (true)
            {
                var page = db.Query<RemoteTrack>(
                    "SELECT MusicId,Href FROM RemoteTrack WHERE MusicId>? ORDER BY MusicId LIMIT ?", after, PageSize);
                if (page.Count == 0) break;
                foreach (var row in page)
                    db.Execute("UPDATE RemoteTrack SET LocatorHrefHash=? WHERE MusicId=?", row.LocatorHrefHash, row.MusicId);
                after = page[^1].MusicId;
            }

            db.Execute("CREATE INDEX IX_RemoteTrack_LocatorHrefHash ON RemoteTrack(LocatorHrefHash,SourceId) WHERE LocatorHrefHash IS NOT NULL");
        }

        db.Execute("CREATE INDEX IF NOT EXISTS IX_Song_FavoriteOrder ON Song(FavoriteOrder) WHERE IsFavorite=1 AND MergedIntoSongId IS NULL");
    });

    private static bool HasIndex(SQLiteConnection db, string name) =>
        db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='index' AND name=?)", name) != 0;
}

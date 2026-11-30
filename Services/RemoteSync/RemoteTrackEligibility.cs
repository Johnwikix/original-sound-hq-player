using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

internal static class RemoteTrackEligibility
{
    private const string TrackSql = """
        SELECT m.Id AS MusicId, m.SongId, m.Title, r.Href AS TrackGuid
        FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId AND m.SourceId=r.SourceId
        JOIN WebDavSource s ON s.Id=r.SourceId
        JOIN Song g ON g.Id=m.SongId AND g.MergedIntoSongId IS NULL
        WHERE s.Id=? AND s.Kind IN (?,?,?) AND s.Enabled=1 AND m.IsDetached=0 AND m.IsMissing=0 AND r.Missing=0 AND r.Href<>''
        """;

    internal static bool IsEligible(SQLiteConnection db, int sourceId, string guid, int songId = 0) =>
        db.FindWithQuery<RemoteTrackCandidate>(TrackSql + " AND r.Href=? AND (?=0 OR m.SongId=?)", sourceId,
            RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome, guid, songId, songId) is not null;

    internal static List<RemoteTrackCandidate> ReadSource(SQLiteConnection db, int sourceId) =>
        db.Query<RemoteTrackCandidate>(TrackSql, sourceId, RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome);

    internal static Task<List<RemoteTrackCandidate>> ReadSongAsync(SQLiteAsyncConnection db, int sourceId, int songId) =>
        db.QueryAsync<RemoteTrackCandidate>(TrackSql + " AND m.SongId=?", sourceId, RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome, songId);

    internal static async Task<string?> ResolveMusicAsync(SQLiteAsyncConnection db, int sourceId, int musicId, bool preferActual,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var settings = await RemoteSyncStore.ReadSettingsAsync(db, sourceId).ConfigureAwait(false);
        return await ResolveMusicAsync(db, settings, musicId, preferActual, token).ConfigureAwait(false);
    }

    internal static async Task<string?> ResolveMusicAsync(SQLiteAsyncConnection db, RemoteSyncSettings settings, int musicId, bool preferActual,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (settings.SourceId <= 0 || settings.AccountKey.Length == 0 || musicId <= 0) return null;
        int sourceId = settings.SourceId;
        int songId = await db.ExecuteScalarAsync<int>("SELECT SongId FROM Music WHERE Id=?", musicId).ConfigureAwait(false);
        var candidates = await ReadSongAsync(db, sourceId, songId).ConfigureAwait(false);
        string? selected = await db.ExecuteScalarAsync<string?>(
            "SELECT TrackGuid FROM RemoteSyncTrackSelection WHERE AccountKey=? AND SongId=?", RemoteSyncStore.Scope(settings), songId)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Choose(candidates, preferActual ? musicId : 0, selected)?.TrackGuid;
    }

    internal static RemoteTrackCandidate? Choose(IReadOnlyList<RemoteTrackCandidate> candidates, int preferredMusicId,
        string? selected)
    {
        if (preferredMusicId > 0)
        {
            var exact = candidates.FirstOrDefault(track => track.MusicId == preferredMusicId);
            if (exact is not null) return exact;
        }
        if (!string.IsNullOrEmpty(selected))
            return candidates.FirstOrDefault(track => string.Equals(track.TrackGuid, selected, StringComparison.Ordinal));
        return candidates.Count == 1 ? candidates[0] : null;
    }
}

internal sealed class RemoteTrackCandidate
{
    public int MusicId { get; set; }
    public int SongId { get; set; }
    public string Title { get; set; } = "";
    public string TrackGuid { get; set; } = "";
}

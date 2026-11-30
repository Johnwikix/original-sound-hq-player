using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

internal static class RemoteTrackEligibility
{
    private const string EligibleTracksSql = """
        FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId AND m.SourceId=r.SourceId
        JOIN WebDavSource s ON s.Id=r.SourceId
        JOIN Song g ON g.Id=m.SongId AND g.MergedIntoSongId IS NULL
        WHERE s.Id=? AND s.Kind IN (?,?,?) AND s.Enabled=1 AND m.IsDetached=0 AND m.IsMissing=0 AND r.Missing=0 AND r.Href<>''
        """;

    private const string TrackSql = """
        SELECT m.Id AS MusicId, m.SongId, m.Title, r.Href AS TrackGuid,
            COALESCE(NULLIF(m.Extension,''),r.Extension,'') AS Extension,COALESCE(m.CodecId,'') AS CodecId,
            m.EncodingKind,m.SampleRate,m.BitDepth
        """ + " " + EligibleTracksSql;

    internal static bool IsEligible(SQLiteConnection db, int sourceId, string guid, int songId = 0) =>
        db.ExecuteScalar<int>("SELECT 1 " + EligibleTracksSql + " AND r.Href=? AND (?=0 OR m.SongId=?) LIMIT 1", sourceId,
            RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome, guid, songId, songId) == 1;

    internal static List<RemoteTrackCandidate> ReadSource(SQLiteConnection db, int sourceId) =>
        db.Query<RemoteTrackCandidate>(TrackSql, sourceId, RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome);

    internal static Dictionary<string, RemoteTrackCandidate> ReadPlaylistTracks(SQLiteConnection db, int sourceId,
        IReadOnlyList<RemotePlaylistTrackEntry> entries)
    {
        var candidates = new Dictionary<string, RemoteTrackCandidate>(StringComparer.Ordinal);
        foreach (string[] batch in entries.Select(static entry => entry.TrackGuid).Distinct(StringComparer.Ordinal).Chunk(500))
        {
            object[] values = [sourceId, RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome, .. batch];
            string placeholders = string.Join(",", Enumerable.Repeat("?", batch.Length));
            foreach (var track in db.Query<RemoteTrackCandidate>(TrackSql + $" AND r.Href IN ({placeholders})", values))
                candidates.Add(track.TrackGuid, track);
        }
        return candidates;
    }

    internal static Task<List<RemoteTrackCandidate>> ReadSongAsync(SQLiteAsyncConnection db, int sourceId, int songId) =>
        db.QueryAsync<RemoteTrackCandidate>(TrackSql + " AND m.SongId=?", sourceId, RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome, songId);

    internal static async Task<string?> ResolveMusicAsync(SQLiteAsyncConnection db, int sourceId, int musicId, bool preferActual,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var settings = await RemoteSyncStore.ReadSettingsAsync(db, sourceId).ConfigureAwait(false);
        int songId = await ReadSongIdAsync(db, musicId).ConfigureAwait(false);
        var (track, _) = await ResolveCandidateAsync(db, settings, songId, preferActual ? musicId : 0, token).ConfigureAwait(false);
        return track?.TrackGuid;
    }

    internal static Task<int> ReadSongIdAsync(SQLiteAsyncConnection db, int musicId) => db.ExecuteScalarAsync<int>(
        "SELECT SongId FROM Music WHERE Id=? AND IsMissing=0 AND IsDetached=0", musicId);

    internal static async Task<(RemoteTrackCandidate? Track, bool HasPreference)> ResolveCandidateAsync(SQLiteAsyncConnection db,
        RemoteSyncSettings settings, int songId, int preferredMusicId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (settings.SourceId <= 0 || settings.AccountKey.Length == 0 || songId <= 0) return default;
        var candidates = await ReadSongAsync(db, settings.SourceId, songId).ConfigureAwait(false);
        if (candidates.Count == 0) return default;
        string? selected = await db.ExecuteScalarAsync<string?>(
            "SELECT TrackGuid FROM RemoteSyncTrackSelection WHERE AccountKey=? AND SongId=?", RemoteSyncStore.Scope(settings), songId)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var preferred = FindPreferred(candidates, preferredMusicId, selected);
        return (preferred ?? ChooseBest(candidates), preferred is not null);
    }

    internal static RemoteTrackCandidate? FindPreferred(IReadOnlyList<RemoteTrackCandidate> candidates, int preferredMusicId,
        string? selected)
    {
        RemoteTrackCandidate? accountChoice = null;
        foreach (var candidate in candidates)
        {
            if (preferredMusicId > 0 && candidate.MusicId == preferredMusicId) return candidate;
            if (string.Equals(candidate.TrackGuid, selected, StringComparison.Ordinal)) accountChoice = candidate;
        }
        return accountChoice;
    }

    internal static RemoteTrackCandidate? ChooseBest(IEnumerable<RemoteTrackCandidate> candidates)
    {
        RemoteTrackCandidate? best = null;
        foreach (var candidate in candidates)
            if (best is null || CompareQuality(candidate, best) < 0) best = candidate;
        return best;
    }

    internal static int CompareQuality(RemoteTrackCandidate left, RemoteTrackCandidate right)
    {
        bool leftIsLossless = left.IsLossless;
        int lossless = right.IsLossless.CompareTo(leftIsLossless);
        if (lossless != 0) return lossless;
        if (leftIsLossless)
        {
            int rate = right.SampleRate.CompareTo(left.SampleRate);
            if (rate != 0) return rate;
            int depth = right.BitDepth.CompareTo(left.BitDepth);
            if (depth != 0) return depth;
        }
        return left.MusicId.CompareTo(right.MusicId);
    }
}

internal sealed class RemoteTrackCandidate
{
    public int MusicId { get; set; }
    public int SongId { get; set; }
    public string Title { get; set; } = "";
    public string TrackGuid { get; set; } = "";
    public string Extension { get; set; } = "";
    public string CodecId { get; set; } = "";
    public int EncodingKind { get; set; }
    public int SampleRate { get; set; }
    public int BitDepth { get; set; }
    internal bool IsLossless => CatalogAudioEncoding.IsLossless(EncodingKind, CodecId, Extension, BitDepth);
}

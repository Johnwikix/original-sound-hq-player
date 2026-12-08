using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed partial class RemoteSyncService
{
    private async Task<bool> SyncFavoritesAsync(SyncRun run)
    {
        var remote = await _api.GetFavoritesAsync(run.Source, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
        if (run.Capabilities.RequiresFavoriteDoubleRead)
        {
            var repeated = await _api.GetFavoritesAsync(run.Source, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (!remote.SetEquals(repeated)) throw new RemoteSyncException(RemoteSyncFailure.InvalidResponse);
            remote = repeated;
        }

        List<RemoteTrackCandidate> tracks = [];
        Dictionary<int, RemoteSyncFavoritePair> pairs = [];
        Dictionary<int, string> selected = [];
        HashSet<int> favorites = [];
        Dictionary<int, HashSet<string>> attemptsBySong = [];
        await InTransactionAsync(run, db =>
        {
            tracks = RemoteTrackEligibility.ReadSource(db, run.Source.Id);
            pairs = db.Query<RemoteSyncFavoritePair>("SELECT * FROM RemoteSyncFavoritePair WHERE AccountKey=?", run.Scope)
                .ToDictionary(pair => pair.SongId);
            selected = db.Query<RemoteSyncFavoritePair>("SELECT SongId,TrackGuid FROM RemoteSyncTrackSelection WHERE AccountKey=?", run.Scope)
                .ToDictionary(row => row.SongId, row => row.TrackGuid);
            favorites = db.Query<RemoteSyncFavoriteSong>("SELECT Id AS SongId FROM Song WHERE MergedIntoSongId IS NULL AND IsFavorite=1")
                .Select(row => row.SongId).ToHashSet();
            attemptsBySong = db.Query<RemoteSyncOperation>(
                "SELECT LocalId,ItemKey FROM RemoteSyncOperation WHERE AccountKey=? AND Kind='Favorite'", run.Scope)
                .GroupBy(row => row.LocalId).ToDictionary(group => group.Key,
                    group => group.Select(row => row.ItemKey).ToHashSet(StringComparer.Ordinal));
        }).ConfigureAwait(false);

        bool changed = false;
        int attempts = 0;
        bool wrote = false;
        var pairByTrack = pairs.Values.ToDictionary(pair => pair.TrackGuid, StringComparer.Ordinal);
        foreach (var group in tracks.GroupBy(track => track.SongId))
        {
            run.Token.ThrowIfCancellationRequested();
            int songId = group.Key;
            var candidates = group.ToArray();
            var bound = RemoteTrackEligibility.FindPreferred(candidates, 0, pairs.GetValueOrDefault(songId)?.TrackGuid)
                ?? RemoteTrackEligibility.ChooseBest(candidates.Where(candidate => pairByTrack.ContainsKey(candidate.TrackGuid)));
            var remoteLovedTrack = RemoteTrackEligibility.ChooseBest(candidates.Where(candidate => remote.Contains(candidate.TrackGuid)));
            var attempted = attemptsBySong.TryGetValue(songId, out var attemptGuids)
                ? RemoteTrackEligibility.ChooseBest(candidates.Where(candidate => attemptGuids.Contains(candidate.TrackGuid))) : null;
            if (bound is null && attempted is null && remoteLovedTrack is null && !favorites.Contains(songId)) continue;

            // Preserve a known target across retries and remote imports, even if a better file arrives later.
            var track = RemoteTrackEligibility.FindPreferred(candidates, 0, selected.GetValueOrDefault(songId))
                ?? attempted ?? bound ?? remoteLovedTrack ?? RemoteTrackEligibility.ChooseBest(candidates)!;
            var pair = pairByTrack.GetValueOrDefault(track.TrackGuid);

            bool remoteLoved = remote.Contains(track.TrackGuid);
            RemoteSyncFavoriteSong? local = null;
            RemoteSyncOperation? attempt = null;
            await InTransactionAsync(run, db =>
            {
                local = ReadFavoriteSong(db, songId, run.Scope);
                attempt = ReadOperation(db, run.Scope, "Favorite", songId, track.TrackGuid);
            }).ConfigureAwait(false);
            if (local is null) continue;

            bool baseLoved = pair?.Loved ?? false;
            bool explicitChange = pair is null || local.EditRevision > pair.LocalRevision;
            bool localLoved = !local.FromOtherAccount && (explicitChange && pair is not null ? local.EditLoved : local.Loved);
            bool remoteChanged = remoteLoved != baseLoved;
            bool desired = pair is null ? localLoved || remoteLoved :
                explicitChange ? localLoved : remoteChanged ? remoteLoved : baseLoved;
            if (desired != remoteLoved)
            {
                if (!run.AllowPush) continue;
                if (!run.IsManual && attempts == 32) { RequestSync(run.Source.Id); break; }
                string expected = remoteLoved ? "1" : "0";
                string value = desired ? "1" : "0";
                if (!await MarkAttemptAsync(run, "Favorite", songId, track.TrackGuid, local.Title, expected, value,
                    db => IsCurrentFavorite(db, run, track, local)).ConfigureAwait(false)) continue;
                attempts++;
                try
                {
                    await _api.SetFavoriteAsync(run.Source, run.Settings.AccountKey, track.TrackGuid, desired, run.Token).ConfigureAwait(false);
                    wrote = true;
                    run.RemoteChanges = true;
                }
                catch (RemoteSyncException error) when (error.Failure is RemoteSyncFailure.Forbidden or
                    RemoteSyncFailure.Rejected or RemoteSyncFailure.NotFound)
                {
                    run.RecordProblem(error.Failure);
                    await SaveIssueAsync(run, "Favorite", songId, track.TrackGuid, local.Title).ConfigureAwait(false);
                }
                continue;
            }

            if (pair is not null && pair.SongId == songId && pair.Loved == desired &&
                local.EditRevision <= pair.LocalRevision && attempt is null) continue;

            await InTransactionAsync(run, db =>
            {
                if (!IsCurrentFavorite(db, run, track, local)) return;
                var peerFavorite = !desired && !explicitChange && remoteChanged && local.Loved
                    ? FindPeerFavorite(db, run, songId) : null;
                if (peerFavorite is not null)
                {
                    if (local.HasRemoteOrigin)
                    {
                        db.Execute("""
                            DELETE FROM RemoteSyncFavoriteOrigin WHERE AccountKey=? AND MusicId IN(SELECT Id FROM Music WHERE SongId=?)
                            """, run.Scope, songId);
                        db.Execute("INSERT OR IGNORE INTO RemoteSyncFavoriteOrigin(MusicId,AccountKey) VALUES(?,?)",
                            peerFavorite.MusicId, peerFavorite.AccountKey);
                    }
                }
                else if ((pair is null || remoteChanged) && desired != local.Loved && (desired || !local.FromOtherAccount))
                {
                    int order = desired ? db.ExecuteScalar<int>("SELECT COALESCE(MAX(FavoriteOrder),0)+1 FROM Song WHERE IsFavorite=1") : 0;
                    db.Execute("UPDATE Song SET IsFavorite=?,FavoriteOrder=?,Revision=Revision+1 WHERE Id=?", desired, order, songId);
                    db.Execute("UPDATE Music SET IsFavorite=?,[Order]=? WHERE SongId=?", desired, order, songId);
                    db.Execute("DELETE FROM RemoteSyncFavoriteOrigin WHERE MusicId IN(SELECT Id FROM Music WHERE SongId=?)", songId);
                    if (desired) db.Execute("INSERT INTO RemoteSyncFavoriteOrigin(MusicId,AccountKey) VALUES(?,?)", track.MusicId, run.Scope);
                    RemoteSyncStore.AdvanceRevision(db);
                    changed = true;
                    run.NeedsPublication = true;
                }
                db.Execute("DELETE FROM RemoteSyncFavoritePair WHERE AccountKey=? AND TrackGuid=? AND SongId<>?", run.Scope, track.TrackGuid, songId);
                db.Execute("""
                    INSERT INTO RemoteSyncFavoritePair(AccountKey,SongId,TrackGuid,Loved,LocalRevision) VALUES(?,?,?,?,?)
                    ON CONFLICT(AccountKey,SongId) DO UPDATE SET TrackGuid=excluded.TrackGuid,Loved=excluded.Loved,
                        LocalRevision=excluded.LocalRevision
                    """, run.Scope, songId, track.TrackGuid, desired, local.EditRevision);
                DeleteOperation(db, run.Scope, "Favorite", songId, track.TrackGuid);
            }).ConfigureAwait(false);
        }

        if (wrote) RequestSync(run.Source.Id);
        return changed;
    }

    private static RemoteSyncFavoriteSong? FindPeerFavorite(SQLiteConnection db, SyncRun run, int songId) =>
        db.FindWithQuery<RemoteSyncFavoriteSong>("""
            SELECT m.Id AS MusicId,p.AccountKey FROM RemoteSyncFavoritePair p
            JOIN RemoteSyncScope z ON p.AccountKey=CAST(z.SourceId AS TEXT)||'/'||z.AccountKey
            JOIN RemoteSyncSource c ON c.AccountKey=z.AccountKey
            JOIN WebDavSource s ON s.Id=c.SourceId AND s.Enabled=1
            JOIN RemoteTrack r ON r.SourceId=c.SourceId AND r.Href=p.TrackGuid AND r.Missing=0
            JOIN Music m ON m.Id=r.MusicId AND m.SourceId=r.SourceId AND m.IsMissing=0 AND m.IsDetached=0
            WHERE p.AccountKey<>? AND p.Loved=1 AND c.FavoritesEnabled=1 AND m.SongId=? LIMIT 1
            """, run.Scope, songId);

    private static bool IsCurrentFavorite(SQLiteConnection db, SyncRun run, RemoteTrackCandidate track, RemoteSyncFavoriteSong previous) =>
        RemoteTrackEligibility.IsEligible(db, run.Source.Id, track.TrackGuid, track.SongId) &&
        ReadFavoriteSong(db, track.SongId, run.Scope) is { } current &&
        current.Loved == previous.Loved && current.EditRevision == previous.EditRevision &&
        current.FromOtherAccount == previous.FromOtherAccount;

    private static RemoteSyncFavoriteSong? ReadFavoriteSong(SQLiteConnection db, int songId, string scope) =>
        db.FindWithQuery<RemoteSyncFavoriteSong>("""
            SELECT g.Id AS SongId,g.IsFavorite AS Loved,g.Title,COALESCE(e.Revision,0) AS EditRevision,
                COALESCE(e.Loved,0) AS EditLoved, EXISTS(
                    SELECT 1 FROM RemoteSyncFavoriteOrigin o JOIN Music v ON o.MusicId=v.Id
                    WHERE v.SongId=g.Id AND o.AccountKey<>?) AS FromOtherAccount, EXISTS(
                    SELECT 1 FROM RemoteSyncFavoriteOrigin o JOIN Music v ON o.MusicId=v.Id WHERE v.SongId=g.Id) AS HasRemoteOrigin
            FROM Song g LEFT JOIN RemoteSyncFavoriteEdit e ON e.MusicId=(
                SELECT f.MusicId FROM RemoteSyncFavoriteEdit f JOIN Music v ON f.MusicId=v.Id
                WHERE v.SongId=g.Id ORDER BY f.Revision DESC LIMIT 1)
            WHERE g.Id=? AND g.MergedIntoSongId IS NULL
            """, scope, songId);
}

internal sealed class RemoteSyncFavoriteSong
{
    public int SongId { get; set; }
    public int MusicId { get; set; }
    public string AccountKey { get; set; } = "";
    public bool HasRemoteOrigin { get; set; }
    public bool Loved { get; set; }
    public long EditRevision { get; set; }
    public bool EditLoved { get; set; }
    public bool FromOtherAccount { get; set; }
    public string Title { get; set; } = "";
}

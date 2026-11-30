using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services;

public sealed partial class SongVersionStore
{
    private const string RemoteAliasPrefix = "remote-alias:";
    // These are the persisted WebDavSource.Kind values from RemoteSourceKind.
    private const int NavidromeKind = 2;
    private const int FeiNiuKind = 3;
    private bool _hasRemoteCatalog;

    private void InitializeRemoteAliases(SQLiteConnection db, bool seed)
    {
        _hasRemoteCatalog = db.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('WebDavSource','RemoteTrack')
            """) == 2;
        if (!_hasRemoteCatalog) return;

        db.Execute("CREATE TABLE IF NOT EXISTS RemoteVersionAlias(MusicId INTEGER PRIMARY KEY,MatchKey TEXT NOT NULL)");
        db.Execute("CREATE INDEX IF NOT EXISTS IX_RemoteVersionAlias_Key ON RemoteVersionAlias(MatchKey)");
        db.Execute($"""
            CREATE TRIGGER IF NOT EXISTS RemoteVersionAlias_Delete AFTER DELETE ON Music
            BEGIN
                INSERT OR IGNORE INTO SongAutoLinkPending SELECT '{RemoteAliasPrefix}' || MatchKey FROM RemoteVersionAlias WHERE MusicId=OLD.Id;
                DELETE FROM RemoteVersionAlias WHERE MusicId=OLD.Id;
            END
            """);
        db.Execute("""
            CREATE TRIGGER IF NOT EXISTS RemoteVersionAlias_Music AFTER UPDATE OF TrackNumber,DiskNumber,Duration,Path,IsMissing ON Music
            WHEN OLD.TrackNumber IS NOT NEW.TrackNumber OR OLD.DiskNumber IS NOT NEW.DiskNumber
                OR OLD.Duration IS NOT NEW.Duration OR OLD.Path IS NOT NEW.Path OR OLD.IsMissing IS NOT NEW.IsMissing
            BEGIN INSERT OR IGNORE INTO SongAutoLinkDirty SELECT NEW.SongId WHERE NEW.SongId>0; END
            """);
        db.Execute($"""
            CREATE TRIGGER IF NOT EXISTS RemoteVersionAlias_Track AFTER INSERT ON RemoteTrack
            WHEN NEW.Length>0 AND EXISTS(SELECT 1 FROM WebDavSource WHERE Id=NEW.SourceId AND Kind IN ({NavidromeKind},{FeiNiuKind}))
            BEGIN
                INSERT OR IGNORE INTO SongAutoLinkDirty SELECT SongId FROM Music
                WHERE Id=NEW.MusicId AND SongId>0;
            END
            """);

        if (seed)
            db.Execute("""
                INSERT OR IGNORE INTO SongAutoLinkDirty(SongId)
                SELECT DISTINCT m.SongId FROM WebDavSource s JOIN RemoteTrack r ON r.SourceId=s.Id
                JOIN Music m ON m.Id=r.MusicId
                WHERE (s.Kind=? AND m.Title LIKE '% (%.%)' OR s.Kind=?)
                    AND m.SongId>0 AND m.IsDetached=0 AND r.Length>0
                """, NavidromeKind, FeiNiuKind);
    }

    private static void QueueRemoteAliases(SQLiteConnection db, string songIds) =>
        db.Execute($"""
            INSERT OR IGNORE INTO SongAutoLinkPending(MatchKey)
            SELECT ? || a.MatchKey FROM Music m JOIN RemoteVersionAlias a ON a.MusicId=m.Id
            WHERE m.SongId IN ({songIds})
            UNION
            SELECT ? || v.MatchKey FROM Music m JOIN VersionMatch v ON v.MusicId=m.Id
            WHERE m.SongId IN ({songIds}) AND m.SourceId=0
                AND EXISTS(SELECT 1 FROM RemoteVersionAlias a WHERE a.MatchKey=v.MatchKey)
            """, RemoteAliasPrefix, RemoteAliasPrefix);

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RemoteAliasTitle))]
    private static void IndexRemoteAliases(SQLiteConnection db, string songIds)
    {
        var tracks = db.Query<RemoteAliasTitle>($"""
            SELECT m.Id,m.Title,m.Album,s.Kind
            FROM Music m JOIN WebDavSource s ON s.Id=m.SourceId
            WHERE m.SongId IN ({songIds}) AND (s.Kind=? AND m.Title LIKE '% (%.%)' OR s.Kind=?)
                AND m.IsDetached=0 AND COALESCE(m.IsCueContainer,0)=0 AND m.CueSheetId IS NULL
            """, NavidromeKind, FeiNiuKind);
        db.Execute($"DELETE FROM RemoteVersionAlias WHERE MusicId IN (SELECT Id FROM Music WHERE SongId IN ({songIds}))");
        foreach (var track in tracks)
        {
            string title = track.Kind == NavidromeKind ? ReadNavidromeTitle(track.Title) : track.Title;
            if (SongVersionPolicy.GetBucketKey(title, track.Album) is { } key)
                db.Execute("INSERT INTO RemoteVersionAlias(MusicId,MatchKey) VALUES(?,?)", track.Id, key);
        }
        QueueRemoteAliases(db, songIds);
    }

    private static string ReadNavidromeTitle(string title)
    {
        int start = title.LastIndexOf(" (", StringComparison.Ordinal);
        if (start < 1 || title[^1] != ')') return "";
        var domain = title.AsSpan(start + 2, title.Length - start - 3);
        int dot = domain.LastIndexOf('.');
        if (dot <= 0 || domain.Length - dot < 3 || Uri.CheckHostName(domain.ToString()) != UriHostNameType.Dns)
            return "";
        for (int i = 0; i < domain.Length; i++)
        {
            char c = domain[i];
            if (!char.IsAsciiLetter(c) && !(i <= dot && (char.IsAsciiDigit(c) || c is '.' or '-')))
                return "";
        }
        return title[..start];
    }

    private const string AliasCandidatesSql = """
        WITH Candidates AS (
            SELECT MusicId FROM VersionMatch WHERE MatchKey=?
            UNION
            SELECT MusicId FROM RemoteVersionAlias WHERE MatchKey=?
        )
        SELECT m.Id,m.SongId,m.SourceId,m.Path,m.Author,m.TrackNumber,m.DiskNumber,m.Duration AS DurationTicks,
            m.SampleRate,m.BitDepth,m.Extension,coalesce(w.Kind,-1) AS Kind,
            coalesce(r.Length,0) AS FileLength
        FROM Candidates c JOIN Music m ON m.Id=c.MusicId
        JOIN SongAutoLink l ON l.SongId=m.SongId AND l.IsExcluded=0
        JOIN Song s ON s.Id=m.SongId AND s.MergedIntoSongId IS NULL
        LEFT JOIN RemoteVersionAlias a ON a.MusicId=m.Id
        LEFT JOIN RemoteTrack r ON r.MusicId=m.Id AND r.SourceId=m.SourceId
        LEFT JOIN WebDavSource w ON w.Id=m.SourceId
        WHERE m.IsMissing=0 AND m.IsDetached=0 AND COALESCE(m.IsCueContainer,0)=0 AND m.CueSheetId IS NULL
            AND m.TrackNumber>0 AND m.Duration>0
            AND (m.SourceId=0 OR (a.MatchKey=? AND w.Kind IN (?,?) AND r.Missing=0 AND r.Length>0 AND r.Href<>''
                AND NOT EXISTS(SELECT 1 FROM Music v JOIN RemoteTrack x ON x.MusicId=v.Id AND x.SourceId=v.SourceId
                    WHERE v.SongId=m.SongId AND v.Id<>m.Id AND v.SourceId=m.SourceId
                        AND v.IsMissing=0 AND v.IsDetached=0 AND x.Missing=0 AND x.Href<>'')))
        ORDER BY m.Id
        """;

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RemoteAliasCandidate))]
    private async Task<int> ApplyRemoteAliasesAsync(string pendingKey, LyricsRepository lyrics, CancellationToken token)
    {
        if (!_hasRemoteCatalog)
        {
            await database.DeleteAsync<SongAutoLinkPendingRecord>(pendingKey).ConfigureAwait(false);
            return 0;
        }

        string key = pendingKey[RemoteAliasPrefix.Length..];
        object[] parameters = [key, key, key, NavidromeKind, FeiNiuKind];
        var candidates = await database.QueryAsync<RemoteAliasCandidate>(AliasCandidatesSql, parameters).ConfigureAwait(false);
        var local = candidates.Where(track => track.SourceId == 0).ToArray();
        var localGroups = local.Select(track => track.SongId).ToHashSet();
        var matches = new Dictionary<int, HashSet<int>>();
        var lengths = new Dictionary<int, long>();
        foreach (var remote in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (remote.SourceId == 0 || localGroups.Contains(remote.SongId)) continue;
            var credits = remote.Kind == NavidromeKind ? SongVersionPolicy.ArtistCredits(remote.Author) : null;
            foreach (var version in local)
            {
                if (remote.TrackNumber != version.TrackNumber || !SameDisc(remote, version) ||
                    Math.Abs(remote.DurationTicks - version.DurationTicks) >= TimeSpan.TicksPerSecond ||
                    string.IsNullOrEmpty(remote.Extension) ||
                    !string.Equals(remote.Extension, version.Extension, StringComparison.OrdinalIgnoreCase) ||
                    credits is not null && (credits.Count == 0 || !credits.SetEquals(SongVersionPolicy.ArtistCredits(version.Author))) ||
                    remote.Kind == FeiNiuKind && (remote.SampleRate <= 0 || remote.SampleRate != version.SampleRate ||
                                               remote.BitDepth <= 0 || remote.BitDepth != version.BitDepth))
                    continue;

                if (!lengths.TryGetValue(version.Id, out long length))
                {
                    length = GetLocalLength(version.Path);
                    lengths.Add(version.Id, length);
                }
                if (length != remote.FileLength) continue;
                if (!matches.TryGetValue(remote.SongId, out var targetSongs))
                    matches.Add(remote.SongId, targetSongs = []);
                targetSongs.Add(version.SongId);
            }
        }

        // An already linked copy reserves that album slot for its connection.
        var routes = new HashSet<(int LocalSongId, int SourceId)>();
        var ambiguous = new HashSet<(int LocalSongId, int SourceId)>();
        var mapped = new List<(int RemoteSongId, int LocalSongId, int SourceId)>();
        foreach (var remote in candidates.Where(track => track.SourceId > 0)
            .DistinctBy(track => (track.SongId, track.SourceId)))
        {
            int localSongId = remote.SongId;
            if (!localGroups.Contains(localSongId))
            {
                if (!matches.TryGetValue(remote.SongId, out var choices)) continue;
                if (choices.Count != 1)
                {
                    foreach (int choice in choices) ambiguous.Add((choice, remote.SourceId));
                    continue;
                }
                localSongId = choices.Single();
                mapped.Add((remote.SongId, localSongId, remote.SourceId));
            }
            if (!routes.Add((localSongId, remote.SourceId))) ambiguous.Add((localSongId, remote.SourceId));
        }
        var groups = mapped.Where(match => !ambiguous.Contains((match.LocalSongId, match.SourceId)))
            .GroupBy(match => match.LocalSongId)
            .Select(group => group.Select(match => match.RemoteSongId).Append(group.Key).Distinct().ToArray()).ToArray();
        await lyrics.EnsureSharedForSongsAsync(groups.SelectMany(group => group).ToArray(), token).ConfigureAwait(false);

        int linked = 0;
        await database.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            if (!db.Query<RemoteAliasCandidate>(AliasCandidatesSql, parameters).SequenceEqual(candidates)) return;
            foreach (var candidate in candidates)
                if (db.Find<SongAutoLinkDirtyRecord>(candidate.SongId) is not null) return;
            foreach (var group in groups)
            {
                string ids = string.Join(',', group);
                var songs = db.Query<SongRecord>($"SELECT * FROM Song WHERE Id IN ({ids}) ORDER BY Id");
                if (songs.Count != group.Length || songs.Exists(song => db.Find<SongLyricsRecord>(song.Id) is null)) return;
                if (HasCueAlternatives(db, songs)) continue;
                MergeAutomaticBucket(db, songs, token);
                linked += songs.Count - 1;
            }
            db.Delete<SongAutoLinkPendingRecord>(pendingKey);
        }).ConfigureAwait(false);
        return linked;
    }

    private static long GetLocalLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return 0;
        }
    }

    private static bool SameDisc(RemoteAliasCandidate remote, RemoteAliasCandidate local)
    {
        if (remote.Kind == FeiNiuKind)
            return Math.Max(remote.DiskNumber, 1) == Math.Max(local.DiskNumber, 1);
        return remote.DiskNumber > 0 && remote.DiskNumber == local.DiskNumber;
    }

    private sealed class RemoteAliasTitle
    {
        public int Id { get; set; }
        public int Kind { get; set; }
        public string Title { get; set; } = "";
        public string Album { get; set; } = "";
    }

    private sealed record RemoteAliasCandidate
    {
        public int Id { get; set; }
        public int SongId { get; set; }
        public int SourceId { get; set; }
        public int Kind { get; set; }
        public string Path { get; set; } = "";
        public string Author { get; set; } = "";
        public int TrackNumber { get; set; }
        public int DiskNumber { get; set; }
        public int SampleRate { get; set; }
        public int BitDepth { get; set; }
        public string Extension { get; set; } = "";
        public long DurationTicks { get; set; }
        public long FileLength { get; set; }
    }
}

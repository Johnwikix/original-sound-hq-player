using SQLite;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

/// <summary>Favorite files transfer logical Song selections. Resolving a locator never opens or imports its media.</summary>
internal static class FavoriteM3u8Transfer
{
    private const string RemoteScheme = "osp-remote";
    private const int WriteBatchSize = 128;
    internal sealed record Candidate(MusicPlaylistFile.Entry Entry, int DirectCueTrack, int SongId,
        long SongRevision, int MusicId, long MusicRevision, bool WasFavorite);
    internal readonly record struct AppliedFavorite(int SongId, int Order);
    internal sealed record Commit(FavoriteM3u8ImportResult Result, List<AppliedFavorite> Applied);
    private readonly record struct SourceIdentity(string Scope, bool IsDav, int ConfigurationRevision);

    private sealed class Catalog
    {
        internal readonly Dictionary<int, SongRecord> Songs;
        internal readonly Dictionary<MusicPlaylistFile.TrackKey, List<Music>> Local = [];
        internal readonly Dictionary<string, SortedDictionary<int, List<Music>>> Cues = new(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, List<Music>> Remote = new(StringComparer.Ordinal);
        internal readonly HashSet<string> RemoteSources;
        internal readonly HashSet<string> UnverifiedRemoteTracks = new(StringComparer.Ordinal);

        internal Catalog(SQLiteConnection db, CancellationToken token)
        {
            Songs = db.Query<SongRecord>("""
                SELECT Id,IsFavorite,FavoriteOrder,Revision FROM Song WHERE MergedIntoSongId IS NULL
                """).ToDictionary(song => song.Id);
            var scopeById = ReadRemoteScopes(db);
            RemoteSources = scopeById.Values.Select(source => source.Scope).ToHashSet(StringComparer.Ordinal);
            var remoteByMusic = db.Query<RemoteTrack>("SELECT MusicId,SourceId,Href,SeenRun FROM RemoteTrack")
                .ToDictionary(track => track.MusicId);
            foreach (var music in db.Query<Music>("""
                SELECT Id,SongId,Title,Author,Path,SourceId,CuePath,CueTrackNo,CueMappingActive,StartSample,EndSample,
                    SampleRate,IsCueContainer,IsMissing,MetadataRevision
                FROM Music WHERE IsDetached=0 AND COALESCE(IsCueContainer,0)=0 ORDER BY Id
                """))
            {
                token.ThrowIfCancellationRequested();
                if (!Songs.ContainsKey(music.SongId)) continue;
                if (music.IsRemote)
                {
                    if (RemoteLocator(music, scopeById, remoteByMusic, out bool verified) is { } locator)
                    {
                        if (verified) Add(Remote, locator, music);
                        else UnverifiedRemoteTracks.Add(locator);
                    }
                    continue;
                }
                if (MusicPlaylistFile.TrackKey.From(music) is not { } key) continue;
                Add(Local, key, music);
                if (key.CueTrack > 0)
                {
                    if (!Cues.TryGetValue(key.CuePath, out var tracks)) Cues.Add(key.CuePath, tracks = []);
                    Add(tracks, key.CueTrack, music);
                }
            }
        }

        internal (Music? Music, FavoriteM3u8ItemStatus Status) Resolve(MusicPlaylistFile.Entry entry, int directCueTrack = 0)
        {
            if (MusicPlaylistFile.IsRemote(entry.Path))
            {
                if (!TryReadRemoteLocator(entry.Path, out string scope, out string locator) || !RemoteSources.Contains(scope))
                    return (null, FavoriteM3u8ItemStatus.UnverifiedRemote);
                if (!Remote.TryGetValue(locator, out var remote) && UnverifiedRemoteTracks.Contains(locator))
                    return (null, FavoriteM3u8ItemStatus.UnverifiedRemote);
                return UniqueSong(remote, entry, checkCueRange: false);
            }
            if (directCueTrack > 0 && Cues.TryGetValue(entry.Path, out var group))
            {
                group.TryGetValue(directCueTrack, out var tracks);
                return UniqueSong(tracks, entry, checkCueRange: false);
            }
            if (MusicPlaylistFile.TrackKey.From(entry) is not { } key) return (null, FavoriteM3u8ItemStatus.Unmatched);
            Local.TryGetValue(key, out var local);
            return UniqueSong(local, entry, checkCueRange: key.CueTrack > 0);
        }

        private static (Music? Music, FavoriteM3u8ItemStatus Status) UniqueSong(List<Music>? candidates,
            MusicPlaylistFile.Entry entry, bool checkCueRange)
        {
            Music? match = null;
            if (candidates is not null)
                foreach (var candidate in candidates)
                {
                    if (checkCueRange && (!MatchesSampleTime(entry.CueStart, candidate.StartSample, candidate.SampleRate) ||
                        !MatchesSampleTime(entry.CueStop, candidate.EndSample, candidate.SampleRate))) continue;
                    if (match is not null && match.SongId != candidate.SongId) return (null, FavoriteM3u8ItemStatus.Ambiguous);
                    if (match is null || match.IsMissing && !candidate.IsMissing) match = candidate;
                }
            return (match, match is null ? FavoriteM3u8ItemStatus.Unmatched : FavoriteM3u8ItemStatus.New);
        }

        private static void Add<TKey>(IDictionary<TKey, List<Music>> index, TKey key, Music music) where TKey : notnull
        {
            if (!index.TryGetValue(key, out var rows)) index.Add(key, rows = []);
            rows.Add(music);
        }
    }

    internal static async Task<FavoriteM3u8ImportPreview> PreviewAsync(SQLiteAsyncConnection db, string path,
        IReadOnlyList<FavoriteM3u8PathMapping>? mappings, CancellationToken token)
    {
        string source = MusicPlaylistFile.NormalizeSourcePath(path);
        var prefixes = ValidateMappings(mappings);
        string content = await File.ReadAllTextAsync(source, token).ConfigureAwait(false);
        var entries = MusicPlaylistFile.Parse(content, source);
        List<FavoriteM3u8Item> items = new(entries.Count);
        List<Candidate> candidates = new(entries.Count);
        if (entries.Count == 0) return new(source, items, candidates);

        // Only copy catalog data under the database reader lock. Resolving and grouping stay off the UI thread.
        Catalog? snapshot = null;
        await db.RunInTransactionAsync(tx =>
        {
            token.ThrowIfCancellationRequested();
            snapshot = new Catalog(tx, token);
        }).ConfigureAwait(false);
        var catalog = snapshot!;
        HashSet<int> seen = [];
        foreach (var original in entries)
        {
            token.ThrowIfCancellationRequested();
            var entry = MapEntry(original, prefixes);
            string title = MusicPlaylistFile.DisplayTitle(original);
            if (entry.IsCueSheet && catalog.Cues.TryGetValue(entry.Path, out var tracks))
                foreach (var track in tracks.Keys) Add(entry, original.Path, title, track);
            else Add(entry, original.Path, title, 0);
        }
        return new(source, items, candidates);

        void Add(MusicPlaylistFile.Entry entry, string originalPath, string title, int directCueTrack)
        {
            var (music, status) = catalog.Resolve(entry, directCueTrack);
            if (music is not null)
            {
                var song = catalog.Songs[music.SongId];
                if (directCueTrack > 0) title = music.Title;
                if (!seen.Add(song.Id)) status = FavoriteM3u8ItemStatus.Duplicate;
                else
                {
                    status = song.IsFavorite ? FavoriteM3u8ItemStatus.AlreadyFavorite : FavoriteM3u8ItemStatus.New;
                    candidates.Add(new(entry, directCueTrack, song.Id, song.Revision, music.Id, music.MetadataRevision, song.IsFavorite));
                }
            }
            items.Add(new(title, originalPath, status));
        }
    }

    internal static async Task<FavoriteM3u8ExportPreview> PreviewExportAsync(SQLiteAsyncConnection db, CancellationToken token)
    {
        List<SongRecord> songs = [];
        List<Music> versions = [];
        Dictionary<int, SourceIdentity> remoteScopes = [];
        Dictionary<int, RemoteTrack> remotes = [];
        await db.RunInTransactionAsync(tx =>
        {
            token.ThrowIfCancellationRequested();
            songs = tx.Query<SongRecord>("SELECT Id,Title,PreferredMusicId,FavoriteOrder FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL");
            if (songs.Count == 0) return;
            versions = tx.Query<Music>("""
                SELECT m.Id,m.SongId,m.SourceId,m.Title,m.Author,m.Duration,m.Path,m.CuePath,m.CueTrackNo,m.SampleRate,
                    m.StartSample,m.EndSample,m.IsMissing,m.IsDetached,m.IsCueContainer,m.CueMappingActive,
                    m.EncodingKind,m.Extension,m.CodecId,m.BitDepth,m.BitRate,m.Channel
                FROM Music m JOIN Song s ON s.Id=m.SongId WHERE s.IsFavorite=1 AND s.MergedIntoSongId IS NULL ORDER BY m.Id
                """);
            remoteScopes = ReadRemoteScopes(tx);
            remotes = tx.Query<RemoteTrack>("""
                SELECT r.MusicId,r.SourceId,r.Href,r.SeenRun FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId
                JOIN Song s ON s.Id=m.SongId WHERE s.IsFavorite=1 AND s.MergedIntoSongId IS NULL
                """).ToDictionary(track => track.MusicId);
        }).ConfigureAwait(false);

        var bySong = versions.ToLookup(music => music.SongId);
        var export = new List<(SongRecord Song, Music? Music, string? Path)>(songs.Count);
        foreach (var song in songs)
        {
            token.ThrowIfCancellationRequested();
            var group = bySong[song.Id].ToArray();
            // Pick the normal representative with a usable locator. A missing/detached saved path is still a reference.
            var ordered = SongVersionPolicy.Order(group.Where(IsActiveLocator).ToArray(), song.PreferredMusicId);
            (Music Music, string Path)? selected = FindExportVersion(ordered, remoteScopes, remotes)
                ?? FindExportVersion(group.Where(music => !IsActiveLocator(music)), remoteScopes, remotes);
            export.Add((song, selected?.Music, selected?.Path));
        }
        export.Sort(static (a, b) =>
        {
            int order = b.Song.FavoriteOrder.CompareTo(a.Song.FavoriteOrder);
            if (order != 0) return order;
            int version = (a.Music?.Id ?? int.MaxValue).CompareTo(b.Music?.Id ?? int.MaxValue);
            return version != 0 ? version : a.Song.Id.CompareTo(b.Song.Id);
        });
        StringBuilder content = new StringBuilder().AppendLine("#EXTM3U");
        List<FavoriteM3u8Item> skipped = [];
        foreach (var (song, music, path) in export)
        {
            token.ThrowIfCancellationRequested();
            if (music is not null && path is not null) MusicPlaylistFile.WriteEntry(content, music, path);
            else skipped.Add(new(song.Title, "", FavoriteM3u8ItemStatus.Unmatched));
        }
        return new(songs.Count - skipped.Count, skipped, content.ToString());
    }

    internal static async Task<FavoriteM3u8ExportResult> WriteAsync(string path, FavoriteM3u8ExportPreview preview,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (preview.Writable == 0) return new(0, preview.SkippedItems.Count);
        string target = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.part");
        try
        {
            await File.WriteAllTextAsync(temporary, preview.Content, Encoding.UTF8, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new(preview.Writable, preview.SkippedItems.Count);
    }

    // Called within the favorite store's transaction and under the same service gate as a favorite toggle.
    internal static (IReadOnlyList<LastFmFavoriteChange> Changes, Commit Result) ApplyInTransaction(SQLiteConnection db,
        FavoriteM3u8ImportPreview preview, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var catalog = new Catalog(db, token);
        List<Music> add = new(preview.NewCount);
        int already = 0, changed = 0;
        foreach (var candidate in preview.Candidates)
        {
            token.ThrowIfCancellationRequested();
            var (music, _) = catalog.Resolve(candidate.Entry, candidate.DirectCueTrack);
            if (music is null || music.SongId != candidate.SongId || music.Id != candidate.MusicId ||
                music.MetadataRevision != candidate.MusicRevision)
            {
                changed++;
                continue;
            }
            var song = catalog.Songs[music.SongId];
            if (song.IsFavorite) already++;
            else if (candidate.WasFavorite || song.Revision != candidate.SongRevision) changed++;
            else add.Add(music);
        }

        List<LastFmFavoriteChange> changes = new(add.Count);
        List<AppliedFavorite> applied = new(add.Count);
        if (add.Count == 0) return (changes, new(new(0, already, changed), applied));
        int highestOrder = db.ExecuteScalar<int>("SELECT COALESCE(MAX(FavoriteOrder),0) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL");
        if ((long)highestOrder + add.Count > int.MaxValue)
            throw new InvalidOperationException("The favorite order cannot accommodate new entries.");
        int order = Math.Max(0, highestOrder) + add.Count;
        foreach (var music in add)
        {
            applied.Add(new(music.SongId, order));
            changes.Add(new(music.Id, new(music.Title?.Trim() ?? "", music.Author?.Trim() ?? "", "", 0), true, order));
            order--;
        }
        for (int offset = 0; offset < applied.Count; offset += WriteBatchSize)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(WriteBatchSize, applied.Count - offset);
            object[] args = new object[size * 2];
            for (int index = 0; index < size; index++)
            {
                args[index * 2] = applied[offset + index].SongId;
                args[index * 2 + 1] = applied[offset + index].Order;
            }
            string values = string.Join(',', Enumerable.Repeat("(?,?)", size));
            db.Execute($"""
                WITH Incoming(SongId,Position) AS (VALUES {values})
                UPDATE Song SET IsFavorite=1,FavoriteOrder=Incoming.Position,Revision=Revision+1
                FROM Incoming WHERE Song.Id=Incoming.SongId
                """, args);
            db.Execute($"""
                WITH Incoming(SongId,Position) AS (VALUES {values})
                UPDATE Music SET IsFavorite=1,[Order]=Incoming.Position FROM Incoming WHERE Music.SongId=Incoming.SongId
                """, args);
        }
        token.ThrowIfCancellationRequested();
        return (changes, new(new(applied.Count, already, changed), applied));
    }

    internal static async Task<List<SongRecord>> ReadCurrentFavoritesAsync(SQLiteAsyncConnection db,
        IReadOnlyList<AppliedFavorite> favorites)
    {
        List<SongRecord> rows = new(favorites.Count);
        await db.RunInTransactionAsync(tx =>
        {
            for (int offset = 0; offset < favorites.Count; offset += WriteBatchSize)
            {
                int size = Math.Min(WriteBatchSize, favorites.Count - offset);
                object[] ids = new object[size];
                for (int i = 0; i < size; i++) ids[i] = favorites[offset + i].SongId;
                string parameters = string.Join(',', Enumerable.Repeat("?", size));
                rows.AddRange(tx.Query<SongRecord>(
                    $"SELECT Id,IsFavorite,FavoriteOrder FROM Song WHERE MergedIntoSongId IS NULL AND Id IN ({parameters})", ids));
            }
        }).ConfigureAwait(false);
        return rows;
    }

    private static bool IsActiveLocator(Music music) => !music.IsDetached && !music.IsCueContainer &&
        (!music.IsCueTrack || music.CueMappingActive);

    private static (Music, string)? FindExportVersion(IEnumerable<Music> versions, Dictionary<int, SourceIdentity> remoteScopes,
        Dictionary<int, RemoteTrack> remotes)
    {
        foreach (var music in versions)
        {
            string? path;
            if (music.IsRemote)
            {
                path = RemoteLocator(music, remoteScopes, remotes, out bool verified);
                if (!verified) continue;
            }
            else path = MusicPlaylistFile.NormalizeLocalPath(music.Path);
            if (path is null || path.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 || path.StartsWith('#')) continue;
            if (music.IsCueTrack && (music.SampleRate <= 0 || music.EndSample <= music.StartSample ||
                MusicPlaylistFile.NormalizeLocalPath(music.CuePath) is null || music.CuePath.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)) continue;
            return (music, path);
        }
        return null;
    }

    private static bool MatchesSampleTime(string? text, long sample, int rate) =>
        text is null || rate > 0 && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
        Math.Abs(seconds * rate - sample) <= 0.51;

    private static List<FavoriteM3u8PathMapping> ValidateMappings(IReadOnlyList<FavoriteM3u8PathMapping>? mappings)
    {
        List<FavoriteM3u8PathMapping> result = [];
        if (mappings is null) return result;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in mappings)
        {
            string? source = MusicPlaylistFile.NormalizeLocalPath(mapping.SourceDirectory);
            string? target = MusicPlaylistFile.NormalizeLocalPath(mapping.TargetDirectory);
            if (source is null || target is null)
                throw new ArgumentException("Favorite path mappings require absolute local or UNC directories.", nameof(mappings));
            if (!seen.Add(Path.TrimEndingDirectorySeparator(source)))
                throw new ArgumentException("A favorite source directory can only be mapped once.", nameof(mappings));
            result.Add(new(source, target));
        }
        result.Sort(static (a, b) => b.SourceDirectory.Length.CompareTo(a.SourceDirectory.Length));
        return result;
    }

    private static MusicPlaylistFile.Entry MapEntry(MusicPlaylistFile.Entry entry, List<FavoriteM3u8PathMapping> mappings)
    {
        if (mappings.Count == 0 || MusicPlaylistFile.IsRemote(entry.Path)) return entry;
        string path = Map(entry.Path, mappings);
        string? marker = entry.Cue;
        if (entry.TryGetCue(out int track, out string cue))
            marker = MusicPlaylistFile.CueMarker(track, Map(cue, mappings), path);
        return entry with { Path = path, Cue = marker };
    }

    private static string Map(string path, List<FavoriteM3u8PathMapping> mappings)
    {
        foreach (var mapping in mappings)
            if (LibraryPath.IsWithin(path, mapping.SourceDirectory))
                return Path.GetFullPath(Path.GetRelativePath(mapping.SourceDirectory, path), mapping.TargetDirectory);
        return path;
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RemoteScope))]
    private static Dictionary<int, SourceIdentity> ReadRemoteScopes(SQLiteConnection db)
    {
        Dictionary<int, SourceIdentity> scopes = [];
        foreach (var source in db.Query<RemoteScope>("""
            SELECT s.Id,s.Kind,s.BaseUri,s.UserName,s.ConfigurationRevision,COALESCE(r.AccountKey,'') AS AccountKey
            FROM WebDavSource s LEFT JOIN RemoteSyncSource r ON r.SourceId=s.Id
            """))
        {
            if (source.Kind == RemoteSourceKind.WebDav)
            {
                if (WebDavSource.GetDavCatalogNamespace(source.BaseUri, source.UserName) is { } dav)
                    scopes.Add(source.Id, new(dav, true, source.ConfigurationRevision));
                continue;
            }
            if (string.IsNullOrWhiteSpace(source.AccountKey) || !Uri.TryCreate(source.BaseUri, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                continue;
            string endpoint = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            string scope = Digest(FormattableString.Invariant($"{(int)source.Kind}\n{endpoint}\n{source.AccountKey}"));
            scopes.Add(source.Id, new(scope, false, source.ConfigurationRevision));
        }
        return scopes;
    }

    private static string? RemoteLocator(Music music, Dictionary<int, SourceIdentity> scopes, Dictionary<int, RemoteTrack> tracks,
        out bool verified)
    {
        verified = false;
        if (!scopes.TryGetValue(music.SourceId, out var scope) || !tracks.TryGetValue(music.Id, out var track) ||
            track.SourceId != music.SourceId || string.IsNullOrWhiteSpace(track.Href)) return null;

        if (!scope.IsDav) verified = true;
        else
        {
            // Older rows have no account stamp. Only the original unedited configuration is safe to infer.
            string run = track.SeenRun ?? "";
            int marker = run.IndexOf('/');
            verified = marker >= 0 ? run.AsSpan(marker + 1).SequenceEqual(scope.Scope) : scope.ConfigurationRevision == 0;
        }
        return $"{RemoteScheme}://{scope.Scope}/{Digest(track.Href)}";
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool TryReadRemoteLocator(string path, out string scope, out string locator)
    {
        scope = locator = "";
        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || uri.Scheme != RemoteScheme || uri.Port != -1 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        if (uri.AbsolutePath.Length != 65 || uri.AbsolutePath[0] != '/') return false;
        string hash = uri.AbsolutePath[1..];
        if (uri.Host.Length != 64 || hash.Length != 64 || !uri.Host.All(char.IsAsciiHexDigit) || !hash.All(char.IsAsciiHexDigit)) return false;
        scope = uri.Host.ToLowerInvariant();
        locator = $"{RemoteScheme}://{scope}/{hash.ToLowerInvariant()}";
        return true;
    }

    private sealed class RemoteScope
    {
        public int Id { get; set; }
        public RemoteSourceKind Kind { get; set; }
        public string BaseUri { get; set; } = "";
        public string UserName { get; set; } = "";
        public string AccountKey { get; set; } = "";
        public int ConfigurationRevision { get; set; }
    }
}

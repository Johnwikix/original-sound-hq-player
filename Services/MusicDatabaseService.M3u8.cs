using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    private readonly RemoteAudioCache _playlistAudioCache;

    private readonly record struct PlaylistTrackRequest(MusicPlaylistFile.TrackKey Track, string? Start = null, string? Stop = null)
    {
        internal static PlaylistTrackRequest? From(MusicPlaylistFile.Entry entry) =>
            MusicPlaylistFile.TrackKey.From(entry) is { } track
                ? new(track, track.CueTrack > 0 ? entry.CueStart : null, track.CueTrack > 0 ? entry.CueStop : null)
                : null;
    }

    private sealed record PreparedPlaylistTrack(Music? Hint, Music? Parsed = null, LyricsDocument? Lyrics = null,
        CueSheetReader? Cue = null, bool IsUnavailable = false);

    private sealed class M3u8ImportBatch
    {
        internal readonly MusicPlaylistFile.LibraryIndex Index = new([]);
        internal readonly HashSet<string> IndexedPaths = new(StringComparer.Ordinal);
        internal readonly Dictionary<int, RemoteAudioCache.CompleteFileAvailability> ProbedRemoteAvailability = [];
        internal readonly Dictionary<string, CueText> CueTexts = new(StringComparer.OrdinalIgnoreCase);
        internal int CachedCueTextSize;
        internal readonly Dictionary<string, CueInput> CueSources = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> UnreadablePaths = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<int> NewPlaylists = [];
        internal bool PlaylistsChanged;
        internal bool LibraryChanged;
        internal bool GroupingNeeded;
    }

    public Task<IReadOnlyList<M3u8ImportResult>> ImportM3u8FilesAsync(IReadOnlyList<string> paths,
        Func<M3u8ImportConflict, CancellationToken, Task<bool>> confirmReplace, CancellationToken cancellationToken = default)
        => Task.Run(() => ImportM3u8BatchAsync(paths, confirmReplace, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<M3u8ImportResult>> ImportM3u8BatchAsync(IReadOnlyList<string> paths,
        Func<M3u8ImportConflict, CancellationToken, Task<bool>> confirmReplace, CancellationToken token)
    {
        await WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        var batch = new M3u8ImportBatch();
        var results = new List<M3u8ImportResult>(paths.Count);
        try
        {
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    results.Add(await ImportM3u8FileAsync(path, confirmReplace, batch, token).ConfigureAwait(false));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "M3U8 import failed: {Path}", path);
                    results.Add(new(path, path, M3u8ImportStatus.Failed));
                }
            }
            return results;
        }
        finally
        {
            // Earlier complete transactions survive cancellation or a later file's failure.
            try
            {
                if (batch.GroupingNeeded) await Versions.ApplyAutomaticLinksAsync(Lyrics).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not update song grouping after M3U8 import");
            }
            finally
            {
                if (batch.LibraryChanged || batch.PlaylistsChanged || _librarySnapshotRequired)
                {
                    await PublishM3u8ChangesAsync(batch).ConfigureAwait(false);
                    RemoteSyncDataChanged?.Invoke();
                }
                else if (batch.ProbedRemoteAvailability.Count > 0)
                {
                    await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                    {
                        if (!AppViewModel.CanPublishState || !ApplyPlaylistCacheAvailability(batch)) return Task.CompletedTask;
                        AppViewModel.RefreshPlayListSummaries();
                        return AppViewModel.RefreshPlayListSongMapping();
                    }).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<M3u8ImportResult> ImportM3u8FileAsync(string path,
        Func<M3u8ImportConflict, CancellationToken, Task<bool>> confirmReplace, M3u8ImportBatch batch, CancellationToken token)
    {
        path = MusicPlaylistFile.NormalizeSourcePath(path);
        string pathKey = path.ToUpperInvariant();
        string name = Path.GetFileNameWithoutExtension(path);
        byte[] data = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        string hash = Convert.ToHexString(SHA256.HashData(data));
        var expected = await M3u8ImportStore.ReadAsync(_dbConnection, pathKey).ConfigureAwait(false);
        bool unchanged = expected?.Version.FileHash == hash;
        if (unchanged && expected is { } same &&
            same.Unavailable.Count == 0)
            return new(path, same.Version.Name, M3u8ImportStatus.Unchanged, same.EntryCount, same.Unavailable.Count);

        List<MusicPlaylistFile.Entry> entries = [];
        IReadOnlyList<MusicPlaylistFile.Entry> pathsToResolve;
        if (unchanged)
        {
            var members = expected!.Unavailable.AsEnumerable();
            // A blocked playlist can still report the availability of its already-pinned cached remote versions.
            if (expected.Version.RemoteBlock != M3u8ImportConflictReason.None)
                members = members.Where(row => row.RequestedMusicId is not null && MusicPlaylistFile.IsRemote(row.M3u8Path!));
            pathsToResolve = members.Select(MusicPlaylistFile.Entry.From).ToArray();
        }
        else
        {
            using var reader = new StreamReader(new MemoryStream(data, writable: false));
            entries = MusicPlaylistFile.Parse(reader.ReadToEnd(), path);
            if (expected is { } old)
            {
                if (old.Version.RemoteBlock != M3u8ImportConflictReason.None)
                    return new(path, old.Version.Name, M3u8ImportStatus.Conflict, old.EntryCount, old.Unavailable.Count, old.Version.RemoteBlock);
                var conflict = new M3u8ImportConflict(path, old.Version.Name, old.Version.ImportedMembers != old.Version.CurrentMembers);
                if (!await confirmReplace(conflict, token).ConfigureAwait(false))
                    return new(path, old.Version.Name, M3u8ImportStatus.Declined, old.EntryCount, old.Unavailable.Count);
            }
            pathsToResolve = entries;
        }
        token.ThrowIfCancellationRequested();
        var cueExpansions = new Dictionary<string, List<MusicPlaylistFile.Entry>>(StringComparer.OrdinalIgnoreCase);
        var cachedRemoteTracks = new Dictionary<int, RemoteTrack>();
        Dictionary<PlaylistTrackRequest, PreparedPlaylistTrack> prepared = pathsToResolve.Count == 0
            ? [] : await PrepareM3u8TracksAsync(pathsToResolve, batch, cueExpansions, cachedRemoteTracks, token).ConfigureAwait(false);
        if (unchanged && prepared.Count == 0 && cueExpansions.Count == 0)
            return new(path, expected!.Version.Name, M3u8ImportStatus.Unchanged, expected.EntryCount, expected.Unavailable.Count);
        if (!unchanged && cueExpansions.Count > 0)
        {
            List<MusicPlaylistFile.Entry> expanded = new(entries.Count);
            foreach (var entry in entries)
            {
                if (entry.IsCueSheet && cueExpansions.TryGetValue(entry.Path, out var tracks)) expanded.AddRange(tracks);
                else expanded.Add(entry);
            }
            entries = expanded;
        }
        var resolved = new Dictionary<(PlaylistTrackRequest Track, int? Requested), Music?>();
        var verifiedCueSources = new Dictionary<CueSheetReader, bool>(ReferenceEqualityComparer.Instance);
        var verifiedRemoteTracks = new Dictionary<int, RemoteTrack?>();
        var verifiedCacheFiles = new Dictionary<int, RemoteAudioCache.CompleteFileAvailability>();
        bool externalChanged = false;
        bool writesCue = prepared.Values.Any(static item => item.Cue is not null);
        if (writesCue) await _metadataGate.WaitAsync(token).ConfigureAwait(false);
        M3u8ImportStore.Change change;
        try
        {
            change = await M3u8ImportStore.ApplyAsync(_dbConnection, pathKey, name, hash, expected, entries, cueExpansions, Resolve, token,
                cachedRemoteTracks.Count == 0 ? null : IsCachedRemoteCurrent).ConfigureAwait(false);
        }
        finally
        {
            if (writesCue) _metadataGate.Release();
        }
        if (change.Status is M3u8ImportStatus.Imported or M3u8ImportStatus.Updated)
        {
            if (change.Status == M3u8ImportStatus.Imported) batch.NewPlaylists.Add(change.PlaylistId);
            batch.PlaylistsChanged = true;
        }
        if (externalChanged)
        {
            batch.LibraryChanged = true;
            batch.GroupingNeeded = true;
        }
        foreach (var track in resolved.Values)
        {
            if (track is not null) batch.Index.Add(track);
        }

        return new(path, expected?.Version.Name ?? name, change.Status, change.EntryCount, change.UnavailableCount, change.ConflictReason);

        bool IsCachedRemoteCurrent(SQLiteConnection db, int id)
        {
            if (!cachedRemoteTracks.TryGetValue(id, out var expectedRemote)) return false;
            if (!verifiedRemoteTracks.TryGetValue(id, out var currentRemote))
            {
                currentRemote = db.FindWithQuery<RemoteTrack>(RemotePlaylistTrackSql, id, expectedRemote.SourceId);
                if (currentRemote is not null && !RemoteTrackResource.IsSameVersion(expectedRemote, currentRemote))
                    currentRemote = null;
                verifiedRemoteTracks.Add(id, currentRemote);
            }
            if (currentRemote is null)
            {
                // A changed catalog row has its own availability status; do not publish evidence for its predecessor.
                batch.ProbedRemoteAvailability.Remove(id);
                return false;
            }
            if (!verifiedCacheFiles.TryGetValue(id, out var availability) || availability.Revision != _playlistAudioCache.ContentsRevision)
            {
                availability = ReadPlaylistCacheAvailability(currentRemote);
                verifiedCacheFiles[id] = availability;
                batch.ProbedRemoteAvailability[id] = availability;
            }
            return availability.Exists;
        }

        Music? Resolve(SQLiteConnection db, MusicPlaylistFile.Entry entry, int? requested)
        {
            if (PlaylistTrackRequest.From(entry) is not { } request || !prepared.TryGetValue(request, out var ready) || ready.IsUnavailable)
                return null;
            if (resolved.TryGetValue((request, requested), out var music))
                return music is { IsMissing: true, SourceId: not 0 } && !IsCachedRemoteCurrent(db, music.Id) ? null : music;
            if (ready.Cue is { } sourceGroup)
            {
                if (!verifiedCueSources.TryGetValue(sourceGroup, out bool current))
                {
                    current = sourceGroup.IsCurrent();
                    verifiedCueSources.Add(sourceGroup, current);
                }
                if (!current) return null;
            }
            // The reads ran outside the SQLite writer. Revalidate the exact version before pinning it.
            music = FindCurrentPlaylistTrack(db, entry, requested ?? ready.Hint?.Id, requireHint: requested is not null,
                expectedCue: ready.Cue is null ? null : ready.Parsed,
                isRemoteCached: cachedRemoteTracks.Count == 0 ? null : IsCachedRemoteCurrent);
            bool changed = false;
            if (music is null && ready.Parsed is { } parsed)
            {
                if (ready.Cue is { } cue)
                {
                    // A mixed list may explicitly request both the whole source and one of its CUE tracks.
                    // Resolve the whole source first so assigning CUE ownership cannot hide that occurrence.
                    var wholeSource = new PlaylistTrackRequest(new(request.Track.Path, 0, ""));
                    if (!unchanged && prepared.ContainsKey(wholeSource))
                        Resolve(db, new(entry.Path, null, null, null, null), null);
                    music = CommitPlaylistCueTrack(db, cue, parsed, requested, out changed);
                }
                else if (requested is null || db.Find<Music>(requested.Value) is { } prior &&
                    MusicPlaylistFile.Matches(entry, prior, includeUnavailable: true))
                {
                    // Force recovery of the original library row when repairing a pinned occurrence.
                    parsed.Id = requested.GetValueOrDefault();
                    var write = CommitScanMusic(db, parsed, ready.Lyrics);
                    changed = write.Added is not null || write.Updated > 0;
                    music = FindCurrentPlaylistTrack(db, entry, requested ?? parsed.Id, requireHint: requested is not null);
                }
            }
            if (changed && !externalChanged)
            {
                EnsureExternalFolder(db);
                externalChanged = true;
            }
            resolved.Add((request, requested), music);
            return music;
        }
    }

    private async Task<Dictionary<PlaylistTrackRequest, PreparedPlaylistTrack>> PrepareM3u8TracksAsync(
        IReadOnlyList<MusicPlaylistFile.Entry> entries, M3u8ImportBatch batch,
        Dictionary<string, List<MusicPlaylistFile.Entry>> cueExpansions, Dictionary<int, RemoteTrack> cachedRemoteTracks, CancellationToken token)
    {
        Dictionary<PlaylistTrackRequest, PreparedPlaylistTrack> prepared = [];
        HashSet<PlaylistTrackRequest> seen = [];
        HashSet<string> readable = new(StringComparer.OrdinalIgnoreCase);
        await ReadM3u8CandidatesAsync(entries, batch, readable, token).ConfigureAwait(false);
        var cues = new Dictionary<(string Sheet, string Audio), CueSheetReader?>();
        var attemptedSheets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parser = new Lyrics.LyricsParser();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.IsCueSheet)
            {
                if (attemptedSheets.Add(entry.Path))
                    await ExpandCueSheetAsync(entry.Path).ConfigureAwait(false);
                continue;
            }
            if (PlaylistTrackRequest.From(entry) is not { } request || !seen.Add(request) || prepared.ContainsKey(request)) continue;
            var hint = batch.Index.Find(entry);
            if (MusicPlaylistFile.IsRemote(entry.Path))
            {
                if (hint is null) continue;
                if (hint.IsMissing)
                {
                    var track = await _dbConnection.FindWithQueryAsync<RemoteTrack>(RemotePlaylistTrackSql, hint.Id, hint.SourceId)
                        .ConfigureAwait(false);
                    var availability = track is null
                        ? new RemoteAudioCache.CompleteFileAvailability(_playlistAudioCache.ContentsRevision, false)
                        : ReadPlaylistCacheAvailability(track);
                    if (!availability.Exists)
                    {
                        batch.ProbedRemoteAvailability[hint.Id] = availability;
                        continue;
                    }
                    if (track is not null) cachedRemoteTracks.TryAdd(hint.Id, track);
                }
                prepared.Add(request, new(hint));
                continue;
            }
            if (!readable.Contains(entry.Path)) continue;
            if (hint is { IsMissing: false } && request.Start is null && request.Stop is null)
                prepared.Add(request, new(hint));
            else if (entry.TryGetCue(out int trackNumber, out string cuePath))
            {
                var cueKey = (cuePath.ToUpperInvariant(), entry.Path.ToUpperInvariant());
                if (!cues.TryGetValue(cueKey, out var sheet))
                {
                    try
                    {
                        var text = await ReadCueTextAsync(batch, cuePath, token).ConfigureAwait(false);
                        sheet = await CueSheetReader.ReadAsync(text, batch.CueSources, token, onlySource: entry.Path).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException)
                    { _logger.LogWarning(ex, "M3U8 CUE could not be verified: {Path}", cuePath); }
                    cues.Add(cueKey, sheet);
                }
                var track = sheet?.Tracks.FirstOrDefault(track => track.CueTrackNo == trackNumber);
                // Explicit time options identify a range, even if a stale library row still has the same track number.
                if (track is not null && MusicPlaylistFile.MatchesCueRange(entry, track))
                    prepared.Add(request, new(hint, track, Cue: sheet));
            }
            else if (ToolUtils.IsMusicFile(Path.GetExtension(entry.Path)))
            {
                var (music, lyrics) = await AddFolderService.ReadMusicAsync(entry.Path, token).ConfigureAwait(false);
                if (music is not null && (music.SampleRate > 0 || music.Duration > TimeSpan.Zero) && MusicPlaylistFile.Matches(entry, music))
                    prepared.Add(request, new(hint, music, ParseScanLyrics(parser, music, lyrics)));
                else
                    prepared.Add(request, new(hint));
            }
        }
        return prepared;

        async Task ExpandCueSheetAsync(string path)
        {
            if (!Path.IsPathFullyQualified(path)) return;
            try
            {
                var text = await ReadCueTextAsync(batch, path, token).ConfigureAwait(false);
                var tracks = await CueSheetReader.ReadPlaylistAsync(text, batch.CueSources,
                    (source, error) => _logger.LogWarning(error, "M3U8 CUE source is unavailable: {Path}", source), token)
                    .ConfigureAwait(false);
                List<MusicPlaylistFile.Entry> expanded = new(tracks.Count);
                foreach (var track in tracks)
                {
                    string marker = MusicPlaylistFile.CueMarker(track.Number, path, track.Path);
                    var music = track.Music;
                    string extInfo = FormattableString.Invariant($"{music?.Duration.TotalSeconds ?? -1:0.###},{track.Title}");
                    var start = music is null ? track.StartFrame / 75d : (double)music.StartSample / music.SampleRate;
                    var stop = music is null ? track.EndFrame / 75d : (double)music.EndSample / music.SampleRate;
                    var entry = new MusicPlaylistFile.Entry(track.Path, extInfo, marker,
                        FormattableString.Invariant($"{start:0.#########}"),
                        stop is double seconds ? FormattableString.Invariant($"{seconds:0.#########}") : null);
                    expanded.Add(entry);
                    if (PlaylistTrackRequest.From(entry) is not { } request) continue;
                    var source = track.SourceGroup;
                    if (source is null)
                    {
                        prepared[request] = new(null, IsUnavailable: true);
                        continue;
                    }
                    cues[(path.ToUpperInvariant(), track.Path.ToUpperInvariant())] = source;
                    prepared[request] = new(null, music, Cue: source);
                }
                if (expanded.Count > 0) cueExpansions.Add(path, expanded);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                ArgumentException or NotSupportedException or OverflowException)
            {
                _logger.LogWarning(ex, "Could not expand CUE listed in M3U8: {Path}", path);
            }
        }
    }

    private const string RemotePlaylistTrackSql = """
        SELECT r.* FROM RemoteTrack r JOIN WebDavSource s ON s.Id=r.SourceId AND s.Enabled=1
        WHERE r.MusicId=? AND r.SourceId=?
        """;

    private const string PlaylistTrackColumns =
        "Id,SongId,Path,SourceId,CuePath,CueTrackNo,IsMissing,IsDetached,IsCueContainer,CueMappingActive,StartSample,EndSample,SampleRate";

    private async Task ReadM3u8CandidatesAsync(IReadOnlyList<MusicPlaylistFile.Entry> entries, M3u8ImportBatch batch,
        HashSet<string> readable, CancellationToken token)
    {
        List<string> local = [], remote = [];
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.IsCueSheet || MusicPlaylistFile.TrackKey.From(entry) is not { } key) continue;
            if (MusicPlaylistFile.IsRemote(entry.Path))
            {
                if (batch.IndexedPaths.Add(key.Path)) remote.Add(key.Path);
                continue;
            }
            if (batch.UnreadablePaths.Contains(key.Path)) continue;
            if (readable.Add(entry.Path) && !CanReadPlaylistTrack(entry.Path))
            {
                readable.Remove(entry.Path);
                batch.UnreadablePaths.Add(key.Path);
                continue;
            }
            if (batch.IndexedPaths.Add(key.Path)) local.Add(key.Path);
        }

        await ReadPathsAsync(local, "LocalLocatorKey", "SourceId=0").ConfigureAwait(false);
        await ReadPathsAsync(remote, "Path COLLATE NOCASE", "SourceId<>0").ConfigureAwait(false);

        async Task ReadPathsAsync(List<string> paths, string column, string source)
        {
            foreach (var chunk in paths.Chunk(256))
            {
                token.ThrowIfCancellationRequested();
                string marks = string.Join(',', Enumerable.Repeat("?", chunk.Length));
                var rows = await _dbConnection.QueryAsync<Music>($"""
                    SELECT {PlaylistTrackColumns} FROM Music WHERE {column} IN ({marks}) AND {source} AND IsDetached=0
                    """, chunk).ConfigureAwait(false);
                foreach (var row in rows) batch.Index.Add(row);
            }
        }
    }

    private static async Task<CueText> ReadCueTextAsync(M3u8ImportBatch batch, string path, CancellationToken token)
    {
        const int cacheCapacity = 16 * 1024 * 1024;
        if (batch.CueTexts.TryGetValue(path, out var prior))
        {
            if (prior.Revision.Matches(path)) return prior;
            batch.CueTexts.Remove(path);
            batch.CachedCueTextSize -= prior.Bytes.Length;
        }

        var text = await CueSheetReader.ReadTextAsync(path, token).ConfigureAwait(false);
        if (text.Bytes.Length <= cacheCapacity - batch.CachedCueTextSize)
        {
            batch.CueTexts.Add(path, text);
            batch.CachedCueTextSize += text.Bytes.Length;
        }
        return text;
    }

    private static Music? FindCurrentPlaylistTrack(SQLiteConnection db, MusicPlaylistFile.Entry entry, int? hintId, bool requireHint,
        Music? expectedCue = null, Func<SQLiteConnection, int, bool>? isRemoteCached = null)
    {
        entry.TryGetCue(out int trackNo, out _);
        if (hintId is > 0 && db.FindWithQuery<Music>($"SELECT {PlaylistTrackColumns} FROM Music WHERE Id=?", hintId.Value) is { } found &&
            Matches(found))
            return found;
        if (requireHint) return null;
        bool remote = MusicPlaylistFile.IsRemote(entry.Path);
        string column = remote ? "Path COLLATE NOCASE" : "LocalLocatorKey";
        string? path = remote ? entry.Path : Music.GetLocalLocatorKey(entry.Path);
        if (path is null) return null;
        string source = remote ? "SourceId<>0" : "SourceId=0";
        foreach (var row in db.Query<Music>($"""
            SELECT {PlaylistTrackColumns} FROM Music WHERE {column}=? AND {source} AND COALESCE(CueTrackNo,0)=?
                AND IsDetached=0 AND COALESCE(IsCueContainer,0)=0 ORDER BY IsMissing,Id
            """, path, trackNo))
            if (Matches(row)) return row;
        return null;

        bool Matches(Music music) => MusicPlaylistFile.Matches(entry, music) &&
            (trackNo == 0 || MusicPlaylistFile.MatchesCueRange(entry, music)) &&
            (expectedCue is null || music.StartSample == expectedCue.StartSample &&
                music.EndSample == expectedCue.EndSample && music.SampleRate == expectedCue.SampleRate) &&
            (!music.IsMissing || music.SourceId != 0 && isRemoteCached?.Invoke(db, music.Id) == true);
    }

    private static bool CanReadPlaylistTrack(string path)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return file.ReadByte() >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private bool ApplyPlaylistCacheAvailability(M3u8ImportBatch batch)
    {
        bool changed = false;
        foreach (var (id, availability) in batch.ProbedRemoteAvailability)
        {
            if (availability.Revision != _playlistAudioCache.ContentsRevision ||
                AppViewModel.FindById(id) is not { } music || music.IsRemoteCached == availability.Exists) continue;
            music.IsRemoteCached = availability.Exists;
            changed = true;
        }
        return changed;
    }

    private RemoteAudioCache.CompleteFileAvailability ReadPlaylistCacheAvailability(RemoteTrack track) =>
        _playlistAudioCache.ReadCompleteFileAvailability(RemoteTrackResource.Identity(track), RemoteTrackResource.Entry(track));

    private async Task PublishM3u8ChangesAsync(M3u8ImportBatch batch)
    {
        await _libraryPublishGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var dispatcher = App.MainWindow.DispatcherQueue;
            var delta = _librarySnapshotRequired ? null : await LibraryChanges.ReadAsync(_dbConnection).ConfigureAwait(false);
            var snapshot = delta is null
                ? await LibraryChanges.ReadSnapshotAsync(_dbConnection, includePlaylists: true).ConfigureAwait(false)
                : null;
            var songs = delta?.Tracks ?? snapshot!.Music;
            LocalizeUnknownTags(songs);
            List<PlayList> created = [];
            if (snapshot is null && batch.NewPlaylists.Count > 0)
            {
                string ids = string.Join(',', batch.NewPlaylists);
                created = await _dbConnection.QueryAsync<PlayList>($"SELECT * FROM PlayList WHERE Id IN ({ids}) ORDER BY SortOrder,Id")
                    .ConfigureAwait(false);
            }
            await dispatcher.EnqueueAsync(() =>
            {
                if (!AppViewModel.CanPublishState) return Task.CompletedTask;
                if (snapshot is not null)
                {
                    AppData.AllPlayListMusics = snapshot.Entries;
                    AppViewModel.ApplyLibraryPlaylists(snapshot.Playlists!);
                }
                var current = AppViewModel.AllPlayList;
                if (created.Count > 0)
                {
                    var liveIds = current.Select(list => list.Id).ToHashSet();
                    created.RemoveAll(list => liveIds.Contains(list.Id));
                    if (created.Count > 0) current.AddRange(created);
                }
                ApplyPlaylistCacheAvailability(batch);
                foreach (var song in songs)
                    if (batch.ProbedRemoteAvailability.TryGetValue(song.Id, out var availability) &&
                        availability.Revision == _playlistAudioCache.ContentsRevision)
                        song.IsRemoteCached = availability.Exists;
                if (delta is null) AppViewModel.ApplyLibrarySnapshot(songs, preserveRows: true);
                else if (delta.TrackIds.Count > 0 || delta.EntryIds.Count > 0)
                    AppViewModel.ApplyLibraryChanges(delta, refreshAllViews: false);
                else AppViewModel.RefreshPlayListSummaries();
                PublishRecommendationPreferencesChanged();
                _librarySnapshotRequired = false;
                return AppViewModel.RefreshPlayListSongMapping();
            }).ConfigureAwait(false);
        }
        catch
        {
            _librarySnapshotRequired = true;
            throw;
        }
        finally { _libraryPublishGate.Release(); }
    }
}

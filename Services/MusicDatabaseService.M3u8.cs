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
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    private sealed record PreparedPlaylistTrack(Music? Hint, Music? Parsed = null, LyricsDocument? Lyrics = null,
        CueSheetReader? Cue = null, bool IsUnavailable = false);

    private sealed class M3u8ImportBatch
    {
        internal MusicPlaylistFile.LibraryIndex? Index;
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
                if (batch.LibraryChanged || batch.PlaylistsChanged)
                {
                    await PublishM3u8ChangesAsync(batch).ConfigureAwait(false);
                    RemoteSyncDataChanged?.Invoke();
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
            pathsToResolve = expected!.Unavailable.Select(MusicPlaylistFile.Entry.From).ToArray();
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
        if (unchanged && expected!.Version.RemoteBlock != M3u8ImportConflictReason.None)
            return new(path, expected.Version.Name, M3u8ImportStatus.Unchanged, expected.EntryCount, expected.Unavailable.Count);

        token.ThrowIfCancellationRequested();
        if (pathsToResolve.Count > 0 && batch.Index is null)
        {
            var rows = await _dbConnection.QueryAsync<Music>("""
                SELECT Id,Path,CuePath,CueTrackNo,IsMissing,IsCueContainer,CueMappingActive
                FROM Music WHERE IsDetached=0
                """).ConfigureAwait(false);
            batch.Index = new(rows);
        }
        var cueExpansions = new Dictionary<string, List<MusicPlaylistFile.Entry>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<MusicPlaylistFile.TrackKey, PreparedPlaylistTrack> prepared = pathsToResolve.Count == 0
            ? [] : await PrepareM3u8TracksAsync(pathsToResolve, batch, cueExpansions, token).ConfigureAwait(false);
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
        var resolved = new Dictionary<(MusicPlaylistFile.TrackKey Track, int? Requested), Music?>();
        var verifiedCueSources = new Dictionary<CueSheetReader, bool>(ReferenceEqualityComparer.Instance);
        bool externalChanged = false;
        bool writesCue = prepared.Values.Any(static item => item.Cue is not null);
        if (writesCue) await _metadataGate.WaitAsync(token).ConfigureAwait(false);
        M3u8ImportStore.Change change;
        try
        {
            change = await M3u8ImportStore.ApplyAsync(_dbConnection, pathKey, name, hash, expected, entries, cueExpansions, Resolve, token)
                .ConfigureAwait(false);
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
            if (track is not null) batch.Index?.Add(track);
        }

        return new(path, expected?.Version.Name ?? name, change.Status, change.EntryCount, change.UnavailableCount, change.ConflictReason);

        Music? Resolve(SQLiteConnection db, MusicPlaylistFile.Entry entry, int? requested)
        {
            if (MusicPlaylistFile.TrackKey.From(entry) is not { } key || !prepared.TryGetValue(key, out var ready) || ready.IsUnavailable)
                return null;
            if (resolved.TryGetValue((key, requested), out var music)) return music;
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
                expectedCue: ready.Cue is null ? null : ready.Parsed);
            bool changed = false;
            if (music is null && ready.Parsed is { } parsed)
            {
                if (ready.Cue is { } cue)
                {
                    // A mixed list may explicitly request both the whole source and one of its CUE tracks.
                    // Resolve the whole source first so assigning CUE ownership cannot hide that occurrence.
                    if (!unchanged && prepared.ContainsKey(new(key.Path, 0, "")))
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
            resolved.Add((key, requested), music);
            return music;
        }
    }

    private async Task<Dictionary<MusicPlaylistFile.TrackKey, PreparedPlaylistTrack>> PrepareM3u8TracksAsync(
        IReadOnlyList<MusicPlaylistFile.Entry> entries, M3u8ImportBatch batch,
        Dictionary<string, List<MusicPlaylistFile.Entry>> cueExpansions, CancellationToken token)
    {
        Dictionary<MusicPlaylistFile.TrackKey, PreparedPlaylistTrack> prepared = [];
        HashSet<MusicPlaylistFile.TrackKey> seen = [];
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
            if (MusicPlaylistFile.TrackKey.From(entry) is not { } key || !seen.Add(key)) continue;
            if (prepared.ContainsKey(key)) continue;
            var hint = batch.Index!.Find(entry);
            if (MusicPlaylistFile.IsRemote(entry.Path))
            {
                prepared.Add(key, new(hint));
                continue;
            }
            if (batch.UnreadablePaths.Contains(entry.Path)) continue;
            if (!CanReadPlaylistTrack(entry.Path))
            {
                batch.UnreadablePaths.Add(entry.Path);
                continue;
            }
            if (hint is { IsMissing: false })
                prepared.Add(key, new(hint));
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
                prepared.Add(key, new(hint, track, Cue: sheet));
            }
            else if (ToolUtils.IsMusicFile(Path.GetExtension(entry.Path)))
            {
                var (music, lyrics) = await AddFolderService.ReadMusicAsync(entry.Path, token).ConfigureAwait(false);
                if (music is not null && (music.SampleRate > 0 || music.Duration > TimeSpan.Zero) && MusicPlaylistFile.Matches(entry, music))
                    prepared.Add(key, new(hint, music, ParseScanLyrics(parser, music, lyrics)));
                else
                    prepared.Add(key, new(hint));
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
                    if (MusicPlaylistFile.TrackKey.From(entry) is not { } key) continue;
                    var source = track.SourceGroup;
                    if (source is null)
                    {
                        prepared[key] = new(null, IsUnavailable: true);
                        continue;
                    }
                    cues[(path.ToUpperInvariant(), track.Path.ToUpperInvariant())] = source;
                    prepared[key] = new(batch.Index!.Find(entry), music, Cue: source);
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
        Music? expectedCue = null)
    {
        const string columns = "Id,SongId,Path,CuePath,CueTrackNo,IsMissing,IsDetached,IsCueContainer,CueMappingActive,StartSample,EndSample,SampleRate";
        if (hintId is > 0 && db.FindWithQuery<Music>($"SELECT {columns} FROM Music WHERE Id=?", hintId.Value) is { IsMissing: false } found &&
            Matches(found))
            return found;
        if (requireHint) return null;
        entry.TryGetCue(out int trackNo, out _);
        foreach (var row in db.Query<Music>($"""
            SELECT {columns} FROM Music WHERE Path=? COLLATE NOCASE AND COALESCE(CueTrackNo,0)=?
                AND IsDetached=0 AND IsMissing=0 AND COALESCE(IsCueContainer,0)=0 ORDER BY Id
            """, entry.Path, trackNo))
            if (Matches(row)) return row;
        return null;

        bool Matches(Music music) => (expectedCue is null ||
            music.StartSample == expectedCue.StartSample && music.EndSample == expectedCue.EndSample && music.SampleRate == expectedCue.SampleRate) &&
            MusicPlaylistFile.Matches(entry, music);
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

    private async Task PublishM3u8ChangesAsync(M3u8ImportBatch batch)
    {
        await _libraryPublishGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var dispatcher = App.MainWindow.DispatcherQueue;
            List<Music>? songs = null;
            List<PlayListMusic> entries;
            if (batch.LibraryChanged)
            {
                (songs, entries) = await Versions.ReadLibraryAsync(includePlaylists: true).ConfigureAwait(false);
                LocalizeUnknownTags(songs);
            }
            else entries = await _dbConnection.Table<PlayListMusic>().ToListAsync().ConfigureAwait(false);
            List<PlayList> created = [];
            if (batch.NewPlaylists.Count > 0)
            {
                string ids = string.Join(',', batch.NewPlaylists);
                created = await _dbConnection.QueryAsync<PlayList>($"SELECT * FROM PlayList WHERE Id IN ({ids}) ORDER BY SortOrder,Id")
                    .ConfigureAwait(false);
            }
            await dispatcher.EnqueueAsync(() =>
            {
                if (!AppViewModel.CanPublishState) return Task.CompletedTask;
                AppData.AllPlayListMusics = entries;
                var current = AppViewModel.AllPlayList;
                if (created.Count > 0)
                {
                    var liveIds = current.Select(list => list.Id).ToHashSet();
                    created.RemoveAll(list => liveIds.Contains(list.Id));
                    if (created.Count > 0) current.AddRange(created);
                }
                if (songs is not null) AppViewModel.ApplyLibrarySnapshot(songs, preserveRows: true);
                else
                {
                    AppViewModel.RefreshPlayListSummaries();
                    PublishRecommendationPreferencesChanged();
                }
                return AppViewModel.RefreshPlayListSongMapping();
            }).ConfigureAwait(false);
        }
        finally { _libraryPublishGate.Release(); }
    }
}

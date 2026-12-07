using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

internal static class MusicPlaylistFile
{
    private const string ExtInfoPrefix = "#EXTINF:";
    private const string CuePrefix = "#OSP-CUE:";
    private const string CueStartPrefix = "#EXTVLCOPT:start-time=";
    private const string CueStopPrefix = "#EXTVLCOPT:stop-time=";

    internal readonly record struct Entry(string Path, string? ExtInfo, string? Cue, string? CueStart, string? CueStop)
    {
        internal static Entry From(PlayListMusic row) => new(row.M3u8Path!, row.M3u8ExtInfo,
            row.M3u8Cue, row.M3u8CueStart, row.M3u8CueStop);

        internal bool IsCueSheet => Cue is null && !IsRemote(Path) &&
            System.IO.Path.GetExtension(Path).Equals(".cue", StringComparison.OrdinalIgnoreCase);

        internal bool TryGetCue(out int track, out string path)
        {
            track = 0;
            path = "";
            if (Cue is null) return false;
            int separator = Cue.IndexOf('|');
            if (separator <= 0 || !int.TryParse(Cue.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out track) ||
                track <= 0) return false;
            if (IsRemote(Path) || !System.IO.Path.IsPathFullyQualified(Path)) return false;
            string reference = Cue[(separator + 1)..];
            if (reference.Length == 0 || Normalize(reference, System.IO.Path.GetDirectoryName(Path)) is not { } fullPath ||
                IsRemote(fullPath) || !System.IO.Path.GetExtension(fullPath).Equals(".cue", StringComparison.OrdinalIgnoreCase)) return false;
            path = fullPath;
            return true;
        }
    }

    internal static void WriteEntry(StringBuilder output, PlayListMusicItem item)
    {
        if (item is { IsUnavailable: true, M3u8Relation: { } relation })
        {
            var entry = Entry.From(relation);
            if (entry.ExtInfo is not null) output.AppendLine(ExtInfoPrefix + entry.ExtInfo);
            if (entry.Cue is not null) output.AppendLine(CuePrefix + entry.Cue);
            if (entry.CueStart is not null) output.AppendLine(CueStartPrefix + entry.CueStart);
            if (entry.CueStop is not null) output.AppendLine(CueStopPrefix + entry.CueStop);
            output.AppendLine(entry.Path);
            return;
        }
        WriteEntry(output, item.Music);
    }

    internal static void WriteEntry(StringBuilder output, Music music, string? pathOverride = null)
    {
        string title = $"{music.Author} - {music.Title}".Replace('\r', ' ').Replace('\n', ' ');
        output.AppendLine(FormattableString.Invariant($"{ExtInfoPrefix}{music.Duration.TotalSeconds:0.###},{title}"));
        if (music.IsCueTrack && music.SampleRate > 0)
        {
            output.AppendLine(FormattableString.Invariant($"{CuePrefix}{CueMarker(music.CueTrackNo, music.CuePath, music.Path)}"));
            output.AppendLine(FormattableString.Invariant($"{CueStartPrefix}{(double)music.StartSample / music.SampleRate:0.#########}"));
            output.AppendLine(FormattableString.Invariant($"{CueStopPrefix}{(double)music.EndSample / music.SampleRate:0.#########}"));
        }
        output.AppendLine(pathOverride ?? music.Path);
    }

    internal static List<Entry> Parse(string content, string sourcePath)
    {
        using var reader = new StringReader(content);
        if (!string.Equals(reader.ReadLine()?.TrimStart('\uFEFF').Trim(), "#EXTM3U", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("The playlist must start with #EXTM3U.");

        string directory = Path.GetDirectoryName(sourcePath)!;
        List<Entry> result = [];
        string? extInfo = null, cue = null, start = null, stop = null;
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith(ExtInfoPrefix, StringComparison.OrdinalIgnoreCase)) extInfo = line[ExtInfoPrefix.Length..];
            else if (line.StartsWith(CuePrefix, StringComparison.OrdinalIgnoreCase)) cue = line[CuePrefix.Length..];
            else if (line.StartsWith(CueStartPrefix, StringComparison.OrdinalIgnoreCase)) start = line[CueStartPrefix.Length..];
            else if (line.StartsWith(CueStopPrefix, StringComparison.OrdinalIgnoreCase)) stop = line[CueStopPrefix.Length..];
            else if (line[0] != '#')
            {
                result.Add(new(Normalize(line, directory) ?? line, extInfo, cue, start, stop));
                extInfo = cue = start = stop = null;
            }
        }
        return result;
    }

    internal static string NormalizeSourcePath(string path) => Path.GetFullPath(WithoutExtendedPrefix(path));

    internal static string? NormalizeLocalPath(string path) => Normalize(path) is { } value && !IsRemote(value) ? value : null;

    private static string? Normalize(string path, string? directory = null)
    {
        if (path.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile) return path;
            path = uri.LocalPath;
        }
        path = WithoutExtendedPrefix(path);
        // Drive-relative paths depend on process state rather than the playlist directory.
        if (path.Length >= 2 && path[1] == ':' && !Path.IsPathFullyQualified(path)) return null;
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return null;
        try
        {
            if (Path.IsPathFullyQualified(path)) return Path.GetFullPath(path);
            return directory is null ? null : Path.GetFullPath(path, directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string WithoutExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        if (path.Length >= 7 && path.StartsWith(@"\\?\", StringComparison.Ordinal) && path[5] == ':') return path[4..];
        return path;
    }

    internal static bool IsRemote(string path) => path.Contains("://", StringComparison.Ordinal);

    internal static bool MatchesScope(string path, int scope)
    {
        if (scope == -1) return true;
        if (!IsRemote(path)) return scope == 0;
        if (scope == -2) return true;
        int host = path.IndexOf("://", StringComparison.Ordinal) + 3;
        int end = path.IndexOf('/', host);
        return end > host && int.TryParse(path.AsSpan(host, end - host), NumberStyles.None, CultureInfo.InvariantCulture, out int sourceId) &&
            sourceId == scope;
    }

    internal static string DisplayTitle(Entry entry)
    {
        if (entry.ExtInfo is { } info)
        {
            int separator = info.IndexOf(',');
            if (separator >= 0 && separator + 1 < info.Length) return info[(separator + 1)..].Trim();
        }
        return FileName(entry.Path);
    }

    internal static string CueMarker(int track, string cuePath, string audioPath)
    {
        string reference = string.Equals(Path.GetDirectoryName(audioPath), Path.GetDirectoryName(cuePath), StringComparison.OrdinalIgnoreCase)
            ? FileName(cuePath) : cuePath;
        return FormattableString.Invariant($"{track}|{reference}");
    }

    private static string FileName(string path) => path[(Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1)..];

    internal readonly record struct TrackKey(string Path, int CueTrack, string CuePath)
    {
        internal static TrackKey? From(Music music, bool includeUnavailable = false)
        {
            if (!includeUnavailable && (music.IsDetached || music.IsCueContainer || music.IsCueTrack && !music.CueMappingActive)) return null;
            string? path = Normalize(music.Path);
            if (path is null) return null;
            if (!music.IsCueTrack) return new(PathKey(path), 0, "");
            string? cuePath = Normalize(music.CuePath, System.IO.Path.GetDirectoryName(path));
            return cuePath is null ? null : new(PathKey(path), music.CueTrackNo, PathKey(cuePath));
        }

        internal static TrackKey? From(Entry entry)
        {
            string? path = Normalize(entry.Path);
            if (path is null) return null;
            string key = PathKey(path);
            if (entry.Cue is null) return new(key, 0, "");
            return entry.TryGetCue(out int track, out string cuePath) ? new(key, track, PathKey(cuePath)) : null;
        }
    }

    private static string PathKey(string path) => IsRemote(path) ? path : path.ToUpperInvariant();

    internal static bool Matches(Entry entry, Music music, bool includeUnavailable = false) =>
        TrackKey.From(entry) is { } key && TrackKey.From(music, includeUnavailable) == key;

    internal static bool MatchesCueRange(Entry entry, Music music) =>
        MatchesCueRange(entry.CueStart, entry.CueStop, music.StartSample, music.EndSample, music.SampleRate);

    internal static bool MatchesCueRange(string? start, string? stop, long startSample, long endSample, int rate) =>
        MatchesSampleTime(start, startSample, rate) && MatchesSampleTime(stop, endSample, rate);

    private static bool MatchesSampleTime(string? time, long sample, int rate) =>
        time is null || rate > 0 && double.TryParse(time, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
        Math.Abs(seconds * rate - sample) <= 0.51;

    internal sealed class LibraryIndex
    {
        private readonly Dictionary<TrackKey, Music> _tracks = [];

        internal LibraryIndex(IEnumerable<Music> music)
        {
            foreach (var track in music) Add(track);
        }

        internal Music? Find(Entry entry) => TrackKey.From(entry) is { } key ? _tracks.GetValueOrDefault(key) : null;

        internal void Add(Music music)
        {
            if (TrackKey.From(music) is not { } key) return;
            if (!_tracks.TryGetValue(key, out var previous) || previous.IsMissing && !music.IsMissing ||
                previous.IsMissing == music.IsMissing && music.Id <= previous.Id)
                _tracks[key] = music;
        }
    }
}

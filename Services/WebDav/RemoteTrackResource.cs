using System;
using System.IO;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.WebDav;

internal static class RemoteTrackResource
{
    internal static string Identity(RemoteTrack track) => string.IsNullOrEmpty(track.ResourcePath)
        ? $"webdav://{track.SourceId}{track.Href}" : track.ResourcePath;

    internal static WebDavEntry Entry(RemoteTrack track) => new(track.Href,
        string.IsNullOrEmpty(track.ResourcePath) ? Uri.UnescapeDataString(Path.GetFileName(track.Href)) : track.Href, false,
        track.Length, track.ETag, DateTimeOffset.TryParse(track.Modified, out var date) ? date : null);

    internal static bool IsSameVersion(RemoteTrack first, RemoteTrack second) =>
        first.SourceId == second.SourceId && first.Length == second.Length && first.ETag == second.ETag &&
        first.Modified == second.Modified && Identity(first) == Identity(second);
}

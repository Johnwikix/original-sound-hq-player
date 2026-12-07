using System;

namespace WinUIMusicPlayer.Model;

internal static class LocalMusicLocator
{
    internal static string? GetKey(string? path, string? directory = null)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (path.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile) return null;
            path = uri.LocalPath;
        }

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.Length >= 7 && path.StartsWith(@"\\?\", StringComparison.Ordinal) && path[5] == ':')
            path = path[4..];
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal)) return null;

        try
        {
            if (System.IO.Path.IsPathFullyQualified(path)) return System.IO.Path.GetFullPath(path).ToUpperInvariant();
            if (directory is null || path.Length >= 2 && path[1] == ':') return null;
            return System.IO.Path.GetFullPath(path, directory).ToUpperInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException)
        {
            return null;
        }
    }
}

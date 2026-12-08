using AnimatedWin2dControls.Impressionist;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Reader;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.WebService;

namespace WinUIMusicPlayer.Utils;

public partial class ToolUtils
{
    public static async Task<byte[]> GetRawImage(Music music, bool isManual = false,
        CancellationToken cancellationToken = default) =>
        (await ReadCoverAsync(CoverRequest.Capture(music), cancellationToken, isManual).ConfigureAwait(false))?.Bytes ?? [];

    internal static async Task<CoverData?> ReadCoverAsync(CoverRequest request, CancellationToken token, bool isManual = false)
    {
        token.ThrowIfCancellationRequested();
        if (!request.IsCurrent()) return null;
        if (request.CoverOverridePath.Length > 0)
        {
            var bytes = await CoverEncodedData.ReadFileAsync(request.CoverOverridePath, token).ConfigureAwait(false);
            if (bytes is not null)
            {
                if (WebDavCachePaths.IsVersionCoverKey(request.ImageHash) &&
                    (!string.Equals(Path.GetFileNameWithoutExtension(request.CoverOverridePath), request.ImageHash, StringComparison.OrdinalIgnoreCase) ||
                     !request.ImageHash.AsSpan(request.ImageHash.IndexOf('-') + 1).SequenceEqual(Convert.ToHexString(SHA256.HashData(bytes)))))
                    return request.IsCurrent() ? new([], request) : null;
                return request.IsCurrent() ? new(bytes, request) : null;
            }
        }
        if (request.IsRemote)
        {
            var bytes = await GetRemoteRawImageAsync(request, isManual, token).ConfigureAwait(false);
            return request.IsCurrent() ? new(bytes, request) : null;
        }

        int generation = PlaybackCoverCache.Generation;
        try
        {
            long audioTicks = File.GetLastWriteTimeUtc(request.Path).Ticks;
            string directory = Path.GetDirectoryName(request.Path) ?? "";
            string revision = LocalCoverSource.GetRevision(directory, false, token);
            if (revision == request.CoverSourceStamp && request.ImageHash.Length > 0)
            {
                string cached = GetRawCachePath(request.ImageHash);
                if (File.Exists(cached) && request.IsLocalCacheCurrent(cached, token) &&
                    await CoverEncodedData.ReadFileAsync(cached, token).ConfigureAwait(false) is { } cachedBytes &&
                    ComputeCoverHash(cachedBytes) == request.ImageHash)
                    return request.IsCurrent() ? new(cachedBytes, request) : null;
            }

            var picture = await LocalCoverSource.ReadAsync(request, request.Path, revision, ReadEmbeddedPicture, token).ConfigureAwait(false);
            if (picture.Length > 0 && !await CoverEncodedData.IsDecodableAsync(picture, token).ConfigureAwait(false))
                picture = [];
            if (picture.Length == 0) picture = await ReadOnlineCoverAsync(request, isManual, generation, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string hash = picture.Length > 0 ? ComputeCoverHash(picture) : "";
            string target = GetRawCachePath(hash);
            if (target.Length > 0)
            {
                try
                {
                    await PlaybackCoverCache.StoreAsync(target, picture, token, generation).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Cannot cache the cover for {Path}", request.Path);
                }
            }

            var resolved = request with { CoverAudioWriteTicks = audioTicks, CoverSourceStamp = revision, ImageHash = hash };
            if (File.GetLastWriteTimeUtc(request.Path).Ticks != audioTicks ||
                LocalCoverSource.GetRevision(directory, false, token, forceMetadataRefresh: true) != revision)
                return null;
            if (resolved == request) return request.IsCurrent() ? new(picture, request) : null;
            if (!request.IsCurrent() && !resolved.IsCurrent()) return null;
            if (request.Id > 0 && !await App.Services.GetRequiredService<MusicDatabaseService>()
                .UpdateCoverSourceAsync(request.Id, request.Path, request.CoverSourceStamp, request.CoverOverridePath,
                    request.ImageHash, revision, hash, request.CoverAudioWriteTicks, audioTicks,
                    request.Title, request.Author, request.Album).ConfigureAwait(false))
                return null;
            bool accepted = await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                if (token.IsCancellationRequested) return false;
                if (resolved.IsCurrent()) return true;
                if (!request.IsCurrent()) return false;
                var music = request.Music;
                music.CoverAudioWriteTicks = audioTicks;
                music.ImageHash = hash;
                music.CoverSourceStamp = revision;
                return resolved.IsCurrent();
            });
            token.ThrowIfCancellationRequested();
            return accepted ? new(picture, resolved) : null;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogWarning(ex, "Failed to resolve cover for {Path}", request.Path);
            return null;
        }
    }

    private static string ComputeCoverHash(byte[] picture)
    {
        Span<byte> hash = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(hash, XxHash64.HashToUInt64(picture));
        return Convert.ToHexString(hash);
    }

    private static byte[] ReadEmbeddedPicture(CoverRequest request)
    {
        try
        {
            if (FastReadExtensions.Contains(request.Extension))
            {
                using var file = new FileStream(request.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return AudioCoverReader.ReadCover(file, request.Extension, CoverImageLimits.MaxEncodedBytes);
            }
            var pictures = new ATL.Track(request.Path).EmbeddedPictures;
            return pictures is { Count: > 0 } && CoverImageLimits.IsEncodedSizeSupported(pictures[0].PictureData.Length)
                ? pictures[0].PictureData : [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Cannot read embedded cover for {Path}", request.Path);
            return [];
        }
    }

    internal static string GetRawCachePath(string imageHash) => WebDavCachePaths.LocalCover(AppSettings.MusicCoverCache, imageHash);

    internal static string FindRawCachePath(string imageHash)
    {
        if (!WebDavCachePaths.IsCoverKey(imageHash)) return "";
        if (WebDavCachePaths.IsVersionCoverKey(imageHash))
        {
            var database = App.Services.GetRequiredService<MusicDatabaseService>().GetDbConnection();
            string original = Path.Combine(Path.GetDirectoryName(database.DatabasePath)!, "VersionCovers", imageHash + ".bin");
            if (File.Exists(original)) return original;
        }
        string cacheRoot = AppSettings.MusicCoverCache;
        string rawPath = WebDavCachePaths.FindCover(cacheRoot, imageHash);
        if (File.Exists(rawPath) || string.IsNullOrWhiteSpace(cacheRoot)) return rawPath;

        // A remote display copy still carries the same revision when the original file is unavailable.
        string remote = WebDavCachePaths.Cover(cacheRoot, imageHash);
        if (PlaybackCoverImage.IsValidCache(PlaybackCoverImage.GetCachePath(remote))) return remote;
        if (imageHash.StartsWith("jf-", StringComparison.Ordinal))
        {
            string matched = WebDavCachePaths.MatchedCover(cacheRoot, imageHash);
            if (PlaybackCoverImage.IsValidCache(PlaybackCoverImage.GetCachePath(matched))) return matched;
        }
        return rawPath;
    }

    internal static string GetDisplayCoverCachePath(string rawPath)
    {
        string? directory = Path.GetDirectoryName(rawPath);
        if (string.Equals(Path.GetFileName(directory), "VersionCovers", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(AppSettings.MusicCoverCache))
            return Path.Combine(AppSettings.MusicCoverCache, "Cache", "Display",
                Path.GetFileNameWithoutExtension(rawPath) + PlaybackCoverImage.CacheSuffix);
        return PlaybackCoverImage.GetCachePath(rawPath);
    }

    private static async Task<byte[]> ReadOnlineCoverAsync(CoverRequest request, bool manual, int generation, CancellationToken token)
    {
        if (manual || !AppSettings.IsAutoCoverEnabled) return [];
        string root = AppSettings.MusicCoverCache;
        string title = request.Title, album = request.Album, author = request.Author;
        string identity = string.Create(CultureInfo.InvariantCulture, $"{title.Length}:{title}{album.Length}:{album}{author.Length}:{author}");
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        string cachePath = string.IsNullOrWhiteSpace(root) ? "" : Path.Combine(root, "Cache", "Matched", key + ".bin");
        if (await CoverEncodedData.ReadFileAsync(cachePath, token).ConfigureAwait(false) is { } cached)
            return cached;

        var bytes = await App.Services.GetRequiredService<LrcService>()
            .GetMixedCoverImageAsync(title, author, album, token).ConfigureAwait(false);
        if (bytes is not { Length: > 0 }) return [];
        if (cachePath.Length > 0 && request.IsCurrent())
        {
            try { await PlaybackCoverCache.StoreAsync(cachePath, bytes, token, generation).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Cannot cache matched artwork");
            }
        }
        return bytes;
    }
}

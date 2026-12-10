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
using System.Text.RegularExpressions;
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
    private static readonly Regex LegacyCoverFileName = new(
        "[" + Regex.Escape(new string(Path.GetInvalidFileNameChars()) + new string(Path.GetInvalidPathChars())) + "]",
        RegexOptions.Compiled);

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
            string directory = Path.GetDirectoryName(request.Path) ?? "";
            var audio = LocalCoverSource.GetAudioState(request.Path);
            var folder = LocalCoverSource.GetDirectoryState(directory, false, token);
            byte[]? cachedMatch = null;
            byte[]? picture = null;
            bool checkedMatch = false;
            if (request.ImageHash.Length > 0 && request.CoverOverridePath.Length == 0)
            {
                string cached = GetRawCachePath(request.ImageHash);
                if (cached.Length > 0 && LocalCoverSource.IsCacheCurrent(audio, folder, request.CoverSourceStamp,
                        request.CoverAudioWriteTicks, cached))
                {
                    if (await CoverEncodedData.ReadFileAsync(cached, token).ConfigureAwait(false) is { } cachedBytes &&
                        ComputeCoverHash(cachedBytes) == request.ImageHash)
                        return request.IsCurrent() ? new(cachedBytes, request) : null;

                    if (!isManual && AppSettings.IsAutoCoverEnabled)
                    {
                        checkedMatch = true;
                        cachedMatch = await ReadCachedOnlineCoverAsync(request, GetMatchedCoverPath(request), token).ConfigureAwait(false);
                        if (cachedMatch is not null && ComputeCoverHash(cachedMatch) == request.ImageHash)
                            picture = cachedMatch;
                    }
                }
            }

            string revision = folder.Revision;
            long audioTicks = audio.WrittenUtc.Ticks;
            bool reuseAssignedMatch = picture is not null;
            if (picture is null)
            {
                picture = await LocalCoverSource.ReadAsync(request, request.Path, revision, ReadEmbeddedPicture, token, audio).ConfigureAwait(false);
                if (picture.Length > 0 && !await CoverEncodedData.IsDecodableAsync(picture, token).ConfigureAwait(false))
                    picture = [];
                if (picture.Length == 0 && !isManual && AppSettings.IsAutoCoverEnabled)
                    picture = await ReadOnlineCoverAsync(request, generation, token, cachedMatch, checkedMatch).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            // An unresolved lookup cannot invalidate artwork already assigned to the same
            // audio and directory revision. The existing thumbnails may be the only saved copy.
            if (picture.Length == 0 && request.ImageHash.Length > 0 && (!audio.Exists ||
                request.CoverAudioWriteTicks == audioTicks && request.CoverSourceStamp == revision))
                return request.IsCurrent() ? new([], request) : null;

            if (LocalCoverSource.GetAudioState(request.Path, forceRefresh: true) != audio ||
                LocalCoverSource.GetDirectoryState(directory, false, token, forceMetadataRefresh: true) != folder)
                return null;

            if (reuseAssignedMatch && !request.IsCurrent()) return null;
            string hash = request.ImageHash;
            if (!reuseAssignedMatch)
                hash = picture.Length > 0 ? ComputeCoverHash(picture) : "";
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

            // Rebuilding the cache for an assigned match does not change its source metadata.
            var resolved = reuseAssignedMatch ? request : request with
            {
                CoverAudioWriteTicks = audioTicks,
                CoverSourceStamp = revision,
                ImageHash = hash
            };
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
            if (isManual || !AppSettings.IsAutoCoverEnabled || !request.IsCurrent()) return null;
            var fallback = await ReadCachedOnlineCoverAsync(request, GetMatchedCoverPath(request), token).ConfigureAwait(false);
            return fallback is not null && request.IsCurrent() &&
                (request.ImageHash.Length == 0 || ComputeCoverHash(fallback) == request.ImageHash)
                ? new(fallback, request) : null;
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
            if (File.Exists(original) || PlaybackCoverImage.FindExistingDisplayPath(GetDisplayCoverCachePath(original)) is not null)
                return original;
        }
        string cacheRoot = AppSettings.MusicCoverCache;
        string rawPath = WebDavCachePaths.FindCover(cacheRoot, imageHash);
        if (File.Exists(rawPath) || string.IsNullOrWhiteSpace(cacheRoot)) return rawPath;

        // A remote display copy still carries the same revision when the original file is unavailable.
        string remote = WebDavCachePaths.Cover(cacheRoot, imageHash);
        if (PlaybackCoverImage.FindExistingDisplayPath(PlaybackCoverImage.GetCachePath(remote)) is not null)
            return remote;
        if (imageHash.StartsWith("jf-", StringComparison.Ordinal))
        {
            string matched = WebDavCachePaths.MatchedCover(cacheRoot, imageHash);
            if (PlaybackCoverImage.FindExistingDisplayPath(PlaybackCoverImage.GetCachePath(matched)) is not null)
                return matched;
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

    private static string GetMatchedCoverPath(CoverRequest request)
    {
        string root = AppSettings.MusicCoverCache;
        if (string.IsNullOrWhiteSpace(root)) return "";
        string title = request.Title, album = request.Album, author = request.Author;
        string identity = string.Create(CultureInfo.InvariantCulture, $"{title.Length}:{title}{album.Length}:{album}{author.Length}:{author}");
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(root, "Cache", "Matched", key + ".bin");
    }

    private static async Task<byte[]?> ReadCachedOnlineCoverAsync(CoverRequest request, string cachePath, CancellationToken token)
    {
        if (cachePath.Length == 0) return null;
        if (await CoverEncodedData.ReadFileAsync(cachePath, token).ConfigureAwait(false) is { } cached &&
            await CoverEncodedData.IsDecodableAsync(cached, token).ConfigureAwait(false))
            return cached;

        string root = AppSettings.MusicCoverCache;
        if (!CoverDiskMaintenance.CanReadLegacyMatches(root)) return null;
        string legacyName = LegacyCoverFileName.Replace($"{request.Title}_{request.Album}_{request.Author}", "_") + ".bin";
        if (legacyName.Length > 255) return null;
        var bytes = await CoverEncodedData.ReadFileAsync(Path.Combine(root, legacyName), token).ConfigureAwait(false);
        return bytes is not null && await CoverEncodedData.IsDecodableAsync(bytes, token).ConfigureAwait(false) ? bytes : null;
    }

    private static async Task<byte[]> ReadOnlineCoverAsync(CoverRequest request, int generation, CancellationToken token,
        byte[]? cachedMatch, bool checkedMatch)
    {
        string cachePath = GetMatchedCoverPath(request);
        var cached = checkedMatch ? cachedMatch : await ReadCachedOnlineCoverAsync(request, cachePath, token).ConfigureAwait(false);
        if (cached is not null) return cached;
        var bytes = await App.Services.GetRequiredService<LrcService>()
            .GetMixedCoverImageAsync(request.Title, request.Author, request.Album, token).ConfigureAwait(false);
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

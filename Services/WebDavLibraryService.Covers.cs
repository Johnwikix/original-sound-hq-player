using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    private const int CatalogCoverLimit = 8 * 1024 * 1024;

    private async Task<(byte[] Bytes, bool CanMatch)> ReadJellyfinCoverAsync(CoverRequest request, WebDavSource source, RemoteTrack track, CancellationToken token, int generation)
    {
        string key = JellyfinCoverKey(request, track);
        string root = AppSettings.MusicCoverCache;
        string raw = WebDavCachePaths.Cover(root, key);
        if (await CoverEncodedData.ReadFileAsync(raw, token).ConfigureAwait(false) is { Length: <= CatalogCoverLimit } cached)
            return (cached, false);

        string missing = WebDavCachePaths.MissingCover(root, key);
        if (string.IsNullOrEmpty(track.CoverId) || File.Exists(missing))
            return await ReadJellyfinMatchedCoverAsync(root, key, source.Id, track.Missing, token).ConfigureAwait(false);
        if (track.Missing || IsSourceOffline(source.Id)) return ([], false);

        var (bytes, notFound) = await ReadCatalogCoverAsync(source, track, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (notFound)
        {
            // Older versions used an empty raw file for multiple outcomes. This marker represents a confirmed miss only.
            await StoreJellyfinCoverCacheAsync(missing, [], token, generation).ConfigureAwait(false);
            return await ReadJellyfinMatchedCoverAsync(root, key, source.Id, track.Missing, token).ConfigureAwait(false);
        }
        if (bytes.Length > 0)
            await StoreJellyfinCoverCacheAsync(raw, bytes, token, generation).ConfigureAwait(false);
        return (bytes, false);
    }

    private async Task<(byte[] Bytes, bool CanMatch)> ReadJellyfinMatchedCoverAsync(string root, string key, int sourceId, bool trackMissing,
        CancellationToken token)
    {
        string matched = WebDavCachePaths.MatchedCover(root, key);
        if (await CoverEncodedData.ReadFileAsync(matched, token).ConfigureAwait(false) is { Length: <= CatalogCoverLimit } cached)
            return (cached, false);
        token.ThrowIfCancellationRequested();
        return ([], !trackMissing && !IsSourceOffline(sourceId));
    }

    /// <summary>Stores a matched image beside the confirmed server miss while the music and cover revision still agree.</summary>
    public Task CacheMatchedCoverAsync(Music music, string expectedImageHash, byte[] picture, CancellationToken token)
    {
        var request = CoverRequest.Capture(music);
        return request.ImageHash == expectedImageHash
            ? CacheMatchedCoverAsync(request, picture, token, PlaybackCoverCache.Generation) : Task.CompletedTask;
    }

    internal async Task<bool> CacheMatchedCoverAsync(CoverRequest request, byte[] picture, CancellationToken token, int generation)
    {
        if (picture.Length is 0 or > CatalogCoverLimit) return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        await _coverSlot.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!request.IsCurrent() || request.CoverOverridePath.Length > 0) return false;
            var (source, track) = await ResolveCoverAsync(request).ConfigureAwait(false);
            if (source is not { Kind: RemoteSourceKind.Jellyfin } || track is null || track.Missing || IsSourceOffline(source.Id)) return false;
            string root = AppSettings.MusicCoverCache;
            string key = JellyfinCoverKey(request, track);
            string rawPath = WebDavCachePaths.Cover(root, key);
            if (File.Exists(rawPath) && new FileInfo(rawPath).Length > 0) return false;
            if (!string.IsNullOrEmpty(track.CoverId) && !File.Exists(WebDavCachePaths.MissingCover(root, key))) return false;
            if (!request.IsCurrent() || !await CoverEncodedData.IsDecodableAsync(picture, linked.Token).ConfigureAwait(false)) return false;
            await StoreJellyfinCoverCacheAsync(WebDavCachePaths.MatchedCover(root, key), picture, linked.Token, generation).ConfigureAwait(false);
            return request.IsCurrent();
        }
        catch (IOException) { return false; }
        finally { _coverSlot.Release(); }
    }

    private static string JellyfinCoverKey(CoverRequest request, RemoteTrack track) => request.ImageHash.Length > 0
        ? request.ImageHash
        : WebDavCachePaths.GetJellyfinImageHash(track.SourceId, track.Href, "", request.Title, request.Author, request.Album);

    private async Task StoreJellyfinCoverCacheAsync(string path, byte[] bytes, CancellationToken token, int generation)
    {
        try { await PlaybackCoverCache.StoreAsync(path, bytes, token, generation).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Jellyfin cover cache write failed: {ErrorType}", ex.GetType().Name);
        }
    }
}

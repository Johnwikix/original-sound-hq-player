using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Searchers;
using Lyricify.Lyrics.Searchers.Helpers;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.WebService
{

    /// <summary>
    /// 在线歌词搜索结果分类：区分"确认无结果"与"网络故障"。
    /// 前者由统一搜索服务按提供方及匹配元数据保存，后者属临时失败，应保留重试机会。
    /// </summary>
    public enum LyricsSearchStatus
    {
        /// <summary>获取到歌词内容</summary>
        Found,
        /// <summary>请求成功但确认无歌词（纯音乐、曲库未收录等）</summary>
        NoResult,
        /// <summary>网络或服务异常，临时性失败</summary>
        NetworkError,
    }

    public partial class LrcService : IDisposable
    {
        private HttpClient _httpClient;
        private readonly HttpClientHandler _clientHandler;
        private ILogger<LrcService> _logger;
        public LrcService(ILogger<LrcService> logger)
        {
            _logger = logger;
            _clientHandler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.None,
                UseCookies = true,
            };
            _httpClient = new HttpClient(_clientHandler) { MaxResponseContentBufferSize = 8 * 1024 * 1024 };
        }
        public Task<byte[]?> GetMixedCoverImageAsync(Music music, CancellationToken cancellationToken = default) =>
            GetMixedCoverImageAsync(music.Title, music.Author, music.Album, cancellationToken);

        internal async Task<byte[]?> GetMixedCoverImageAsync(string title, string artist, string album,
            CancellationToken cancellationToken)
        {
            if (AppData.UnknownAlbums.Contains(album)) return null;
            var query = new TrackMultiArtistMetadata
            {
                Album = album, Title = title, Artists = [.. SplitArtists(artist)]
            };
            return await GetCoverImageAsync(query, Searchers.Netease, cancellationToken).ConfigureAwait(false)
                ?? await GetCoverImageAsync(query, Searchers.QQMusic, cancellationToken).ConfigureAwait(false);
        }

        private async Task<byte[]?> GetCoverImageAsync(TrackMultiArtistMetadata query, Searchers searcher,
            CancellationToken cancellationToken)
        {
            try
            {
                var result = await SearchHelper.Search(query, searcher, CompareHelper.MatchType.Low, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return result switch
                {
                    NeteaseSearchResult netease => await GetSongAlbumPicData(netease.AlbumPicUrl, cancellationToken).ConfigureAwait(false),
                    QQMusicSearchResult qq => await GetSongAlbumPicDataFromQQ(qq.AlbumId, cancellationToken).ConfigureAwait(false),
                    _ => null
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "在线封面匹配失败");
                return null;
            }
        }

        public async Task<(string Lyrics, string Trans, LyricsSearchStatus Status)> GetMixedLyricsAsync(Music music, CancellationToken cancellationToken = default)
        {
            var netease = await GetLyricsAsync(music, Searchers.Netease, cancellationToken);
            if (netease.Status == LyricsSearchStatus.Found) return netease;

            var qq = await GetLyricsAsync(music, Searchers.QQMusic, cancellationToken);
            if (qq.Status == LyricsSearchStatus.Found) return qq;

            // 只有两方都确认无结果才能缓存；单个服务故障不阻断其它来源。
            return (string.Empty, string.Empty,
                netease.Status == LyricsSearchStatus.NetworkError || qq.Status == LyricsSearchStatus.NetworkError
                    ? LyricsSearchStatus.NetworkError : LyricsSearchStatus.NoResult);
        }

        public async Task<(string Lyrics, string Trans, LyricsSearchStatus Status)> GetLyricsAsync(Music music, Searchers searchers = Searchers.QQMusic, CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var search = searchers == Searchers.Netease
                    ? await FindLyricsTrackAsync(_neteaseLyricsSearcher, CreateLyricsQuery(music),
                        CompareHelper.MatchType.Medium, cancellationToken).ConfigureAwait(false)
                    : await SearchHelper.Search(CreateLyricsQuery(music), searchers,
                        CompareHelper.MatchType.Medium, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                string lyrics, trans;
                if (search is NeteaseSearchResult neteaseSearch)
                {
                    var res = await ProviderHelper.NeteaseApi.GetLyric(neteaseSearch.Id, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    lyrics = res?.Lrc?.Lyric ?? string.Empty;
                    trans = res?.Tlyric?.Lyric ?? string.Empty;
                }
                else if (search is QQMusicSearchResult qQMusicSearchResult)
                {
                    var res = await ProviderHelper.QQMusicApi.GetLyric(qQMusicSearchResult.Mid, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    lyrics = res?.Lyric ?? string.Empty;
                    trans = res?.Trans ?? string.Empty;
                }
                else
                {
                    return (string.Empty, string.Empty, LyricsSearchStatus.NoResult);
                }

                return string.IsNullOrWhiteSpace(lyrics)
                    ? (string.Empty, string.Empty, LyricsSearchStatus.NoResult)
                    : (lyrics, trans, LyricsSearchStatus.Found);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogError(ex, $"GetLyricsAsync 歌词获取失败: {ex.Message}");
                return (string.Empty, string.Empty, LyricsSearchStatus.NetworkError);
            }
        }

        public async Task<(string Lyrics, string Trans, LyricsSearchStatus Status)> GetWordLyricsAsync(Music music, CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var search = await FindLyricsTrackAsync(_qqLyricsSearcher, CreateLyricsQuery(music),
                    CompareHelper.MatchType.PrettyHigh, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (search is not QQMusicSearchResult qQMusicSearchResult)
                    return (string.Empty, string.Empty, LyricsSearchStatus.NoResult);

                var res = await ProviderHelper.QQMusicApi.GetLyricsAsync(qQMusicSearchResult.Id, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var lyrics = res?.Lyrics ?? string.Empty;
                var trans = res?.Trans ?? string.Empty;

                return string.IsNullOrWhiteSpace(lyrics)
                    ? (string.Empty, string.Empty, LyricsSearchStatus.NoResult)
                    : (lyrics, trans, LyricsSearchStatus.Found);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogError(ex, $"GetWordLyricsAsync 歌词获取失败: {ex.Message}");
                return (string.Empty, string.Empty, LyricsSearchStatus.NetworkError);
            }
        }

        public async Task<byte[]?> GetSongAlbumPicData(string? url, CancellationToken cancellationToken = default)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                return null;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                byte[] image = await CoverEncodedData.ReadStreamAsync(stream, response.Content.Headers.ContentLength,
                    8 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
                return await CoverEncodedData.IsDecodableAsync(image, deadline.Token).ConfigureAwait(false) ? image : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                _logger.LogDebug(ex, "在线封面下载失败");
                return null;
            }
        }

        public Task<byte[]?> GetSongAlbumPicDataFromQQ(string? albumMid, CancellationToken cancellationToken = default) =>
            string.IsNullOrWhiteSpace(albumMid) ? Task.FromResult<byte[]?>(null) :
            GetSongAlbumPicData($"https://y.qq.com/music/photo_new/T002R800x800M000{Uri.EscapeDataString(albumMid)}.jpg", cancellationToken);

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (disposing)
            {
                _httpClient.Dispose();
                _clientHandler.Dispose();
            }
        }
    }
}

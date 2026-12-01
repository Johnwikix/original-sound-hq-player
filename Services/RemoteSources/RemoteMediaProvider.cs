using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal sealed record CatalogTrack(string Id, string Title, string Artist, string Album, string AlbumId, string AlbumArtist,
    string Genre, int TrackNumber, int DiscNumber, int Year, TimeSpan Duration, string Extension, long Length,
    string CoverId, string CoverVersion, int BitRate = 0, int SampleRate = 0, int Channels = 0, int BitDepth = 0,
    string CodecId = "")
{
    internal int EncodingKind => CatalogAudioEncoding.GetCodecEncodingKind(CodecId);
}

internal static class CatalogAudioEncoding
{
    internal static int GetCodecEncodingKind(string codecId)
    {
        if (codecId.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase) &&
            !codecId.Equals("pcm_alaw", StringComparison.OrdinalIgnoreCase) &&
            !codecId.Equals("pcm_mulaw", StringComparison.OrdinalIgnoreCase)) return 1;
        if (codecId.StartsWith("dsd_", StringComparison.OrdinalIgnoreCase)) return 1;
        return codecId.ToLowerInvariant() switch
        {
            "flac" or "alac" or "ape" or "tak" or "tta" or "shorten" or "mlp" or "truehd" or "dst" or "wmalossless" => 1,
            "aac" or "ac3" or "eac3" or "mp2" or "mp3" or "opus" or "vorbis" or "wmav1" or "wmav2" or
                "wmapro" or "wmavoice" or "pcm_alaw" or "pcm_mulaw" => 2,
            _ => 0
        };
    }

    internal static bool IsLossless(int encodingKind, string codecId, string extension, int bitDepth)
    {
        if (encodingKind != 0) return encodingKind == 1;
        if (!string.IsNullOrEmpty(codecId)) return GetCodecEncodingKind(codecId) == 1;
        // Legacy scans and format-only APIs carry the original file type but may omit the codec.
        return extension.TrimStart('.').ToLowerInvariant() switch
        {
            "flac" or "alac" or "ape" or "tak" or "tta" or "shn" or "dsf" or "dff" or "mlp" or "truehd" => true,
            "wav" or "aif" or "aiff" => bitDepth >= 16,
            _ => false
        };
    }
}

internal record CatalogSession(Uri Root, string UserName, string Secret, string AccountId = "", string Authorization = "")
{
    public override string ToString() => "Music catalog connection";
}

internal interface IRemoteMediaProvider
{
    RemoteSourceKind Kind { get; }
    Task<CatalogSession> AuthenticateAsync(Uri root, string userName, string password, CancellationToken token, string? deviceId = null);
    Task ProbeAsync(CatalogSession session, CancellationToken token);
    IAsyncEnumerable<CatalogTrack> EnumerateAsync(CatalogSession session, CancellationToken token);
    Task<WebDavResponse> OpenAudioAsync(CatalogSession session, string id, long? start, long? end, bool foreground, CancellationToken token);
    Task<WebDavResponse> OpenCoverAsync(CatalogSession session, string id, CancellationToken token);
}

internal sealed class RemoteMediaHttp : IDisposable
{
    // Catalog work cannot consume the connections reserved for playback. Responses own their slot.
    private readonly SemaphoreSlim _all = new(8, 8);
    private readonly SemaphoreSlim _background = new(6, 6);
    private readonly HttpClient _client;

    internal RemoteMediaHttp(HttpMessageHandler? handler = null) => _client = new HttpClient(handler ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // A server that ignores a range probe can return the full body. Disposal must release the request
        // without background draining, so it does not continue downloading outside the response's lease.
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<JsonDocument> ReadJsonAsync(HttpRequestMessage request, CancellationToken token, Action? beforeSend = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var response = await SendAsync(request, null, null, false, deadline.Token, beforeSend: beforeSend).ConfigureAwait(false);
        try
        {
            // Provider requests use bounded pages. Reject unexpectedly large or invalid API replies.
            using var content = await ReadBodyAsync(response, 8 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(content, cancellationToken: deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            throw new WebDavException("InvalidDirectoryResponse");
        }
    }

    public async Task<T> ReadJsonAsync<T>(HttpRequestMessage request, JsonTypeInfo<T> type, CancellationToken token, Action? beforeSend)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var response = await SendAsync(request, null, null, false, deadline.Token, beforeSend: beforeSend).ConfigureAwait(false);
        try
        {
            using var content = await ReadBodyAsync(response, 8 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync(content, type, deadline.Token).ConfigureAwait(false)
                ?? throw new WebDavException("InvalidDirectoryResponse");
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            throw new WebDavException("InvalidDirectoryResponse");
        }
    }

    public static async Task<MemoryStream> ReadBodyAsync(WebDavResponse response, int limit, CancellationToken token)
    {
        long length = response.Message.Content.Headers.ContentLength ?? 0;
        if (length > limit) throw new WebDavException("InvalidDirectoryResponse");
        var content = new MemoryStream((int)length);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int count = await response.Stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (count == 0)
                {
                    content.Position = 0;
                    return content;
                }
                if (content.Length + count > limit) throw new WebDavException("InvalidDirectoryResponse");
                content.Write(buffer.AsSpan(0, count));
            }
        }
        catch
        {
            content.Dispose();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public async Task<WebDavResponse> SendAsync(HttpRequestMessage request, long? start, long? end, bool foreground,
        CancellationToken token, bool followAudioRedirects = false, Action? beforeSend = null)
    {
        using (request)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            bool background = false;
            bool held = false;
            HttpResponseMessage? response = null;
            try
            {
                if (!foreground)
                {
                    await _background.WaitAsync(deadline.Token).ConfigureAwait(false);
                    background = true;
                }
                await _all.WaitAsync(deadline.Token).ConfigureAwait(false);
                held = true;
                var origin = request.RequestUri!;
                var target = origin;
                bool sendCookie = true;
                int redirects = 0;
                while (true)
                {
                    using var redirected = redirects == 0 ? null : new HttpRequestMessage(HttpMethod.Get, target);
                    var current = redirected ?? request;
                    if (redirected is not null && sendCookie && request.Headers.TryGetValues("Cookie", out var cookies))
                        current.Headers.TryAddWithoutValidation("Cookie", cookies);
                    current.Headers.AcceptEncoding.ParseAdd("identity");
                    if (start.HasValue) current.Headers.Range = new RangeHeaderValue(start, end);
                    deadline.Token.ThrowIfCancellationRequested();
                    beforeSend?.Invoke();
                    response = await _client.SendAsync(current, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                    if (!followAudioRedirects || (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) break;

                    if (redirects == 5 || response.Headers.Location is not { } location ||
                        !Uri.TryCreate(target, location, out var next) || next.Scheme is not ("http" or "https") ||
                        next.UserInfo.Length != 0 || (target.Scheme == "https" && next.Scheme != "https"))
                        throw new WebDavException("InvalidRedirect", response.StatusCode);
                    sendCookie &= WebDavTransport.SameOrigin(origin, next);
                    target = next;
                    redirects++;
                    response.Dispose();
                    response = null;
                }
                var status = response.StatusCode;
                if (!response.IsSuccessStatusCode)
                    throw new WebDavException(status switch
                    {
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when sendCookie => "AuthenticationFailed",
                        HttpStatusCode.NotFound => "ResourceMissing",
                        >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "InvalidRedirect",
                        _ => "RequestFailed"
                    }, status);
                foreach (string encoding in response.Content.Headers.ContentEncoding)
                    if (!encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                        throw new WebDavException("UnexpectedContentEncoding");
                var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                var result = new WebDavResponse(response, stream, _all, background ? _background : null, isRedirected: redirects != 0);
                response = null;
                held = background = false;
                return result;
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.NameResolutionError ||
                ex.HttpRequestError == HttpRequestError.ConnectionError &&
                ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
            {
                throw new RemoteMediaConnectionNotEstablishedException();
            }
            catch (HttpRequestException ex)
            {
                throw new WebDavException(ex.HttpRequestError == HttpRequestError.SecureConnectionError
                    ? "TlsConnectionFailed" : "ConnectionFailed", ex.StatusCode);
            }
            finally
            {
                response?.Dispose();
                if (held) _all.Release();
                if (background) _background.Release();
            }
        }
    }

    public void Dispose() => _client.Dispose();
}

internal sealed class RemoteMediaConnectionNotEstablishedException() : WebDavException("ConnectionFailed");

internal static class CatalogJson
{
    public static JsonElement Property(this JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    public static string Text(this JsonElement item, string name) =>
        item.Property(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? "" : "";

    public static long Long(this JsonElement item, string name, long fallback = 0) =>
        item.Property(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out long number) ? number : fallback;

    public static int Int(this JsonElement item, string name) => (int)Math.Clamp(item.Long(name), 0, int.MaxValue);

    public static string Names(this JsonElement item, string name)
    {
        if (item.Property(name) is not { ValueKind: JsonValueKind.Array } values) return "";
        var result = new List<string>(values.GetArrayLength());
        foreach (var element in values.EnumerateArray())
        {
            string? value = element.ValueKind == JsonValueKind.String ? element.GetString() : element.Text("Name");
            if (!string.IsNullOrWhiteSpace(value)) result.Add(value);
        }
        return string.Join("; ", result);
    }

    public static string RequiredId(this JsonElement item, string name)
    {
        string value = item.Text(name);
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024)
            throw new WebDavException("InvalidDirectoryResponse");
        return value;
    }

    public static string Extension(string extension)
    {
        int end = extension.AsSpan().IndexOf(',');
        if (end >= 0) extension = extension[..end];
        return extension.TrimStart('.').ToLowerInvariant();
    }

    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    public static string Escape(string value) => Uri.EscapeDataString(value);
}

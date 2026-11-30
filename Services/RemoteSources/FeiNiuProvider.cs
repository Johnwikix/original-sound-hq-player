using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal sealed partial class FeiNiuProvider(RemoteMediaHttp http) : IRemoteMediaProvider
{
    private const int PageSize = 100;
    public RemoteSourceKind Kind => RemoteSourceKind.FeiNiu;

    public async Task<CatalogSession> AuthenticateAsync(Uri root, string userName, string password, CancellationToken token,
        string? deviceId = null)
    {
        string device = Guid.TryParse(deviceId, out var id) ? id.ToString("N") : Guid.NewGuid().ToString("N");
        byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
        string digest;
        try { digest = Convert.ToHexStringLower(SHA256.HashData(passwordBytes)); }
        finally { CryptographicOperations.ZeroMemory(passwordBytes); }

        string path = root.AbsolutePath;
        var api = path.EndsWith("/music/api/v1/", StringComparison.Ordinal) ? root
            : new Uri(root, path.EndsWith("/music/", StringComparison.Ordinal) ? "api/v1/" : "music/api/v1/");
        var login = new FeiNiuLogin(userName, digest, device);
        string cookie = await LoginAsync(api, login, token).ConfigureAwait(false);
        return new FeiNiuSession(api, login, cookie);
    }

    public async Task ProbeAsync(CatalogSession session, CancellationToken token)
    {
        using var document = await ReadPageAsync((FeiNiuSession)session, 1, 1, token).ConfigureAwait(false);
        var (items, total) = Page(document);
        ValidatePage(items.GetArrayLength(), total, 0, 1);
    }

    public async IAsyncEnumerable<CatalogTrack> EnumerateAsync(CatalogSession session, [EnumeratorCancellation] CancellationToken token)
    {
        var connection = (FeiNiuSession)session;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int expectedTotal = -1;

        for (int page = 1; ;)
        {
            using var document = await ReadPageAsync(connection, page, PageSize, token).ConfigureAwait(false);
            var (items, total) = Page(document);
            if (expectedTotal >= 0 && total != expectedTotal) throw new WebDavException("InvalidDirectoryResponse");
            expectedTotal = total;
            ValidatePage(items.GetArrayLength(), total, seen.Count, PageSize);
            foreach (var item in items.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string id = item.RequiredId("guid");
                if (!seen.Add(id)) throw new WebDavException("InvalidDirectoryResponse");
                if (!IsDeleted(item)) yield return ParseTrack(item, id);
            }

            if (seen.Count == total) yield break;
            page = checked(page + 1);
        }
    }

    public Task<WebDavResponse> OpenAudioAsync(CatalogSession session, string id, long? start, long? end, bool foreground,
        CancellationToken token) =>
        OpenMediaAsync((FeiNiuSession)session, "track/stream?guid=" + CatalogJson.Escape(id), start, end, foreground, token, followAudioRedirects: true);

    public Task<WebDavResponse> OpenCoverAsync(CatalogSession session, string id, CancellationToken token) =>
        OpenMediaAsync((FeiNiuSession)session, "static/cover?coverId=" + CatalogJson.Escape(id) + "&size=800", null, null, false, token);

    internal async Task<List<string>> ReadLyricsAsync(CatalogSession session, string trackId, CancellationToken token)
    {
        using var document = await ReadAuthenticatedJsonAsync((FeiNiuSession)session,
            "lyric/list?trackGUID=" + CatalogJson.Escape(trackId), token).ConfigureAwait(false);
        var data = document.RootElement.Property("data");
        var items = data.Property("list");
        if (items.ValueKind == JsonValueKind.Null) return [];
        if (items.ValueKind != JsonValueKind.Array) throw new WebDavException("InvalidDirectoryResponse");

        string preferredId = data.Text("preferred");
        var candidates = new List<string>();
        string? preferred = null;
        foreach (var item in items.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string content = item.Text("content").TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(content)) continue;
            content = ApplyLyricsOffset(content, Numeric(item, "offset"));

            if (preferred is null && preferredId.Length != 0 && item.Text("guid") == preferredId)
                preferred = content;
            else
                candidates.Add(content);
        }
        if (preferred is not null) candidates.Insert(0, preferred);
        return candidates;
    }

    private static string ApplyLyricsOffset(string content, long offsetMs)
    {
        if (offsetMs is 0 or < -604800000 or > 604800000 ||
            content.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
            return content;

        foreach (var line in content.AsSpan().EnumerateLines())
            if (line.StartsWith("[offset:", StringComparison.OrdinalIgnoreCase))
                return content;

        // 飞牛给播放时钟加偏移，本地解析器给歌词时间戳加偏移，转换时需要反号。
        return "[offset:" + (-offsetMs).ToString(CultureInfo.InvariantCulture) + "]\n" + content;
    }

    private async Task<string> LoginAsync(Uri api, FeiNiuLogin login, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(login, FeiNiuJsonContext.Wire.FeiNiuLogin);
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(api, "user/password-login"))
            {
                Content = new ByteArrayContent(body)
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            FeiNiuRequestSignature.Add(request, body);
            using var document = await http.ReadJsonAsync(request, token).ConfigureAwait(false);
            string userToken = ReadEnvelope(document, isLogin: true).Text("userToken");
            if (string.IsNullOrWhiteSpace(userToken) || userToken.Length > 4096)
                throw new WebDavException("AuthenticationFailed");
            return "music-token=" + CatalogJson.Escape(userToken);
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    private Task<JsonDocument> ReadPageAsync(FeiNiuSession session, int page, int size, CancellationToken token) =>
        ReadAuthenticatedJsonAsync(session, $"track/list?page={CatalogJson.Number(page)}&size={CatalogJson.Number(size)}", token);

    private Task<JsonDocument> ReadAuthenticatedJsonAsync(FeiNiuSession session, string path, CancellationToken token) =>
        WithSessionAsync(session, async cookie =>
        {
            var document = await http.ReadJsonAsync(Request(session.Root, path, cookie), token).ConfigureAwait(false);
            try
            {
                _ = ReadEnvelope(document);
                return document;
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }, token);

    private Task<WebDavResponse> OpenMediaAsync(FeiNiuSession session, string path, long? start, long? end, bool foreground,
        CancellationToken token, bool followAudioRedirects = false) => WithSessionAsync(session, async cookie =>
    {
        var response = await http.SendAsync(Request(session.Root, path, cookie), start, end, foreground, token, followAudioRedirects).ConfigureAwait(false);
        string? mediaType = response.Message.Content.Headers.ContentType?.MediaType;
        bool isJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "text/json", StringComparison.OrdinalIgnoreCase);
        if (!isJson && !string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            return response;

        await using (response)
        {
            if (isJson)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                using var body = await RemoteMediaHttp.ReadBodyAsync(response, 16 * 1024, deadline.Token).ConfigureAwait(false);
                try
                {
                    using var document = await JsonDocument.ParseAsync(body, cancellationToken: deadline.Token).ConfigureAwait(false);
                    _ = ReadEnvelope(document);
                }
                catch (JsonException) { throw new WebDavException("InvalidDirectoryResponse"); }
            }
            throw new WebDavException("RequestFailed");
        }
    }, token);

    private async Task<T> WithSessionAsync<T>(FeiNiuSession session, Func<string, Task<T>> request, CancellationToken token)
    {
        string original = session.Cookie;
        try { return await request(original).ConfigureAwait(false); }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed" && ex.Status != HttpStatusCode.Forbidden)
        {
            await RefreshCookieAsync(session, original, token).ConfigureAwait(false);
        }

        return await request(session.Cookie).ConfigureAwait(false);
    }

    private async Task RefreshCookieAsync(FeiNiuSession session, string previous, CancellationToken token)
    {
        await session.RefreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(previous, session.Cookie))
                session.Cookie = await LoginAsync(session.Root, session.Login, token).ConfigureAwait(false);
        }
        finally { session.RefreshGate.Release(); }
    }

    private Task<JsonDocument> ReadJsonAsync(HttpRequestMessage request, CancellationToken token, Action? beforeSend = null) =>
        http.ReadJsonAsync(request, token, beforeSend);

    private static HttpRequestMessage Request(Uri api, string path, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(api, path));
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return request;
    }

    private static JsonElement ReadEnvelope(JsonDocument document, bool isLogin = false)
    {
        var root = document.RootElement;
        long code = Numeric(root, "code", -1);
        if (code == 0) return root.Property("data");
        if (code is 401 or 120001 || root.Text("msg").Contains("INVALID TOKEN", StringComparison.OrdinalIgnoreCase))
            throw new WebDavException("AuthenticationFailed");
        throw new WebDavException(isLogin && code >= 0 ? "AuthenticationFailed" : "InvalidDirectoryResponse");
    }

    private static (JsonElement Items, int Total) Page(JsonDocument document)
    {
        var data = document.RootElement.Property("data");
        var items = data.Property("list");
        long total = Numeric(data, "total", -1);
        if (items.ValueKind != JsonValueKind.Array || total < 0 || total > int.MaxValue)
            throw new WebDavException("InvalidDirectoryResponse");
        return (items, (int)total);
    }

    private static void ValidatePage(int count, int total, int seen, int size)
    {
        // 页码接口使用固定步长。非末页截短或中途修改总数时结束为失败，保留上一轮索引。
        if (count != Math.Min(size, total - seen)) throw new WebDavException("InvalidDirectoryResponse");
    }

    private static bool IsDeleted(JsonElement item) =>
        Numeric(item, "accessStatus") == 3 || IsTrue(item, "audioFileDeleted") ||
        IsTrue(item, "isAudioFileDeleted") || IsTrue(item, "audio_file_deleted");

    private static bool IsTrue(JsonElement item, string key) => item.Property(key) is { ValueKind: JsonValueKind.True } ||
        Numeric(item, key) == 1 || item.Text(key).Equals("true", StringComparison.OrdinalIgnoreCase);

    private static long Numeric(JsonElement item, string key, long fallback = 0)
    {
        var value = item.Property(key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        return fallback;
    }

    private static int PositiveInt(JsonElement item, string key) => (int)Math.Clamp(Numeric(item, key), 0L, int.MaxValue);

    private static CatalogTrack ParseTrack(JsonElement item, string id)
    {
        var album = item.Property("album");
        var audio = item.Property("audioSpec");
        string coverId = item.Text("coverId");
        JsonElement coverOwner = item;
        if (coverId.Length == 0)
        {
            coverId = album.Text("coverId");
            coverOwner = album;
        }
        long duration = Numeric(item, "duration", Numeric(audio, "duration"));
        long length = Numeric(audio, "size");
        string extension = CatalogJson.Extension(audio.Text("format"));
        if (extension.Length == 0) extension = CatalogJson.Extension(audio.Text("container"));
        return new(id, item.Text("title"), Names(item, "artists"), album.Text("name"), album.Text("guid"), Names(album, "artists"),
            Names(item, "genres"), PositiveInt(item, "trackNo"), PositiveInt(item, "discNo"), PositiveInt(item, "year"),
            TimeSpan.FromMilliseconds(Math.Clamp(duration, 0L, int.MaxValue)), extension,
            length > 0 ? length : -1, coverId, Numeric(coverOwner, "updatedAt").ToString(CultureInfo.InvariantCulture),
            PositiveInt(audio, "bitrate") / 1000, PositiveInt(audio, "sampleRate"), PositiveInt(audio, "channel"),
            PositiveInt(audio, "bitDepth"), audio.Text("codec"));
    }

    private static string Names(JsonElement item, string key)
    {
        if (item.Property(key) is not { ValueKind: JsonValueKind.Array } values) return "";
        var names = new List<string>(values.GetArrayLength());
        foreach (var value in values.EnumerateArray())
        {
            string? name = value.ValueKind == JsonValueKind.String ? value.GetString() : value.Text("name");
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
        }
        return string.Join("; ", names);
    }

    private sealed record FeiNiuSession : CatalogSession
    {
        private string _cookie;
        public volatile SyncAccount? VerifiedAccount;

        public FeiNiuSession(Uri api, FeiNiuLogin login, string cookie) : base(api, login.UserName, "")
        {
            Login = login;
            _cookie = cookie;
        }

        public FeiNiuLogin Login { get; }
        public SemaphoreSlim RefreshGate { get; } = new(1, 1);
        public string Cookie
        {
            get => Volatile.Read(ref _cookie);
            set => Volatile.Write(ref _cookie, value);
        }

        public override string ToString() => "FeiNiu music session";
    }
}

internal sealed class FeiNiuLogin(string userName, string password, string deviceId)
{
    [JsonPropertyName("username")] public string UserName { get; } = userName;
    [JsonPropertyName("password")] public string Password { get; } = password;
    [JsonPropertyName("deviceId")] public string DeviceId { get; } = deviceId;
}

[JsonSerializable(typeof(FeiNiuLogin))]
[JsonSerializable(typeof(FeiNiuTrackReference))]
[JsonSerializable(typeof(FeiNiuPlaylistCreate))]
[JsonSerializable(typeof(FeiNiuPlaylistEdit))]
[JsonSerializable(typeof(FeiNiuPlaylistTracks))]
[JsonSerializable(typeof(FeiNiuPlaylistReference))]
[JsonSerializable(typeof(FeiNiuEvents))]
internal sealed partial class FeiNiuJsonContext : JsonSerializerContext
{
    internal static FeiNiuJsonContext Wire { get; } = new(new JsonSerializerOptions
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}

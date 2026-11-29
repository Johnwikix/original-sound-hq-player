using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal sealed partial class FeiNiuProvider
{
    internal Task<FeiNiuIdentity> ReadSyncIdentityAsync(CatalogSession session, CancellationToken token) =>
        WithSyncSessionAsync((FeiNiuSession)session, (root, cookie) => VerifySyncIdentityAsync((FeiNiuSession)session, cookie, token), token);

    internal Task<IReadOnlySet<string>> ReadFavoritesAsync(CatalogSession session, CancellationToken token, string? expectedAccountKey = null) =>
        WithVerifiedReadAsync<IReadOnlySet<string>>((FeiNiuSession)session, expectedAccountKey, async (root, cookie, identity) =>
        {
            const string path = "favorite-track/list";
            var tracks = await ReadTrackPagesAsync(root, cookie, path, token).ConfigureAwait(false);
            var unique = new HashSet<string>(tracks, StringComparer.Ordinal);
            if (unique.Count != tracks.Count) throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
            if (tracks.Count > PageSize)
            {
                var repeated = await ReadTrackPagesAsync(root, cookie, path, token).ConfigureAwait(false);
                if (repeated.Count != tracks.Count || !unique.SetEquals(repeated))
                    throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
            }
            return unique;
        }, token);

    internal Task SetFavoriteAsync(CatalogSession session, string expectedAccountKey, string guid, bool favorite,
        CancellationToken token) => WithVerifiedWriteAsync(session, expectedAccountKey, (root, cookie, identity) =>
        WriteSyncJsonAsync(root, cookie, favorite ? "favorite-track/create" : "favorite-track/delete",
            new FeiNiuTrackReference(RequireSyncId(guid)), FeiNiuJsonContext.Wire.FeiNiuTrackReference, static _ => true, token), token);

    internal Task<IReadOnlyList<FeiNiuPlaylist>> ReadPlaylistsAsync(CatalogSession session, CancellationToken token, string? expectedAccountKey = null) =>
        WithVerifiedReadAsync<IReadOnlyList<FeiNiuPlaylist>>((FeiNiuSession)session, expectedAccountKey, async (root, cookie, identity) =>
        {
            return await ReadSyncDataAsync(Request(root, "playlist/list", cookie), data =>
            {
                var (list, total) = ReadSyncPage(data);
                if (list.Count != total) throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
                var playlists = new List<FeiNiuPlaylist>(total);
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in list)
                {
                    var parsed = ParseSyncPlaylist(item, identity.UserGuid);
                    if (!ids.Add(parsed.Playlist.Guid)) throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
                    playlists.Add(parsed.Playlist);
                }
                return playlists;
            }, token).ConfigureAwait(false);
        }, token);

    internal Task<FeiNiuPlaylistSnapshot> ReadPlaylistAsync(CatalogSession session, string guid, CancellationToken token,
        string? expectedAccountKey = null) => WithVerifiedReadAsync((FeiNiuSession)session, expectedAccountKey, async (root, cookie, identity) =>
        {
            string userGuid = identity.UserGuid;
            var before = await ReadPlaylistDetailAsync(root, cookie, guid, userGuid, token).ConfigureAwait(false);
            string path = "track/playlist-detail/list?playlistGUID=" + CatalogJson.Escape(guid);
            var tracks = await ReadTrackPagesAsync(root, cookie, path, token).ConfigureAwait(false);
            if (tracks.Count > PageSize)
            {
                var repeated = await ReadTrackPagesAsync(root, cookie, path, token).ConfigureAwait(false);
                if (!tracks.SequenceEqual(repeated, StringComparer.Ordinal))
                    throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
            }
            var after = await ReadPlaylistDetailAsync(root, cookie, guid, userGuid, token).ConfigureAwait(false);
            if (before != after || (after.TrackCount is int count && count != tracks.Count))
                throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
            return new FeiNiuPlaylistSnapshot(after.Playlist, tracks);
        }, token);

    internal Task<string> CreatePlaylistAsync(CatalogSession session, string expectedAccountKey, string name, CancellationToken token)
    {
        name = RequirePlaylistName(name);
        string? cover = null;
        return WithVerifiedWriteAsync(session, expectedAccountKey, async (root, cookie, identity) =>
        {
            cover ??= await UploadDefaultCoverAsync(root, cookie, token).ConfigureAwait(false);
            return await WriteSyncJsonAsync(root, cookie, "playlist/create", new FeiNiuPlaylistCreate(name, cover),
                FeiNiuJsonContext.Wire.FeiNiuPlaylistCreate, data => RequireSyncId(data.Text("guid")), token).ConfigureAwait(false);
        }, token);
    }

    internal Task RenamePlaylistAsync(CatalogSession session, string expectedAccountKey, string guid, string name,
        CancellationToken token, bool provenCreatedByAccount) =>
        WithEditablePlaylistAsync(session, expectedAccountKey, guid, provenCreatedByAccount, (root, cookie, playlist) =>
            WriteSyncJsonAsync(root, cookie, "playlist/edit", new FeiNiuPlaylistEdit(guid, RequirePlaylistName(name), playlist.CoverId),
                FeiNiuJsonContext.Wire.FeiNiuPlaylistEdit, static _ => true, token), token);

    internal Task SetPlaylistTrackAsync(CatalogSession session, string expectedAccountKey, string playlistGuid, string trackGuid,
        bool included, CancellationToken token, bool provenCreatedByAccount, bool allowUnverifiedAdd = false) =>
        WithEditablePlaylistAsync(session, expectedAccountKey, playlistGuid, provenCreatedByAccount, (root, cookie, _) =>
            WriteSyncJsonAsync(root, cookie, included ? "playlist/add-track" : "playlist/remove-track",
                new FeiNiuPlaylistTracks(playlistGuid, [RequireSyncId(trackGuid)]), FeiNiuJsonContext.Wire.FeiNiuPlaylistTracks,
                static _ => true, token), token, included && allowUnverifiedAdd);

    internal Task DeletePlaylistAsync(CatalogSession session, string expectedAccountKey, string guid, CancellationToken token,
        bool provenCreatedByAccount) => WithEditablePlaylistAsync(session, expectedAccountKey, guid, provenCreatedByAccount,
        (root, cookie, _) => WriteSyncJsonAsync(root, cookie, "playlist/delete", new FeiNiuPlaylistReference(guid),
            FeiNiuJsonContext.Wire.FeiNiuPlaylistReference, static _ => true, token), token);

    internal Task<IReadOnlyList<FeiNiuPlayHistoryEntry>> ReadPlayHistoryAsync(CatalogSession session, CancellationToken token,
        string? expectedAccountKey = null) => WithVerifiedReadAsync((FeiNiuSession)session, expectedAccountKey, (root, cookie, identity) =>
            ReadSyncDataAsync<IReadOnlyList<FeiNiuPlayHistoryEntry>>(Request(root, "play-history/list?page=1&size=100", cookie), data =>
            {
                var (list, _) = ReadSyncPage(data);
                var entries = new List<FeiNiuPlayHistoryEntry>(list.Count);
                foreach (var item in list) entries.Add(new(RequireSyncId(item.Text("guid")), Numeric(item, "lastPlayedAt")));
                return entries;
            }, token), token);

    internal Task ReportPlaybackAsync(CatalogSession session, string expectedAccountKey, string trackGuid, long occurredAt,
        CancellationToken token) => WithVerifiedWriteAsync(session, expectedAccountKey, (root, cookie, identity) =>
        WriteSyncJsonAsync(root, cookie, "event/report", new FeiNiuEvents([new("track_play", occurredAt, new(RequireSyncId(trackGuid)))]),
            FeiNiuJsonContext.Wire.FeiNiuEvents, static _ => true, token), token);

    private Task<T> WithEditablePlaylistAsync<T>(CatalogSession session, string expectedAccountKey, string guid,
        bool provenCreatedByAccount, Func<Uri, string, FeiNiuPlaylist, Task<T>> write, CancellationToken token,
        bool allowUnverifiedAdd = false) =>
        WithVerifiedWriteAsync(session, expectedAccountKey, async (root, cookie, identity) =>
        {
            var detail = await ReadPlaylistDetailAsync(root, cookie, guid, identity.UserGuid, token).ConfigureAwait(false);
            if (detail.Playlist.WriteDenied || (!detail.Playlist.CanEdit && !provenCreatedByAccount && !allowUnverifiedAdd))
                throw new FeiNiuSyncException(FeiNiuSyncFailure.Forbidden);
            return await write(root, cookie, detail.Playlist).ConfigureAwait(false);
        }, token);

    private Task<T> WithVerifiedWriteAsync<T>(CatalogSession session, string expectedAccountKey,
        Func<Uri, string, FeiNiuIdentity, Task<T>> write, CancellationToken token) =>
        WithSyncSessionAsync((FeiNiuSession)session, async (root, cookie) =>
        {
            var identity = await VerifySyncIdentityAsync((FeiNiuSession)session, cookie, token).ConfigureAwait(false);
            RequireSyncAccount(expectedAccountKey, identity);
            return await write(root, cookie, identity).ConfigureAwait(false);
        }, token);

    private Task<T> WithVerifiedReadAsync<T>(FeiNiuSession session, string? expectedAccountKey,
        Func<Uri, string, FeiNiuIdentity, Task<T>> read, CancellationToken token) =>
        WithSyncSessionAsync(session, async (root, cookie) =>
        {
            var last = session.VerifiedAccount;
            var identity = ReferenceEquals(last?.Cookie, cookie) ? last!.Identity :
                await VerifySyncIdentityAsync(session, cookie, token).ConfigureAwait(false);
            if (expectedAccountKey is not null) RequireSyncAccount(expectedAccountKey, identity);
            return await read(root, cookie, identity).ConfigureAwait(false);
        }, token);

    private static void RequireSyncAccount(string expectedAccountKey, FeiNiuIdentity identity)
    {
        if (!string.Equals(expectedAccountKey, identity.AccountKey, StringComparison.Ordinal))
            throw new FeiNiuSyncException(FeiNiuSyncFailure.AccountChanged);
    }

    private async Task<T> WithSyncSessionAsync<T>(FeiNiuSession session, Func<Uri, string, Task<T>> readOrWrite,
        CancellationToken token)
    {
        string original = session.Cookie;
        try { return await readOrWrite(session.Root, original).ConfigureAwait(false); }
        catch (FeiNiuSyncException e) when (e.Failure == FeiNiuSyncFailure.Authentication)
        {
            try { await RefreshCookieAsync(session, original, token).ConfigureAwait(false); }
            catch (WebDavException error) { throw ClassifySyncFailure(error, dispatchedWrite: false); }
        }
        // Authentication rejection is explicit. The next invocation verifies the identity bound to the new cookie.
        return await readOrWrite(session.Root, session.Cookie).ConfigureAwait(false);
    }

    private async Task<FeiNiuIdentity> VerifySyncIdentityAsync(FeiNiuSession session, string cookie, CancellationToken token)
    {
        string serverGuid = await ReadSyncDataAsync(Request(session.Root, "sys/config", cookie),
            data => RequireSyncId(data.Text("serverGUID")), token).ConfigureAwait(false);
        string userGuid = await ReadSyncUserAsync(session.Root, cookie, token).ConfigureAwait(false);
        var identity = new FeiNiuIdentity(serverGuid, userGuid);
        session.VerifiedAccount = new(cookie, identity);
        return identity;
    }

    private sealed class SyncAccount(string cookie, FeiNiuIdentity identity)
    {
        public string Cookie { get; } = cookie;
        public FeiNiuIdentity Identity { get; } = identity;
    }

    private Task<string> ReadSyncUserAsync(Uri root, string cookie, CancellationToken token) =>
        ReadSyncDataAsync(Request(root, "user/me", cookie), data => RequireSyncId(data.Text("guid")), token);

    private Task<PlaylistDetail> ReadPlaylistDetailAsync(Uri root, string cookie, string guid, string userGuid, CancellationToken token) =>
        ReadSyncDataAsync(Request(root, "playlist/detail?guid=" + CatalogJson.Escape(RequireSyncId(guid)), cookie), data =>
        {
            var detail = ParseSyncPlaylist(data, userGuid);
            if (detail.Playlist.Guid != guid) throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
            return detail;
        }, token);

    private async Task<List<string>> ReadTrackPagesAsync(Uri root, string cookie, string path, CancellationToken token)
    {
        var all = new List<string>();
        int total = -1;
        string? sort = null;
        string delimiter = path.Contains('?') ? "&" : "?";
        for (int page = 1; ; page++)
        {
            string query = $"{path}{delimiter}page={CatalogJson.Number(page)}&size={CatalogJson.Number(PageSize)}";
            var next = await ReadSyncDataAsync(Request(root, query, cookie), data =>
            {
                var (list, count) = ReadSyncPage(data);
                var tracks = new List<string>(list.Count);
                foreach (var item in list) tracks.Add(RequireSyncId(item.Text("guid")));
                return (Tracks: tracks, Total: count, Sort: data.Text("sort"));
            }, token).ConfigureAwait(false);
            if ((total >= 0 && total != next.Total) || (sort is not null && sort != next.Sort) ||
                next.Tracks.Count != Math.Min(PageSize, next.Total - all.Count))
                throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
            total = next.Total;
            sort = next.Sort;
            all.AddRange(next.Tracks);
            if (all.Count == total) return all;
        }
    }

    private static (IReadOnlyList<JsonElement> Items, int Total) ReadSyncPage(JsonElement data)
    {
        var list = data.Property("list");
        long total = Numeric(data, "total", -1);
        if (total < 0 || total > int.MaxValue ||
            (list.ValueKind != JsonValueKind.Array && (list.ValueKind != JsonValueKind.Null || total != 0)))
            throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
        return (list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [], (int)total);
    }

    private static PlaylistDetail ParseSyncPlaylist(JsonElement item, string userGuid)
    {
        string id = RequireSyncId(item.Text("guid"));
        string name = item.Text("name");
        if (string.IsNullOrWhiteSpace(name)) throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
        string owner = item.Text("ownerGUID");
        if (owner.Length == 0) owner = item.Text("ownerGuid");
        var isOwner = item.Property("isOwner").ValueKind;
        var canEdit = item.Property("canEdit").ValueKind;
        bool denied = isOwner == JsonValueKind.False || canEdit == JsonValueKind.False ||
            (owner.Length != 0 && owner != userGuid) || item.Property("readOnly").ValueKind == JsonValueKind.True ||
            item.Property("isSystem").ValueKind == JsonValueKind.True;
        bool owned = !denied && (owner == userGuid || isOwner == JsonValueKind.True);
        long count = Numeric(item, "trackCount", -1);
        var playlist = new FeiNiuPlaylist(id, name, owned, owned && canEdit == JsonValueKind.True,
            Numeric(item, "createdAt"), Numeric(item, "updatedAt"), item.Text("coverId"), denied);
        return new(playlist, count is >= 0 and <= int.MaxValue ? (int)count : null);
    }

    private sealed record PlaylistDetail(FeiNiuPlaylist Playlist, int? TrackCount);

    private static string RequireSyncId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.Any(char.IsControl))
            throw new FeiNiuSyncException(FeiNiuSyncFailure.InvalidResponse);
        return value;
    }

    private static string RequirePlaylistName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 32 || name.Any(char.IsControl))
            throw new FeiNiuSyncException(FeiNiuSyncFailure.Rejected);
        return name;
    }

    private Task<T> WriteSyncJsonAsync<TBody, T>(Uri root, string cookie, string path, TBody body,
        JsonTypeInfo<TBody> type, Func<JsonElement, T> parse, CancellationToken token)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body, type);
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, path)) { Content = new ByteArrayContent(bytes) };
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return ReadSyncDataAsync(request, parse, token, bytes);
    }

    private async Task<string> UploadDefaultCoverAsync(Uri root, string cookie, CancellationToken token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "static/cover/playlist"));
        var form = new MultipartFormDataContent();
        request.Content = form;
        var image = new ByteArrayContent(DefaultPlaylistCover.Value);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "file", "playlist.png");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        try
        {
            // The web API signs JSON.stringify(FormData), which is {}, and needs a real cover id for creation.
            return await ReadSyncDataAsync(request, data => RequireSyncId(data.Text("coverId")), token, "{}"u8.ToArray())
                .ConfigureAwait(false);
        }
        catch (FeiNiuSyncException e) when (e.Failure == FeiNiuSyncFailure.UnknownWriteOutcome)
        {
            // Uploading a cover cannot create a playlist. No playlist request was sent in this attempt.
            throw new FeiNiuSyncException(FeiNiuSyncFailure.Connection, e.Status, e.BusinessCode);
        }
    }

    // Original 344px artwork supplied only for new playlists, preserving any existing remote cover on rename.
    private static readonly Lazy<byte[]> DefaultPlaylistCover = new(() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAVgAAAFYAQMAAAAsonYDAAAABlBMVEUiJkGjuP9YCtAKAAAA9klEQVR42u3YwQ2C" +
        "MBiG4ZKS9MgIjNLRZANXchQ2kCMHYgX9e/9KaCD6vucnxlBq++scEREREREREdEJdclasNhft3PBvsBisVgsFovF" +
        "YrFY7N/aVrdhHUhVG1MaRNusk+4k2rBNxaLttxFatHGzd81+RvOnZBsb5BXrC2wosF2B7QtsLLC3SjbptqlkfSUbL" +
        "mC7C9geW9XGPZ/rsDVs3hevE23Q/3uuZn2lYzP/rk8H23wOjYq18+1xtLWNPDj9pRRvkuqrkxd5kayXly0vhrQUt" +
        "hijZqP8yOyhidfvID8Gu/+q9/oof93vfV2udURERERERLS/Nxv/SQWWge+XAAAAAElFTkSuQmCC"));

    private async Task<T> ReadSyncDataAsync<T>(HttpRequestMessage request, Func<JsonElement, T> parse,
        CancellationToken token, byte[]? body = null)
    {
        using (request)
        {
            bool write = request.Method == HttpMethod.Post;
            bool dispatched = false;
            FeiNiuRequestSignature.Add(request, body);
            try
            {
                using var document = await ReadJsonAsync(request, token, write ? () => dispatched = true : null).ConfigureAwait(false);
                var root = document.RootElement;
                long code = Numeric(root, "code", long.MinValue);
                if (code == long.MinValue) throw SyncResponseFailure(dispatched);
                if (code != 0)
                {
                    var failure = code switch
                    {
                        401 or 120001 => FeiNiuSyncFailure.Authentication,
                        403 => FeiNiuSyncFailure.Forbidden,
                        404 => FeiNiuSyncFailure.NotFound,
                        _ => FeiNiuSyncFailure.Rejected
                    };
                    throw new FeiNiuSyncException(failure, businessCode: code);
                }
                try { return parse(root.Property("data")); }
                catch (FeiNiuSyncException e) when (dispatched && e.Failure == FeiNiuSyncFailure.InvalidResponse)
                {
                    throw SyncResponseFailure(dispatched);
                }
            }
            catch (WebDavException e) { throw ClassifySyncFailure(e, dispatched); }
            catch (OperationCanceledException) when (dispatched || !token.IsCancellationRequested)
            {
                throw new FeiNiuSyncException(dispatched ? FeiNiuSyncFailure.UnknownWriteOutcome : FeiNiuSyncFailure.Connection);
            }
            catch (IOException) { throw SyncResponseFailure(dispatched); }
        }
    }

    private static FeiNiuSyncException SyncResponseFailure(bool dispatched) => new(dispatched
        ? FeiNiuSyncFailure.UnknownWriteOutcome : FeiNiuSyncFailure.InvalidResponse);

    internal static FeiNiuSyncException ClassifySyncFailure(WebDavException error, bool dispatchedWrite)
    {
        var failure = error.Status switch
        {
            HttpStatusCode.Forbidden => FeiNiuSyncFailure.Forbidden,
            HttpStatusCode.Unauthorized => FeiNiuSyncFailure.Authentication,
            HttpStatusCode.NotFound => FeiNiuSyncFailure.NotFound,
            HttpStatusCode.RequestTimeout => dispatchedWrite ? FeiNiuSyncFailure.UnknownWriteOutcome : FeiNiuSyncFailure.Connection,
            >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError => FeiNiuSyncFailure.Rejected,
            _ when dispatchedWrite => FeiNiuSyncFailure.UnknownWriteOutcome,
            _ when error.Code is "AuthenticationFailed" or "AuthenticationRequired" => FeiNiuSyncFailure.Authentication,
            _ when error.Code is "InvalidDirectoryResponse" or "InvalidRedirect" or "UnexpectedContentEncoding" => FeiNiuSyncFailure.InvalidResponse,
            _ => FeiNiuSyncFailure.Connection
        };
        return new(failure, error.Status);
    }
}

internal sealed record FeiNiuTrackReference([property: JsonPropertyName("trackGUID")] string TrackGuid);
internal sealed record FeiNiuPlaylistCreate([property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("coverId")] string CoverId);
internal sealed record FeiNiuPlaylistEdit([property: JsonPropertyName("guid")] string Guid,
    [property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("coverId")] string CoverId);
internal sealed record FeiNiuPlaylistTracks([property: JsonPropertyName("guid")] string Guid,
    [property: JsonPropertyName("trackGUIDs")] string[] TrackGuids);
internal sealed record FeiNiuPlaylistReference([property: JsonPropertyName("guid")] string Guid);
internal sealed record FeiNiuEvents([property: JsonPropertyName("events")] FeiNiuEvent[] Events);
internal sealed record FeiNiuEvent([property: JsonPropertyName("eventType")] string EventType,
    [property: JsonPropertyName("occurredAt")] long OccurredAt, [property: JsonPropertyName("payload")] FeiNiuTrackReference Payload);

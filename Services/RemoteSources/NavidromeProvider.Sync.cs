using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal sealed partial class NavidromeProvider
{
    public RemoteSyncCapabilities Capabilities { get; } = new(255, false, false,
        RemotePlaylistRemoveMode.ByIndex, RemotePlaybackTriggerMode.ListeningThreshold,
        14L * 24 * 60 * 60 * 1000, SupportsNowPlaying: true, SupportsHistoricalPlayback: true);

    public RemoteSyncException ClassifyConnectionFailure(WebDavException error) => RemoteSyncHttp.Classify(error);

    public async Task<RemoteAccountIdentity> ReadSyncIdentityAsync(CatalogSession session, CancellationToken token)
    {
        await ReadSyncAsync(session, "ping", "", static _ => true, token).ConfigureAwait(false);
        string username = await ReadSyncAsync(session, "getUser", "&username=" + CatalogJson.Escape(session.UserName),
            static response => response.Property("user").RequiredId("username"), token).ConfigureAwait(false);
        string root = session.Root.GetLeftPart(UriPartial.Path).TrimEnd('/').ToLowerInvariant();
        return new(Kind, root, username);
    }

    public async Task<IReadOnlySet<string>> ReadFavoritesAsync(CatalogSession session, CancellationToken token,
        string? expectedAccountKey = null)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        return await ReadSyncAsync<IReadOnlySet<string>>(session, "getStarred2", "", static response =>
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var songs = SyncArray(response.Property("starred2"), "song");
            if (songs.ValueKind == JsonValueKind.Array)
                foreach (var item in songs.EnumerateArray())
                    if (!result.Add(item.RequiredId("id"))) throw RemoteSyncHttp.InvalidResponse();
            return result;
        }, token).ConfigureAwait(false);
    }

    public async Task SetFavoriteAsync(CatalogSession session, string expectedAccountKey, string guid, bool favorite,
        CancellationToken token)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        await WriteSyncAsync(session, favorite ? "star" : "unstar", SyncIdParameter(guid), token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemotePlaylist>> ReadPlaylistsAsync(CatalogSession session, CancellationToken token,
        string? expectedAccountKey = null)
    {
        var identity = await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        return await ReadSyncAsync<IReadOnlyList<RemotePlaylist>>(session, "getPlaylists", "", response =>
        {
            var playlists = SyncArray(response.Property("playlists"), "playlist");
            if (playlists.ValueKind != JsonValueKind.Array) return [];
            var result = new List<RemotePlaylist>(playlists.GetArrayLength());
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in playlists.EnumerateArray())
            {
                var playlist = ParseSyncPlaylist(item, identity.UserGuid);
                if (!ids.Add(playlist.Guid)) throw RemoteSyncHttp.InvalidResponse();
                result.Add(playlist);
            }
            return result;
        }, token).ConfigureAwait(false);
    }

    public async Task<RemotePlaylistSnapshot> ReadPlaylistAsync(CatalogSession session, string guid, CancellationToken token,
        string? expectedAccountKey = null)
    {
        var identity = await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        return await ReadSyncPlaylistAsync(session, identity, guid, token).ConfigureAwait(false);
    }

    public async Task<string> CreatePlaylistAsync(CatalogSession session, string expectedAccountKey, string name, CancellationToken token)
    {
        string parameter = "&name=" + CatalogJson.Escape(RemoteSyncHttp.RequireName(name, Capabilities.MaxPlaylistNameLength));
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        return await ReadSyncAsync(session, "createPlaylist", parameter, static response => response.Property("playlist").RequiredId("id"),
            token, write: true).ConfigureAwait(false);
    }

    public async Task RenamePlaylistAsync(CatalogSession session, string expectedAccountKey, string guid, string name,
        CancellationToken token, bool provenCreatedByAccount = false)
    {
        string parameter = "&name=" + CatalogJson.Escape(RemoteSyncHttp.RequireName(name, Capabilities.MaxPlaylistNameLength));
        await ReadEditableSyncPlaylistAsync(session, expectedAccountKey, guid, token).ConfigureAwait(false);
        await WriteSyncAsync(session, "updatePlaylist", "&playlistId=" + CatalogJson.Escape(guid) + parameter, token).ConfigureAwait(false);
    }

    public async Task SetPlaylistTrackAsync(CatalogSession session, string expectedAccountKey, string playlistGuid,
        RemotePlaylistTrackMutation mutation, CancellationToken token)
    {
        var snapshot = await ReadEditableSyncPlaylistAsync(session, expectedAccountKey, playlistGuid, token).ConfigureAwait(false);
        string parameters = "&playlistId=" + CatalogJson.Escape(playlistGuid);
        if (mutation.Included)
            parameters += "&songIdToAdd=" + CatalogJson.Escape(mutation.TrackGuid);
        else
        {
            if (mutation.Index is not int index || (uint)index >= (uint)snapshot.Entries.Count ||
                snapshot.Playlist.UpdatedAt <= 0 || snapshot.Playlist.UpdatedAt != mutation.ExpectedUpdatedAt ||
                !string.Equals(snapshot.Entries[index].TrackGuid, mutation.TrackGuid, StringComparison.Ordinal))
                throw new RemoteSyncException(RemoteSyncFailure.Rejected);
            for (int i = 0; i < snapshot.Entries.Count; i++)
                if (i != index && string.Equals(snapshot.Entries[i].TrackGuid, mutation.TrackGuid, StringComparison.Ordinal))
                    throw new RemoteSyncException(RemoteSyncFailure.Rejected);
            parameters += "&songIndexToRemove=" + CatalogJson.Number(index);
        }
        await WriteSyncAsync(session, "updatePlaylist", parameters, token).ConfigureAwait(false);
    }

    public async Task DeletePlaylistAsync(CatalogSession session, string expectedAccountKey, string guid, CancellationToken token,
        bool provenCreatedByAccount = false)
    {
        var snapshot = await ReadEditableSyncPlaylistAsync(session, expectedAccountKey, guid, token).ConfigureAwait(false);
        if (!snapshot.Playlist.CanDelete) throw RemoteSyncHttp.Forbidden();
        await WriteSyncAsync(session, "deletePlaylist", SyncIdParameter(guid), token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemotePlayHistoryEntry>> ReadPlayHistoryAsync(CatalogSession session, CancellationToken token,
        string? expectedAccountKey = null)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        // Subsonic 只公开单曲播放时间，没有可分页的曲目播放历史入口。
        return [];
    }

    public async Task ReportPlaybackAsync(CatalogSession session, string expectedAccountKey, RemotePlaybackReport report,
        CancellationToken token)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        await WriteSyncAsync(session, "scrobble", SyncIdParameter(report.TrackGuid) +
            "&time=" + CatalogJson.Number(report.OccurredAt) + "&submission=true", token).ConfigureAwait(false);
    }

    public async Task ReportNowPlayingAsync(CatalogSession session, string expectedAccountKey, string trackGuid, CancellationToken token)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        await WriteSyncAsync(session, "scrobble", SyncIdParameter(trackGuid) + "&submission=false", token).ConfigureAwait(false);
    }

    private async Task<RemoteAccountIdentity> VerifySyncAccountAsync(CatalogSession session, string? expectedAccountKey, CancellationToken token)
    {
        var identity = await ReadSyncIdentityAsync(session, token).ConfigureAwait(false);
        RemoteSyncHttp.VerifyAccount(expectedAccountKey, identity);
        return identity;
    }

    private async Task<RemotePlaylistSnapshot> ReadEditableSyncPlaylistAsync(CatalogSession session, string expectedAccountKey,
        string guid, CancellationToken token)
    {
        var snapshot = await ReadPlaylistAsync(session, guid, token, expectedAccountKey).ConfigureAwait(false);
        if (!snapshot.Playlist.CanEdit) throw RemoteSyncHttp.Forbidden();
        return snapshot;
    }

    private Task<RemotePlaylistSnapshot> ReadSyncPlaylistAsync(CatalogSession session, RemoteAccountIdentity identity, string guid,
        CancellationToken token) => ReadSyncAsync(session, "getPlaylist", SyncIdParameter(guid), response =>
    {
        var item = response.Property("playlist");
        var playlist = ParseSyncPlaylist(item, identity.UserGuid);
        var entries = SyncArray(item, "entry");
        int count = entries.ValueKind == JsonValueKind.Array ? entries.GetArrayLength() : 0;
        if (playlist.Guid != guid || item.Long("songCount", -1) != count) throw RemoteSyncHttp.InvalidResponse();
        var result = new RemotePlaylistTrackEntry[count];
        for (int i = 0; i < count; i++) result[i] = new(entries[i].RequiredId("id"), Index: i);
        return new RemotePlaylistSnapshot(playlist, result);
    }, token);

    private static RemotePlaylist ParseSyncPlaylist(JsonElement item, string username)
    {
        string id = item.RequiredId("id");
        string name = item.Text("name");
        string owner = item.Text("owner");
        long changed = RemoteSyncHttp.Timestamp(item.Text("changed"));
        var readOnly = item.Property("readonly").ValueKind;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(owner) || changed <= 0 ||
            readOnly is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Undefined))
            throw RemoteSyncHttp.InvalidResponse();
        bool writable = readOnly != JsonValueKind.True && string.Equals(owner, username, StringComparison.OrdinalIgnoreCase);
        return new(id, name, writable, writable, RemoteSyncHttp.Timestamp(item.Text("created")), changed, WriteDenied: !writable);
    }

    private static string SyncIdParameter(string id) => "&id=" + CatalogJson.Escape(id);

    private static JsonElement SyncArray(JsonElement parent, string name)
    {
        var values = parent.Property(name);
        if (parent.ValueKind != JsonValueKind.Object || values.ValueKind is not (JsonValueKind.Array or JsonValueKind.Undefined))
            throw RemoteSyncHttp.InvalidResponse();
        return values;
    }

    private Task WriteSyncAsync(CatalogSession session, string method, string parameters, CancellationToken token) =>
        ReadSyncAsync(session, method, parameters, static _ => true, token, write: true);

    private Task<T> ReadSyncAsync<T>(CatalogSession session, string method, string parameters, Func<JsonElement, T> parse,
        CancellationToken token, bool write = false) => RemoteSyncHttp.ExecuteAsync(async dispatched =>
    {
        using var request = Request(session, method, parameters, write ? HttpMethod.Post : HttpMethod.Get);
        if (write)
        {
            // Navidrome 支持带查询参数的 POST，空请求体保留传输层的防重发保护。
            request.Headers.CacheControl = new() { NoStore = true };
            RemoteSyncHttp.PrepareWrite(request);
        }
        using var document = await http.ReadJsonAsync(request, token, dispatched).ConfigureAwait(false);
        var response = document.RootElement.Property("subsonic-response");
        string status = response.Text("status");
        if (status == "ok") return parse(response);
        long code = response.Property("error").Long("code", -1);
        if (status != "failed" || code < 0) throw RemoteSyncHttp.InvalidResponse();
        throw new RemoteSyncException(code switch
        {
            40 or 41 or 42 or 43 or 44 => RemoteSyncFailure.Authentication,
            50 or 60 => RemoteSyncFailure.Forbidden,
            70 => RemoteSyncFailure.NotFound,
            _ => RemoteSyncFailure.Rejected
        }, businessCode: code);
    }, write, token);
}

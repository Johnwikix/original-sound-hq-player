using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal sealed partial class JellyfinProvider
{
    public RemoteSyncCapabilities Capabilities { get; } = new(255, false, false, RemotePlaylistRemoveMode.ByEntryId);

    public RemoteSyncException ClassifyConnectionFailure(WebDavException error) => RemoteSyncHttp.Classify(error);

    public async Task<RemoteAccountIdentity> ReadSyncIdentityAsync(CatalogSession session, CancellationToken token)
    {
        var wire = JellyfinJsonContext.Default;
        string serverId = JellyfinId((await ReadSyncAsync(session, "System/Info/Public", wire.JellyfinSyncId, token)
            .ConfigureAwait(false)).Id ?? "");
        string userId = JellyfinId((await ReadSyncAsync(session, "Users/Me", wire.JellyfinSyncId, token)
            .ConfigureAwait(false)).Id ?? "");
        if (userId != session.AccountId) throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
        return new(Kind, serverId, userId);
    }

    public async Task<IReadOnlySet<string>> ReadFavoritesAsync(CatalogSession session, CancellationToken token,
        string? expectedAccountKey = null)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        string path = AudioItemsPath(session) + "&filters=IsFavorite&sortBy=SortName";
        var (items, multiplePages) = await ReadSyncItemsAsync(session, path, token).ConfigureAwait(false);
        var ids = AudioIds(items);
        if (multiplePages)
        {
            var (check, _) = await ReadSyncItemsAsync(session, path, token).ConfigureAwait(false);
            if (!ids.SetEquals(AudioIds(check))) throw RemoteSyncHttp.InvalidResponse();
        }
        return ids;
    }

    public async Task SetFavoriteAsync(CatalogSession session, string expectedAccountKey, string guid, bool favorite,
        CancellationToken token)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        await WriteSyncAsync(session, favorite ? HttpMethod.Post : HttpMethod.Delete,
            $"UserFavoriteItems/{JellyfinId(guid)}?userId={session.AccountId}", token).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<RemotePlaylist>> ReadPlaylistsAsync(CatalogSession session, CancellationToken token,
        string? expectedAccountKey = null) => ListPlaylistsAsync(session, token, expectedAccountKey, permissions: true);

    public Task<IReadOnlyList<RemotePlaylist>> ReadPlaylistIndexAsync(CatalogSession session, CancellationToken token, string accountKey) =>
        ListPlaylistsAsync(session, token, accountKey, permissions: false);

    private async Task<IReadOnlyList<RemotePlaylist>> ListPlaylistsAsync(CatalogSession session, CancellationToken token,
        string? expectedAccountKey, bool permissions)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        var (items, _) = await ReadSyncItemsAsync(session, $"Items?userId={session.AccountId}&recursive=true&includeItemTypes=Playlist" +
            "&fields=CanDelete,Etag,DateCreated&sortBy=SortName", token).ConfigureAwait(false);
        var playlists = new List<RemotePlaylist>(items.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            string id = JellyfinId(item.Id ?? "");
            if (!ids.Add(id)) throw RemoteSyncHttp.InvalidResponse();
            if (item.Type != "Playlist" || string.IsNullOrWhiteSpace(item.Name)) throw RemoteSyncHttp.InvalidResponse();
            playlists.Add(permissions
                ? (await ReadSyncPlaylistPermissionsAsync(session, id, item, token).ConfigureAwait(false)).Playlist
                : new RemotePlaylist(id, item.Name, false, false) { PermissionsKnown = false });
        }
        return playlists;
    }

    public async Task<RemotePlaylistSnapshot> ReadPlaylistAsync(CatalogSession session, string guid, CancellationToken token,
        string? expectedAccountKey = null)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        return await ReadSyncPlaylistAsync(session, JellyfinId(guid), token).ConfigureAwait(false);
    }

    public async Task<string> CreatePlaylistAsync(CatalogSession session, string expectedAccountKey, string name, CancellationToken token)
    {
        name = RemoteSyncHttp.RequireName(name, Capabilities.MaxPlaylistNameLength);
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        return await RemoteSyncHttp.ExecuteAsync(async dispatched =>
        {
            var wire = JellyfinJsonContext.Default;
            using var request = SyncBodyRequest(session, "Playlists", new JellyfinSyncCreatePlaylist(name, session.AccountId, "Audio", [], IsPublic: false),
                wire.JellyfinSyncCreatePlaylist);
            var result = await http.ReadJsonAsync(request, wire.JellyfinSyncId, token, dispatched).ConfigureAwait(false);
            return JellyfinId(result.Id ?? "");
        }, write: true, token).ConfigureAwait(false);
    }

    public async Task RenamePlaylistAsync(CatalogSession session, string expectedAccountKey, string guid, string name,
        CancellationToken token, bool provenCreatedByAccount = false)
    {
        name = RemoteSyncHttp.RequireName(name, Capabilities.MaxPlaylistNameLength);
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        string id = JellyfinId(guid);
        var playlist = await ReadSyncPlaylistPermissionsAsync(session, id, null, token).ConfigureAwait(false);
        if (!playlist.Playlist.CanEdit) throw RemoteSyncHttp.Forbidden();
        using var request = SyncBodyRequest(session, $"Playlists/{id}", new JellyfinSyncRenamePlaylist(name),
            JellyfinJsonContext.Default.JellyfinSyncRenamePlaylist);
        await SendSyncWriteAsync(request, token).ConfigureAwait(false);
    }

    public async Task SetPlaylistTrackAsync(CatalogSession session, string expectedAccountKey, string playlistGuid,
        RemotePlaylistTrackMutation mutation, CancellationToken token)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        string id = JellyfinId(playlistGuid);
        string track = JellyfinId(mutation.TrackGuid);
        string path = $"Playlists/{id}/Items?userId={session.AccountId}";
        var playlist = await ReadSyncPlaylistPermissionsAsync(session, id, null, token).ConfigureAwait(false);
        if (!playlist.Playlist.CanEdit) throw RemoteSyncHttp.Forbidden();
        if (mutation.Included)
        {
            await WriteSyncAsync(session, HttpMethod.Post, path + "&ids=" + track, token).ConfigureAwait(false);
            return;
        }
        var snapshot = await ReadSyncPlaylistEntriesAsync(session, playlist, token).ConfigureAwait(false);
        string? entryId = mutation.EntryId;
        if (entryId is not null)
        {
            foreach (var entry in snapshot.Entries)
            {
                if (entry.EntryId != entryId || entry.TrackGuid != track) continue;
                await WriteSyncAsync(session, HttpMethod.Delete, path + "&entryIds=" + CatalogJson.Escape(entryId), token).ConfigureAwait(false);
                return;
            }
        }
        throw new RemoteSyncException(RemoteSyncFailure.Rejected);
    }

    public async Task DeletePlaylistAsync(CatalogSession session, string expectedAccountKey, string guid, CancellationToken token,
        bool provenCreatedByAccount = false)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        string id = JellyfinId(guid);
        var playlist = await ReadSyncPlaylistPermissionsAsync(session, id, null, token).ConfigureAwait(false);
        if (!playlist.Playlist.CanDelete) throw RemoteSyncHttp.Forbidden();
        var snapshot = await ReadSyncPlaylistEntriesAsync(session, playlist, token).ConfigureAwait(false);
        if (!snapshot.Playlist.CanDelete || snapshot.NonAudioEntryCount != 0) throw RemoteSyncHttp.Forbidden();
        await WriteSyncAsync(session, HttpMethod.Delete, $"Items/{id}", token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemotePlayHistoryEntry>> ReadPlayHistoryAsync(CatalogSession session, CancellationToken token,
        string? expectedAccountKey = null)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        var items = await ReadSyncAsync(session, AudioItemsPath(session) +
            "&isPlayed=true&enableUserData=true&sortBy=DatePlayed&sortOrder=Descending&limit=100",
            JellyfinJsonContext.Default.JellyfinSyncPage, token).ConfigureAwait(false);
        var history = new List<RemotePlayHistoryEntry>();
        foreach (var item in items.Items ?? throw RemoteSyncHttp.InvalidResponse())
            if (item.UserData?.LastPlayedDate is { } played)
                history.Add(new(JellyfinId(item.Id ?? ""), played.ToUnixTimeMilliseconds()));
        return history;
    }

    public async Task ReportPlaybackAsync(CatalogSession session, string expectedAccountKey, RemotePlaybackReport report,
        CancellationToken token)
    {
        await VerifySyncAccountAsync(session, expectedAccountKey, token).ConfigureAwait(false);
        string utc = DateTimeOffset.FromUnixTimeMilliseconds(report.OccurredAt).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        await WriteSyncAsync(session, HttpMethod.Post, $"UserPlayedItems/{JellyfinId(report.TrackGuid)}?userId={session.AccountId}" +
            "&datePlayed=" + CatalogJson.Escape(utc), token).ConfigureAwait(false);
    }

    private async Task VerifySyncAccountAsync(CatalogSession session, string? expectedAccountKey, CancellationToken token)
    {
        var identity = await ReadSyncIdentityAsync(session, token).ConfigureAwait(false);
        RemoteSyncHttp.VerifyAccount(expectedAccountKey, identity);
    }

    private async Task<RemotePlaylistSnapshot> ReadSyncPlaylistAsync(CatalogSession session, string id, CancellationToken token)
    {
        var playlist = await ReadSyncPlaylistPermissionsAsync(session, id, null, token).ConfigureAwait(false);
        return await ReadSyncPlaylistEntriesAsync(session, playlist, token).ConfigureAwait(false);
    }

    private async Task<(RemotePlaylist Playlist, string[]? ItemIds)> ReadSyncPlaylistPermissionsAsync(CatalogSession session, string id, JellyfinSyncItem? listedItem,
        CancellationToken token)
    {
        var wire = JellyfinJsonContext.Default;
        string playlistPath = $"Playlists/{id}";
        var details = await ReadSyncAsync(session, playlistPath, wire.JellyfinSyncPlaylistDetails, token).ConfigureAwait(false);
        if (details.OpenAccess is not bool openAccess || details.Shares is null) throw RemoteSyncHttp.InvalidResponse();
        bool? sharedEdit = null;
        foreach (var share in details.Shares)
        {
            if (JellyfinId(share.UserId ?? "") != session.AccountId) continue;
            if (sharedEdit is not null || share.CanEdit is null) throw RemoteSyncHttp.InvalidResponse();
            sharedEdit = share.CanEdit;
        }

        // 公开访问和管理员权限都无法证明归属。共享列表入口对所有者单独授权。
        bool owned = !openAccess && sharedEdit is null ||
            openAccess && sharedEdit is null && await IsSyncPlaylistOwnerAsync(session, playlistPath, token).ConfigureAwait(false);
        bool canEdit = owned || sharedEdit == true;
        var item = listedItem;
        // 12.4 的列表 CanDelete 可能高估权限。所有者的删除能力以单项端点为准。
        if (item is null || owned)
            item = await ReadSyncAsync(session, $"Items/{id}?userId={session.AccountId}&fields=CanDelete,Etag,DateCreated",
                wire.JellyfinSyncItem, token).ConfigureAwait(false);

        if (JellyfinId(item.Id ?? "") != id || item.Type != "Playlist" || string.IsNullOrWhiteSpace(item.Name))
            throw RemoteSyncHttp.InvalidResponse();
        return (new RemotePlaylist(id, item.Name, owned, canEdit, item.DateCreated?.ToUnixTimeMilliseconds() ?? 0, WriteDenied: !canEdit)
        {
            CanDelete = owned && item.CanDelete == true
        }, details.ItemIds);
    }

    private async Task<bool> IsSyncPlaylistOwnerAsync(CatalogSession session, string playlistPath, CancellationToken token)
    {
        try
        {
            await ReadSyncAsync(session, playlistPath + "/Users", JellyfinJsonContext.Default.JellyfinSyncShareArray, token)
                .ConfigureAwait(false);
            return true;
        }
        catch (RemoteSyncException error) when (error.Failure == RemoteSyncFailure.Forbidden)
        {
            return false;
        }
    }

    private async Task<RemotePlaylistSnapshot> ReadSyncPlaylistEntriesAsync(CatalogSession session, (RemotePlaylist Playlist, string[]? ItemIds) detail,
        CancellationToken token)
    {
        var (playlist, allIds) = detail;
        var (items, _) = await ReadSyncItemsAsync(session, $"Playlists/{playlist.Guid}/Items?userId={session.AccountId}", token)
            .ConfigureAwait(false);
        var entries = new List<RemotePlaylistTrackEntry>(items.Count);
        var entryIds = new HashSet<string>(StringComparer.Ordinal);
        // Jellyfin filters the paged entries by user visibility. Only the details endpoint lists every member.
        bool complete = allIds is not null && allIds.Length == items.Count;
        int nonAudio = 0;
        for (int index = 0; index < items.Count; index++)
        {
            var item = items[index];
            complete = complete && Guid.TryParse(item.Id, out var itemId) && Guid.TryParse(allIds![index], out var listedId) && itemId == listedId;
            string? entryId = item.PlaylistItemId;
            if (string.IsNullOrWhiteSpace(item.Type) || entryId is { Length: > 0 } && !entryIds.Add(entryId))
                throw RemoteSyncHttp.InvalidResponse();
            if (item.Type != "Audio")
            {
                nonAudio++;
                continue;
            }
            if (string.IsNullOrWhiteSpace(entryId) || entryId.AsSpan().Contains(',')) throw RemoteSyncHttp.InvalidResponse();
            entries.Add(new(JellyfinId(item.Id ?? ""), entryId, index));
        }
        return new(complete ? playlist : playlist with { CanDelete = false }, entries, nonAudio);
    }

    private async Task<(List<JellyfinSyncItem> Items, bool MultiplePages)> ReadSyncItemsAsync(CatalogSession session, string path, CancellationToken token)
    {
        var result = new List<JellyfinSyncItem>();
        int? total = null;
        bool multiplePages = false;
        do
        {
            var page = await ReadSyncAsync(session, path + "&enableTotalRecordCount=true" +
                $"&startIndex={CatalogJson.Number(result.Count)}&limit={CatalogJson.Number(PageSize)}",
                JellyfinJsonContext.Default.JellyfinSyncPage, token).ConfigureAwait(false);
            if (page.TotalRecordCount is not int pageTotal || pageTotal < result.Count ||
                total.HasValue && total.Value != pageTotal || page.Items is null ||
                page.Items.Length > Math.Min(PageSize, pageTotal - result.Count) ||
                page.Items.Length == 0 && pageTotal != result.Count)
                throw RemoteSyncHttp.InvalidResponse();
            multiplePages |= total.HasValue;
            total = pageTotal;
            result.AddRange(page.Items);
        }
        while (result.Count != total);
        return (result, multiplePages);
    }

    private static HashSet<string> AudioIds(List<JellyfinSyncItem> items)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
            if (item.Type != "Audio" || !result.Add(JellyfinId(item.Id ?? ""))) throw RemoteSyncHttp.InvalidResponse();
        return result;
    }

    private static string AudioItemsPath(CatalogSession session) =>
        $"Items?userId={session.AccountId}&recursive=true&includeItemTypes=Audio";

    private Task<T> ReadSyncAsync<T>(CatalogSession session, string path, JsonTypeInfo<T> type, CancellationToken token) =>
        RemoteSyncHttp.ExecuteAsync(dispatched => http.ReadJsonAsync(Request(session.Root, path, session.Authorization), type, token, dispatched),
            write: false, token);

    private Task WriteSyncAsync(CatalogSession session, HttpMethod method, string path, CancellationToken token) =>
        SendSyncWriteAsync(Request(session.Root, path, session.Authorization, method), token);

    private Task SendSyncWriteAsync(HttpRequestMessage request, CancellationToken token) =>
        RemoteSyncHttp.ExecuteAsync(async dispatched =>
        {
            RemoteSyncHttp.PrepareWrite(request);
            await using var response = await http.SendAsync(request, null, null, false, token, beforeSend: dispatched).ConfigureAwait(false);
            return true;
        }, write: true, token);

    private static HttpRequestMessage SyncBodyRequest<T>(CatalogSession session, string path, T value, JsonTypeInfo<T> type)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(value, type);
        var request = Request(session.Root, path, session.Authorization, HttpMethod.Post);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return request;
    }
}

internal sealed record JellyfinSyncId(string? Id);
internal sealed record JellyfinSyncPage(JellyfinSyncItem[]? Items, int? TotalRecordCount);
internal sealed record JellyfinSyncItem(string? Id, string? Name, string? Type, string? PlaylistItemId,
    bool? CanDelete, DateTimeOffset? DateCreated, JellyfinSyncUserData? UserData);
internal sealed record JellyfinSyncUserData(DateTimeOffset? LastPlayedDate);
internal sealed record JellyfinSyncPlaylistDetails(bool? OpenAccess, JellyfinSyncShare[]? Shares, string[]? ItemIds);
internal sealed record JellyfinSyncShare(string? UserId, bool? CanEdit);
internal sealed record JellyfinSyncCreatePlaylist(string Name, string UserId, string MediaType, string[] Ids, bool IsPublic);
internal sealed record JellyfinSyncRenamePlaylist(string Name);

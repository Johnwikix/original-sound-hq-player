using System.Net;
using System.Text.Json;
using WinUIMusicPlayer.Services.RemoteSources;
using static Program;
using static SyncHttpFixture;

internal static class JellyfinSyncChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        string user = Id(1), server = Id(2), owned = Id(3), editable = Id(4), readOnly = Id(5), mixed = Id(6), track = Id(7), libraryPlaylist = Id(9);
        string currentUser = user;
        bool drift = false;
        bool loseResponse = false;
        bool mixVideo = true;
        bool favorite = false;
        bool hiddenVideo = false;
        int detailReads = 0;
        int ownerReads = 0;
        bool ownerCanDelete = true;
        bool ownerShareCanEdit = false;
        bool ownerProbeUnavailable = false;
        int starts = 0;
        int favoritesReads = 0;
        int writes = 0;

        using var http = new RemoteMediaHttp(new SyncHttpFixture(async (request, stop) =>
        {
            string path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (path == "System/Info/Public") return Json($$"""{"Id":"{{server.ToUpperInvariant()}}"}""");
            if (path == "Users/Me") return Json($$"""{"Id":"{{currentUser}}"}""");
            if (request.Method == HttpMethod.Get && path == "Items")
            {
                Check(Query(request, "userId") == user && Query(request, "enableTotalRecordCount") == "true", "Jellyfin paged scope");
                if (Query(request, "includeItemTypes") == "Playlist")
                    return Page([Item(owned), Item(editable), Item(readOnly), Item(mixed)], 4);
                Check(Query(request, "filters") == "IsFavorite" && Query(request, "sortBy") == "SortName", "Jellyfin favorite query");
                int offset = int.Parse(Query(request, "startIndex")!);
                int limit = int.Parse(Query(request, "limit")!);
                favoritesReads++;
                int total = 129 + (favorite ? 1 : 0);
                return Page(Enumerable.Range(offset, Math.Min(limit, total - offset)).Select(i =>
                {
                    string id = i == 129 ? track : Id(drift && favoritesReads > 2 && i == 128 ? 999 : 100 + i);
                    return $$"""{"Id":"{{id}}","Type":"Audio"}""";
                }), total);
            }
            var parts = path.Split('/');
            if (request.Method == HttpMethod.Get && parts[0] == "Items")
                return Json(Item(parts[1], ownerCanDelete && parts[1] != editable && parts[1] != readOnly));
            if (request.Method == HttpMethod.Get && parts[0] == "Playlists")
            {
                string id = parts[1];
                if (parts.Length == 2)
                {
                    detailReads++;
                    string members = id == mixed && (mixVideo || hiddenVideo) ? $"\"{track}\",\"{Id(8)}\"" : $"\"{track}\"";
                    bool shareCanEdit = id == editable || id == owned && ownerShareCanEdit;
                    string shares = id == owned || id == editable || id == readOnly
                        ? $$"""[{"UserId":"{{user}}","CanEdit":{{(shareCanEdit ? "true" : "false")}}}]""" : "[]";
                    return Json($$"""{"OpenAccess":false,"Shares":{{shares}},"ItemIds":[{{members}}]}""");
                }
                if (parts[2] == "Users")
                {
                    ownerReads++;
                    if (id == owned && ownerProbeUnavailable) return new(HttpStatusCode.ServiceUnavailable);
                    return id == owned || id == mixed ? Json("[]") : new(HttpStatusCode.Forbidden);
                }
                Check(parts[2] == "Items", "unexpected Jellyfin playlist read");
                string audio = $$"""{"Id":"{{track}}","Type":"Audio","PlaylistItemId":"opaque-entry"}""";
                return id == mixed && mixVideo
                    ? Page([audio, $$"""{"Id":"{{Id(8)}}","Type":"Movie","PlaylistItemId":"video-entry"}"""], 2) : Page([audio], 1);
            }
            writes++;
            if (path == "Playlists")
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(stop));
                var root = json.RootElement;
                Check(root.GetProperty("Name").GetString() == "Created" && root.GetProperty("UserId").GetString() == user &&
                    root.GetProperty("MediaType").GetString() == "Audio" && root.GetProperty("Ids").GetArrayLength() == 0,
                    "Jellyfin create playlist wire");
                Check(root.TryGetProperty("IsPublic", out var visibility) && visibility.ValueKind == JsonValueKind.False,
                    "Jellyfin creates a private playlist");
                return Json($$"""{"Id":"{{owned}}"}""");
            }
            if (path == $"Playlists/{editable}" || path == $"Playlists/{owned}")
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(stop));
                Check(json.RootElement.EnumerateObject().Count() == 1 && json.RootElement.GetProperty("Name").GetString() == "Rename",
                    "Jellyfin rename sends Name only");
            }
            else if (path == $"Playlists/{mixed}/Items")
                Check(request.Method == HttpMethod.Delete && Query(request, "entryIds") == "opaque-entry" &&
                    Query(request, "userId") == user, "Jellyfin removal addresses one audio entry");
            else if (path == $"UserFavoriteItems/{track}")
                favorite = request.Method == HttpMethod.Post;
            else if (path == $"UserPlayedItems/{track}")
            {
                Check(Query(request, "userId") == user && Query(request, "datePlayed") == "2023-11-14T22:13:20.1230000Z",
                    "Jellyfin played endpoint takes precise UTC timestamp");
                starts++;
                if (loseResponse) throw new HttpRequestException(HttpRequestError.ResponseEnded, "fixture");
            }
            else Check((path == $"Items/{mixed}" || path == $"Items/{owned}") && request.Method == HttpMethod.Delete, "Unexpected Jellyfin mutation");
            return new(HttpStatusCode.NoContent);
        }));

        IRemoteSyncProvider api = new JellyfinProvider(http);
        var session = new CatalogSession(new("https://jellyfin.invalid/"), "listener", "", user, "fixture");
        var identity = await api.ReadSyncIdentityAsync(session, token);
        string key = identity.AccountKey;
        Check(identity.ServerGuid == server && identity.UserGuid == user && key.StartsWith("jellyfin:32:", StringComparison.Ordinal),
            "Jellyfin verified identity");
        currentUser = Id(99);
        await RejectAsync(() => api.SetFavoriteAsync(session, key, track, true, token), RemoteSyncFailure.AccountChanged);
        currentUser = user;
        Check(writes == 0, "Jellyfin rejected mismatching session before dispatch");
        Check((await api.ReadFavoritesAsync(session, token, key)).Count == 129 && favoritesReads == 4,
            "Jellyfin repeats all pages of a multi-page favorite snapshot");
        favoritesReads = 0;
        drift = true;
        await RejectAsync(() => api.ReadFavoritesAsync(session, token, key), RemoteSyncFailure.InvalidResponse);
        drift = false;
        await api.SetFavoriteAsync(session, key, track, true, token);
        Check((await api.ReadFavoritesAsync(session, token, key)).Contains(track), "Jellyfin favorite readback");
        await api.SetFavoriteAsync(session, key, track, false, token);
        Check(!(await api.ReadFavoritesAsync(session, token, key)).Contains(track), "Jellyfin unfavorite readback");

        var index = await api.ReadPlaylistIndexAsync(session, token, key);
        Check(index.Count == 4 && index.All(item => !item.PermissionsKnown) && detailReads == 0 && ownerReads == 0,
            "background index enumerates every playlist without fetching details or ownership");
        var playlists = await api.ReadPlaylistsAsync(session, token, key);
        Check(playlists[0] is { Owned: true, CanEdit: true, CanDelete: true } &&
            playlists[1] is { Owned: false, CanEdit: true, CanDelete: false, WriteDenied: false } &&
            playlists[2] is { Owned: false, CanEdit: false, CanDelete: false, WriteDenied: true },
            "Jellyfin playlist ACLs preserve ownership when the owner also has a read-only share");
        Check((await api.ReadPlaylistAsync(session, libraryPlaylist, token, key)).Playlist is { Owned: false, CanEdit: false, CanDelete: false },
            "a readable private library playlist without a share does not establish ownership");
        ownerProbeUnavailable = true;
        await RejectAsync(() => api.ReadPlaylistAsync(session, owned, token, key), RemoteSyncFailure.Connection);
        ownerProbeUnavailable = false;
        ownerShareCanEdit = true;
        Check((await api.ReadPlaylistAsync(session, owned, token, key)).Playlist is { Owned: true, CanEdit: true, CanDelete: true },
            "Jellyfin retries ownership on the next request and preserves an owner with an editable share");
        ownerShareCanEdit = false;
        ownerCanDelete = false;
        Check((await api.ReadPlaylistsAsync(session, token, key))[0] is { Owned: true, CanEdit: true, CanDelete: false },
            "Jellyfin single-item deletion rights override optimistic list metadata");
        ownerCanDelete = true;
        var snapshot = await api.ReadPlaylistAsync(session, mixed, token, key);
        Check(snapshot.NonAudioEntryCount == 1 && snapshot.Entries.SequenceEqual([new(track, "opaque-entry", 0)]),
            "Jellyfin protects mixed-media playlist entries");
        int before = writes;
        await RejectAsync(() => api.DeletePlaylistAsync(session, key, editable, "", token), RemoteSyncFailure.Forbidden);
        await RejectAsync(() => api.RenamePlaylistAsync(session, key, readOnly, "Denied", token), RemoteSyncFailure.Forbidden);
        await RejectAsync(() => api.DeletePlaylistAsync(session, key, mixed, snapshot.GetDeleteFingerprint(), token), RemoteSyncFailure.Forbidden);
        await RejectAsync(() => api.SetPlaylistTrackAsync(session, key, mixed, new(track, false, "video-entry"), token), RemoteSyncFailure.Rejected);
        Check(writes == before, "Jellyfin permission and non-audio checks precede dispatch");
        await api.RenamePlaylistAsync(session, key, owned, "Rename", token);
        var ownedSnapshot = await api.ReadPlaylistAsync(session, owned, token, key);
        await api.DeletePlaylistAsync(session, key, owned, ownedSnapshot.GetDeleteFingerprint(), token);
        await api.RenamePlaylistAsync(session, key, editable, "Rename", token);
        await api.SetPlaylistTrackAsync(session, key, mixed, new(track, false, "opaque-entry"), token);
        mixVideo = false;
        hiddenVideo = true;
        await RejectAsync(() => api.DeletePlaylistAsync(session, key, mixed, snapshot.GetDeleteFingerprint(), token), RemoteSyncFailure.Forbidden);
        hiddenVideo = false;
        int beforeChangedDelete = writes;
        await RejectAsync(() => api.DeletePlaylistAsync(session, key, mixed, snapshot.GetDeleteFingerprint(), token),
            RemoteSyncFailure.PlaylistChanged);
        Check(writes == beforeChangedDelete, "Jellyfin did not delete a playlist that changed after approval.");
        var updatedMixed = await api.ReadPlaylistAsync(session, mixed, token, key);
        await api.DeletePlaylistAsync(session, key, mixed, updatedMixed.GetDeleteFingerprint(), token);
        Check(await api.CreatePlaylistAsync(session, key, "Created", token) == owned, "Jellyfin create playlist ID");
        Check(starts == 0 && writes == before + 6, "non-playback operations must not send a playback report");
        await api.ReportPlaybackAsync(session, key, new(track, 1_700_000_000_123), token);
        loseResponse = true;
        await RejectAsync(() => api.ReportPlaybackAsync(session, key, new(track, 1_700_000_000_123), token),
            RemoteSyncFailure.UnknownWriteOutcome);
        Check(starts == 2, "Jellyfin response loss never retried the play submission");
        Console.WriteLine("PASS Jellyfin sync wire: identity, stable paging, three ACLs, minimal rename, mixed media, entry IDs and UTC playback");
    }

    private static string Id(int i) => i.ToString("x32");
    private static string Item(string id, bool canDelete = true) =>
        $$"""{"Id":"{{id}}","Name":"{{id}}","Type":"Playlist","CanDelete":{{(canDelete ? "true" : "false")}}}""";
    private static HttpResponseMessage Page(IEnumerable<string> items, int count) =>
        Json($$"""{"TotalRecordCount":{{count}},"Items":[{{string.Join(",", items)}}]}""");
}

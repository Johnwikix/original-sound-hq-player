using System.Net.Http;
using WinUIMusicPlayer.Services.RemoteSources;
using static Program;
using static SyncHttpFixture;

internal static class NavidromeSyncChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        string changed = "2026-11-30T10:00:00.123Z";
        string entries = """[{"id":"a"},{"id":"b"}]""";
        int songCount = 2;
        bool favorite = false;
        bool disconnected = false;
        bool lostResponse = false;
        int writes = 0;
        int snapshots = 0;
        long submitted = 0;

        using var http = new RemoteMediaHttp(new SyncHttpFixture((request, _) =>
        {
            string method = Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath);
            string id = Query(request, "id") ?? "";
            string playlist(string key, string owner, bool readOnly) =>
                $$"""{"id":"{{key}}","name":"{{key}}","owner":"{{owner}}","public":true,"readonly":{{(readOnly ? "true" : "false")}},"changed":"{{changed}}","songCount":{{songCount}},"entry":{{entries}}}""";
            string data = method switch
            {
                "ping" => disconnected ? throw new HttpRequestException(HttpRequestError.NameResolutionError, "fixture") : "",
                "getUser" => ""","user":{"username":"Listener"}""",
                "getStarred2" => favorite ? ""","starred2":{"song":[{"id":"a"}]}""" : ""","starred2":{}""",
                "getPlaylists" => $$""","playlists":{"playlist":[{{playlist("owned", "listener", false)}},{{playlist("smart", "Listener", true)}},{{playlist("foreign", "other", false)}}]}""",
                "getPlaylist" => ",\"playlist\":" + playlist(id, id == "foreign" ? "other" : "Listener", id == "smart"),
                "createPlaylist" => ""","playlist":{"id":"created"}""",
                "star" or "unstar" or "updatePlaylist" or "deletePlaylist" or "scrobble" => "",
                _ => throw new CheckException($"Unexpected Subsonic method {method}")
            };
            if (method == "getPlaylist") snapshots++;
            if (method is "star" or "unstar" or "updatePlaylist" or "deletePlaylist" or "createPlaylist" or "scrobble")
            {
                Check(request.Method == HttpMethod.Post && request.Content?.Headers.ContentLength == 0 &&
                    request.Headers.ExpectContinue == false, $"{method} uses a POST with an explicit empty body");
                writes++;
            }
            else
                Check(request.Method == HttpMethod.Get && request.Content is null, $"{method} remains a bodyless read");
            if (method is "star" or "unstar") favorite = method == "star";
            if (method == "updatePlaylist" && Query(request, "songIndexToRemove") is { } index)
            {
                Check(index == "1" && snapshots > 0, "Navidrome deletes the verified zero-based index");
                entries = """[{"id":"a"}]""";
                songCount = 1;
            }
            if (method == "scrobble")
            {
                Check(Query(request, "submission") == "true", "Navidrome scrobble explicitly submits playback");
                submitted = long.Parse(Query(request, "time")!);
                if (lostResponse) throw new HttpRequestException(HttpRequestError.ResponseEnded, "fixture");
            }
            return Task.FromResult(Json("{\"subsonic-response\":{\"status\":\"ok\"" + data + "}}"));
        }));

        IRemoteSyncProvider api = new NavidromeProvider(http);
        var session = await api.AuthenticateAsync(new("https://NAVIDROME.invalid:7443/Base/"), "listener", "secret", token);
        var identity = await api.ReadSyncIdentityAsync(session, token);
        var lowerPath = session with { Root = new("https://navidrome.invalid:7443/base/") };
        var other = await api.ReadSyncIdentityAsync(lowerPath, token);
        Check(other.AccountKey != identity.AccountKey, "case-sensitive reverse proxy roots must remain separate accounts");
        string key = identity.AccountKey;
        Check(identity.ServerGuid == "https://navidrome.invalid:7443/Base" && identity.UserGuid == "Listener",
            "Navidrome canonical account identity");
        await RejectAsync(() => api.SetFavoriteAsync(session, "wrong", "a", true, token), RemoteSyncFailure.AccountChanged);
        Check(writes == 0, "Navidrome account mismatch sent a mutation");
        await api.SetFavoriteAsync(session, key, "a", true, token);
        Check((await api.ReadFavoritesAsync(session, token, key)).SetEquals(["a"]), "Navidrome favorite readback");
        await api.SetFavoriteAsync(session, key, "a", false, token);
        Check((await api.ReadFavoritesAsync(session, token, key)).Count == 0, "Navidrome favorite removal readback");
        var playlists = await api.ReadPlaylistsAsync(session, token, key);
        Check(playlists[0] is { Owned: true, CanEdit: true, CanDelete: true } &&
            playlists.Skip(1).All(p => p is { Owned: false, CanEdit: false, CanDelete: false, WriteDenied: true }),
            "Navidrome denies smart and foreign public playlists");
        int before = writes;
        await RejectAsync(() => api.RenamePlaylistAsync(session, key, "smart", "New", token), RemoteSyncFailure.Forbidden);
        await RejectAsync(() => api.DeletePlaylistAsync(session, key, "foreign", "", token), RemoteSyncFailure.Forbidden);
        var snapshot = await api.ReadPlaylistAsync(session, "owned", token, key);
        Check(snapshot.Entries.SequenceEqual([new("a", Index: 0), new("b", Index: 1)]), "Navidrome preserves order and index");
        var remove = new RemotePlaylistTrackMutation("b", false, Index: 1, ExpectedUpdatedAt: snapshot.Playlist.UpdatedAt);
        changed = "2026-11-30T10:00:01.123Z";
        await RejectAsync(() => api.SetPlaylistTrackAsync(session, key, "owned", remove, token), RemoteSyncFailure.Rejected);
        changed = "2026-11-30T10:00:00.123Z";
        entries = """[{"id":"b"},{"id":"a"}]""";
        await RejectAsync(() => api.SetPlaylistTrackAsync(session, key, "owned", remove, token), RemoteSyncFailure.Rejected);
        entries = """[{"id":"b"},{"id":"b"}]""";
        await RejectAsync(() => api.SetPlaylistTrackAsync(session, key, "owned", remove, token), RemoteSyncFailure.Rejected);
        songCount = 3;
        await RejectAsync(() => api.ReadPlaylistAsync(session, "owned", token, key), RemoteSyncFailure.InvalidResponse);
        Check(writes == before, "Navidrome rejects stale indices, duplicates and incomplete snapshots before dispatch");
        songCount = 2;
        entries = """[{"id":"a"},{"id":"b"}]""";
        await api.SetPlaylistTrackAsync(session, key, "owned", remove, token);
        Check((await api.ReadPlaylistAsync(session, "owned", token, key)).TrackGuids.SequenceEqual(["a"]),
            "Navidrome removes the intended track");
        Check(await api.CreatePlaylistAsync(session, key, "Created & playlist", token) == "created", "Navidrome returns new playlist ID");

        int beforeDelete = writes;
        await RejectAsync(() => api.DeletePlaylistAsync(session, key, "owned", snapshot.GetDeleteFingerprint(), token),
            RemoteSyncFailure.PlaylistChanged);
        Check(writes == beforeDelete, "Navidrome did not send a playlist delete after its fresh read differed.");
        var current = await api.ReadPlaylistAsync(session, "owned", token, key);
        await api.DeletePlaylistAsync(session, key, "owned", current.GetDeleteFingerprint(), token);

        const long occurredAt = 1_700_000_000_123;
        await api.ReportPlaybackAsync(session, key, new("a", occurredAt), token);
        Check(submitted == occurredAt, "Navidrome sends the exact playback timestamp");
        disconnected = true;
        await RejectAsync(() => api.ReportPlaybackAsync(session, key, new("a", occurredAt), token), RemoteSyncFailure.Connection);
        disconnected = false;
        lostResponse = true;
        before = writes;
        await RejectAsync(() => api.ReportPlaybackAsync(session, key, new("a", occurredAt), token), RemoteSyncFailure.UnknownWriteOutcome);
        Check(writes == before + 1, "Navidrome response loss retains an uncertain write without resending");
        Console.WriteLine("PASS Navidrome sync wire: account, favorites, ACL, ordered index writes, scrobble and dispatch failures");
    }
}

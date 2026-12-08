using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Services.RemoteSync;
using WinUIMusicPlayer.Services.RemoteSources;
using static Program;

internal static class FeiNiuSyncChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var handler = new MusicHandler();
        using var http = new RemoteMediaHttp(handler);
        IRemoteSyncProvider api = new FeiNiuProvider(http);
        var session = await api.AuthenticateAsync(new("http://music-fixture.invalid/music/"), "listener", "fixture-secret", token);
        var identity = await api.ReadSyncIdentityAsync(session, token);
        Check(identity.ServerGuid == "server" && identity.UserGuid == "listener-id" && identity.AccountKey == "feiniu:6:serverlistener-id", "FeiNiu server and account identities");
        var favorites = await api.ReadFavoritesAsync(session, token, identity.AccountKey);
        Check(favorites.Count == 101 && favorites.Contains("track-100") && handler.FavoriteGets == 4,
            "FeiNiu favorites complete their pages and verify stability before publication");
        handler.FavoriteGets = 0;
        handler.SplitPages = true;
        await RejectAsync(() => api.ReadFavoritesAsync(session, token, identity.AccountKey), RemoteSyncFailure.InvalidResponse);
        handler.SplitPages = false;

        var playlists = await api.ReadPlaylistsAsync(session, token, identity.AccountKey);
        Check(playlists.Count == 2 && playlists[0] is { Owned: true, CanEdit: true } && playlists[1] is { CanEdit: false, WriteDenied: false },
            "FeiNiu list requires positive evidence for editable playlists");
        var detail = await api.ReadPlaylistAsync(session, "owned", token, identity.AccountKey);
        Check(detail.TrackGuids.SequenceEqual(["track-0", "track-0", "track-3"]), "FeiNiu playlist read preserves visible order and repeats");
        var foreign = await api.ReadPlaylistAsync(session, "foreign", token, identity.AccountKey);
        Check(foreign.Playlist is { Owned: false, CanEdit: false, WriteDenied: true },
            "FeiNiu playlist detail carries explicit permission denial to the sync engine");

        await RejectAsync(() => api.DeletePlaylistAsync(session, identity.AccountKey, "foreign", foreign.GetDeleteFingerprint(), token, true), RemoteSyncFailure.Forbidden);
        await RejectAsync(() => api.DeletePlaylistAsync(session, identity.AccountKey, "unknown", "", token, false), RemoteSyncFailure.Forbidden);
        await RejectAsync(() => api.SetPlaylistTrackAsync(session, identity.AccountKey, "foreign", new("track-4", true, AllowUnverifiedAdd: true), token), RemoteSyncFailure.Forbidden);
        await RejectAsync(() => api.SetPlaylistTrackAsync(session, identity.AccountKey, "unknown", new("track-4", false, AllowUnverifiedAdd: true), token), RemoteSyncFailure.Forbidden);
        await RejectAsync(() => api.SetPlaylistTrackAsync(session, identity.AccountKey, "unknown", new("track-4", true), token),
            RemoteSyncFailure.Forbidden);
        Check(handler.Writes == 0 && handler.Logins == 1, "FeiNiu ACL failure sends no mutation or refresh");
        Check(await api.CreatePlaylistAsync(session, identity.AccountKey, "通勤", token) == "new-playlist", "FeiNiu playlist creation returns exact remote GUID");
        await api.RenamePlaylistAsync(session, identity.AccountKey, "owned", "更名", token, false);
        await api.SetPlaylistTrackAsync(session, identity.AccountKey, "unknown", new("track-4", true, AllowUnverifiedAdd: true), token);
        var unknown = await api.ReadPlaylistAsync(session, "unknown", token, identity.AccountKey);
        await api.DeletePlaylistAsync(session, identity.AccountKey, "unknown", unknown.GetDeleteFingerprint(), token, true);
        handler.ChangeDeleteMembers = true;
        int beforeDelete = handler.Writes;
        await RejectAsync(() => api.DeletePlaylistAsync(session, identity.AccountKey, "owned", detail.GetDeleteFingerprint(), token, false),
            RemoteSyncFailure.PlaylistChanged);
        Check(handler.Writes == beforeDelete, "FeiNiu did not delete a list with a different duplicate member count.");
        handler.ChangeDeleteMembers = false;
        await api.DeletePlaylistAsync(session, identity.AccountKey, "owned", detail.GetDeleteFingerprint(), token, false);
        await api.SetFavoriteAsync(session, identity.AccountKey, "track-4", true, token);
        await api.ReportPlaybackAsync(session, identity.AccountKey, new("track-9", 1_700_000_000_123), token);
        var history = await api.ReadPlayHistoryAsync(session, token, identity.AccountKey);
        Check(history is [{ TrackGuid: "track-9", LastPlayedAt: 1_700_000_000_123 }, { TrackGuid: "track-8", LastPlayedAt: null }],
            "FeiNiu recent history preserves service order and optional play timestamps");
        Check(handler.Writes == 8, "FeiNiu successful mutations use expected endpoints");

        handler.RejectBusiness = true;
        await RejectAsync(() => api.ReportPlaybackAsync(session, identity.AccountKey, new("track-9", 1_700_000_000_123), token), RemoteSyncFailure.Rejected);
        handler.RejectBusiness = false;

        handler.WriteFailure = HttpStatusCode.Forbidden;
        await RejectAsync(() => api.SetFavoriteAsync(session, identity.AccountKey, "track-4", false, token), RemoteSyncFailure.Forbidden);
        Check(handler.Logins == 1, "FeiNiu 403 never retries authentication");
        handler.WriteFailure = HttpStatusCode.ServiceUnavailable;
        int failedSend = handler.Writes;
        await RejectAsync(() => api.ReportPlaybackAsync(session, identity.AccountKey, new("track-9", 1_700_000_000_123), token),
            RemoteSyncFailure.UnknownWriteOutcome);
        Check(handler.Writes == failedSend + 1, "FeiNiu uncertain writes are never replayed");
        handler.WriteFailure = null;

        handler.RejectNextWriteAuthentication = true;
        int refreshAttempt = handler.Writes;
        await api.ReportPlaybackAsync(session, identity.AccountKey, new("track-9", 1_700_000_000_123), token);
        Check(handler.Logins == 2 && handler.Writes == refreshAttempt + 2,
            "FeiNiu explicit authentication rejection refreshes once and rechecks the same account");
        handler.TokenExpired = true;
        handler.UserAfterLogin = "other-user";
        int writes = handler.Writes;
        await RejectAsync(() => api.ReadFavoritesAsync(session, token, identity.AccountKey), RemoteSyncFailure.AccountChanged);
        await RejectAsync(() => api.SetFavoriteAsync(session, identity.AccountKey, "track-4", true, token), RemoteSyncFailure.AccountChanged);
        Check(handler.Logins == 3 && handler.Writes == writes, "FeiNiu refresh verifies account before importing or writing");
        Console.WriteLine("PASS FeiNiu verified account, signed wire shapes, paging, ACL, refresh, and ambiguous write handling");

        CheckContinuousProgress();
    }

    private static async Task RejectAsync(Func<Task> action, RemoteSyncFailure expected)
    {
        try { await action(); }
        catch (RemoteSyncException failure)
        {
            Check(failure.Failure == expected, $"FeiNiu expected {expected}, got {failure.Failure}");
            return;
        }
        Check(false, $"FeiNiu expected {expected}, got success");
    }

    private static void CheckContinuousProgress()
    {
        long tick = Stopwatch.Frequency / 4;
        var snapshot = new ProgressSnapshot(1, -1, 0, 5000, tick, true, PlaybackId: 1);
        var observed = new RemotePlaybackProgress(snapshot);
        Check(!observed.Advance(snapshot), "FeiNiu repeated progress has no rendered interval");
        snapshot = snapshot with { CurrentMs = 3000, SeekId = 1, Timestamp = 2 * tick };
        Check(!observed.Advance(snapshot), "FeiNiu seek doesn't count as play");
        snapshot = snapshot with { CurrentMs = 3100, Playing = false, Timestamp = 3 * tick };
        Check(!observed.Advance(snapshot), "FeiNiu pause or buffer doesn't count as play");
        snapshot = snapshot with { CurrentMs = 3200, Playing = true, Timestamp = 4 * tick };
        Check(!observed.Advance(snapshot), "FeiNiu first unpaused sample doesn't claim paused progress");
        snapshot = snapshot with { CurrentMs = 3300, Timestamp = 5 * tick };
        Check(observed.Advance(snapshot), "FeiNiu first positive continuous rendered interval qualifies");
        Check(!observed.Advance(snapshot with { CurrentMs = 0, Epoch = -2, Timestamp = 6 * tick }), "FeiNiu stream recreation rebases progress");
        Console.WriteLine("PASS FeiNiu playback progress excludes seek, pause, buffering and repeated samples");
    }

    private sealed class MusicHandler : HttpMessageHandler
    {
        internal int Logins, Writes, FavoriteGets;
        internal bool SplitPages, TokenExpired, RejectBusiness, RejectNextWriteAuthentication, ChangeDeleteMembers;
        internal string UserAfterLogin = "listener-id";
        internal HttpStatusCode? WriteFailure;
        private string _user = "listener-id";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string prefix = "/music/api/v1/";
            Check(request.RequestUri?.Host == "music-fixture.invalid" && request.RequestUri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal),
                "FeiNiu requests remain scoped to the configured NAS API");
            string path = request.RequestUri!.AbsolutePath[prefix.Length..];
            string query = request.RequestUri.Query;
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            CheckSignature(request, path == "static/cover/playlist" ? "{}" : body);
            if (path == "user/password-login")
            {
                using var login = JsonDocument.Parse(body);
                Check(request.Method == HttpMethod.Post && login.RootElement.GetProperty("username").GetString() == "listener"
                    && login.RootElement.GetProperty("password").GetString()?.Length == 64, "FeiNiu login sends only the digest and normal login JSON");
                Logins++;
                TokenExpired = false;
                _user = UserAfterLogin;
                return Ok($$"""{"userToken":"session-{{Logins}}"}""");
            }

            Check(request.Headers.GetValues("Cookie").Single() == $"music-token=session-{Logins}", "FeiNiu scoped user session cookie");
            if (path == "sys/config") return Ok("""{"serverGUID":"server"}""");
            if (TokenExpired) return new(HttpStatusCode.Unauthorized);
            if (path == "user/me") return Ok($$"""{"guid":"{{_user}}"}""");

            if (request.Method == HttpMethod.Post)
            {
                Writes++;
                if (WriteFailure is { } failure) return new(failure);
                if (RejectBusiness) return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"code":160001,"data":null}""", Encoding.UTF8, "application/json")
                };
                if (RejectNextWriteAuthentication)
                {
                    RejectNextWriteAuthentication = false;
                    return new(HttpStatusCode.Unauthorized);
                }
                if (path == "static/cover/playlist")
                {
                    Check(request.Content is MultipartFormDataContent form && form.Single() is { } file &&
                        file.Headers.ContentDisposition?.Name?.Trim('"') == "file" && file.Headers.ContentType?.MediaType == "image/png",
                        "FeiNiu default cover is a multipart PNG in the documented field");
                    return Ok("""{"coverId":"uploaded-cover"}""");
                }
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                switch (path)
                {
                    case "playlist/create":
                        Check(root.GetProperty("name").GetString() == "通勤" && root.GetProperty("coverId").GetString() == "uploaded-cover",
                            "FeiNiu playlist creation uses accepted default cover id and UTF-8 name");
                        return Ok("""{"guid":"new-playlist"}""");
                    case "playlist/edit":
                        Check(root.GetProperty("guid").GetString() == "owned" && root.GetProperty("name").GetString() == "更名" &&
                            root.GetProperty("coverId").GetString() == "original-cover", "FeiNiu rename preserves artwork");
                        break;
                    case "playlist/add-track":
                        Check(root.GetProperty("guid").GetString() == "unknown" && root.GetProperty("trackGUIDs")[0].GetString() == "track-4",
                            "FeiNiu playlist membership is one exact remote track");
                        break;
                    case "playlist/delete":
                        Check(root.GetProperty("guid").GetString() is "owned" or "unknown", "FeiNiu removes the exact authorized playlist");
                        break;
                    case "favorite-track/create":
                        Check(root.GetProperty("trackGUID").GetString() == "track-4", "FeiNiu favorite uses exact original GUID");
                        break;
                    case "event/report":
                        var item = root.GetProperty("events")[0];
                        Check(item.GetProperty("eventType").GetString() == "track_play" && item.GetProperty("occurredAt").GetInt64() == 1_700_000_000_123 &&
                            item.GetProperty("payload").GetProperty("trackGUID").GetString() == "track-9", "FeiNiu report shape uses actual GUID and Unix milliseconds");
                        break;
                    default:
                        Check(false, "FeiNiu unexpected mutation");
                        break;
                }
                return Ok("null");
            }

            return path switch
            {
                "favorite-track/list" => Favorites(query),
                "playlist/list" => Ok("""{"total":2,"list":[{"guid":"owned","name":"Mine","isOwner":true,"canEdit":true},{"guid":"unknown","name":"Unknown"}]}"""),
                "playlist/detail" => PlaylistDetail(query),
                "track/playlist-detail/list" => ChangeDeleteMembers
                    ? Ok("""{"total":3,"list":[{"guid":"track-0"},{"guid":"track-3"},{"guid":"track-3"}]}""")
                    : Ok("""{"total":3,"list":[{"guid":"track-0"},{"guid":"track-0"},{"guid":"track-3"}]}"""),
                "play-history/list" => query == "?page=1&size=100" ? Ok("""{"total":2,"list":[{"guid":"track-9","lastPlayedAt":1700000000123},{"guid":"track-8"}]}""") : new(HttpStatusCode.BadRequest),
                _ => new(HttpStatusCode.NotFound)
            };
        }

        private HttpResponseMessage Favorites(string query)
        {
            FavoriteGets++;
            if (query == "?page=1&size=100")
            {
                string list = string.Join(',', Enumerable.Range(0, 100).Select(i => $$"""{"guid":"track-{{i}}"}"""));
                return Ok($$"""{"total":101,"list":[{{list}}]}""");
            }
            Check(query == "?page=2&size=100", "FeiNiu page sequence starts at one and stops at total");
            return Ok(SplitPages ? """{"total":102,"list":[{"guid":"track-100"}]}""" : """{"total":101,"list":[{"guid":"track-100"}]}""");
        }

        private static HttpResponseMessage PlaylistDetail(string query) => query switch
        {
            "?guid=owned" => Ok("""{"guid":"owned","name":"Mine","ownerGUID":"listener-id","canEdit":true,"trackCount":3,"coverId":"original-cover"}"""),
            "?guid=unknown" => Ok("""{"guid":"unknown","name":"Unknown"}"""),
            "?guid=foreign" => Ok("""{"guid":"foreign","name":"Foreign","ownerGUID":"other-user","canEdit":true}"""),
            _ => new(HttpStatusCode.NotFound)
        };

        private static HttpResponseMessage Ok(string data) => new(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"code":0,"data":{{data}}}""", Encoding.UTF8, "application/json")
        };

        private static void CheckSignature(HttpRequestMessage request, string body)
        {
            string[] fields = request.Headers.GetValues("authx").Single().Split('&');
            Check(fields is [_, _, _], "FeiNiu sends the standard signed request header");
            string path = request.RequestUri!.AbsolutePath;
            string query = WebUtility.UrlDecode(string.Join('&', request.RequestUri.Query.TrimStart('?').Split('&').Order(StringComparer.Ordinal)));
            string payload = request.Method == HttpMethod.Get ? query : body;
            string hash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(payload)));
            string signature = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(
                $"NDzZTVxnRKP8Z0jXg1VAMonaG8akvh_{path}_{fields[0][6..]}_{fields[1][10..]}_{hash}_6D5602D4-A342-4799-A0F0-BB795E7167D0")));
            Check(fields[2] == "sign=" + signature, "FeiNiu signature covers the exact request body and full pathname");
        }
    }
}

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.RemoteSync;
using static LiveRemoteSyncChecks;
using static Program;
using static SyncHttpFixture;

internal static class ManualRemoteSyncChecks
{
    private const string LocalOnly = "Historical local playlist";
    private const string SameName = "One shared name";
    private const string RepeatedName = "Ambiguous name";
    private const string ReadOnlyName = "Read-only name";
    private const string EmptyName = "Empty local playlist";
    private const string RetryName = "Retry playlist";
    private static readonly string SameId = Id(11);
    private static readonly string AmbiguousId = Id(12);
    private static readonly string ReadOnlyId = Id(13);
    private static readonly string LocalFavorite = Id(21);
    private static readonly string PeerFavorite = Id(22);
    private static readonly string PeerVersion = Id(23);
    private static readonly string RemoteMember = Id(24);

    internal static async Task RunAsync(CancellationToken token)
    {
        foreach (var kind in new[] { RemoteSourceKind.Navidrome, RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin })
        {
            var directory = Directory.CreateTempSubdirectory("remote-sync-manual-");
            try
            {
                var db = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, InitializeAsync, _ => { });
                try { await VerifyAsync(kind, db, token); }
                finally { await db.CloseAsync(); }
            }
            finally { directory.Delete(recursive: true); }
        }
    }

    private static async Task VerifyAsync(RemoteSourceKind kind, SQLiteAsyncConnection db, CancellationToken token)
    {
        var libraryDatabase = new MusicDatabaseService(db);
        using var library = new WebDavLibraryService(libraryDatabase);
        var listener = new Account("listener", kind);
        var peer = new Account("peer", kind);
        using var http = new RemoteMediaHttp(new SyncHttpFixture((request, token) =>
            (request.RequestUri!.Host == listener.Root.Host ? listener : peer).RespondAsync(request, token)));
        IRemoteSyncProvider provider = kind switch
        {
            RemoteSourceKind.Navidrome => new NavidromeProvider(http),
            RemoteSourceKind.FeiNiu => new FeiNiuProvider(http),
            RemoteSourceKind.Jellyfin => new JellyfinProvider(http),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var favorite = await AddMusicAsync("Favorite recorded before setup", true);
        var unmatched = await AddMusicAsync("Local recording without a server track", true);
        var fromPeer = await AddMusicAsync("Favorite originating in another account", false);
        var remoteMember = await AddMusicAsync("Recording in the cloud playlist", false);
        var historical = await AddPlaylistAsync(LocalOnly, [favorite, unmatched]);
        var sameName = await AddPlaylistAsync(SameName, [favorite, unmatched]);
        await AddPlaylistAsync(RepeatedName, [favorite]);
        await AddPlaylistAsync(RepeatedName, [favorite]);
        await AddPlaylistAsync(ReadOnlyName, [favorite]);
        await AddPlaylistAsync(EmptyName, []);
        await AddPlaylistAsync("Playlist with only unmatched members", [unmatched]);
        await AddPlaylistAsync("Cloud playlist from Jellyfin", [favorite], PlaylistCreationOrigin.Jellyfin);

        listener.AddPlaylist(SameId, SameName, [RemoteMember]);
        listener.AddPlaylist(AmbiguousId, RepeatedName, []);
        listener.AddPlaylist(ReadOnlyId, ReadOnlyName, [], readOnly: true);
        peer.Favorites.Add(PeerFavorite);
        await AddSourceAsync(listener, (favorite, LocalFavorite), (fromPeer, PeerVersion), (remoteMember, RemoteMember));
        await AddSourceAsync(peer, (fromPeer, PeerFavorite));

        var api = new RemoteSyncApi(library);
        var background = new RemoteSyncService(libraryDatabase, library, api, NullLogger<RemoteSyncService>.Instance);
        try
        {
            await background.ConfigureAsync(listener.SourceId, true, true, false, token);
            await background.ConfigureAsync(peer.SourceId, true, true, false, token);
            await background.StartAsync();
            foreach (var account in new[] { listener, peer })
            {
                await EventuallyAsync(() => Task.FromResult(background.GetStatus(account.SourceId) is
                        { IsBusy: false, LastSuccessUtc: not null } status ? status : null),
                    () => Task.Delay(20, token), $"{kind} background sync did not finish: {background.GetStatus(account.SourceId).Problem}", 200);
            }
        }
        finally { await background.StopAsync(); }
        Check(listener.Favorites.SetEquals([LocalFavorite]) && peer.Favorites.SetEquals([PeerFavorite]) &&
            await db.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=?", fromPeer.SongId),
            "initial sync pushes historical local favorites and imports the other account's favorite without replicating it");
        Check(listener.Created.Count == 0 && listener.Playlists[SameId].Tracks.SequenceEqual([RemoteMember]) && peer.Writes == 0,
            "background sync leaves historical local playlists and existing same-name cloud playlists alone");

        var engine = new RemoteSyncService(libraryDatabase, library, api, NullLogger<RemoteSyncService>.Instance);
        try
        {
            var result = await engine.SyncSameNamePlaylistsAsync(listener.SourceId, token);
            Check(result is { Paired: 1, NeedsChoice: 1, Skipped: 1 } && listener.Created.Count == 0 &&
                listener.Playlists[SameId].Tracks.SequenceEqual([RemoteMember, LocalFavorite]) &&
                listener.Playlists[ReadOnlyId].Tracks.Count == 0 && await LocalMemberCountAsync(db, sameName.Id) == 3,
                "one same-name click merges both sides and preserves ambiguous, read-only and unrelated playlists");

            await SyncNowAsync();
            Check(listener.Created.Count == 2 && listener.Created.Contains(LocalOnly) && listener.Created.Contains(EmptyName) &&
                listener.TracksNamed(LocalOnly).SequenceEqual([LocalFavorite]) && listener.TracksNamed(EmptyName).Count == 0 &&
                await LocalMemberCountAsync(db, historical.Id) == 2 && listener.Favorites.SetEquals([LocalFavorite]) && peer.Writes == 0,
                "one immediate sync publishes the old playlist with its matching member and leaves unrelated accounts alone");

            int retained = listener.Writes;
            await SyncNowAsync();
            await engine.SyncSameNamePlaylistsAsync(listener.SourceId, token);
            Check(listener.Writes == retained, "repeating both manual actions produces no duplicate writes");

            var retry = await AddPlaylistAsync(RetryName, [favorite]);
            await engine.ConfigureAsync(listener.SourceId, false, false, false, token);
            await SyncNowAsync();
            await RejectAsync(() => engine.SyncSameNamePlaylistsAsync(listener.SourceId, token), RemoteSyncFailure.Forbidden);
            Check(listener.Writes == retained, "disabled synchronization prevents both manual actions from writing");

            await engine.ConfigureAsync(listener.SourceId, true, true, false, token);
            listener.LoseNextMemberResponse = true;
            await engine.SyncNowAsync(listener.SourceId, token);
            await SyncNowAsync();
            Check(listener.Created.Count == 3 && listener.Created.Last() == RetryName && listener.TracksNamed(RetryName).SequenceEqual([LocalFavorite]),
                "retry after losing a successful add response keeps one playlist and one member");

            await engine.DetachPlaylistAsync(listener.SourceId, retry.Id, deleteRemote: false, token);
            listener.RemovePlaylist(RetryName);
            retained = listener.Writes;
            await SyncNowAsync();
            Check(listener.Writes == retained, "manual sync respects an explicitly detached historical playlist");

            const string bulkName = "Large local playlist";
            var bulkSongs = new Music[35];
            var bulkTracks = new string[bulkSongs.Length];
            for (int index = 0; index < bulkSongs.Length; index++)
            {
                var music = await AddMusicAsync($"New local favorite {index}", true);
                string track = Id(100 + index);
                var serverVersion = new Music { SongId = music.SongId, Title = music.Title,
                    SourceId = listener.SourceId, Path = $"remote://fixture/{track}", Extension = "flac" };
                await db.InsertAsync(serverVersion);
                await db.InsertAsync(new RemoteTrack { MusicId = serverVersion.Id, SourceId = listener.SourceId, Href = track });
                bulkSongs[index] = music;
                bulkTracks[index] = track;
            }
            await AddPlaylistAsync(bulkName, bulkSongs);
            await SyncNowAsync();
            Check(listener.Favorites.IsSupersetOf(bulkTracks) && listener.TracksNamed(bulkName).ToHashSet().SetEquals(bulkTracks),
                "one immediate action writes every eligible favorite and playlist member past the periodic pass limits");

            retained = listener.Writes;
            listener.ReportedUser = "replacement";
            await engine.SyncNowAsync(listener.SourceId, token);
            Check(engine.GetStatus(listener.SourceId).Problem == nameof(RemoteSyncFailure.AccountChanged) && listener.Writes == retained,
                "a changed server identity blocks manual writes to a replacement account");
        }
        finally { await engine.StopAsync(); }

        Console.WriteLine($"PASS {kind} manual sync: historical favorites and playlists, same-name merge, background and account isolation, disabled actions, retry and detach");

        async Task<Music> AddMusicAsync(string title, bool loved)
        {
            var song = new SongRecord { Title = title, IsFavorite = loved };
            await db.InsertAsync(song);
            var music = new Music { SongId = song.Id, Title = title, IsFavorite = loved, Path = $"local-{song.Id}.flac", Extension = "flac" };
            await db.InsertAsync(music);
            return music;
        }

        async Task<PlayList> AddPlaylistAsync(string name, Music[] members, PlaylistCreationOrigin origin = PlaylistCreationOrigin.Local)
        {
            var list = new PlayList { Name = name, CreationOrigin = origin };
            await db.InsertAsync(list);
            foreach (var music in members) await AddLocalAsync(db, list, music);
            return list;
        }

        async Task AddSourceAsync(Account account, params (Music Local, string Id)[] tracks)
        {
            var session = await provider.AuthenticateAsync(account.Root, account.User, "fixture", token);
            var source = new WebDavSource { Kind = kind, Name = account.User, BaseUri = session.Root.AbsoluteUri };
            await db.InsertAsync(source);
            account.SourceId = source.Id;
            library.Connect(source, provider, session);
            var catalog = tracks.Select(track => new CatalogTrack(track.Id, track.Local.Title, "", "", "", "", "",
                0, 0, 0, TimeSpan.FromSeconds(10), "flac", 0, "", "")).ToArray();
            await libraryDatabase.CommitCatalogTracksAsync(source, "manual-sync-fixture", catalog, token);
            foreach (var (local, id) in tracks)
            {
                // Use the song identity produced by song matching as sync input.
                await db.ExecuteAsync("UPDATE Music SET SongId=? WHERE Id=(SELECT MusicId FROM RemoteTrack WHERE SourceId=? AND Href=?)",
                    local.SongId, source.Id, id);
            }
        }

        async Task SyncNowAsync()
        {
            await engine.SyncNowAsync(listener.SourceId, token);
            Check(engine.GetStatus(listener.SourceId).Problem is null,
                $"immediate sync returned {engine.GetStatus(listener.SourceId).Problem}");
        }
    }

    private static string Id(int value) => value.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class Account(string user, RemoteSourceKind kind)
    {
        internal string User { get; } = user;
        internal Uri Root { get; } = new($"https://{user}.manual-sync-fixture.invalid/");
        internal string ReportedUser { get; set; } = user;
        internal int SourceId { get; set; }
        internal HashSet<string> Favorites { get; } = [];
        internal Dictionary<string, Playlist> Playlists { get; } = [];
        internal List<string> Created { get; } = [];
        internal int Writes { get; private set; }
        internal bool LoseNextMemberResponse { get; set; }

        internal void AddPlaylist(string id, string name, List<string> tracks, bool readOnly = false) =>
            Playlists.Add(id, new(name, tracks, readOnly));

        internal List<string> TracksNamed(string name) => Playlists.Values.Single(list => list.Name == name).Tracks;

        internal void RemovePlaylist(string name) => Playlists.Remove(Playlists.Single(item => item.Value.Name == name).Key);

        internal Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken token) => kind switch
        {
            RemoteSourceKind.FeiNiu => RespondFeiNiuAsync(request, token),
            RemoteSourceKind.Jellyfin => RespondJellyfinAsync(request, token),
            _ => Task.FromResult(RespondNavidrome(request, token))
        };

        private HttpResponseMessage RespondNavidrome(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string method = Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath);
            string id = Query(request, "id") ?? "";
            string payload = method switch
            {
                "ping" => "",
                "getUser" => ",\"user\":{\"username\":" + Quote(ReportedUser) + "}",
                "getStarred2" => ",\"starred2\":{\"song\":[" + Entries(Favorites) + "]}",
                "getPlaylists" => ",\"playlists\":{\"playlist\":[" + string.Join(',', Playlists.Keys.Select(DescribeNavidrome)) + "]}",
                "getPlaylist" => ",\"playlist\":" + DescribeNavidrome(id),
                "star" => WriteFavorite(request, id),
                "createPlaylist" => ",\"playlist\":" + DescribeNavidrome(Create(request, Query(request, "name")!)),
                "updatePlaylist" => AddMember(request, Query(request, "playlistId")!, Query(request, "songIdToAdd")!),
                _ => throw new CheckException($"Unexpected manual Navidrome fixture endpoint {method}")
            };
            return Json("{\"subsonic-response\":{\"status\":\"ok\"" + payload + "}}");
        }

        private string DescribeNavidrome(string id)
        {
            var list = Playlists[id];
            return $$"""{"id":{{Quote(id)}},"name":{{Quote(list.Name)}},"owner":{{Quote(User)}},"readonly":{{(list.ReadOnly ? "true" : "false")}},"changed":"2026-11-30T10:00:00Z","songCount":{{list.Tracks.Count}},"entry":[{{Entries(list.Tracks)}}]}""";
        }

        private async Task<HttpResponseMessage> RespondFeiNiuAsync(HttpRequestMessage request, CancellationToken token)
        {
            const string prefix = "/music/api/v1/";
            string path = request.RequestUri!.AbsolutePath[prefix.Length..];
            string payload;
            if (request.Method == HttpMethod.Post)
            {
                if (path == "user/password-login") return FeiNiu("""{"userToken":"fixture-session"}""");
                if (path == "static/cover/playlist") return FeiNiu("""{"coverId":"fixture-cover"}""");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var data = body.RootElement;
                payload = path switch
                {
                    "favorite-track/create" => WriteFavorite(request, data.GetProperty("trackGUID").GetString()!),
                    "playlist/create" => $$"""{"guid":{{Quote(Create(request, data.GetProperty("name").GetString()!))}}}""",
                    "playlist/add-track" => AddMember(request, data.GetProperty("guid").GetString()!, data.GetProperty("trackGUIDs")[0].GetString()!),
                    _ => throw new CheckException($"Unexpected FeiNiu fixture write {path}")
                };
            }
            else
            {
                payload = path switch
                {
                    "sys/config" => """{"serverGUID":"fixture-server"}""",
                    "user/me" => $$"""{"guid":{{Quote(ReportedUser)}}}""",
                    "favorite-track/list" => FeiNiuPage(Favorites.Select(FeiNiuTrack)),
                    "playlist/list" => FeiNiuPage(Playlists.Keys.Select(DescribeFeiNiu)),
                    "playlist/detail" => DescribeFeiNiu(Query(request, "guid")!),
                    "track/playlist-detail/list" => FeiNiuPage(Playlists[Query(request, "playlistGUID")!].Tracks.Select(FeiNiuTrack)),
                    _ => throw new CheckException($"Unexpected FeiNiu fixture read {path}")
                };
            }
            return FeiNiu(payload.Length == 0 ? "null" : payload);
        }

        private string DescribeFeiNiu(string id)
        {
            var list = Playlists[id];
            return $$"""{"guid":{{Quote(id)}},"name":{{Quote(list.Name)}},"ownerGUID":{{Quote(User)}},"canEdit":{{(!list.ReadOnly ? "true" : "false")}},"trackCount":{{list.Tracks.Count}}}""";
        }

        private static HttpResponseMessage FeiNiu(string data) => Json($$"""{"code":0,"data":{{data}}}""");
        private static string FeiNiuPage(IEnumerable<string> items) => Page(items, "total", "list");
        private static string FeiNiuTrack(string id) => $$"""{"guid":{{Quote(id)}}}""";

        private async Task<HttpResponseMessage> RespondJellyfinAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath.TrimStart('/');
            string account = Id(User == "listener" ? 1 : 2);
            string[] parts = path.Split('/');
            if (request.Method == HttpMethod.Post)
            {
                switch (path)
                {
                    case "Users/AuthenticateByName":
                        return Json("{\"AccessToken\":\"fixture-session\",\"User\":{\"Id\":" + Quote(account) + "}}");
                    case "Playlists":
                        using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)))
                            return Json($$"""{"Id":{{Quote(Create(request, body.RootElement.GetProperty("Name").GetString()!))}}}""");
                }
                if (parts is ["UserFavoriteItems", var favorite])
                    WriteFavorite(request, favorite);
                else if (parts is ["Playlists", var playlist, "Items"])
                    AddMember(request, playlist, Query(request, "ids")!);
                else
                    throw new CheckException($"Unexpected Jellyfin fixture write {path}");
                return new(System.Net.HttpStatusCode.NoContent);
            }

            if (path == "Items")
                return Json(Query(request, "includeItemTypes") == "Playlist" ? JellyfinPage(Playlists.Keys.Select(DescribeJellyfin)) :
                    JellyfinPage(Favorites.Select((id, index) => JellyfinTrack(id, index))));
            if (parts is ["Items", var item])
                return Json(DescribeJellyfin(item));
            if (parts is ["Playlists", var detail])
            {
                var list = Playlists[detail];
                string shares = list.ReadOnly ? $$"""[{"UserId":{{Quote(account)}},"CanEdit":false}]""" : "[]";
                return Json($$"""{"OpenAccess":false,"Shares":{{shares}},"ItemIds":[{{string.Join(',', list.Tracks.Select(Quote))}}]}""");
            }
            if (parts is ["Playlists", var entries, "Items"])
                return Json(JellyfinPage(Playlists[entries].Tracks.Select((id, index) => JellyfinTrack(id, index))));
            return path switch
            {
                "System/Info/Public" => Json($$"""{"Id":{{Quote(Id(4))}}}"""),
                "Users/Me" => Json($$"""{"Id":{{Quote(ReportedUser == User ? account : Id(3))}}}"""),
                _ => throw new CheckException($"Unexpected Jellyfin fixture read {path}")
            };
        }

        private string DescribeJellyfin(string id) => $$"""{"Id":{{Quote(id)}},"Name":{{Quote(Playlists[id].Name)}},"Type":"Playlist","CanDelete":true}""";
        private static string JellyfinTrack(string id, int index) => $$"""{"Id":{{Quote(id)}},"Type":"Audio","PlaylistItemId":"entry-{{index}}"}""";
        private static string JellyfinPage(IEnumerable<string> items) => Page(items, "TotalRecordCount", "Items");

        private static string Page(IEnumerable<string> items, string totalProperty, string itemsProperty)
        {
            string[] values = items.ToArray();
            return $$"""{"{{totalProperty}}":{{values.Length}},"{{itemsProperty}}":[{{string.Join(',', values)}}]}""";
        }

        private string WriteFavorite(HttpRequestMessage request, string id)
        {
            RecordWrite(request);
            Favorites.Add(id);
            return "";
        }

        private string Create(HttpRequestMessage request, string name)
        {
            RecordWrite(request);
            Created.Add(name);
            string id = Id(30 + Created.Count);
            AddPlaylist(id, name, []);
            return id;
        }

        private string AddMember(HttpRequestMessage request, string playlistId, string track)
        {
            RecordWrite(request);
            Check(!string.IsNullOrEmpty(track), "unexpected playlist rename or member removal");
            Playlists[playlistId].Tracks.Add(track);
            if (LoseNextMemberResponse)
            {
                LoseNextMemberResponse = false;
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "fixture");
            }
            return "";
        }

        private void RecordWrite(HttpRequestMessage request)
        {
            Check(request.Method == HttpMethod.Post, "manual fixture writes must use POST");
            Writes++;
        }

        private static string Entries(IEnumerable<string> ids) => string.Join(',', ids.Select(id => $$"""{"id":{{Quote(id)}}}"""));

        private static string Quote(string value) => JsonSerializer.Serialize(value, SyncFixtureJsonContext.Default.String);

        internal sealed record Playlist(string Name, List<string> Tracks, bool ReadOnly);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class SyncFixtureJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

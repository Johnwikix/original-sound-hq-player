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
        Check(!listener.Favorites.Contains(LocalFavorite) && listener.Writes == 0 &&
            peer.Favorites.SetEquals([PeerFavorite]) &&
            await db.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=?", fromPeer.SongId),
            "initial pull-only sync imports the other account's favorite without pushing local favorites");
        Check(listener.Created.Count == 0 && listener.Playlists[SameId].Tracks.SequenceEqual([RemoteMember]) && peer.Writes == 0,
            "background sync leaves historical local playlists and existing same-name cloud playlists alone");

        var engine = new RemoteSyncService(libraryDatabase, library, api, NullLogger<RemoteSyncService>.Instance);
        try
        {
            var result = await engine.SyncSameNamePlaylistsAsync(listener.SourceId, token);
            Check(result is { Paired: 1, NeedsChoice: 1, Skipped: 1 } && listener.Writes == 0 &&
                listener.Created.Count == 0 && listener.Playlists[SameId].Tracks.SequenceEqual([RemoteMember]) &&
                await LocalMemberCountAsync(db, sameName.Id) == 3,
                "pull-only same-name click pairs and pulls remote tracks without writing to the server");

            await SyncNowAsync();
            Check(listener.Writes == 0 && listener.Created.Count == 0 && listener.Favorites.Count == 0,
                "pull-only immediate sync performs no writes to the server");

            await engine.PushNowAsync(listener.SourceId, token);
            await SyncNowAsync();
            Check(listener.Created.Count == 2 && listener.Created.Contains(LocalOnly) && listener.Created.Contains(EmptyName) &&
                listener.Playlists[SameId].Tracks.SequenceEqual([RemoteMember, LocalFavorite]) &&
                listener.Playlists[ReadOnlyId].Tracks.Count == 0 &&
                listener.TracksNamed(LocalOnly).SequenceEqual([LocalFavorite]) && listener.TracksNamed(EmptyName).Count == 0 &&
                await LocalMemberCountAsync(db, historical.Id) == 2 && listener.Favorites.SetEquals([LocalFavorite]) && peer.Writes == 0,
                "one manual push publishes favorites, same-name local additions and old playlists while leaving unrelated accounts alone");

            await engine.ConfigureAsync(listener.SourceId, true, true, false, RemoteSyncMode.Bidirectional, token);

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

            if (kind == RemoteSourceKind.FeiNiu)
            {
                await VerifyFeiNiuMirrorsAsync(engine, listener, db, favorite, token);
                await engine.ConfigureAsync(listener.SourceId, false, true, false, RemoteSyncMode.PullOnly, token);
                string verificationGuid = Id(900);
                const string verificationName = "Approve adding missing tracks";
                var verification = await AddPlaylistAsync(verificationName, [favorite, fromPeer, remoteMember]);
                listener.AddPlaylist(verificationGuid, verificationName, []);
                listener.UnverifiedPlaylists.Add(verificationGuid);
                await engine.BindPlaylistAsync(listener.SourceId, verification.Id, verificationGuid, null, token);
                await engine.PushNowAsync(listener.SourceId, token);
                Check(listener.Playlists[verificationGuid].Tracks.ToHashSet().SetEquals([LocalFavorite, PeerVersion, RemoteMember]),
                    "one PullOnly push adds and verifies all three eligible members of an unverified playlist");
            }
            await VerifyPullAsync(engine, listener, peer, db, sameName.Id, token);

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

    private static async Task VerifyFeiNiuMirrorsAsync(RemoteSyncService engine, Account listener, SQLiteAsyncConnection db,
        Music localMusic, CancellationToken token)
    {
        var settings = engine.GetSettings(listener.SourceId);
        string scope = RemoteSyncStore.Scope(settings);
        var remoteMusic = await FindMusicAsync(db, listener.SourceId, LocalFavorite);
        var normal = await SeedAsync("Mirrored local occurrence", 85);
        var readOnly = await SeedAsync("Now read-only", 86, readOnly: true);
        var addOnly = await SeedAsync("Unverified add-only pair", 87, unverified: true);
        var repeated = await SeedAsync("Remote occurrence twice", 88, doubleRemote: true);
        var localRepeat = await SeedAsync("Intentional local repeat", 89);
        var pinned = await SeedAsync("Pinned local version", 90);
        var moved = await SeedAsync("User moved mirror", 91);
        var pending = await SeedAsync("Pending membership write", 92);
        var differentSource = await SeedAsync("Another source's mirror", 93);
        await db.RunInTransactionAsync(sql =>
        {
            sql.Insert(new PlayListMusic { PlayListId = localRepeat.PlaylistId, MusicId = localMusic.Id, SongId = localMusic.SongId, Order = 1 });
            sql.Execute("UPDATE PlayListMusic SET RequestedMusicId=? WHERE Id=?", localMusic.Id, pinned.Original.Id);
            sql.Execute("UPDATE PlayListMusic SET [Order]=6 WHERE Id=?", moved.Mirror.Id);
            sql.Execute("UPDATE PlayListMusic SET RemoteSourceId=999 WHERE Id=?", differentSource.Mirror.Id);
            sql.Execute("""
                INSERT INTO RemoteSyncOperation(AccountKey,Kind,LocalId,ItemKey,Desired,Attempted,Conflict)
                VALUES(?,'Member',?,?,'0',1,1)
                """, scope, pending.PlaylistId, LocalFavorite);
            RemoteSyncStore.AdvanceRevision(sql);
        });
        int writes = listener.Writes;

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await engine.SyncNowAsync(listener.SourceId, cancelled.Token); }
        catch (OperationCanceledException) { }
        Check(await LocalMemberCountAsync(db, normal.PlaylistId) == 2 && listener.Writes == writes,
            "cancelled sync leaves the original and mirror untouched");

        await engine.SyncNowAsync(listener.SourceId, token);
        Check(engine.GetStatus(listener.SourceId).Problem is null && listener.Writes == writes,
            $"mirror reconciliation uses the real playlist sync read path without any provider writes (problem: {engine.GetStatus(listener.SourceId).Problem ?? "none"}, writes: {listener.Writes - writes})");
        foreach (var item in new[] { normal, readOnly, addOnly })
        {
            var remaining = await db.FindAsync<PlayListMusic>(item.Original.Id);
            Check(await LocalMemberCountAsync(db, item.PlaylistId) == 1 && remaining.Order == item.Original.Order &&
                  remaining.MusicId == localMusic.Id && await LinkCountAsync(item, item.Original.Id) == 1 &&
                  await LinkCountAsync(item, item.Mirror.Id) == 0,
                "mirror reconciliation retains the original local ID and position and transfers its scoped link");
        }
        foreach (var item in new[] { repeated, localRepeat, pinned, moved, pending, differentSource })
            Check(await db.FindAsync<PlayListMusic>(item.Mirror.Id) is not null && await LinkCountAsync(item, item.Mirror.Id) == 1,
                "reconciliation preserves remote repeats, local repeats, a pin, a moved row, a pending write and another source");

        long revision = await db.ExecuteScalarAsync<long>("SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1");
        await engine.SyncNowAsync(listener.SourceId, token);
        Check(await db.ExecuteScalarAsync<long>("SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1") == revision &&
              listener.Writes == writes, "repeated reconciliation is idle after the first correction");

        await RemoveLocalAsync(db, normal.PlaylistId, localMusic.SongId);
        await engine.SyncNowAsync(listener.SourceId, token);
        Check(listener.Writes == writes + 1 && listener.Playlists[normal.RemoteGuid].Tracks.Count == 0,
            "removing the last remaining local entry retains the genuine remote removal path");

        async Task<int> LinkCountAsync((int PlaylistId, string RemoteGuid, PlayListMusic Original, PlayListMusic Mirror) item, int entryId) =>
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistEntry WHERE AccountKey=? AND LocalId=? AND EntryId=? AND TrackGuid=?",
                scope, item.PlaylistId, entryId, LocalFavorite);

        async Task<(int PlaylistId, string RemoteGuid, PlayListMusic Original, PlayListMusic Mirror)> SeedAsync(string name, int id,
            bool readOnly = false, bool unverified = false, bool doubleRemote = false)
        {
            string guid = Id(id);
            listener.AddPlaylist(guid, name, doubleRemote ? [LocalFavorite, LocalFavorite] : [LocalFavorite], readOnly);
            if (unverified) listener.UnverifiedPlaylists.Add(guid);
            var list = new PlayList { Name = name };
            await db.InsertAsync(list);
            var original = new PlayListMusic { PlayListId = list.Id, MusicId = localMusic.Id, SongId = localMusic.SongId, Order = 5 };
            var mirror = new PlayListMusic { PlayListId = list.Id, MusicId = remoteMusic.Id, SongId = localMusic.SongId, Order = 0,
                RemoteSourceId = listener.SourceId, RemoteAccountKey = settings.AccountKey, RemoteTrackGuid = LocalFavorite };
            await db.RunInTransactionAsync(sql =>
            {
                sql.Insert(original);
                sql.Insert(mirror);
                sql.Execute("INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId,RemoteGuid,BaseName,VerificationPending) VALUES(?,?,?,?,?)",
                    scope, list.Id, guid, name, unverified);
                sql.Execute("INSERT INTO RemoteSyncPlaylistEntry(AccountKey,LocalId,EntryId,TrackGuid) VALUES(?,?,?,?)",
                    scope, list.Id, mirror.Id, LocalFavorite);
                sql.Execute("INSERT INTO RemoteSyncPlaylistMember(AccountKey,LocalId,TrackGuid) VALUES(?,?,?)",
                    scope, list.Id, LocalFavorite);
                RemoteSyncStore.AdvanceRevision(sql);
            });
            return (list.Id, guid, original, mirror);
        }
    }

    private static async Task VerifyPullAsync(RemoteSyncService engine, Account listener, Account peer,
        SQLiteAsyncConnection db, int sameNameLocalId, CancellationToken token)
    {
        string firstId = Id(80), secondId = Id(81);
        const string emptyCloudName = "Unpaired empty cloud playlist";
        listener.AddPlaylist(firstId, SameName, [RemoteMember]);
        listener.AddPlaylist(secondId, emptyCloudName, []);
        peer.AddPlaylist(firstId, "Other account copy", []);
        var actual = await engine.GetPlaylistsAsync(listener.SourceId, token);
        string[] candidates = [SameId, firstId, secondId, ReadOnlyId, ReadOnlyId];
        int writes = listener.Writes;
        int oldCount = await LocalMemberCountAsync(db, sameNameLocalId);
        Check(actual.Remote.Single(list => list.Guid == SameId) is { IsBound: true, CanImport: false } &&
            actual.Remote.Single(list => list.Guid == ReadOnlyId) is { IsBound: false, CanImport: true },
            "the list distinguishes paired and still importable read-only server playlists");

        string peerKey = (await engine.GetPlaylistsAsync(peer.SourceId, token)).AccountKey;
        await RejectAsync(() => engine.PullPlaylistsAsync(peer.SourceId, candidates, actual.AccountKey, token),
            RemoteSyncFailure.AccountChanged);
        listener.UnavailablePlaylist = secondId;
        await RejectAsync(() => engine.PullPlaylistsAsync(listener.SourceId, candidates, actual.AccountKey, token),
            RemoteSyncFailure.Connection);
        listener.UnavailablePlaylist = null;
        Check(await engine.PullPlaylistsAsync(listener.SourceId, candidates, actual.AccountKey, token) == 2 &&
            await engine.PullPlaylistsAsync(listener.SourceId, candidates, actual.AccountKey, token) == 0,
            "batch import resumes after a failed read, deduplicates selections and creates writable and read-only playlists");
        var refreshed = await engine.GetPlaylistsAsync(listener.SourceId, token);
        int duplicateId = refreshed.Local.Single(list => list.RemoteGuid == firstId).Id;
        int emptyId = refreshed.Local.Single(list => list.RemoteGuid == secondId).Id;
        Check(refreshed.Local.Single(list => list.Id == emptyId).Name == emptyCloudName &&
            refreshed.Remote.Single(list => list.Guid == ReadOnlyId) is { IsBound: false, CanImport: false } &&
            duplicateId != sameNameLocalId && await LocalMemberCountAsync(db, duplicateId) == 1 &&
            await LocalMemberCountAsync(db, sameNameLocalId) == oldCount &&
            await LocalMemberCountAsync(db, emptyId) == 0,
            "real import preserves the existing same-name local playlist, empty lists and the read-only local copy");

        var duplicateList = await db.FindAsync<PlayList>(duplicateId);
        var serverSong = await FindMusicAsync(db, listener.SourceId, RemoteMember);
        var matchedElsewhere = await FindMusicAsync(db, listener.SourceId, LocalFavorite);
        var unmatched = await db.FindWithQueryAsync<Music>(
            "SELECT * FROM Music WHERE Title='Local recording without a server track' AND SourceId=0");
        await AddLocalAsync(db, duplicateList, serverSong);
        await AddLocalAsync(db, duplicateList, matchedElsewhere);
        await AddLocalAsync(db, duplicateList, unmatched);
        var partial = await engine.CheckPlaylistCoverageAsync(listener.SourceId, duplicateId, firstId, actual.AccountKey, token);
        var emptyList = await db.FindAsync<PlayList>(emptyId);
        await AddLocalAsync(db, emptyList, unmatched);
        var noMatches = await engine.CheckPlaylistCoverageAsync(listener.SourceId, emptyId, secondId, actual.AccountKey, token);
        await AddLocalAsync(db, emptyList, matchedElsewhere);
        var nothingUploaded = await engine.CheckPlaylistCoverageAsync(listener.SourceId, emptyId, secondId, actual.AccountKey, token);
        await RejectAsync(() => engine.CheckPlaylistCoverageAsync(listener.SourceId, duplicateId, firstId, peerKey, token),
            RemoteSyncFailure.AccountChanged);
        Check(partial is { LocalEntries: 4, MatchedEntries: 3, MatchTargets: 2, PresentTargets: 1 } &&
            noMatches is { LocalEntries: 1, MatchedEntries: 0, MatchTargets: 0, PresentTargets: 0 } &&
            nothingUploaded is { LocalEntries: 2, MatchedEntries: 1, MatchTargets: 1, PresentTargets: 0 } &&
            listener.Writes == writes,
            "coverage uses the sync projection, distinguishes zero or partial remote presence and counts duplicate targets once");

        await engine.DetachPlaylistPairAsync(listener.SourceId, emptyId, secondId, actual.AccountKey, token);
        await RejectAsync(() => engine.CheckPlaylistCoverageAsync(listener.SourceId, emptyId, secondId, actual.AccountKey, token),
            RemoteSyncFailure.NotFound);
        var detached = (await engine.GetPlaylistsAsync(listener.SourceId, token)).Remote.Single(list => list.Guid == secondId);
        Check(detached is { IsBound: false, CanPair: true, CanImport: false } &&
            await engine.PullPlaylistsAsync(listener.SourceId, [secondId], actual.AccountKey, token) == 0 &&
            await engine.PullPlaylistsAsync(peer.SourceId, [firstId], peerKey, token) == 1 &&
            listener.Writes == writes && peer.Writes == 0,
            "explicit unlink survives Pull All, identical GUIDs remain independent, and pull performs no server writes");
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
        internal string? UnavailablePlaylist { get; set; }
        internal HashSet<string> UnverifiedPlaylists { get; } = [];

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
            if (method == "getPlaylist" && id == UnavailablePlaylist) return new(System.Net.HttpStatusCode.ServiceUnavailable);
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
            if (path == "playlist/detail" && UnavailablePlaylist is { } unavailable && Query(request, "guid") == unavailable)
                return new(System.Net.HttpStatusCode.ServiceUnavailable);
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
                    "playlist/remove-track" => RemoveMember(request, data.GetProperty("guid").GetString()!, data.GetProperty("trackGUIDs")[0].GetString()!),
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
            if (UnverifiedPlaylists.Contains(id))
                return $$"""{"guid":{{Quote(id)}},"name":{{Quote(list.Name)}},"trackCount":{{list.Tracks.Count}}}""";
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
                if (detail == UnavailablePlaylist) return new(System.Net.HttpStatusCode.ServiceUnavailable);
                var list = Playlists[detail];
                string shares = list.ReadOnly ? $$"""[{"UserId":{{Quote(account)}},"CanEdit":false}]""" : "[]";
                return Json($$"""{"OpenAccess":false,"Shares":{{shares}},"ItemIds":[{{string.Join(',', list.Tracks.Select(Quote))}}]}""");
            }
            if (parts is ["Playlists", var sharedPlaylist, "Users"])
                return Playlists[sharedPlaylist].ReadOnly ? new(System.Net.HttpStatusCode.Forbidden) : Json("[]");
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

        private string RemoveMember(HttpRequestMessage request, string playlistId, string track)
        {
            RecordWrite(request);
            Check(Playlists[playlistId].Tracks.Remove(track), "expected an existing member to be removed");
            return "";
        }

        private static string Entries(IEnumerable<string> ids) => string.Join(',', ids.Select(id => $$"""{"id":{{Quote(id)}}}"""));

        private static string Quote(string value) => JsonSerializer.Serialize(value, SyncFixtureJsonContext.Default.String);

        internal sealed record Playlist(string Name, List<string> Tracks, bool ReadOnly);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class SyncFixtureJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BassPlayerIpc.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.RemoteSync;
using WinUIMusicPlayer.State;
using static Program;
using static SyncHttpFixture;

internal static class LiveRemoteSyncChecks
{
    internal static Task RunAsync(CancellationToken token) => TestDispatcher.RunAsync(async () =>
    {
        using var transport = new RemoteMediaHttp();
        using var raw = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        await RoundTripAsync(new JellyfinProvider(transport), raw, "JELLYFIN", "http://127.0.0.1:8096/", token);
        await RoundTripAsync(new NavidromeProvider(transport), raw, "NAVIDROME", "http://127.0.0.1:4533/", token);
    });

    private static async Task RoundTripAsync(IRemoteSyncProvider provider, HttpClient raw, string protocol, string url, CancellationToken token)
    {
        Uri root = new(url);
        var listener = await SignInAsync(provider, root, protocol, "PLAYBACK", token);
        var identity = await provider.ReadSyncIdentityAsync(listener, token);
        string key = identity.AccountKey;
        string prefix = "OSP phase2 " + Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("remote-sync-live-");
        SQLiteAsyncConnection? database = null;
        RemoteSyncService? sync = null;
        WebDavLibraryService? library = null;
        var cleanup = new List<(CatalogSession Session, string Key, string Guid)>();
        CatalogSession? owner = null;
        string? ownerKey = null;
        string? restoreTrack = null;
        bool restoreLoved = false;
        try
        {
            database = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, InitializeAsync, _ => { });
            var db = database;
            var dbService = new MusicDatabaseService(db);
            library = new WebDavLibraryService(dbService);
            var source = new WebDavSource { Kind = provider.Kind, Name = protocol, BaseUri = root.AbsoluteUri };
            await dbService.SaveWebDavSourceAsync(source);
            await provider.ProbeAsync(listener, token);
            List<CatalogTrack> tracks = [];
            await foreach (var track in provider.EnumerateAsync(listener, token)) tracks.Add(track);
            Check(tracks.Count >= 2, $"{protocol} live catalog must contain two songs");
            foreach (var batch in tracks.Chunk(64)) await dbService.CommitCatalogTracksAsync(source, prefix, batch, token);
            await dbService.CompleteCatalogSyncAsync(source, prefix, token);
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteTrack WHERE SourceId=?", source.Id) == tracks.Count,
                $"{protocol} scan committed all remote IDs to SQLite");
            var first = await FindMusicAsync(db, source.Id, tracks[0].Id);
            var second = await FindMusicAsync(db, source.Id, tracks[1].Id);
            string firstId = tracks[0].Id, secondId = tracks[1].Id;
            restoreLoved = (await provider.ReadFavoritesAsync(listener, token, key)).Contains(firstId);
            restoreTrack = firstId;

            library.Connect(source, provider, listener);
            var api = new RemoteSyncApi(library);
            sync = new RemoteSyncService(dbService, library, api, NullLogger<RemoteSyncService>.Instance);
            await sync.StartAsync();
            Check(sync.GetSettings(source.Id) is { FavoritesEnabled: true, PlaylistsEnabled: true, PlaybackEnabled: true, SyncMode: RemoteSyncMode.PullOnly },
                $"{protocol} defaults to pull-only sync with all switches enabled");
            await SyncAsync();
            Check(sync.GetSettings(source.Id).AccountKey == key, $"{protocol} engine enrolled the verified account");
            await sync.ConfigureAsync(source.Id, true, true, true, RemoteSyncMode.Bidirectional, token);

            await LocalFavoriteAsync(false);
            await LocalFavoriteAsync(true);
            await provider.SetFavoriteAsync(listener, key, firstId, false, token);
            await SyncAsync();
            Check(!await db.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=?", first.SongId),
                $"{protocol} remote removal cleared the local heart");
            await provider.SetFavoriteAsync(listener, key, firstId, true, token);
            await SyncAsync();
            Check(await db.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=?", first.SongId),
                $"{protocol} remote favorite imported into the local song");

            var local = new PlayList { Name = prefix + " published" };
            await db.InsertAsync(local);
            await AddLocalAsync(db, local, first);
            await sync.PublishPlaylistAsync(source.Id, local.Id, token);
            var binding = await EventuallyAsync(async () =>
            {
                var row = await db.FindWithQueryAsync<RemoteSyncPlaylistBinding>(
                    "SELECT * FROM RemoteSyncPlaylistBinding WHERE LocalId=? AND RemoteGuid<>''", local.Id);
                return row;
            }, SyncAsync, $"{protocol} publish did not bind the playlist");
            cleanup.Add((listener, key, binding.RemoteGuid));
            await EventuallyAsync(async () => (await SnapshotAsync(binding.RemoteGuid)).Entries.Count == 1 ? local : null,
                SyncAsync, $"{protocol} publish did not send the first member");

            local.Name = prefix + " renamed locally";
            await db.RunInTransactionAsync(sql =>
            {
                sql.Update(local);
                RemoteSyncStore.AdvanceRevision(sql);
            });
            await SyncAsync();
            Check((await SnapshotAsync(binding.RemoteGuid)).Playlist.Name == local.Name, $"{protocol} pushed rename");
            string remoteName = prefix + " renamed remotely";
            await provider.RenamePlaylistAsync(listener, key, binding.RemoteGuid, remoteName, token);
            await SyncAsync();
            Check((await db.FindAsync<PlayList>(local.Id)).Name == remoteName, $"{protocol} pulled rename");

            await AddLocalAsync(db, local, second);
            var both = await EventuallyAsync(async () =>
            {
                var snapshot = await SnapshotAsync(binding.RemoteGuid);
                return snapshot.Entries.Count == 2 ? snapshot : null;
            }, SyncAsync, $"{protocol} did not push the second member");
            await RemoveLocalAsync(db, local.Id, first.SongId);
            await EventuallyAsync(async () =>
            {
                var snapshot = await SnapshotAsync(binding.RemoteGuid);
                return snapshot.TrackGuids.SequenceEqual([secondId]) ? snapshot : null;
            }, SyncAsync, $"{protocol} did not delete one remote member");
            await provider.SetPlaylistTrackAsync(listener, key, binding.RemoteGuid, new(firstId, true), token);
            await SyncAsync();
            Check(await LocalMemberCountAsync(db, local.Id) == 2, $"{protocol} pulled a new remote member");
            both = await SnapshotAsync(binding.RemoteGuid);
            var remoteEntry = both.Entries.Single(entry => entry.TrackGuid == firstId);
            await provider.SetPlaylistTrackAsync(listener, key, binding.RemoteGuid,
                new(firstId, false, remoteEntry.EntryId, remoteEntry.Index, both.Playlist.UpdatedAt), token);
            await SyncAsync();
            Check(await LocalMemberCountAsync(db, local.Id) == 1, $"{protocol} pulled a remote member removal");

            await sync.DeletePlaylistPairAsync(source.Id, local.Id, binding.RemoteGuid, key, token);
            await EventuallyAsync(async () => await db.FindAsync<PlayList>(local.Id) is null ? local : null,
                SyncAsync, $"{protocol} did not delete the local side of the pair");
            Check(!(await provider.ReadPlaylistsAsync(listener, token, key)).Any(item => item.Guid == binding.RemoteGuid),
                $"{protocol} did not delete the remote side of the pair");

            string importedGuid = await CreateAsync(listener, key, " imported");
            await provider.SetPlaylistTrackAsync(listener, key, importedGuid, new(secondId, true), token);
            await sync.ImportPlaylistAsync(source.Id, importedGuid, token);
            var imported = await db.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name=?", prefix + " imported");
            var expectedOrigin = provider.Kind == RemoteSourceKind.Jellyfin ? PlaylistCreationOrigin.Jellyfin : PlaylistCreationOrigin.Navidrome;
            Check(imported is not null && imported.CreationOrigin == expectedOrigin && await LocalMemberCountAsync(db, imported.Id) == 1,
                $"{protocol} imported the cloud playlist and its member with protocol origin");

            if (provider.Kind == RemoteSourceKind.Jellyfin)
            {
                owner = await SignInAsync(provider, root, protocol, "ADMIN", token);
                ownerKey = (await provider.ReadSyncIdentityAsync(owner, token)).AccountKey;
                string sharedRead = await CreateAsync(owner, ownerKey, " read-only share");
                string sharedEdit = await CreateAsync(owner, ownerKey, " editable share");
                await ShareAsync(raw, owner, sharedRead, listener.AccountId, false, token);
                await ShareAsync(raw, owner, sharedEdit, listener.AccountId, true, token);
                var listed = await sync.GetPlaylistsAsync(source.Id, token);
                Check(listed.Remote.Single(item => item.Guid == importedGuid) is { IsOwned: true, IsEditable: true, CanDelete: true } &&
                    listed.Remote.Single(item => item.Guid == sharedRead) is { IsOwned: false, IsEditable: false, CanDelete: false, CanPair: false } &&
                    listed.Remote.Single(item => item.Guid == sharedEdit) is { IsOwned: false, IsEditable: true, CanDelete: false, CanPair: true },
                    "Jellyfin live owned, read-only and editable ACLs");
                await sync.ImportPlaylistAsync(source.Id, sharedRead, token);
                var copied = await db.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name=?", prefix + " read-only share");
                Check(copied is { CreationOrigin: PlaylistCreationOrigin.Local } &&
                    await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistBinding WHERE LocalId=?", copied.Id) == 0,
                    "Jellyfin read-only share imports as an independent copy");
                await sync.ImportPlaylistAsync(source.Id, sharedEdit, token);
                var pairing = await db.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name=?", prefix + " editable share");
                await RejectAsync(() => sync.DeletePlaylistPairAsync(source.Id, pairing.Id, sharedEdit, key, token), RemoteSyncFailure.Forbidden);
                await provider.SetPlaylistTrackAsync(listener, key, sharedEdit, new(secondId, true), token);
                string sharedRename = prefix + " renamed share";
                await provider.RenamePlaylistAsync(listener, key, sharedEdit, sharedRename, token);
                var sharedSnapshot = await SnapshotAsync(sharedEdit);
                Check(sharedSnapshot.Playlist is { CanEdit: true, CanDelete: false } && sharedSnapshot.Playlist.Name == sharedRename &&
                    sharedSnapshot.TrackGuids.SequenceEqual([secondId]), "Jellyfin rename preserves shared ACL and members");
                Console.WriteLine("PASS Jellyfin 12.4.0 live three playlist ACLs, read-only copy and shared delete gate");
            }

            await VerifyPlaybackAsync(db, dbService, sync, api, raw, listener, source, first, firstId, token);
            string version;
            if (provider.Kind == RemoteSourceKind.Jellyfin)
            {
                using var info = await GetAsync(raw, listener, "System/Info/Public", token);
                version = info.RootElement.GetProperty("Version").GetString()!;
                Check(version == "12.4.0", "Unexpected Jellyfin test-service version");
            }
            else
            {
                using var ping = await GetNavidromeAsync(raw, listener, "ping", "", token);
                version = ping.RootElement.GetProperty("subsonic-response").GetProperty("serverVersion").GetString()!;
                Check(version.Contains("0.64.2", StringComparison.Ordinal), "Unexpected Navidrome test-service version");
            }
            Console.WriteLine($"PASS {protocol} {version} live: {tracks.Count} scanned tracks, favorite round trips, playlist publish/import/rename/members/pair delete, first-progress playback readback");

            async Task LocalFavoriteAsync(bool loved)
            {
                await EditFavoriteAsync(db, first, loved);
                await SyncAsync();
                Check((await provider.ReadFavoritesAsync(listener, token, key)).Contains(firstId) == loved,
                    $"{protocol} explicit local heart did not reach the server");
            }

            async Task SyncAsync()
            {
                await sync.SyncNowAsync(source.Id, token);
                var problem = sync.GetStatus(source.Id).Problem;
                Check(problem is null, $"{protocol} sync status {problem}");
            }

            Task<RemotePlaylistSnapshot> SnapshotAsync(string guid) => provider.ReadPlaylistAsync(listener, guid, token, key);

            async Task<string> CreateAsync(CatalogSession session, string account, string suffix)
            {
                string guid = await provider.CreatePlaylistAsync(session, account, prefix + suffix, token);
                cleanup.Add((session, account, guid));
                return guid;
            }
        }
        finally
        {
            var failures = new List<Exception>();
            if (sync is not null)
                await CleanAsync(sync.StopAsync);
            if (restoreTrack is { } track)
                await CleanAsync(async () =>
                {
                    await provider.SetFavoriteAsync(listener, key, track, restoreLoved, CancellationToken.None);
                    Check((await provider.ReadFavoritesAsync(listener, CancellationToken.None, key)).Contains(track) == restoreLoved,
                        $"{protocol} cleanup did not restore the original favorite");
                });
            await CleanAsync(() => CleanPlaylistsAsync(listener, key));
            if (owner is not null && ownerKey is not null)
                await CleanAsync(() => CleanPlaylistsAsync(owner, ownerKey));
            library?.Dispose();
            if (database is not null) await CleanAsync(database.CloseAsync);
            directory.Delete(recursive: true);
            if (failures.Count != 0)
                throw new CheckException($"{protocol} cleanup failed in {failures.Count} steps ({string.Join(", ", failures.Select(e => e.GetType().Name))})");
            Console.WriteLine($"PASS {protocol} test playlists removed, favorite restored, isolated SQLite deleted");

            async Task CleanPlaylistsAsync(CatalogSession session, string account)
            {
                var playlists = await provider.ReadPlaylistsAsync(session, CancellationToken.None, account);
                var known = cleanup.Where(item => item.Key == account).Select(item => item.Guid).ToHashSet();
                foreach (var item in playlists)
                {
                    if (!item.Owned || !known.Contains(item.Guid) && !item.Name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    await CleanAsync(async () =>
                    {
                        var snapshot = await provider.ReadPlaylistAsync(session, item.Guid, CancellationToken.None, account);
                        await provider.DeletePlaylistAsync(session, account, item.Guid, snapshot.GetDeleteFingerprint(), CancellationToken.None);
                    });
                }
                playlists = await provider.ReadPlaylistsAsync(session, CancellationToken.None, account);
                Check(!playlists.Any(item => item.Owned && (known.Contains(item.Guid) || item.Name.StartsWith(prefix, StringComparison.Ordinal))),
                    $"{protocol} cleanup left a test playlist");
            }

            async Task CleanAsync(Func<Task> action)
            {
                try { await action(); }
                catch (Exception error) { failures.Add(error); }
            }
        }
    }

    private static async Task VerifyPlaybackAsync(SQLiteAsyncConnection db, MusicDatabaseService database, RemoteSyncService sync,
        IRemoteSyncApi api, HttpClient raw, CatalogSession session, WebDavSource source, Music music, string id, CancellationToken token)
    {
        var before = await ReadPlaybackAsync(raw, session, source.Kind, id, token);
        var state = new AppState();
        var coordinator = new PlaybackCoordinator();
        var ipc = new IpcService();
        var dispatcher = new DispatcherQueue();
        var bridge = new RemotePlaybackBridge(state, coordinator, new(), ipc, sync, database, api, NullLogger<RemotePlaybackBridge>.Instance);
        bridge.Start(dispatcher);
        try
        {
            state.Playback.CurrentPlayingMusic = music;
            state.Playback.IsPlaying = true;
            long tick = Stopwatch.Frequency;
            var baseline = new ProgressSnapshot(1, 0, 0, 10_000, tick, true, PlaybackId: 1);
            ipc.Snapshot = baseline;
            coordinator.Confirm(music, baseline);
            Check((await ReadPlaybackAsync(raw, session, source.Kind, id, token)).Count == before.Count,
                "Starting playback must leave the remote play count unchanged before rendering");
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox") == 0,
                "Starting playback must leave the durable outbox empty before rendering");

            var delivered = await EventuallyAsync<RemotePlaybackEvent>(async () => await db.FindWithQueryAsync<RemotePlaybackEvent>(
                "SELECT * FROM RemoteSyncPlaybackOutbox WHERE SourceId=? AND Delivery=?", source.Id, RemotePlaybackDelivery.Reported),
                async () => { Advance(1); await Task.Delay(100, token); },
                "Playback worker did not acknowledge the first-progress report", attempts: 100);
            var after = await ReadPlaybackAsync(raw, session, source.Kind, id, token);
            Check(after.Count == before.Count + 1 && after.PlayedAt == delivered.OccurredAt &&
                delivered.PlayedMs == 1000 && delivered.TrackGuid == id,
                $"{source.Kind} remote count or precise play timestamp did not match one first-progress submission");

            void Advance(int seconds)
            {
                ipc.Snapshot = baseline with { CurrentMs = seconds * 1000, Timestamp = (seconds + 1) * tick };
                dispatcher.Timer.Advance();
            }
        }
        finally { await bridge.StopAsync(); }
    }

    internal static async Task InitializeAsync(SQLiteAsyncConnection db, bool upgrading)
    {
        await db.CreateTableAsync<Music>();
        await db.CreateTableAsync<SongRecord>();
        await db.CreateTableAsync<PlayList>();
        await db.CreateTableAsync<PlayListMusic>();
        await MusicDatabaseService.EnsureRemoteCatalogSchemaAsync(db, upgrading);
        await RemoteSyncStore.InitializeAsync(db, upgrading);
    }

    internal static Task<Music> FindMusicAsync(SQLiteAsyncConnection db, int source, string id) =>
        db.FindWithQueryAsync<Music>("SELECT m.* FROM Music m JOIN RemoteTrack r ON r.MusicId=m.Id WHERE r.SourceId=? AND r.Href=?", source, id);

    internal static Task AddLocalAsync(SQLiteAsyncConnection db, PlayList list, Music music) => db.RunInTransactionAsync(sql =>
    {
        sql.Insert(new PlayListMusic { PlayListId = list.Id, MusicId = music.Id, SongId = music.SongId, Order = music.Id });
        RemoteSyncStore.AdvanceRevision(sql);
    });

    internal static Task RemoveLocalAsync(SQLiteAsyncConnection db, int listId, int songId) => db.RunInTransactionAsync(sql =>
    {
        var member = sql.FindWithQuery<PlayListMusic>("SELECT * FROM PlayListMusic WHERE PlayListId=? AND SongId=?", listId, songId);
        if (member is null) throw new CheckException("missing local member");
        RemoteSyncStore.RecordPlaylistRemoval(sql, listId, member.Id);
        sql.Delete(member);
        RemoteSyncStore.AdvanceRevision(sql);
    });

    internal static Task<int> LocalMemberCountAsync(SQLiteAsyncConnection db, int list) =>
        db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", list);

    internal static Task EditFavoriteAsync(SQLiteAsyncConnection db, Music music, bool loved) => db.RunInTransactionAsync(sql =>
    {
        sql.Execute("UPDATE Song SET IsFavorite=? WHERE Id=?", loved, music.SongId);
        sql.Execute("UPDATE Music SET IsFavorite=? WHERE SongId=?", loved, music.SongId);
        RemoteSyncStore.RecordFavoriteEdit(sql, music.Id, loved);
    });

    internal static async Task<T> EventuallyAsync<T>(Func<Task<T?>> read, Func<Task> advance, string failure, int attempts = 8)
        where T : class
    {
        for (int i = 0; i < attempts; i++)
        {
            await advance();
            if (await read() is { } value) return value;
        }
        throw new CheckException(failure);
    }

    private static Task<CatalogSession> SignInAsync(IRemoteMediaProvider provider, Uri root, string kind, string role, CancellationToken token) =>
        provider.AuthenticateAsync(root, Environment.GetEnvironmentVariable($"OSP_SYNC_{kind}_{role}_USER") ??
            throw new CheckException("Live regression requires TestService credentials"),
            Environment.GetEnvironmentVariable($"OSP_SYNC_{kind}_{role}_PASSWORD") ?? "", token);

    private static async Task ShareAsync(HttpClient raw, CatalogSession owner, string playlist, string user, bool canEdit, CancellationToken token)
    {
        using var request = JellyfinProviderRequest(owner, $"Playlists/{playlist}", HttpMethod.Post);
        request.Content = new StringContent($$"""{"IsPublic":false,"Users":[{"UserId":"{{user}}","CanEdit":{{(canEdit ? "true" : "false")}}}]}""",
            Encoding.UTF8, "application/json");
        using var response = await raw.SendAsync(request, token);
        Check(response.IsSuccessStatusCode, "Jellyfin test share setup was rejected");
    }

    private static HttpRequestMessage JellyfinProviderRequest(CatalogSession session, string relative, HttpMethod method)
    {
        var request = new HttpRequestMessage(method, new Uri(session.Root, relative));
        request.Headers.TryAddWithoutValidation("Authorization", session.Authorization);
        return request;
    }

    private static async Task<JsonDocument> GetAsync(HttpClient raw, CatalogSession session, string relative, CancellationToken token)
    {
        using var request = JellyfinProviderRequest(session, relative, HttpMethod.Get);
        using var response = await raw.SendAsync(request, token);
        return JsonDocument.Parse(await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(token));
    }

    private static Task<JsonDocument> GetNavidromeAsync(HttpClient raw, CatalogSession session, string method, string query, CancellationToken token)
    {
        string salt = Guid.NewGuid().ToString("N");
        byte[] bytes = Encoding.UTF8.GetBytes(session.Secret + salt);
        string hash;
        try { hash = Convert.ToHexStringLower(MD5.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return GetAsync(raw, session, $"rest/{method}.view?v=1.16.1&f=json&c=OSPPhase2&u={CatalogJson.Escape(session.UserName)}&t={hash}&s={salt}{query}", token);
    }

    private static async Task<(int Count, long PlayedAt)> ReadPlaybackAsync(HttpClient raw, CatalogSession session,
        RemoteSourceKind kind, string id, CancellationToken token)
    {
        if (kind == RemoteSourceKind.Jellyfin)
        {
            using var json = await GetAsync(raw, session, $"Items/{id}?userId={session.AccountId}&enableUserData=true", token);
            var data = json.RootElement.Property("UserData");
            return (data.Int("PlayCount"), RemoteSyncHttp.Timestamp(data.Text("LastPlayedDate")));
        }
        using var song = await GetNavidromeAsync(raw, session, "getSong", "&id=" + CatalogJson.Escape(id), token);
        var track = song.RootElement.Property("subsonic-response").Property("song");
        Check(track.Text("id") == id, "Navidrome getSong state readback failed");
        return (track.Int("playCount"), RemoteSyncHttp.Timestamp(track.Text("played")));
    }
}

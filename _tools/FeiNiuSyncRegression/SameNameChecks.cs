using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;

internal static class SameNameChecks
{
    internal static async Task RunAsync(SQLiteAsyncConnection database, RemoteSyncService service, RemoteFixture api)
    {
        var unique = new PlayList { Name = "pair exact" };
        await database.InsertAsync(unique);
        await database.InsertAsync(new PlayListMusic { PlayListId = unique.Id, MusicId = 14, SongId = 2, Order = 1 });
        api.Playlists.Add("name-unique", new(new("name-unique", unique.Name, true, true), [new("cloud-loved")]));

        foreach (string title in new[] { "case mismatch", "has-space ", "local duplicates", "local duplicates", "remote duplicates", "read only", "local only" })
            await database.InsertAsync(new PlayList { Name = title });

        Add("name-case", "CASE MISMATCH");
        Add("name-space", "has-space");
        Add("name-local-duplicate", "local duplicates");
        Add("name-remote-duplicate-1", "remote duplicates");
        Add("name-remote-duplicate-2", "remote duplicates");
        Add("name-cloud-only", "cloud only");
        api.Playlists.Add("name-read-only", new(new("name-read-only", "read only", true, false, WriteDenied: true), []));
        int writes = api.TrackWriteCalls;
        int lists = api.PlaylistListReads;
        int details = api.PlaylistDetailReads;

        var result = await service.SyncSameNamePlaylistsAsync(1);
        Check(result is { Paired: 1, NeedsChoice: 2 } && result.Skipped >= 1, "only exact writable one-to-one group binds");
        Check(api.PlaylistListReads == lists + 1 && api.PlaylistDetailReads >= details + 2,
            "the batch lists once and reads a fresh snapshot before writing a matched playlist");
        Check(api.TrackWriteCalls == writes + 1 &&
            api.Playlists["name-unique"].TrackGuids.ToHashSet().SetEquals(["cloud-loved", "arrived-later"]),
            "the same-name command exports the eligible member before returning");
        var issues = (await service.GetIssuesAsync(1)).Where(issue => issue.Kind == "SameName").ToArray();
        Check(issues.Select(issue => issue.Title).ToHashSet().SetEquals(["local duplicates", "remote duplicates"]),
            "ambiguous exact pairs are persisted for manual choice");

        var repeat = await service.SyncSameNamePlaylistsAsync(1);
        Check(repeat.Paired == 0 && repeat.AlreadyPaired > 0 && repeat.NeedsChoice == 2, "repeat preserves existing bindings and pending choices");
        Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistBinding WHERE LocalId=? AND RemoteGuid='name-unique'",
            unique.Id) == 1, "single active binding");
        await service.SyncNowAsync(1);
        await service.SyncNowAsync(1);
        Check(api.Playlists["name-unique"].TrackGuids.ToHashSet().SetEquals(["cloud-loved", "arrived-later"]),
            "bound worker reconciles first members by union");
        Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", unique.Id) == 2,
            "remote-only initial member joins local playlist");
        await service.DetachPlaylistAsync(1, unique.Id, false);
        var detached = await service.SyncSameNamePlaylistsAsync(1);
        Check(detached.Paired == 0 && await database.ExecuteScalarAsync<bool>("SELECT Detached FROM RemoteSyncPlaylistBinding WHERE LocalId=?",
            unique.Id), "detached binding is never implicitly revived");

        var manual = await database.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name='remote duplicates'");
        await service.BindPlaylistAsync(1, manual.Id, "name-remote-duplicate-2", manual.Name);
        var afterChoice = await service.SyncSameNamePlaylistsAsync(1);
        Check(afterChoice.NeedsChoice == 1 && !(await service.GetIssuesAsync(1)).Any(issue => issue.Kind == "SameName" &&
            issue.Title == "remote duplicates"), "manual choice consumes resolved outstanding group");
        var withoutAcl = new PlayList { Name = "ordinary list no ACL" };
        await database.InsertAsync(withoutAcl);
        await database.InsertAsync(new PlayListMusic { PlayListId = withoutAcl.Id, MusicId = 14, SongId = 2, Order = 1 });
        api.Playlists.Add("name-ordinary", new(new("name-ordinary", withoutAcl.Name, false, false), [new("cloud-loved")]));
        var unverified = await service.SyncSameNamePlaylistsAsync(1);
        Check(unverified is { Paired: 1, AwaitingPermission: 1 }, "list of GUID/name still establishes a limited pair");
        Check(api.UnverifiedWriteCalls == 0, "user action only stages permission");
        await service.SyncNowAsync(1);
        await service.SyncNowAsync(1);
        var permission = await database.ExecuteScalarAsync<int>("SELECT AddPermission FROM RemoteSyncPlaylistBinding WHERE LocalId=?", withoutAcl.Id);
        Check(permission == (int)RemoteSyncPlaylistAddPermission.Confirmed && api.UnverifiedWriteCalls == 1,
            "one actual eligible addition, confirmed by response and readback, earns add-only evidence");
        Check(api.Playlists["name-ordinary"].TrackGuids.ToHashSet().SetEquals(["cloud-loved", "arrived-later"]) &&
            await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", withoutAcl.Id) == 2,
            "limited pair pulls the known remote member and adds the actual local member");
        var noEligible = new PlayList { Name = "ordinary no eligible members" };
        await database.InsertAsync(noEligible);
        api.Playlists.Add("name-no-eligible", new(new("name-no-eligible", noEligible.Name, false, false), []));
        await service.SyncSameNamePlaylistsAsync(1);
        await service.SyncNowAsync(1);
        Check(api.UnverifiedWriteCalls == 1 && api.Playlists["name-no-eligible"].Entries.Count == 0,
            "no test tracks or permission probes are sent for a playlist with no eligible addition");
        var uncertain = new PlayList { Name = "ordinary uncertain" };
        await database.InsertAsync(uncertain);
        await database.InsertAsync(new PlayListMusic { PlayListId = uncertain.Id, MusicId = 14, SongId = 2, Order = 1 });
        api.Playlists.Add("name-uncertain", new(new("name-uncertain", uncertain.Name, false, false), []));
        api.AmbiguousVerificationTarget = "name-uncertain";
        await service.SyncSameNamePlaylistsAsync(1);
        await service.SyncNowAsync(1);
        await service.SyncNowAsync(1);
        await service.SyncSameNamePlaylistsAsync(1);
        await service.SyncNowAsync(1);
        Check(api.UnverifiedWriteCalls == 2 && api.Playlists["name-uncertain"].Entries.Count == 0,
            "unverified outcome is never replayed by poll or pair action");

        var staged = new PlayList { Name = "staged before matching remote" };
        await database.InsertAsync(staged);
        await service.PublishPlaylistAsync(1, staged.Id);
        Add("staged-peer", staged.Name);
        int previousCreations = api.CreateCalls;
        await service.SyncNowAsync(1);
        Check(api.CreateCalls == previousCreations, "a newly visible remote match takes precedence over an unsent create");
        var pairedStaged = await service.SyncSameNamePlaylistsAsync(1);
        Check(pairedStaged.Paired == 1 && await database.ExecuteScalarAsync<string>(
            "SELECT RemoteGuid FROM RemoteSyncPlaylistBinding WHERE LocalId=?", staged.Id) == "staged-peer",
            "an unsent create may be paired by the explicit same-name action");
        string account = service.GetSettings(1).AccountKey;
        await RejectDetachAsync("old-pair", account, RemoteSyncFailure.NotFound);
        await RejectDetachAsync("staged-peer", "old-account", RemoteSyncFailure.AccountChanged);
        await service.DetachPlaylistPairAsync(1, staged.Id, "staged-peer", account);
        Check(api.Playlists.ContainsKey("staged-peer") && await database.ExecuteScalarAsync<bool>(
            "SELECT Detached FROM RemoteSyncPlaylistBinding WHERE LocalId=?", staged.Id),
            "unlinking a confirmed pair detaches locally and preserves the remote playlist");
        await CheckImportedPlaylistsAsync(database, service, api);
        Console.WriteLine("PASS FeiNiu same-name playlists: precise names, ACL, ambiguity, immediate union and verified add-only fallback");

        async Task RejectDetachAsync(string remoteGuid, string accountKey, RemoteSyncFailure failure)
        {
            try { await service.DetachPlaylistPairAsync(1, staged.Id, remoteGuid, accountKey); }
            catch (RemoteSyncException error) when (error.Failure == failure) { return; }
            throw new InvalidOperationException("Unexpectedly unlinked a stale pair");
        }

        void Add(string guid, string title) => api.Playlists.Add(guid, new RemotePlaylistSnapshot(new(guid, title, true, true), []));
    }

    private static async Task CheckImportedPlaylistsAsync(SQLiteAsyncConnection db, RemoteSyncService service, RemoteFixture api)
    {
        var unique = await AddLocalAsync("M3U8 exact");
        await db.InsertAsync(new PlayListMusic { PlayListId = unique.Id, MusicId = 14, SongId = 2, RequestedMusicId = 14, Order = 1 });
        AddRemote("m3u8-exact", unique.Name);
        var localDuplicate = await AddLocalAsync("M3U8 duplicate locally");
        await db.InsertAsync(new PlayList { Name = localDuplicate.Name });
        AddRemote("m3u8-manual-collision", localDuplicate.Name);
        var remoteDuplicate = await AddLocalAsync("M3U8 duplicate remotely");
        AddRemote("m3u8-cloud-1", remoteDuplicate.Name);
        AddRemote("m3u8-cloud-2", remoteDuplicate.Name);
        var readOnly = await AddLocalAsync("M3U8 denied");
        AddRemote("m3u8-denied", readOnly.Name, editable: false, denied: true);
        var unverifiable = await AddLocalAsync("M3U8 no write evidence");
        AddRemote("m3u8-no-evidence", unverifiable.Name, editable: false);
        var occupied = await AddLocalAsync("M3U8 occupied");
        var incumbent = new PlayList { Name = "M3U8 different incumbent name" };
        await db.InsertAsync(incumbent);
        AddRemote("m3u8-occupied", occupied.Name);
        await service.BindPlaylistAsync(1, incumbent.Id, "m3u8-occupied", incumbent.Name);
        var alreadyBound = await AddLocalAsync("M3U8 already bound");
        AddRemote("m3u8-existing-peer", alreadyBound.Name + " manual peer");
        AddRemote("m3u8-replacement", alreadyBound.Name);
        await service.BindPlaylistAsync(1, alreadyBound.Id, "m3u8-existing-peer", alreadyBound.Name + " manual peer");
        await db.ExecuteAsync("UPDATE PlayList SET Name=? WHERE Id=?", alreadyBound.Name, alreadyBound.Id);

        int creations = api.CreateCalls;
        await service.SyncNowAsync(1);
        Check(await GuidAsync(unique) is null && api.CreateCalls == creations,
            "background sync does not pair or auto-create the M3U8 playlist");
        int additions = api.UnverifiedWriteCalls;
        var result = await service.SyncSameNamePlaylistsAsync(1);
        Check(result.Paired == 1 && await GuidAsync(unique) == "m3u8-exact" &&
            api.Playlists["m3u8-exact"].TrackGuids.Contains("arrived-later"),
            "explicit same-name sync pairs the sole writable M3U8 match and reconciles its eligible fixed version");
        foreach (var playlist in new[] { localDuplicate, remoteDuplicate, readOnly, unverifiable, occupied })
            Check(await GuidAsync(playlist) is null, $"unsafe same-name match remains unbound: {playlist.Name}");
        Check(await GuidAsync(alreadyBound) == "m3u8-existing-peer" && await GuidAsync(incumbent) == "m3u8-occupied" &&
            api.UnverifiedWriteCalls == additions, "existing/occupied bindings survive and imported rows never probe write permission");
        Check((await service.SyncSameNamePlaylistsAsync(1)).Paired == 0,
            "explicit same-name M3U8 pairing is idempotent");

        async Task<PlayList> AddLocalAsync(string name)
        {
            var playlist = new PlayList { Name = name, CreationOrigin = PlaylistCreationOrigin.M3u8 };
            await db.InsertAsync(playlist);
            return playlist;
        }

        Task<string?> GuidAsync(PlayList playlist) => db.ExecuteScalarAsync<string?>(
            "SELECT RemoteGuid FROM RemoteSyncPlaylistBinding WHERE LocalId=? AND Detached=0", playlist.Id);

        void AddRemote(string guid, string name, bool editable = true, bool denied = false) =>
            api.Playlists.Add(guid, new(new(guid, name, editable, editable, WriteDenied: denied), []));
    }

    private static void Check(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException(text);
    }
}

using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSync;
using WinUIMusicPlayer.Services.RemoteSources;

internal static class PlaybackChecks
{
    internal static async Task RunAsync(SQLiteAsyncConnection database, RemoteSyncService service)
    {
        const int sourceId = 1;
        var before = service.GetSettings(sourceId);
        const long now = 1_700_000_000_123;
        RemotePlaybackEvent Play(string id, RemoteSyncSettings settings, int musicId = 1, string track = "shared", long enqueuedAt = now) =>
            new()
            {
                EventId = id, RunId = "current-process", SourceId = settings.SourceId, AccountKey = settings.AccountKey,
                ConfigurationRevision = settings.PlaybackRevision, MusicId = musicId, TrackGuid = track,
                OccurredAt = now - 2000, EnqueuedAt = enqueuedAt
            };

        Check(!await RemotePlaybackStore.EnqueueAsync(database, Play("disabled", before), default), "disabled playback cannot enqueue");
        await service.ConfigureAsync(before.SourceId, before.FavoritesEnabled, before.PlaylistsEnabled, true);
        var enabled = service.GetSettings(sourceId);
        Check(!await RemotePlaybackStore.EnqueueAsync(database, Play("stale-config", before), default), "old configuration cannot enqueue");
        Check(!await RemotePlaybackStore.EnqueueAsync(database, Play("switched-account", enabled with { AccountKey = "different" }), default),
            "event cannot cross account binding");
        var example = Play("qualified", enabled);
        Check(await RemotePlaybackStore.EnqueueAsync(database, example, default), "qualified event persisted");
        Check(!await RemotePlaybackStore.EnqueueAsync(database, example, default), "same occurrence may enqueue only once");
        Check(await RemotePlaybackStore.EnqueueAsync(database, Play("past-window", enabled, enqueuedAt: now - 45001), default), "test stale event persisted");
        Check(await RemotePlaybackStore.EnqueueAsync(database, Play("wrong-source", enabled, 2, "not-feiniu", now - 1), default), "test ineligible event persisted");

        var claimed = await RemotePlaybackStore.ClaimAsync(database, enabled, "current-process", now, default);
        Check(claimed?.EventId == "qualified" && claimed.OccurredAt == now - 2000, "claim retains original playback time and valid same-group GUID");
        Check(await Delivery("past-window") == RemotePlaybackDelivery.Unsent, "elapsed live report is preserved without delayed upload");
        Check(await Delivery("wrong-source") == RemotePlaybackDelivery.Unsent, "ordinary WebDAV cannot qualify at dispatch");

        Check(await RemotePlaybackStore.EnqueueAsync(database, Play("ready-when-exiting", enabled), default), "next queued occurrence persisted");
        Check(await RemotePlaybackStore.ClaimAsync(database, enabled, "restart", now + 1, default) is null,
            "restart never automatically replays ambiguous or historical events");
        Check(await Delivery("qualified") == RemotePlaybackDelivery.Uncertain, "interrupted send retains uncertain result");
        Check(await Delivery("ready-when-exiting") == RemotePlaybackDelivery.Unsent, "previous process's queued event stays unsent");

        var fresh = Play("fresh", enabled);
        fresh.RunId = "restart";
        Check(await RemotePlaybackStore.EnqueueAsync(database, fresh, default) &&
            (await RemotePlaybackStore.ClaimAsync(database, enabled, "restart", now + 1, default))?.EventId == "fresh", "post-restart playback may report");
        await RemotePlaybackStore.FinishAsync(database, fresh.EventId, RemotePlaybackDelivery.Reported);
        Check(await Delivery("fresh") == RemotePlaybackDelivery.Reported, "acknowledgement durably settles the send");

        await service.ConfigureAsync(before.SourceId, false, false, true);
        var playbackOnly = service.GetSettings(sourceId);
        await database.ExecuteAsync("UPDATE Music SET Extension='flac',SampleRate=44100,BitDepth=16 WHERE Id=11");
        await database.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Title) VALUES(15,1,1,'second FeiNiu version')");
        await database.InsertAsync(new RemoteTrack { MusicId = 15, SourceId = 1, Href = "second-version" });
        var automatic = await RemotePlaybackStore.ResolveTargetsAsync(database, [playbackOnly], 0, 1, default);
        Check(automatic.Single().TrackGuid == "shared" &&
            await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncOperation WHERE Kind='TrackChoice' AND LocalId=1") == 0,
            "local playback resolves the lossless candidate automatically when only playback is enabled");
        await service.ChooseTrackAsync(sourceId, 1, "second-version");
        Check(await RemoteTrackEligibility.ResolveMusicAsync(database, 1, 1, true, default) == "second-version" &&
            await RemoteTrackEligibility.ResolveMusicAsync(database, 1, 11, true, default) == "shared",
            "the saved choice overrides the automatic target while actual remote playback retains its version");
        Check(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaybackOutbox WHERE TrackGuid='second-version'") == 0,
            "choosing a version does not queue a playback event");
        await database.ExecuteAsync("UPDATE RemoteTrack SET Missing=1 WHERE MusicId=15");
        var fallback = await RemotePlaybackStore.ResolveTargetsAsync(database, [playbackOnly], 0, 1, default);
        Check(fallback.Single().TrackGuid == "shared", "a missing saved version falls back to an eligible version");
        await database.ExecuteAsync("UPDATE RemoteTrack SET Missing=0 WHERE MusicId=15");

        var alias = playbackOnly with { SourceId = 31, Revision = 1 };
        var secondAccount = playbackOnly with { SourceId = 32, Revision = 1, AccountKey = new RemoteAccountIdentity(RemoteSourceKind.FeiNiu, "another-server", "other-user").AccountKey };
        var noVersion = playbackOnly with { SourceId = 33, Revision = 1, AccountKey = new RemoteAccountIdentity(RemoteSourceKind.FeiNiu, "another-server", "unrelated-user").AccountKey };
        await AddRouteAsync(alias, 131, 1, "alias-version");
        await AddRouteAsync(secondAccount, 132, 1, "second-account-version");
        await AddRouteAsync(noVersion, 133, 2, "other-song");
        RemoteSyncSettings[] connections = [secondAccount, playbackOnly, noVersion, alias];
        var fromAlias = await RemotePlaybackStore.ResolveTargetsAsync(database, connections, 31, 131, default);
        Check(fromAlias.Select(target => (target.Settings.SourceId, target.TrackGuid)).SequenceEqual([
            (31, "alias-version"), (32, "second-account-version")]),
            "actively played source takes priority among aliases, while other accounts use their own eligible GUID");
        var fromLocal = await RemotePlaybackStore.ResolveTargetsAsync(database, connections, 0, 1, default);
        Check(fromLocal.Select(target => (target.Settings.SourceId, target.TrackGuid)).SequenceEqual([
            (1, "second-version"), (32, "second-account-version")]),
            "a local play resolves one target for each eligible verified account");
        await database.ExecuteAsync("UPDATE Music SET Extension='flac',SampleRate=96000,BitDepth=24 WHERE Id=131");
        await database.ExecuteAsync("DELETE FROM RemoteSyncTrackSelection WHERE AccountKey=? AND SongId=1", RemoteSyncStore.Scope(playbackOnly));
        var fromBestAlias = await RemotePlaybackStore.ResolveTargetsAsync(database, connections, 0, 1, default);
        Check(fromBestAlias.Select(target => (target.Settings.SourceId, target.TrackGuid)).SequenceEqual([
            (31, "alias-version"), (32, "second-account-version")]),
            "without a saved preference a local play selects the best eligible version across aliases");
        await service.ChooseTrackAsync(sourceId, 1, "second-version");

        string occurrence = "multi-account-play";
        var aliasEvent = Play(RemotePlaybackStore.EventKey(occurrence, alias.AccountKey), alias, 131, "alias-version");
        var distinctEvent = Play(RemotePlaybackStore.EventKey(occurrence, secondAccount.AccountKey), secondAccount, 131, "second-account-version");
        Check(await RemotePlaybackStore.EnqueueAsync(database, aliasEvent, default) &&
            !await RemotePlaybackStore.EnqueueAsync(database, Play(aliasEvent.EventId, playbackOnly, 131, "second-version"), default) &&
            await RemotePlaybackStore.EnqueueAsync(database, distinctEvent, default),
            "one occurrence is durable once per account even when it is offered by more than one connection");
        Check(await RemotePlaybackStore.ClaimAsync(database, playbackOnly, "current-process", now, default) is null,
            "alias on the same account cannot claim the chosen connection's event");
        var distinctClaim = await RemotePlaybackStore.ClaimAsync(database, secondAccount, "current-process", now, default);
        Check(distinctClaim is { SourceId: 32, TrackGuid: "second-account-version" }, "other account claims its own GUID and route");
        await RemotePlaybackStore.FinishAsync(database, distinctEvent.EventId, RemotePlaybackDelivery.Reported);
        await database.ExecuteAsync("UPDATE RemoteSyncSource SET PlaybackEnabled=0,Revision=Revision+1 WHERE SourceId=31");
        Check(await RemotePlaybackStore.ClaimAsync(database, alias, "current-process", now, default) is null,
            "disabled connection cannot claim an event using its old settings");
        await database.ExecuteAsync("DELETE FROM RemoteSyncSource WHERE SourceId BETWEEN 31 AND 33");
        await database.ExecuteAsync("DELETE FROM RemoteTrack WHERE SourceId BETWEEN 31 AND 33");
        await database.ExecuteAsync("DELETE FROM Music WHERE SourceId BETWEEN 31 AND 33");
        await database.ExecuteAsync("DELETE FROM WebDavSource WHERE Id BETWEEN 31 AND 33");
        await service.ConfigureAsync(before.SourceId, before.FavoritesEnabled, before.PlaylistsEnabled, before.PlaybackEnabled, before.SyncMode);
        Console.WriteLine("PASS FeiNiu playback outbox: multi-account targets, aliases, eligibility, account fences, timestamps and crash recovery");

        Task<RemotePlaybackDelivery> Delivery(string id) => database.ExecuteScalarAsync<RemotePlaybackDelivery>(
            "SELECT Delivery FROM RemoteSyncPlaybackOutbox WHERE EventId=?", id);

        async Task AddRouteAsync(RemoteSyncSettings settings, int musicId, int songId, string guid)
        {
            await database.ExecuteAsync("INSERT INTO WebDavSource(Id,Kind,Enabled) VALUES(?,?,1)", settings.SourceId, RemoteSourceKind.FeiNiu);
            await database.ExecuteAsync("""
                INSERT INTO RemoteSyncSource(SourceId,AccountKey,PlaybackEnabled,Revision,PlaybackRevision) VALUES(?,?,1,?,?)
                """, settings.SourceId, settings.AccountKey, settings.Revision, settings.PlaybackRevision);
            await database.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Title) VALUES(?,?,?,?)", musicId, songId, settings.SourceId, guid);
            await database.InsertAsync(new RemoteTrack { MusicId = musicId, SourceId = settings.SourceId, Href = guid });
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}

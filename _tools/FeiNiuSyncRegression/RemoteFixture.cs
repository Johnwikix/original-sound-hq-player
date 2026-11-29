using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

internal sealed class RemoteFixture : IFeiNiuSyncApi
{
    internal FeiNiuIdentity Identity { get; set; } = new("server", "user");
    internal HashSet<string> Favorites { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, FeiNiuPlaylistSnapshot> Playlists { get; } = new(StringComparer.Ordinal);
    internal int PlaylistListReads { get; private set; }
    internal int PlaylistDetailReads { get; private set; }
    internal int CreateCalls { get; private set; }
    internal int RemoveCalls { get; private set; }
    internal int FavoriteWrites { get; private set; }
    internal int FavoriteReads { get; private set; }
    internal int TrackWriteCalls { get; private set; }
    internal int UnverifiedWriteCalls { get; private set; }
    internal string? AmbiguousVerificationTarget { get; set; }
    internal bool LoseCreateResponse { get; set; }
    internal bool LoseTrackResponseWithStaleRead { get; set; }
    internal bool AlternateFavorites { get; set; }
    internal string? MissingFavoriteTarget { get; set; }
    internal Func<Task>? AfterTrackWrite { get; set; }
    internal Func<CancellationToken, Task>? BeforeFavoritesRead { get; set; }
    private int _favoriteReads;

    public Task<FeiNiuIdentity> GetIdentityAsync(WebDavSource source, CancellationToken token) => Task.FromResult(Identity);
    public async Task<IReadOnlySet<string>> GetFavoritesAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null)
    {
        Require(expectedAccountKey);
        FavoriteReads++;
        if (BeforeFavoritesRead is { } beforeRead)
        {
            BeforeFavoritesRead = null;
            await beforeRead(token);
        }
        var result = Favorites.ToHashSet(StringComparer.Ordinal);
        if (AlternateFavorites && ++_favoriteReads % 2 == 0) result.Add("unstable");
        return result;
    }

    public Task SetFavoriteAsync(WebDavSource source, string expectedAccountKey, string guid, bool favorite, CancellationToken token)
    {
        Require(expectedAccountKey);
        if (string.Equals(guid, MissingFavoriteTarget, StringComparison.Ordinal))
            throw new FeiNiuSyncException(FeiNiuSyncFailure.NotFound);
        if (favorite) Favorites.Add(guid);
        else Favorites.Remove(guid);
        FavoriteWrites++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FeiNiuPlaylist>> GetPlaylistsAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null)
    {
        Require(expectedAccountKey);
        PlaylistListReads++;
        return Task.FromResult<IReadOnlyList<FeiNiuPlaylist>>(Playlists.Values.Select(item => item.Playlist).ToArray());
    }

    public Task<FeiNiuPlaylistSnapshot> GetPlaylistAsync(WebDavSource source, string guid, CancellationToken token, string? expectedAccountKey = null)
    {
        Require(expectedAccountKey);
        PlaylistDetailReads++;
        if (!Playlists.TryGetValue(guid, out var snapshot)) throw new FeiNiuSyncException(FeiNiuSyncFailure.NotFound);
        return Task.FromResult(snapshot);
    }

    public Task<string> CreatePlaylistAsync(WebDavSource source, string expectedAccountKey, string name, CancellationToken token)
    {
        Require(expectedAccountKey);
        string id = "created-" + ++CreateCalls;
        Playlists.Add(id, new(new(id, name, true, true), []));
        if (LoseCreateResponse) throw new FeiNiuSyncException(FeiNiuSyncFailure.UnknownWriteOutcome);
        return Task.FromResult(id);
    }

    public Task RenamePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, string name,
        CancellationToken token, bool provenCreatedByAccount = false)
    {
        Require(expectedAccountKey);
        var snapshot = Playlists[guid];
        Playlists[guid] = snapshot with { Playlist = snapshot.Playlist with { Name = name } };
        return Task.CompletedTask;
    }

    public async Task SetPlaylistTrackAsync(WebDavSource source, string expectedAccountKey, string playlistGuid, string trackGuid,
        bool included, CancellationToken token, bool provenCreatedByAccount = false, bool allowUnverifiedAdd = false)
    {
        Require(expectedAccountKey);
        TrackWriteCalls++;
        if (allowUnverifiedAdd)
        {
            if (!included) throw new InvalidOperationException("unverified operation cannot remove");
            UnverifiedWriteCalls++;
            if (AmbiguousVerificationTarget == playlistGuid)
                throw new FeiNiuSyncException(FeiNiuSyncFailure.UnknownWriteOutcome);
        }
        if (LoseTrackResponseWithStaleRead)
        {
            LoseTrackResponseWithStaleRead = false;
            throw new FeiNiuSyncException(FeiNiuSyncFailure.UnknownWriteOutcome);
        }
        var snapshot = Playlists[playlistGuid];
        var tracks = snapshot.TrackGuids.ToList();
        if (included)
        {
            if (!tracks.Contains(trackGuid)) tracks.Add(trackGuid);
        }
        else
        {
            tracks.RemoveAll(id => id == trackGuid);
            RemoveCalls++;
        }
        Playlists[playlistGuid] = snapshot with { TrackGuids = tracks };
        if (AfterTrackWrite is { } callback)
        {
            AfterTrackWrite = null;
            await callback();
        }
    }

    public Task DeletePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, CancellationToken token,
        bool provenCreatedByAccount = false)
    {
        Require(expectedAccountKey);
        Playlists.Remove(guid);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FeiNiuPlayHistoryEntry>> GetPlayHistoryAsync(WebDavSource source, CancellationToken token,
        string? expectedAccountKey = null) => Task.FromResult<IReadOnlyList<FeiNiuPlayHistoryEntry>>([]);

    public Task ReportPlaybackAsync(WebDavSource source, string expectedAccountKey, string trackGuid, long occurredAt,
        CancellationToken token) => throw new NotSupportedException();

    private void Require(string? account)
    {
        if (account != Identity.AccountKey) throw new FeiNiuSyncException(FeiNiuSyncFailure.AccountChanged);
    }
}

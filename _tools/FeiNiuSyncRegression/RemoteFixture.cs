using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

internal sealed class RemoteFixture : IRemoteSyncApi
{
    internal RemoteAccountIdentity Identity { get; set; } = new(RemoteSourceKind.FeiNiu, "server", "user");
    internal HashSet<string> Favorites { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, RemotePlaylistSnapshot> Playlists { get; } = new(StringComparer.Ordinal);
    internal int PlaylistListReads { get; private set; }
    internal int PlaylistDetailReads { get; private set; }
    internal int CreateCalls { get; private set; }
    internal int RenameCalls { get; private set; }
    internal int DeleteCalls { get; private set; }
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
    internal Action<string>? BeforePlaylistDelete { get; set; }
    internal Func<string, Task>? AfterPlaylistRead { get; set; }
    internal Func<Task>? AfterTrackWrite { get; set; }
    internal Func<CancellationToken, Task>? BeforeFavoritesRead { get; set; }
    private int _favoriteReads;

    internal static RemoteSyncCapabilities FeiNiuCapabilities { get; } = new(32, true, true, RemotePlaylistRemoveMode.ByTrackId,
        SupportsPlaylistOwnershipProof: true);

    public RemoteSyncCapabilities? GetCapabilities(RemoteSourceKind kind) => kind == RemoteSourceKind.FeiNiu ? FeiNiuCapabilities : null;

    public Task<RemoteAccountIdentity> GetIdentityAsync(WebDavSource source, CancellationToken token) => Task.FromResult(Identity);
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
            throw new RemoteSyncException(RemoteSyncFailure.NotFound);
        if (favorite) Favorites.Add(guid);
        else Favorites.Remove(guid);
        FavoriteWrites++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemotePlaylist>> GetPlaylistsAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null)
    {
        Require(expectedAccountKey);
        PlaylistListReads++;
        return Task.FromResult<IReadOnlyList<RemotePlaylist>>(Playlists.Values.Select(item => item.Playlist).ToArray());
    }

    public async Task<RemotePlaylistSnapshot> GetPlaylistAsync(WebDavSource source, string guid, CancellationToken token, string? expectedAccountKey = null)
    {
        Require(expectedAccountKey);
        PlaylistDetailReads++;
        if (!Playlists.TryGetValue(guid, out var snapshot)) throw new RemoteSyncException(RemoteSyncFailure.NotFound);
        if (AfterPlaylistRead is { } afterRead) await afterRead(guid);
        return snapshot;
    }

    public Task<string> CreatePlaylistAsync(WebDavSource source, string expectedAccountKey, string name, CancellationToken token)
    {
        Require(expectedAccountKey);
        string id = "created-" + ++CreateCalls;
        Playlists.Add(id, new(new(id, name, true, true), []));
        if (LoseCreateResponse) throw new RemoteSyncException(RemoteSyncFailure.UnknownWriteOutcome);
        return Task.FromResult(id);
    }

    public Task RenamePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, string name,
        CancellationToken token, bool provenCreatedByAccount = false)
    {
        Require(expectedAccountKey);
        RenameCalls++;
        var snapshot = Playlists[guid];
        Playlists[guid] = snapshot with { Playlist = snapshot.Playlist with { Name = name } };
        return Task.CompletedTask;
    }

    public async Task SetPlaylistTrackAsync(WebDavSource source, string expectedAccountKey, string playlistGuid,
        RemotePlaylistTrackMutation mutation, CancellationToken token)
    {
        Require(expectedAccountKey);
        TrackWriteCalls++;
        if (mutation.AllowUnverifiedAdd)
        {
            if (!mutation.Included) throw new InvalidOperationException("unverified operation cannot remove");
            UnverifiedWriteCalls++;
            if (AmbiguousVerificationTarget == playlistGuid)
                throw new RemoteSyncException(RemoteSyncFailure.UnknownWriteOutcome);
        }
        if (LoseTrackResponseWithStaleRead)
        {
            LoseTrackResponseWithStaleRead = false;
            throw new RemoteSyncException(RemoteSyncFailure.UnknownWriteOutcome);
        }
        var snapshot = Playlists[playlistGuid];
        var tracks = snapshot.TrackGuids.ToList();
        if (mutation.Included)
        {
            if (!tracks.Contains(mutation.TrackGuid)) tracks.Add(mutation.TrackGuid);
        }
        else
        {
            tracks.RemoveAll(id => id == mutation.TrackGuid);
            RemoveCalls++;
        }
        Playlists[playlistGuid] = snapshot with { Entries = tracks.ConvertAll(static id => new RemotePlaylistTrackEntry(id)) };
        if (AfterTrackWrite is { } callback)
        {
            AfterTrackWrite = null;
            await callback();
        }
    }

    public Task DeletePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, string expectedFingerprint, CancellationToken token,
        bool provenCreatedByAccount = false)
    {
        Require(expectedAccountKey);
        token.ThrowIfCancellationRequested();
        BeforePlaylistDelete?.Invoke(guid);
        Playlists[guid].RequireDeleteFingerprint(expectedFingerprint);
        DeleteCalls++;
        Playlists.Remove(guid);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemotePlayHistoryEntry>> GetPlayHistoryAsync(WebDavSource source, CancellationToken token,
        string? expectedAccountKey = null) => Task.FromResult<IReadOnlyList<RemotePlayHistoryEntry>>([]);

    public Task ReportPlaybackAsync(WebDavSource source, string expectedAccountKey, RemotePlaybackReport report,
        CancellationToken token) => throw new NotSupportedException();

    private void Require(string? account)
    {
        if (account != Identity.AccountKey) throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
    }
}

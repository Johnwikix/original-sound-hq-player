using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal sealed class RemoteSyncApi(WebDavLibraryService library) : IRemoteSyncApi
{
    public RemoteSyncCapabilities? GetCapabilities(RemoteSourceKind kind) => library.GetSyncCapabilities(kind);

    public Task<RemoteAccountIdentity> GetIdentityAsync(WebDavSource source, CancellationToken token) =>
        library.UseSyncAccountAsync(source, static (provider, session, stop) => provider.ReadSyncIdentityAsync(session, stop), token);

    public Task<IReadOnlySet<string>> GetFavoritesAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null) =>
        library.UseSyncAccountAsync(source, (provider, session, stop) => provider.ReadFavoritesAsync(session, stop, expectedAccountKey), token);

    public Task SetFavoriteAsync(WebDavSource source, string expectedAccountKey, string guid, bool favorite, CancellationToken token) =>
        WriteAsync(source, (provider, session, stop) => provider.SetFavoriteAsync(session, expectedAccountKey, guid, favorite, stop), token);

    public Task<IReadOnlyList<RemotePlaylist>> GetPlaylistsAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null) =>
        library.UseSyncAccountAsync(source, (provider, session, stop) => provider.ReadPlaylistsAsync(session, stop, expectedAccountKey), token);

    public Task<RemotePlaylistSnapshot> GetPlaylistAsync(WebDavSource source, string guid, CancellationToken token, string? expectedAccountKey = null) =>
        library.UseSyncAccountAsync(source, (provider, session, stop) => provider.ReadPlaylistAsync(session, guid, stop, expectedAccountKey), token);

    public Task<string> CreatePlaylistAsync(WebDavSource source, string expectedAccountKey, string name, CancellationToken token) =>
        library.UseSyncAccountAsync(source, (provider, session, stop) => provider.CreatePlaylistAsync(session, expectedAccountKey, name, stop), token);

    public Task RenamePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, string name,
        CancellationToken token, bool provenCreatedByAccount = false) => WriteAsync(source, (provider, session, stop) =>
            provider.RenamePlaylistAsync(session, expectedAccountKey, guid, name, stop, provenCreatedByAccount), token);

    public Task SetPlaylistTrackAsync(WebDavSource source, string expectedAccountKey, string playlistGuid,
        RemotePlaylistTrackMutation mutation, CancellationToken token) =>
        WriteAsync(source, (provider, session, stop) => provider.SetPlaylistTrackAsync(session, expectedAccountKey,
            playlistGuid, mutation, stop), token);

    public Task DeletePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, CancellationToken token,
        bool provenCreatedByAccount = false) => WriteAsync(source, (provider, session, stop) =>
            provider.DeletePlaylistAsync(session, expectedAccountKey, guid, stop, provenCreatedByAccount), token);

    public Task<IReadOnlyList<RemotePlayHistoryEntry>> GetPlayHistoryAsync(WebDavSource source, CancellationToken token,
        string? expectedAccountKey = null) => library.UseSyncAccountAsync(source, (provider, session, stop) =>
            provider.ReadPlayHistoryAsync(session, stop, expectedAccountKey), token);

    public Task ReportPlaybackAsync(WebDavSource source, string expectedAccountKey, RemotePlaybackReport report, CancellationToken token) =>
        WriteAsync(source, (provider, session, stop) => provider.ReportPlaybackAsync(session, expectedAccountKey, report, stop), token);

    public Task ReportNowPlayingAsync(WebDavSource source, string expectedAccountKey, string trackGuid, CancellationToken token) =>
        GetCapabilities(source.Kind)?.SupportsNowPlaying == true
            ? WriteAsync(source, (provider, session, stop) => provider.ReportNowPlayingAsync(session, expectedAccountKey, trackGuid, stop), token)
            : Task.CompletedTask;

    private Task WriteAsync(WebDavSource source, Func<IRemoteSyncProvider, CatalogSession, CancellationToken, Task> operation, CancellationToken token) =>
        library.UseSyncAccountAsync(source, async (provider, session, stop) =>
        {
            await operation(provider, session, stop).ConfigureAwait(false);
            return true;
        }, token);
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal sealed record FeiNiuIdentity(string ServerGuid, string UserGuid)
{
    public string AccountKey => ServerGuid.Length.ToString(CultureInfo.InvariantCulture) + ":" + ServerGuid + UserGuid;
}

internal sealed record FeiNiuPlaylist(string Guid, string Name, bool Owned, bool CanEdit,
    long CreatedAt = 0, long UpdatedAt = 0, string CoverId = "", bool WriteDenied = false);

internal sealed record FeiNiuPlaylistSnapshot(FeiNiuPlaylist Playlist, IReadOnlyList<string> TrackGuids);

internal sealed record FeiNiuPlayHistoryEntry(string TrackGuid, long LastPlayedAt);

internal enum FeiNiuSyncFailure
{
    Authentication,
    Forbidden,
    NotFound,
    AccountChanged,
    InvalidResponse,
    Rejected,
    Connection,
    UnknownWriteOutcome
}

internal sealed class FeiNiuSyncException(FeiNiuSyncFailure failure, HttpStatusCode? status = null, long? businessCode = null)
    : Exception(failure.ToString())
{
    public FeiNiuSyncFailure Failure { get; } = failure;
    public HttpStatusCode? Status { get; } = status;
    public long? BusinessCode { get; } = businessCode;
}

internal interface IFeiNiuSyncApi
{
    Task<FeiNiuIdentity> GetIdentityAsync(WebDavSource source, CancellationToken token);
    Task<IReadOnlySet<string>> GetFavoritesAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null);
    Task SetFavoriteAsync(WebDavSource source, string expectedAccountKey, string guid, bool favorite, CancellationToken token);
    Task<IReadOnlyList<FeiNiuPlaylist>> GetPlaylistsAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null);
    Task<FeiNiuPlaylistSnapshot> GetPlaylistAsync(WebDavSource source, string guid, CancellationToken token, string? expectedAccountKey = null);
    Task<string> CreatePlaylistAsync(WebDavSource source, string expectedAccountKey, string name, CancellationToken token);
    Task RenamePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, string name, CancellationToken token,
        bool provenCreatedByAccount = false);
    Task SetPlaylistTrackAsync(WebDavSource source, string expectedAccountKey, string playlistGuid, string trackGuid,
        bool included, CancellationToken token, bool provenCreatedByAccount = false, bool allowUnverifiedAdd = false);
    Task DeletePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, CancellationToken token,
        bool provenCreatedByAccount = false);
    Task<IReadOnlyList<FeiNiuPlayHistoryEntry>> GetPlayHistoryAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null);
    Task ReportPlaybackAsync(WebDavSource source, string expectedAccountKey, string trackGuid, long occurredAt, CancellationToken token);
}

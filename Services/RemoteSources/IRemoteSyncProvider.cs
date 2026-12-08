using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal enum RemotePlaylistRemoveMode { ByTrackId, ByEntryId, ByIndex }

internal sealed record RemoteSyncCapabilities(
    int MaxPlaylistNameLength,
    bool RequiresFavoriteDoubleRead,
    bool SupportsUnverifiedPlaylistAdd,
    RemotePlaylistRemoveMode PlaylistRemoveMode,
    bool SupportsPlaylistOwnershipProof = false);

internal sealed record RemoteAccountIdentity(RemoteSourceKind Kind, string ServerGuid, string UserGuid)
{
    public string AccountKey { get; } = Namespace(Kind) + ":" +
        ServerGuid.Length.ToString(CultureInfo.InvariantCulture) + ":" + ServerGuid + UserGuid;

    private static string Namespace(RemoteSourceKind kind) => kind switch
    {
        RemoteSourceKind.FeiNiu => "feiniu",
        RemoteSourceKind.Jellyfin => "jellyfin",
        RemoteSourceKind.Navidrome => "navidrome:v2",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

internal sealed record RemotePlaylist(string Guid, string Name, bool Owned, bool CanEdit,
    long CreatedAt = 0, long UpdatedAt = 0, string CoverId = "", bool WriteDenied = false)
{
    public bool PermissionsKnown { get; init; } = true;
    private readonly bool? _canDelete;
    public bool CanDelete { get => _canDelete ?? (Owned && CanEdit && !WriteDenied); init => _canDelete = value; }

    public bool CanDeleteFor(RemoteSyncCapabilities capabilities, bool createdByAccount) =>
        !WriteDenied && (CanDelete || capabilities.SupportsPlaylistOwnershipProof && createdByAccount);
}

internal readonly record struct RemotePlaylistTrackEntry(string TrackGuid, string? EntryId = null, int? Index = null);
internal sealed record RemotePlaylistSnapshot(RemotePlaylist Playlist, IReadOnlyList<RemotePlaylistTrackEntry> Entries,
    int NonAudioEntryCount = 0)
{
    public IEnumerable<string> TrackGuids => Entries.Select(static entry => entry.TrackGuid);

    internal string GetDeleteFingerprint()
    {
        var builder = new StringBuilder();
        AppendString(builder, Playlist.Guid);
        AppendString(builder, Playlist.Name);
        builder.Append(Playlist.CreatedAt.ToString(CultureInfo.InvariantCulture)).Append(':')
            .Append(Playlist.UpdatedAt.ToString(CultureInfo.InvariantCulture)).Append(':')
            .Append(NonAudioEntryCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var entry in Entries)
        {
            AppendString(builder, entry.TrackGuid);
            AppendString(builder, entry.EntryId ?? "");
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    internal void RequireDeleteFingerprint(string expected)
    {
        if (!string.Equals(GetDeleteFingerprint(), expected, StringComparison.Ordinal))
            throw new RemoteSyncException(RemoteSyncFailure.PlaylistChanged);
    }

    private static void AppendString(StringBuilder target, string value) =>
        target.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('\n');
}

internal readonly record struct RemotePlaylistTrackMutation(string TrackGuid, bool Included,
    string? EntryId = null, int? Index = null, long? ExpectedUpdatedAt = null,
    bool ProvenCreatedByAccount = false, bool AllowUnverifiedAdd = false);

internal readonly record struct RemotePlaybackReport(string TrackGuid, long OccurredAt,
    long DurationMs = 0, long PlayedMs = 0, long PositionMs = 0, string PlaySessionId = "");

internal sealed record RemotePlayHistoryEntry(string TrackGuid, long? LastPlayedAt);

internal enum RemoteSyncFailure
{
    Authentication,
    Forbidden,
    NotFound,
    AccountChanged,
    InvalidResponse,
    Rejected,
    Connection,
    UnknownWriteOutcome,
    PlaylistChanged
}

internal sealed class RemoteSyncException(RemoteSyncFailure failure, HttpStatusCode? status = null, long? businessCode = null)
    : Exception(failure.ToString())
{
    public RemoteSyncFailure Failure { get; } = failure;
    public HttpStatusCode? Status { get; } = status;
    public long? BusinessCode { get; } = businessCode;
}

internal interface IRemoteSyncProvider : IRemoteMediaProvider
{
    RemoteSyncCapabilities Capabilities { get; }
    RemoteSyncException ClassifyConnectionFailure(WebDavException error);
    Task<RemoteAccountIdentity> ReadSyncIdentityAsync(CatalogSession session, CancellationToken token);
    Task<IReadOnlySet<string>> ReadFavoritesAsync(CatalogSession session, CancellationToken token, string? expectedAccountKey = null);
    Task SetFavoriteAsync(CatalogSession session, string expectedAccountKey, string guid, bool favorite, CancellationToken token);
    Task<IReadOnlyList<RemotePlaylist>> ReadPlaylistsAsync(CatalogSession session, CancellationToken token, string? expectedAccountKey = null);
    Task<IReadOnlyList<RemotePlaylist>> ReadPlaylistIndexAsync(CatalogSession session, CancellationToken token, string accountKey) =>
        ReadPlaylistsAsync(session, token, accountKey);
    Task<RemotePlaylistSnapshot> ReadPlaylistAsync(CatalogSession session, string guid, CancellationToken token, string? expectedAccountKey = null);
    Task<string> CreatePlaylistAsync(CatalogSession session, string expectedAccountKey, string name, CancellationToken token);
    Task RenamePlaylistAsync(CatalogSession session, string expectedAccountKey, string guid, string name, CancellationToken token,
        bool provenCreatedByAccount = false);
    Task SetPlaylistTrackAsync(CatalogSession session, string expectedAccountKey, string playlistGuid,
        RemotePlaylistTrackMutation mutation, CancellationToken token);
    Task DeletePlaylistAsync(CatalogSession session, string expectedAccountKey, string guid, string expectedFingerprint, CancellationToken token,
        bool provenCreatedByAccount = false);
    Task<IReadOnlyList<RemotePlayHistoryEntry>> ReadPlayHistoryAsync(CatalogSession session, CancellationToken token, string? expectedAccountKey = null);
    Task ReportPlaybackAsync(CatalogSession session, string expectedAccountKey, RemotePlaybackReport report, CancellationToken token);
}

internal interface IRemoteSyncApi
{
    RemoteSyncCapabilities? GetCapabilities(RemoteSourceKind kind);
    Task<RemoteAccountIdentity> GetIdentityAsync(WebDavSource source, CancellationToken token);
    Task<IReadOnlySet<string>> GetFavoritesAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null);
    Task SetFavoriteAsync(WebDavSource source, string expectedAccountKey, string guid, bool favorite, CancellationToken token);
    Task<IReadOnlyList<RemotePlaylist>> GetPlaylistsAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null);
    Task<IReadOnlyList<RemotePlaylist>> GetPlaylistIndexAsync(WebDavSource source, CancellationToken token, string accountKey) =>
        GetPlaylistsAsync(source, token, accountKey);
    Task<RemotePlaylistSnapshot> GetPlaylistAsync(WebDavSource source, string guid, CancellationToken token, string? expectedAccountKey = null);
    Task<string> CreatePlaylistAsync(WebDavSource source, string expectedAccountKey, string name, CancellationToken token);
    Task RenamePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, string name, CancellationToken token,
        bool provenCreatedByAccount = false);
    Task SetPlaylistTrackAsync(WebDavSource source, string expectedAccountKey, string playlistGuid,
        RemotePlaylistTrackMutation mutation, CancellationToken token);
    Task DeletePlaylistAsync(WebDavSource source, string expectedAccountKey, string guid, string expectedFingerprint, CancellationToken token,
        bool provenCreatedByAccount = false);
    Task<IReadOnlyList<RemotePlayHistoryEntry>> GetPlayHistoryAsync(WebDavSource source, CancellationToken token, string? expectedAccountKey = null);
    Task ReportPlaybackAsync(WebDavSource source, string expectedAccountKey, RemotePlaybackReport report, CancellationToken token);
}

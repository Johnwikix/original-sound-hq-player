using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public sealed record FeiNiuSyncSettings(int SourceId = 0, string AccountKey = "", bool FavoritesEnabled = false,
    bool PlaylistsEnabled = false, bool PlaybackEnabled = false, long Revision = 0, int DataScopeId = 0)
{
    internal bool Enabled => FavoritesEnabled || PlaylistsEnabled || PlaybackEnabled;
}

public sealed record FeiNiuSyncStatus(bool IsBusy = false, DateTime? LastSuccessUtc = null,
    int Pending = 0, int Conflicts = 0, string? Problem = null,
    int PlaybackPending = 0, int PlaybackUncertain = 0, int PlaybackUnsent = 0, int SourceId = 0);

public sealed record FeiNiuLocalPlaylist(int Id, string Name, bool IsBound,
    PlaylistCreationOrigin CreationOrigin = PlaylistCreationOrigin.Local, bool IsPendingCreate = false, string? RemoteGuid = null,
    string Disambiguator = "");
public sealed record FeiNiuPlaylistPreview(IReadOnlyList<string> LocalTracks, IReadOnlyList<string> RemoteTracks);
public sealed record FeiNiuRemotePlaylist(string Guid, string Name, bool IsBound, bool IsOwned, bool IsEditable, bool CanPair = true,
    string Disambiguator = "");
public sealed record FeiNiuSyncPlaylists(IReadOnlyList<FeiNiuLocalPlaylist> Local, IReadOnlyList<FeiNiuRemotePlaylist> Remote,
    string AccountKey = "");
public sealed record FeiNiuTrackChoice(string Guid, string Name);
public sealed record FeiNiuSyncIssue(long Id, string Kind, string Title, bool CanKeepLocal, bool CanUseRemote, bool CanRetry,
    int SongId = 0, int LocalPlaylistId = 0, string? RemoteGuid = null);
public enum FeiNiuIssueResolution { KeepLocal = 1, UseRemote = 2, Retry = 3 }

internal static class FeiNiuSyncStore
{
    internal static Task InitializeAsync(SQLiteAsyncConnection database) => database.RunInTransactionAsync(db =>
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuSyncConfiguration(
                Id INTEGER PRIMARY KEY CHECK(Id=1), SourceId INTEGER NOT NULL DEFAULT 0,
                AccountKey TEXT NOT NULL DEFAULT '', FavoritesEnabled INTEGER NOT NULL DEFAULT 0,
                PlaylistsEnabled INTEGER NOT NULL DEFAULT 0, PlaybackEnabled INTEGER NOT NULL DEFAULT 0,
                Revision INTEGER NOT NULL DEFAULT 0, LibraryRevision INTEGER NOT NULL DEFAULT 0,
                LastSuccessUnixMs INTEGER NOT NULL DEFAULT 0)
            """);
        db.Execute("INSERT OR IGNORE INTO FeiNiuSyncConfiguration(Id) VALUES(1)");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuSyncSource(
                SourceId INTEGER PRIMARY KEY, AccountKey TEXT NOT NULL DEFAULT '',
                FavoritesEnabled INTEGER NOT NULL DEFAULT 1, PlaylistsEnabled INTEGER NOT NULL DEFAULT 1,
                PlaybackEnabled INTEGER NOT NULL DEFAULT 1, Revision INTEGER NOT NULL DEFAULT 0,
                LastSuccessUnixMs INTEGER NOT NULL DEFAULT 0)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuSyncScope(AccountKey TEXT PRIMARY KEY,SourceId INTEGER NOT NULL)
            """);
        db.Execute("""
            INSERT OR IGNORE INTO FeiNiuSyncScope(AccountKey,SourceId)
            SELECT AccountKey,SourceId FROM FeiNiuSyncConfiguration WHERE SourceId>0 AND AccountKey<>''
            """);
        EnsureSources(db);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuPlaylistCreateIntent(
                SourceId INTEGER NOT NULL, LocalId INTEGER NOT NULL, AccountKey TEXT NOT NULL,
                PRIMARY KEY(SourceId, LocalId))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuPlaylistNameOrigin(
                PlaylistId INTEGER PRIMARY KEY, AccountKey TEXT NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuTrackSelection(
                AccountKey TEXT NOT NULL, SongId INTEGER NOT NULL, TrackGuid TEXT NOT NULL,
                PRIMARY KEY(AccountKey, SongId))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuFavoritePair(
                AccountKey TEXT NOT NULL, SongId INTEGER NOT NULL, TrackGuid TEXT NOT NULL,
                Loved INTEGER NOT NULL, LocalRevision INTEGER NOT NULL,
                PRIMARY KEY(AccountKey, SongId), UNIQUE(AccountKey, TrackGuid))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuFavoriteEdit(
                MusicId INTEGER PRIMARY KEY, Revision INTEGER NOT NULL, Loved INTEGER NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuFavoriteOrigin(
                MusicId INTEGER PRIMARY KEY, AccountKey TEXT NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuPlaylistBinding(
                AccountKey TEXT NOT NULL, LocalId INTEGER NOT NULL, RemoteGuid TEXT NOT NULL DEFAULT '',
                BaseName TEXT, DesiredName TEXT, Detached INTEGER NOT NULL DEFAULT 0,
                DeleteRequested INTEGER NOT NULL DEFAULT 0, DeleteRevision INTEGER NOT NULL DEFAULT 0, CreatedRemotely INTEGER NOT NULL DEFAULT 0,
                VerificationPending INTEGER NOT NULL DEFAULT 0, AddPermission INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(AccountKey, LocalId))
            """);
        if (!db.GetTableInfo("FeiNiuPlaylistBinding").Any(column => column.Name == nameof(FeiNiuPlaylistBinding.VerificationPending)))
            db.Execute("ALTER TABLE FeiNiuPlaylistBinding ADD COLUMN VerificationPending INTEGER NOT NULL DEFAULT 0");
        if (!db.GetTableInfo("FeiNiuPlaylistBinding").Any(column => column.Name == nameof(FeiNiuPlaylistBinding.AddPermission)))
            db.Execute("ALTER TABLE FeiNiuPlaylistBinding ADD COLUMN AddPermission INTEGER NOT NULL DEFAULT 0");
        db.Execute("""
            CREATE UNIQUE INDEX IF NOT EXISTS IX_FeiNiuPlaylistBinding_Remote
            ON FeiNiuPlaylistBinding(AccountKey, RemoteGuid) WHERE RemoteGuid<>'' AND Detached=0
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuPlaylistKnown(
                AccountKey TEXT NOT NULL, RemoteGuid TEXT NOT NULL, PRIMARY KEY(AccountKey, RemoteGuid))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuPlaylistListState(
                AccountKey TEXT PRIMARY KEY, Initialized INTEGER NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuPlaylistMember(
                AccountKey TEXT NOT NULL, LocalId INTEGER NOT NULL, TrackGuid TEXT NOT NULL,
                PRIMARY KEY(AccountKey, LocalId, TrackGuid))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuPlaylistEntry(
                AccountKey TEXT NOT NULL, LocalId INTEGER NOT NULL, EntryId INTEGER NOT NULL,
                TrackGuid TEXT NOT NULL, DeletedLocally INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(AccountKey, LocalId, EntryId))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuSyncOperation(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, AccountKey TEXT NOT NULL, Kind TEXT NOT NULL,
                LocalId INTEGER NOT NULL DEFAULT 0, ItemKey TEXT NOT NULL DEFAULT '',
                Title TEXT NOT NULL DEFAULT '', Desired TEXT NOT NULL DEFAULT '',
                Expected TEXT NOT NULL DEFAULT '', Attempted INTEGER NOT NULL DEFAULT 0, AttemptedAt INTEGER NOT NULL DEFAULT 0,
                Conflict INTEGER NOT NULL DEFAULT 0, Resolution INTEGER NOT NULL DEFAULT 0, RequestAcknowledged INTEGER NOT NULL DEFAULT 0,
                UNIQUE(AccountKey, Kind, LocalId, ItemKey))
            """);
        if (!db.GetTableInfo("FeiNiuSyncOperation").Any(column => column.Name == nameof(FeiNiuSyncOperation.RequestAcknowledged)))
            db.Execute("ALTER TABLE FeiNiuSyncOperation ADD COLUMN RequestAcknowledged INTEGER NOT NULL DEFAULT 0");
    });

    internal static void EnsureSources(SQLiteConnection db) => db.Execute("""
        INSERT OR IGNORE INTO FeiNiuSyncSource(SourceId,AccountKey,FavoritesEnabled,PlaylistsEnabled,PlaybackEnabled,Revision,LastSuccessUnixMs)
        SELECT s.Id,COALESCE(c.AccountKey,''),COALESCE(c.FavoritesEnabled,1),COALESCE(c.PlaylistsEnabled,1),
            COALESCE(c.PlaybackEnabled,1),COALESCE(c.Revision,0),COALESCE(c.LastSuccessUnixMs,0)
        FROM WebDavSource s LEFT JOIN FeiNiuSyncConfiguration c ON c.SourceId=s.Id
        WHERE s.Kind=?
        """, RemoteSourceKind.FeiNiu);

    internal static async Task<FeiNiuSyncSettings> ReadSettingsAsync(SQLiteAsyncConnection db, int sourceId)
    {
        var row = await db.FindWithQueryAsync<FeiNiuConfigurationRow>(
            "SELECT c.*,z.SourceId AS DataScopeId FROM FeiNiuSyncSource c LEFT JOIN FeiNiuSyncScope z ON z.AccountKey=c.AccountKey WHERE c.SourceId=?",
            sourceId).ConfigureAwait(false);
        return row?.ToSettings() ?? new(SourceId: sourceId);
    }

    internal static Task<List<FeiNiuConfigurationRow>> ReadSourcesAsync(SQLiteAsyncConnection db) =>
        db.QueryAsync<FeiNiuConfigurationRow>("""
            SELECT c.*,z.SourceId AS DataScopeId,s.Enabled AS SourceEnabled,s.ConfigurationRevision AS SourceConfigurationRevision
            FROM FeiNiuSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
            LEFT JOIN FeiNiuSyncScope z ON z.AccountKey=c.AccountKey WHERE s.Kind=? ORDER BY c.SourceId
            """, RemoteSourceKind.FeiNiu);

    internal static string Scope(FeiNiuSyncSettings settings) =>
        (settings.DataScopeId > 0 ? settings.DataScopeId : settings.SourceId)
            .ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + settings.AccountKey;

    internal static void RequireCurrent(SQLiteConnection db, FeiNiuSyncSettings settings, int configurationRevision)
    {
        if (db.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM FeiNiuSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
            WHERE c.SourceId=? AND c.AccountKey=? AND c.Revision=?
                AND s.Enabled=1 AND s.Kind=? AND s.ConfigurationRevision=?
            """, settings.SourceId, settings.AccountKey, settings.Revision, RemoteSourceKind.FeiNiu, configurationRevision) != 1)
            throw new OperationCanceledException();
    }

    internal static long AdvanceRevision(SQLiteConnection db)
    {
        db.Execute("UPDATE FeiNiuSyncConfiguration SET LibraryRevision=LibraryRevision+1 WHERE Id=1");
        return db.ExecuteScalar<long>("SELECT LibraryRevision FROM FeiNiuSyncConfiguration WHERE Id=1");
    }

    internal static void RecordFavoriteEdit(SQLiteConnection db, int musicId, bool loved)
    {
        long revision = AdvanceRevision(db);
        db.Execute("""
            INSERT INTO FeiNiuFavoriteEdit(MusicId,Revision,Loved) VALUES(?,?,?)
            ON CONFLICT(MusicId) DO UPDATE SET Revision=excluded.Revision,Loved=excluded.Loved
            """, musicId, revision, loved);
        db.Execute("DELETE FROM FeiNiuFavoriteOrigin WHERE MusicId IN (SELECT Id FROM Music WHERE SongId=(SELECT SongId FROM Music WHERE Id=?))", musicId);
    }

    internal static void RecordPlaylistInsert(SQLiteConnection db, PlayList playlist)
    {
        AdvanceRevision(db);
        if (playlist.CreationOrigin != PlaylistCreationOrigin.Local) return;
        EnsureSources(db);
        db.Execute("""
            INSERT OR IGNORE INTO FeiNiuPlaylistCreateIntent(SourceId,LocalId,AccountKey)
            SELECT c.SourceId,?,c.AccountKey FROM FeiNiuSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
            WHERE s.Kind=? AND s.Enabled=1 AND c.PlaylistsEnabled=1
            """, playlist.Id, RemoteSourceKind.FeiNiu);
    }

    internal static void RecordPlaylistRemoval(SQLiteConnection db, int playlistId, int entryId)
    {
        db.Execute("""
            UPDATE FeiNiuPlaylistEntry SET DeletedLocally=1 WHERE LocalId=? AND EntryId=? AND AccountKey IN(
                SELECT CAST(COALESCE(z.SourceId,c.SourceId) AS TEXT)||'/'||c.AccountKey
                FROM FeiNiuSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
                LEFT JOIN FeiNiuSyncScope z ON z.AccountKey=c.AccountKey WHERE c.PlaylistsEnabled=1 AND s.Enabled=1 AND c.AccountKey<>'')
            """, playlistId, entryId);
    }

    internal static readonly string PlaylistEntriesSql = """
        SELECT * FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id
        """;
}

internal sealed class FeiNiuConfigurationRow
{
    public int SourceId { get; set; }
    public string AccountKey { get; set; } = "";
    public bool FavoritesEnabled { get; set; }
    public bool PlaylistsEnabled { get; set; }
    public bool PlaybackEnabled { get; set; }
    public long Revision { get; set; }
    public long LastSuccessUnixMs { get; set; }
    public int DataScopeId { get; set; }
    public bool SourceEnabled { get; set; }
    public int SourceConfigurationRevision { get; set; }

    public FeiNiuSyncSettings ToSettings() => new(SourceId, AccountKey, FavoritesEnabled, PlaylistsEnabled, PlaybackEnabled, Revision, DataScopeId);
}

internal sealed class FeiNiuFavoritePair
{
    public int SongId { get; set; }
    public string TrackGuid { get; set; } = "";
    public bool Loved { get; set; }
    public long LocalRevision { get; set; }
}

internal enum FeiNiuPlaylistAddPermission { Unverified, UserApproved, Attempted, Confirmed, Denied }

internal sealed class FeiNiuPlaylistBinding
{
    public string AccountKey { get; set; } = "";
    public int LocalId { get; set; }
    public string RemoteGuid { get; set; } = "";
    public string? BaseName { get; set; }
    public string? DesiredName { get; set; }
    public bool Detached { get; set; }
    public bool DeleteRequested { get; set; }
    public long DeleteRevision { get; set; }
    public bool CreatedRemotely { get; set; }
    public bool VerificationPending { get; set; }
    public FeiNiuPlaylistAddPermission AddPermission { get; set; }
}

internal sealed class FeiNiuPlaylistEntry
{
    public int EntryId { get; set; }
    public string TrackGuid { get; set; } = "";
    public bool DeletedLocally { get; set; }
}

internal sealed class FeiNiuSyncOperation
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public int LocalId { get; set; }
    public string ItemKey { get; set; } = "";
    public string Title { get; set; } = "";
    public string Desired { get; set; } = "";
    public string Expected { get; set; } = "";
    public bool Attempted { get; set; }
    public long AttemptedAt { get; set; }
    public bool Conflict { get; set; }
    public bool RequestAcknowledged { get; set; }
    public FeiNiuIssueResolution Resolution { get; set; }
}

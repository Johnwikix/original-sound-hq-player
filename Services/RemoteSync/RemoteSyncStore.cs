using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.RemoteSync;

namespace WinUIMusicPlayer.Services;

public enum RemoteSyncMode
{
    PullOnly = 0,
    Bidirectional = 1
}

public sealed record RemoteSyncSettings(int SourceId = 0, string AccountKey = "", bool FavoritesEnabled = false,
    bool PlaylistsEnabled = false, bool PlaybackEnabled = false, long Revision = 0, int DataScopeId = 0,
    RemoteSourceKind Kind = RemoteSourceKind.FeiNiu, long PlaybackRevision = 0,
    RemoteSyncMode SyncMode = RemoteSyncMode.PullOnly)
{
    internal bool Enabled => FavoritesEnabled || PlaylistsEnabled || PlaybackEnabled;
    internal bool AutoPushEnabled => SyncMode == RemoteSyncMode.Bidirectional;
}

public enum RemoteSyncOutcome { Succeeded, NoChanges, Partial, Failed, Cancelled }

public readonly record struct RemoteSyncOperationResult(RemoteSyncOutcome Outcome, string? Problem = null);

public sealed record RemoteSyncStatus(bool IsBusy = false, DateTime? LastSuccessUtc = null,
    int Pending = 0, int Conflicts = 0, string? Problem = null,
    int PlaybackPending = 0, int PlaybackUncertain = 0, int PlaybackUnsent = 0, int SourceId = 0);

public sealed record RemoteLocalPlaylist(int Id, string Name, bool IsBound,
    PlaylistCreationOrigin CreationOrigin = PlaylistCreationOrigin.Local, bool IsPendingCreate = false, string? RemoteGuid = null,
    string Disambiguator = "");
public sealed record RemotePlaylistPreview(IReadOnlyList<string> LocalTracks, IReadOnlyList<string> RemoteTracks);
public readonly record struct RemotePlaylistCoverage(int LocalEntries, int MatchedEntries, int MatchTargets, int PresentTargets);
public sealed record RemotePlaylistSummary(string Guid, string Name, bool IsBound, bool IsOwned, bool IsEditable, bool CanPair = true,
    string Disambiguator = "", bool CanDelete = false, bool CanImport = true);
public sealed record RemoteSyncPlaylists(IReadOnlyList<RemoteLocalPlaylist> Local, IReadOnlyList<RemotePlaylistSummary> Remote,
    string AccountKey = "");
public sealed record RemoteTrackChoice(string Guid, string Name);
public sealed record RemoteSyncIssue(long Id, string Kind, string Title, bool CanKeepLocal, bool CanUseRemote, bool CanRetry,
    int SongId = 0, int LocalPlaylistId = 0, string? RemoteGuid = null);
public enum RemoteIssueResolution { KeepLocal = 1, UseRemote = 2, Retry = 3 }

internal static class RemoteSyncStore
{
    internal static Task InitializeAsync(SQLiteAsyncConnection database, bool upgrading) =>
        InitializeAsync(database, upgrading, upgrading, upgrading, upgrading);

    internal static Task InitializeAsync(SQLiteAsyncConnection database, LibraryDatabaseMigration.DatabaseVersion version) =>
        InitializeAsync(database, version.Includes(12), version.Includes(13), version.Includes(21), version.Includes(22));

    private static Task InitializeAsync(SQLiteAsyncConnection database, bool migrateFeiNiu, bool migrateNavidrome,
        bool migrateSyncMode, bool migratePlaylistDelete) => database.RunInTransactionAsync(db =>
    {
        if (migrateFeiNiu) MigrateFeiNiuTables(db);

        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncConfiguration(
                Id INTEGER PRIMARY KEY CHECK(Id=1), SourceId INTEGER NOT NULL DEFAULT 0,
                AccountKey TEXT NOT NULL DEFAULT '', FavoritesEnabled INTEGER NOT NULL DEFAULT 0,
                PlaylistsEnabled INTEGER NOT NULL DEFAULT 0, PlaybackEnabled INTEGER NOT NULL DEFAULT 0,
                Revision INTEGER NOT NULL DEFAULT 0, LibraryRevision INTEGER NOT NULL DEFAULT 0,
                LastSuccessUnixMs INTEGER NOT NULL DEFAULT 0)
            """);
        db.Execute("INSERT OR IGNORE INTO RemoteSyncConfiguration(Id) VALUES(1)");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncSource(
                SourceId INTEGER PRIMARY KEY, AccountKey TEXT NOT NULL DEFAULT '',
                FavoritesEnabled INTEGER NOT NULL DEFAULT 0, PlaylistsEnabled INTEGER NOT NULL DEFAULT 0,
                PlaybackEnabled INTEGER NOT NULL DEFAULT 0, Revision INTEGER NOT NULL DEFAULT 0,
                LastSuccessUnixMs INTEGER NOT NULL DEFAULT 0, SyncMode INTEGER NOT NULL DEFAULT 0)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncScope(AccountKey TEXT PRIMARY KEY,SourceId INTEGER NOT NULL)
            """);
        db.Execute("""
            INSERT OR IGNORE INTO RemoteSyncScope(AccountKey,SourceId)
            SELECT AccountKey,SourceId FROM RemoteSyncConfiguration WHERE SourceId>0 AND AccountKey<>''
            """);
        EnsureSources(db);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistCreateIntent(
                SourceId INTEGER NOT NULL, LocalId INTEGER NOT NULL, AccountKey TEXT NOT NULL,
                PRIMARY KEY(SourceId, LocalId))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistNameOrigin(
                PlaylistId INTEGER PRIMARY KEY, AccountKey TEXT NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncTrackSelection(
                AccountKey TEXT NOT NULL, SongId INTEGER NOT NULL, TrackGuid TEXT NOT NULL,
                PRIMARY KEY(AccountKey, SongId))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncFavoritePair(
                AccountKey TEXT NOT NULL, SongId INTEGER NOT NULL, TrackGuid TEXT NOT NULL,
                Loved INTEGER NOT NULL, LocalRevision INTEGER NOT NULL,
                PRIMARY KEY(AccountKey, SongId), UNIQUE(AccountKey, TrackGuid))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncFavoriteEdit(
                MusicId INTEGER PRIMARY KEY, Revision INTEGER NOT NULL, Loved INTEGER NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncFavoriteOrigin(
                MusicId INTEGER PRIMARY KEY, AccountKey TEXT NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistBinding(
                AccountKey TEXT NOT NULL, LocalId INTEGER NOT NULL, RemoteGuid TEXT NOT NULL DEFAULT '',
                BaseName TEXT, DesiredName TEXT, Detached INTEGER NOT NULL DEFAULT 0,
                DeleteRequested INTEGER NOT NULL DEFAULT 0, DeleteRevision INTEGER NOT NULL DEFAULT 0,
                DeleteSnapshot TEXT NOT NULL DEFAULT '', CreatedRemotely INTEGER NOT NULL DEFAULT 0,
                DeleteSourceId INTEGER NOT NULL DEFAULT 0, DeleteSourceRevision INTEGER NOT NULL DEFAULT -1,
                DeleteAutoRevision INTEGER NOT NULL DEFAULT -1, DeleteRemoteSnapshot TEXT NOT NULL DEFAULT '',
                VerificationPending INTEGER NOT NULL DEFAULT 0, AddPermission INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(AccountKey, LocalId))
            """);
        var bindingColumns = db.GetTableInfo("RemoteSyncPlaylistBinding");
        if (migratePlaylistDelete)
        {
            // Pre-v22 requests have no proven source or approval. Defaults prevent any connection from executing them.
            foreach (var (name, definition) in new[]
            {
                (nameof(RemoteSyncPlaylistBinding.DeleteSourceId), "INTEGER NOT NULL DEFAULT 0"),
                (nameof(RemoteSyncPlaylistBinding.DeleteSourceRevision), "INTEGER NOT NULL DEFAULT -1"),
                (nameof(RemoteSyncPlaylistBinding.DeleteAutoRevision), "INTEGER NOT NULL DEFAULT -1"),
                (nameof(RemoteSyncPlaylistBinding.DeleteRemoteSnapshot), "TEXT NOT NULL DEFAULT ''")
            })
            {
                if (!bindingColumns.Any(column => column.Name == name))
                    db.Execute($"ALTER TABLE RemoteSyncPlaylistBinding ADD COLUMN {name} {definition}");
            }
        }
        if (!bindingColumns.Any(column => column.Name == nameof(RemoteSyncPlaylistBinding.DeleteSnapshot)))
            db.Execute("ALTER TABLE RemoteSyncPlaylistBinding ADD COLUMN DeleteSnapshot TEXT NOT NULL DEFAULT ''");
        if (!db.GetTableInfo("RemoteSyncPlaylistBinding").Any(column => column.Name == nameof(RemoteSyncPlaylistBinding.VerificationPending)))
            db.Execute("ALTER TABLE RemoteSyncPlaylistBinding ADD COLUMN VerificationPending INTEGER NOT NULL DEFAULT 0");
        if (!db.GetTableInfo("RemoteSyncPlaylistBinding").Any(column => column.Name == nameof(RemoteSyncPlaylistBinding.AddPermission)))
            db.Execute("ALTER TABLE RemoteSyncPlaylistBinding ADD COLUMN AddPermission INTEGER NOT NULL DEFAULT 0");
        db.Execute("""
            CREATE UNIQUE INDEX IF NOT EXISTS IX_RemoteSyncPlaylistBinding_Remote
            ON RemoteSyncPlaylistBinding(AccountKey, RemoteGuid) WHERE RemoteGuid<>'' AND Detached=0
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistKnown(
                AccountKey TEXT NOT NULL, RemoteGuid TEXT NOT NULL, ImportedCopyId INTEGER,
                PRIMARY KEY(AccountKey, RemoteGuid))
            """);
        if (!db.GetTableInfo("RemoteSyncPlaylistKnown").Any(column => column.Name == "ImportedCopyId"))
            db.Execute("ALTER TABLE RemoteSyncPlaylistKnown ADD COLUMN ImportedCopyId INTEGER");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistListState(
                AccountKey TEXT PRIMARY KEY, Initialized INTEGER NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistMember(
                AccountKey TEXT NOT NULL, LocalId INTEGER NOT NULL, TrackGuid TEXT NOT NULL,
                PRIMARY KEY(AccountKey, LocalId, TrackGuid))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistEntry(
                AccountKey TEXT NOT NULL, LocalId INTEGER NOT NULL, EntryId INTEGER NOT NULL,
                TrackGuid TEXT NOT NULL, DeletedLocally INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(AccountKey, LocalId, EntryId))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncOperation(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, AccountKey TEXT NOT NULL, Kind TEXT NOT NULL,
                LocalId INTEGER NOT NULL DEFAULT 0, ItemKey TEXT NOT NULL DEFAULT '',
                Title TEXT NOT NULL DEFAULT '', Desired TEXT NOT NULL DEFAULT '',
                Expected TEXT NOT NULL DEFAULT '', Attempted INTEGER NOT NULL DEFAULT 0, AttemptedAt INTEGER NOT NULL DEFAULT 0,
                Conflict INTEGER NOT NULL DEFAULT 0, Resolution INTEGER NOT NULL DEFAULT 0, RequestAcknowledged INTEGER NOT NULL DEFAULT 0,
                UNIQUE(AccountKey, Kind, LocalId, ItemKey))
            """);
        if (!db.GetTableInfo("RemoteSyncOperation").Any(column => column.Name == nameof(RemoteSyncOperation.RequestAcknowledged)))
            db.Execute("ALTER TABLE RemoteSyncOperation ADD COLUMN RequestAcknowledged INTEGER NOT NULL DEFAULT 0");
        RemotePlaybackStore.Initialize(db);
        if (!db.GetTableInfo("RemoteSyncSource").Any(column => column.Name == nameof(RemoteSyncSettings.PlaybackRevision)))
        {
            db.Execute("ALTER TABLE RemoteSyncSource ADD COLUMN PlaybackRevision INTEGER NOT NULL DEFAULT 0");
            db.Execute("UPDATE RemoteSyncSource SET PlaybackRevision=Revision");
        }
        if (migrateSyncMode && !db.GetTableInfo("RemoteSyncSource").Any(column => column.Name == nameof(RemoteSyncSettings.SyncMode)))
            db.Execute("ALTER TABLE RemoteSyncSource ADD COLUMN SyncMode INTEGER NOT NULL DEFAULT 0");
        if (migrateNavidrome) MigrateNavidromeAccounts(db);
    });

    private static void MigrateNavidromeAccounts(SQLiteConnection db)
    {
        var enrolled = db.Query<RemoteSyncConfigurationRow>(
            "SELECT SourceId,AccountKey FROM RemoteSyncSource WHERE AccountKey GLOB 'navidrome:[0-9]*'");
        foreach (var group in enrolled.GroupBy(row => row.AccountKey, StringComparer.Ordinal))
        {
            string oldKey = group.Key;
            var corrected = new HashSet<string?>(StringComparer.Ordinal);
            foreach (var row in group)
            {
                string? address = db.ExecuteScalar<string?>("SELECT BaseUri FROM WebDavSource WHERE Id=? AND Kind=?",
                    row.SourceId, RemoteSourceKind.Navidrome);
                string? key = null;
                if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
                {
                    string root = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
                    string folded = root.ToLowerInvariant();
                    string prefix = FormattableString.Invariant($"navidrome:{folded.Length}:{folded}");
                    if (oldKey.StartsWith(prefix, StringComparison.Ordinal) && oldKey.Length > prefix.Length)
                        key = new RemoteSources.RemoteAccountIdentity(RemoteSourceKind.Navidrome, root, oldKey[prefix.Length..]).AccountKey;
                }
                corrected.Add(key);
            }
            int scopeId = db.ExecuteScalar<int>("SELECT SourceId FROM RemoteSyncScope WHERE AccountKey=?", oldKey);
            if (corrected.Count != 1 || corrected.Contains(null) || !group.Any(row => row.SourceId == scopeId))
            {
                // The former shared baseline cannot be attributed to one endpoint.
                db.Execute("DELETE FROM RemoteSyncPlaylistCreateIntent WHERE SourceId IN (SELECT SourceId FROM RemoteSyncSource WHERE AccountKey=?)", oldKey);
                db.Execute("""
                    UPDATE RemoteSyncSource SET AccountKey='',FavoritesEnabled=0,PlaylistsEnabled=0,PlaybackEnabled=0,
                        Revision=Revision+1,PlaybackRevision=PlaybackRevision+1,LastSuccessUnixMs=0 WHERE AccountKey=?
                    """, oldKey);
                continue;
            }
            string newKey = corrected.Single()!;
            string scope = scopeId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/";
            foreach (string table in new[] { "RemoteSyncTrackSelection", "RemoteSyncFavoritePair", "RemoteSyncFavoriteOrigin",
                "RemoteSyncPlaylistBinding", "RemoteSyncPlaylistKnown", "RemoteSyncPlaylistListState", "RemoteSyncPlaylistNameOrigin",
                "RemoteSyncPlaylistMember", "RemoteSyncPlaylistEntry", "RemoteSyncOperation" })
                db.Execute($"UPDATE {table} SET AccountKey=? WHERE AccountKey=?", scope + newKey, scope + oldKey);
            foreach (string table in new[] { "RemoteSyncSource", "RemoteSyncScope", "RemoteSyncPlaylistCreateIntent", "RemoteSyncPlaybackOutbox" })
                db.Execute($"UPDATE {table} SET AccountKey=? WHERE AccountKey=?", newKey, oldKey);
            db.Execute("UPDATE PlayListMusic SET RemoteAccountKey=? WHERE RemoteAccountKey=?", newKey, oldKey);
        }
        // Unattributable or removed v12 accounts can never deliver into a v13 scope.
        db.Execute("""
            UPDATE RemoteSyncPlaybackOutbox SET Delivery=CASE WHEN Delivery=? THEN ? ELSE ? END
            WHERE AccountKey GLOB 'navidrome:[0-9]*' AND Delivery IN (?,?)
            """, RemotePlaybackDelivery.Sending, RemotePlaybackDelivery.Uncertain, RemotePlaybackDelivery.Unsent,
            RemotePlaybackDelivery.Ready, RemotePlaybackDelivery.Sending);
    }

    private static void MigrateFeiNiuTables(SQLiteConnection db)
    {
        // Rename in place to preserve row IDs, pending operation IDs, and SQLite sequences.
        // The entire rename and rewrite rolls back together if any migrated key conflicts.
        bool HasTable(string name) => db.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?", name) != 0;

        void Move(string previous, string current, bool scoped = false, bool hasAccountKey = true)
        {
            if (!HasTable(previous)) return;
            db.Execute($"ALTER TABLE {previous} RENAME TO {current}");
            if (!hasAccountKey) return;
            if (scoped)
            {
                db.Execute($"""
                    UPDATE {current} SET AccountKey=substr(AccountKey,1,instr(AccountKey,'/'))||
                        'feiniu:'||substr(AccountKey,instr(AccountKey,'/')+1)
                    WHERE instr(AccountKey,'/')>0 AND length(AccountKey)>instr(AccountKey,'/')
                        AND substr(AccountKey,instr(AccountKey,'/')+1,7)<>'feiniu:'
                    """);
            }
            else
            {
                db.Execute($"UPDATE {current} SET AccountKey='feiniu:'||AccountKey WHERE AccountKey<>'' AND substr(AccountKey,1,7)<>'feiniu:'");
            }
        }

        Move("FeiNiuSyncConfiguration", "RemoteSyncConfiguration");
        Move("FeiNiuSyncSource", "RemoteSyncSource");
        Move("FeiNiuSyncScope", "RemoteSyncScope");
        Move("FeiNiuPlaylistCreateIntent", "RemoteSyncPlaylistCreateIntent");
        Move("FeiNiuPlaybackOutbox", "RemoteSyncPlaybackOutbox");
        Move("FeiNiuFavoriteEdit", "RemoteSyncFavoriteEdit", hasAccountKey: false);
        Move("FeiNiuPlaylistNameOrigin", "RemoteSyncPlaylistNameOrigin", scoped: true);
        Move("FeiNiuTrackSelection", "RemoteSyncTrackSelection", scoped: true);
        Move("FeiNiuFavoritePair", "RemoteSyncFavoritePair", scoped: true);
        Move("FeiNiuFavoriteOrigin", "RemoteSyncFavoriteOrigin", scoped: true);
        Move("FeiNiuPlaylistBinding", "RemoteSyncPlaylistBinding", scoped: true);
        Move("FeiNiuPlaylistKnown", "RemoteSyncPlaylistKnown", scoped: true);
        Move("FeiNiuPlaylistListState", "RemoteSyncPlaylistListState", scoped: true);
        Move("FeiNiuPlaylistMember", "RemoteSyncPlaylistMember", scoped: true);
        Move("FeiNiuPlaylistEntry", "RemoteSyncPlaylistEntry", scoped: true);
        Move("FeiNiuSyncOperation", "RemoteSyncOperation", scoped: true);
        db.Execute("DROP INDEX IF EXISTS IX_FeiNiuPlaylistBinding_Remote");
        db.Execute("DROP INDEX IF EXISTS IX_FeiNiuPlaybackOutbox_Account");

        // Until v12, only FeiNiu used RemoteAccountKey in playlist placeholders.
        db.Execute("""
            UPDATE PlayListMusic SET RemoteAccountKey='feiniu:'||RemoteAccountKey
            WHERE RemoteAccountKey<>'' AND substr(RemoteAccountKey,1,7)<>'feiniu:'
                AND substr(RemoteAccountKey,1,9)<>'jellyfin:' AND substr(RemoteAccountKey,1,10)<>'navidrome:'
            """);
    }

    internal static void RegisterNewSource(SQLiteConnection db, WebDavSource source)
    {
        if (source.Kind is not (RemoteSourceKind.FeiNiu or RemoteSourceKind.Jellyfin or RemoteSourceKind.Navidrome)) return;
        db.Execute("""
            INSERT INTO RemoteSyncSource(SourceId,FavoritesEnabled,PlaylistsEnabled,PlaybackEnabled)
            VALUES(?,1,1,1)
            """, source.Id);
    }

    internal static void RemoveSource(SQLiteConnection db, int sourceId)
    {
        db.Execute("DELETE FROM RemoteSyncSource WHERE SourceId=?", sourceId);
        db.Execute("DELETE FROM RemoteSyncPlaylistCreateIntent WHERE SourceId=?", sourceId);
        db.Execute("DELETE FROM RemoteSyncPlaybackOutbox WHERE SourceId=? AND Delivery IN (?,?,?)",
            sourceId, RemotePlaybackDelivery.Ready, RemotePlaybackDelivery.Sending, RemotePlaybackDelivery.Uncertain);
    }

    // Backfill sources already present in the library using their original defaults.
    internal static void EnsureSources(SQLiteConnection db) => db.Execute("""
        INSERT OR IGNORE INTO RemoteSyncSource(SourceId,AccountKey,FavoritesEnabled,PlaylistsEnabled,PlaybackEnabled,Revision,LastSuccessUnixMs)
        SELECT s.Id,COALESCE(c.AccountKey,''),COALESCE(c.FavoritesEnabled,CASE WHEN s.Kind=? THEN 1 ELSE 0 END),
            COALESCE(c.PlaylistsEnabled,CASE WHEN s.Kind=? THEN 1 ELSE 0 END),
            COALESCE(c.PlaybackEnabled,CASE WHEN s.Kind=? THEN 1 ELSE 0 END),
            COALESCE(c.Revision,0),COALESCE(c.LastSuccessUnixMs,0)
        FROM WebDavSource s LEFT JOIN RemoteSyncConfiguration c ON c.SourceId=s.Id AND s.Kind=?
        WHERE s.Kind IN (?,?,?)
        """, RemoteSourceKind.FeiNiu, RemoteSourceKind.FeiNiu, RemoteSourceKind.FeiNiu, RemoteSourceKind.FeiNiu,
        RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome);

    internal static async Task<RemoteSyncSettings> ReadSettingsAsync(SQLiteAsyncConnection db, int sourceId)
    {
        var row = await db.FindWithQueryAsync<RemoteSyncConfigurationRow>(
            "SELECT c.*,z.SourceId AS DataScopeId,s.Kind AS SourceKind FROM RemoteSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId LEFT JOIN RemoteSyncScope z ON z.AccountKey=c.AccountKey WHERE c.SourceId=?",
            sourceId).ConfigureAwait(false);
        return row?.ToSettings() ?? new(SourceId: sourceId);
    }

    internal static Task<List<RemoteSyncConfigurationRow>> ReadSourcesAsync(SQLiteAsyncConnection db) =>
        db.QueryAsync<RemoteSyncConfigurationRow>("""
            SELECT c.*,z.SourceId AS DataScopeId,s.Enabled AS SourceEnabled,s.ConfigurationRevision AS SourceConfigurationRevision,s.Kind AS SourceKind
            FROM RemoteSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
            LEFT JOIN RemoteSyncScope z ON z.AccountKey=c.AccountKey WHERE s.Kind IN (?,?,?) ORDER BY c.SourceId
            """, RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome);

    internal static string Scope(RemoteSyncSettings settings) =>
        (settings.DataScopeId > 0 ? settings.DataScopeId : settings.SourceId)
            .ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + settings.AccountKey;

    internal static void RequireCurrent(SQLiteConnection db, RemoteSyncSettings settings, int configurationRevision, RemoteSourceKind kind)
    {
        if (db.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM RemoteSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
            WHERE c.SourceId=? AND c.AccountKey=? AND c.Revision=?
                AND s.Enabled=1 AND s.Kind=? AND s.ConfigurationRevision=?
            """, settings.SourceId, settings.AccountKey, settings.Revision, kind, configurationRevision) != 1)
            throw new OperationCanceledException();
    }

    internal static long AdvanceRevision(SQLiteConnection db)
    {
        db.Execute("UPDATE RemoteSyncConfiguration SET LibraryRevision=LibraryRevision+1 WHERE Id=1");
        return db.ExecuteScalar<long>("SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1");
    }

    internal static void RecordFavoriteEdit(SQLiteConnection db, int musicId, bool loved)
    {
        long revision = AdvanceRevision(db);
        db.Execute("""
            INSERT INTO RemoteSyncFavoriteEdit(MusicId,Revision,Loved) VALUES(?,?,?)
            ON CONFLICT(MusicId) DO UPDATE SET Revision=excluded.Revision,Loved=excluded.Loved
            """, musicId, revision, loved);
        db.Execute("DELETE FROM RemoteSyncFavoriteOrigin WHERE MusicId IN (SELECT Id FROM Music WHERE SongId=(SELECT SongId FROM Music WHERE Id=?))", musicId);
    }

    internal static void RecordFavoriteAdds(SQLiteConnection db, IReadOnlyList<int> musicIds)
    {
        if (musicIds.Count == 0) return;
        db.Execute("UPDATE RemoteSyncConfiguration SET LibraryRevision=LibraryRevision+? WHERE Id=1", musicIds.Count);
        long initialRevision = db.ExecuteScalar<long>("SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1") - musicIds.Count;
        const int batchSize = 128;
        for (int offset = 0; offset < musicIds.Count; offset += batchSize)
        {
            int size = Math.Min(batchSize, musicIds.Count - offset);
            object[] ids = new object[size];
            object[] rows = new object[size * 2];
            for (int i = 0; i < size; i++)
            {
                ids[i] = rows[i * 2] = musicIds[offset + i];
                rows[i * 2 + 1] = initialRevision + offset + i + 1;
            }
            string values = string.Join(',', Enumerable.Repeat("(?,?,1)", size));
            db.Execute($"""
                INSERT INTO RemoteSyncFavoriteEdit(MusicId,Revision,Loved) VALUES {values}
                ON CONFLICT(MusicId) DO UPDATE SET Revision=excluded.Revision,Loved=excluded.Loved
                """, rows);
            string parameters = string.Join(',', Enumerable.Repeat("?", size));
            db.Execute($"""
                DELETE FROM RemoteSyncFavoriteOrigin WHERE MusicId IN (
                    SELECT Id FROM Music WHERE SongId IN (SELECT SongId FROM Music WHERE Id IN ({parameters})))
                """, ids);
        }
    }

    internal static void RecordPlaylistInsert(SQLiteConnection db, PlayList playlist)
    {
        AdvanceRevision(db);
        if (playlist.CreationOrigin is not (PlaylistCreationOrigin.Local or PlaylistCreationOrigin.M3u8)) return;
        db.Execute("""
            INSERT OR IGNORE INTO RemoteSyncPlaylistCreateIntent(SourceId,LocalId,AccountKey)
            SELECT c.SourceId,?,c.AccountKey FROM RemoteSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
            WHERE s.Enabled=1 AND c.PlaylistsEnabled=1
            """, playlist.Id);
    }

    internal static void RecordPlaylistRemoval(SQLiteConnection db, int playlistId, int entryId)
    {
        db.Execute("""
            UPDATE RemoteSyncPlaylistEntry SET DeletedLocally=1 WHERE LocalId=? AND EntryId=? AND AccountKey IN(
                SELECT CAST(COALESCE(z.SourceId,c.SourceId) AS TEXT)||'/'||c.AccountKey
                FROM RemoteSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
                LEFT JOIN RemoteSyncScope z ON z.AccountKey=c.AccountKey WHERE c.PlaylistsEnabled=1 AND s.Enabled=1 AND c.AccountKey<>'')
            """, playlistId, entryId);
    }

    internal static string? ComputePlaylistDeleteSnapshot(SQLiteConnection db, int localId)
    {
        if (db.Find<PlayList>(localId) is not { } playlist) return null;
        var entries = db.Query<PlayListMusic>(
            "SELECT Id,MusicId,SongId,RequestedMusicId,[Order],RemoteSourceId,RemoteAccountKey,RemoteTrackGuid FROM PlayListMusic WHERE PlayListId=? ORDER BY Id",
            localId);
        var builder = new StringBuilder();
        AppendString(builder, playlist.Name ?? "");
        builder.Append(entries.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var entry in entries)
        {
            builder.Append(entry.Id.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(entry.MusicId.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(entry.SongId.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(entry.RequestedMusicId?.ToString(CultureInfo.InvariantCulture) ?? "").Append(':')
                .Append(entry.Order.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(entry.RemoteSourceId?.ToString(CultureInfo.InvariantCulture) ?? "").Append(':');
            AppendString(builder, entry.RemoteAccountKey ?? "");
            AppendString(builder, entry.RemoteTrackGuid ?? "");
        }
        return SnapshotDigest(builder);
    }

    private static string SnapshotDigest(StringBuilder builder) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));

    private static void AppendString(StringBuilder target, string value) =>
        target.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('\n');

    internal static readonly string PlaylistEntriesSql = """
        SELECT * FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id
        """;
}

internal sealed class RemoteSyncConfigurationRow
{
    public int SourceId { get; set; }
    public string AccountKey { get; set; } = "";
    public bool FavoritesEnabled { get; set; }
    public bool PlaylistsEnabled { get; set; }
    public bool PlaybackEnabled { get; set; }
    public long Revision { get; set; }
    public long PlaybackRevision { get; set; }
    public long LastSuccessUnixMs { get; set; }
    public int DataScopeId { get; set; }
    public bool SourceEnabled { get; set; }
    public int SourceConfigurationRevision { get; set; }
    public RemoteSourceKind SourceKind { get; set; }
    public RemoteSyncMode SyncMode { get; set; } = RemoteSyncMode.PullOnly;

    public RemoteSyncSettings ToSettings() => new(SourceId, AccountKey, FavoritesEnabled, PlaylistsEnabled, PlaybackEnabled, Revision, DataScopeId, SourceKind, PlaybackRevision, SyncMode);
}

internal sealed class RemoteSyncFavoritePair
{
    public int SongId { get; set; }
    public string TrackGuid { get; set; } = "";
    public bool Loved { get; set; }
    public long LocalRevision { get; set; }
}

internal enum RemoteSyncPlaylistAddPermission { Unverified, UserApproved, Attempted, Confirmed, Denied }

internal sealed class RemoteSyncPlaylistBinding
{
    public string AccountKey { get; set; } = "";
    public int LocalId { get; set; }
    public string RemoteGuid { get; set; } = "";
    public string? BaseName { get; set; }
    public string? DesiredName { get; set; }
    public bool Detached { get; set; }
    public bool DeleteRequested { get; set; }
    public long DeleteRevision { get; set; }
    public string DeleteSnapshot { get; set; } = "";
    public int DeleteSourceId { get; set; }
    public int DeleteSourceRevision { get; set; } = -1;
    public long DeleteAutoRevision { get; set; } = -1;
    public string DeleteRemoteSnapshot { get; set; } = "";
    public bool CreatedRemotely { get; set; }
    public bool VerificationPending { get; set; }
    public RemoteSyncPlaylistAddPermission AddPermission { get; set; }
}

internal sealed class RemoteSyncPlaylistEntry
{
    public int EntryId { get; set; }
    public string TrackGuid { get; set; } = "";
    public bool DeletedLocally { get; set; }
}

internal sealed class RemoteSyncOperation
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
    public RemoteIssueResolution Resolution { get; set; }
    public bool DeleteRetryAuthorized { get; set; }
}

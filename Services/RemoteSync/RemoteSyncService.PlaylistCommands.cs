using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed partial class RemoteSyncService
{
    private const string UnavailablePullGuidsSql = """
        SELECT RemoteGuid FROM RemoteSyncPlaylistBinding WHERE AccountKey=?1 AND RemoteGuid<>''
        UNION ALL
        SELECT k.RemoteGuid FROM RemoteSyncPlaylistKnown k JOIN PlayList p ON p.Id=k.ImportedCopyId WHERE k.AccountKey=?1
        """;

    public async Task<RemoteSyncPlaylists> GetPlaylistsAsync(int sourceId, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        token = linked.Token;
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        await worker.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var local = await Db.QueryAsync<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id").ConfigureAwait(false);
            if (!worker.Settings.PlaylistsEnabled)
                return new(local.Select(playlist => new RemoteLocalPlaylist(playlist.Id, playlist.Name, false, playlist.CreationOrigin)).ToArray(), []);
            var run = await OpenSyncRunAsync(worker, token).ConfigureAwait(false);
            var bindings = await ReadBindingsAsync(run).ConfigureAwait(false);
            var unavailable = await ReadUnavailablePullGuidsAsync(run).ConfigureAwait(false);
            var remote = await _api.GetPlaylistsAsync(run.Source, token, run.Settings.AccountKey).ConfigureAwait(false);
            var localBound = bindings.ToDictionary(binding => binding.LocalId);
            var remoteBound = bindings.Where(binding => binding.RemoteGuid.Length != 0)
                .ToDictionary(binding => binding.RemoteGuid, StringComparer.Ordinal);
            return new(local.Select(playlist =>
                {
                    localBound.TryGetValue(playlist.Id, out var association);
                    return new RemoteLocalPlaylist(playlist.Id, playlist.Name, association is not null, playlist.CreationOrigin,
                        association?.RemoteGuid == "", association?.RemoteGuid is { Length: > 0 } guid ? guid : null);
                }).ToArray(),
                remote.Select(playlist =>
                {
                    remoteBound.TryGetValue(playlist.Guid, out var binding);
                    bool proof = binding?.CreatedRemotely == true;
                    return new RemotePlaylistSummary(playlist.Guid, playlist.Name, binding is not null,
                        !playlist.WriteDenied && (playlist.Owned || proof), CanWrite(playlist, proof), !playlist.WriteDenied,
                        CanDelete: playlist.CanDeleteFor(run.Capabilities, proof), CanImport: !unavailable.Contains(playlist.Guid));
                }).ToArray(), run.Settings.AccountKey);
        }
        finally { worker.Gate.Release(); }
    }

    public async Task<RemotePlaylistPreview> PreviewPlaylistAsync(int sourceId, int localId, string remoteGuid, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        token = linked.Token;
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        await worker.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var run = await OpenSyncRunAsync(worker, token).ConfigureAwait(false);
            var snapshot = await _api.GetPlaylistAsync(run.Source, remoteGuid, token, run.Settings.AccountKey).ConfigureAwait(false);
            var local = await Db.QueryAsync<PlaylistTrackTitle>("""
                SELECT COALESCE(m.Title,p.RemoteTrackGuid,'') AS Title FROM PlayListMusic p
                LEFT JOIN Music m ON m.Id=COALESCE(p.RequestedMusicId,p.MusicId)
                WHERE p.PlayListId=? ORDER BY p.[Order] DESC,p.Id
                """, localId).ConfigureAwait(false);
            var remote = await Db.QueryAsync<RemoteTrackCandidate>("""
                SELECT r.Href AS TrackGuid,m.Title FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId
                WHERE r.SourceId=?
                """, run.Source.Id).ConfigureAwait(false);
            var titles = remote.ToDictionary(item => item.TrackGuid, item => item.Title, StringComparer.Ordinal);
            return new(local.Select(item => item.Title).ToArray(),
                snapshot.TrackGuids.Select(id => titles.GetValueOrDefault(id) ?? "").ToArray());
        }
        finally { worker.Gate.Release(); }
    }

    public async Task<RemotePlaylistCoverage> CheckPlaylistCoverageAsync(int sourceId, int localId,
        string remoteGuid, string expectedAccountKey, CancellationToken token = default)
    {
        RemotePlaylistCoverage result = default;
        await ChangeAccountStateAsync(sourceId, async run =>
        {
            if (expectedAccountKey.Length == 0 || !string.Equals(run.Settings.AccountKey, expectedAccountKey, StringComparison.Ordinal))
                throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);

            var snapshot = await _api.GetPlaylistAsync(run.Source, remoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (!string.Equals(snapshot.Playlist.Guid, remoteGuid, StringComparison.Ordinal))
                throw new RemoteSyncException(RemoteSyncFailure.InvalidResponse);
            var remoteTracks = snapshot.TrackGuids.ToHashSet(StringComparer.Ordinal);
            await InTransactionAsync(run, db =>
            {
                if (FindBinding(db, run.Scope, localId) is not { Detached: false } binding ||
                    binding.RemoteGuid != remoteGuid || db.Find<PlayList>(localId) is null)
                    throw new RemoteSyncException(RemoteSyncFailure.NotFound);

                var projection = ReadPlaylistProjection(db, run, localId, ReadPlaylistCatalog(db, run));
                int matched = 0, targets = 0, present = 0;
                foreach (var (guid, entries) in projection.Local)
                {
                    if (!projection.Catalog.ContainsKey(guid) || projection.InvalidLinks.Contains(guid)) continue;
                    matched += entries.Count;
                    targets++;
                    if (remoteTracks.Contains(guid)) present++;
                }
                result = new(projection.EntryCount, matched, targets, present);
            }).ConfigureAwait(false);
        }, requireIdentity: true, requirePlaylists: true, token, requestSync: false).ConfigureAwait(false);
        return result;
    }

    public Task BindPlaylistAsync(int sourceId, int localId, string remoteGuid, string? chosenName, CancellationToken token = default) =>
        ChangePlaylistAsync(sourceId, async run =>
        {
            var snapshot = await _api.GetPlaylistAsync(run.Source, remoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (snapshot.Playlist.WriteDenied || !snapshot.Playlist.CanEdit && !run.Capabilities.SupportsUnverifiedPlaylistAdd)
                throw new RemoteSyncException(RemoteSyncFailure.Forbidden);
            bool pending = !CanWrite(snapshot.Playlist, false);
            await InTransactionAsync(run, db =>
            {
                var local = db.Find<PlayList>(localId) ?? throw new InvalidOperationException();
                var old = FindBinding(db, run.Scope, localId);
                if (old is { Detached: false } && old.RemoteGuid.Length != 0 && old.RemoteGuid != remoteGuid)
                    throw new InvalidOperationException();
                if (chosenName is null && local.Name != snapshot.Playlist.Name)
                    throw new ArgumentException(nameof(chosenName));
                var taken = db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistBinding WHERE AccountKey=? AND RemoteGuid=? AND LocalId<>? AND Detached=0",
                    run.Scope, remoteGuid, localId);
                if (taken != 0) throw new InvalidOperationException();
                db.Execute("""
                    INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId,RemoteGuid,DesiredName,VerificationPending,AddPermission) VALUES(?,?,?,?,?,?)
                    ON CONFLICT(AccountKey,LocalId) DO UPDATE SET RemoteGuid=excluded.RemoteGuid,DesiredName=excluded.DesiredName,
                        BaseName=NULL,Detached=0,DeleteRequested=0,DeleteRevision=0,DeleteSnapshot='',VerificationPending=excluded.VerificationPending,
                        AddPermission=CASE WHEN RemoteSyncPlaylistBinding.RemoteGuid=excluded.RemoteGuid AND RemoteSyncPlaylistBinding.AddPermission>=2
                            THEN RemoteSyncPlaylistBinding.AddPermission ELSE excluded.AddPermission END,
                        CreatedRemotely=CASE WHEN RemoteSyncPlaylistBinding.RemoteGuid=excluded.RemoteGuid
                            THEN RemoteSyncPlaylistBinding.CreatedRemotely ELSE 0 END
                    """, run.Scope, localId, remoteGuid, chosenName ?? local.Name, pending,
                    pending ? RemoteSyncPlaylistAddPermission.UserApproved : RemoteSyncPlaylistAddPermission.Unverified);
                if (old?.RemoteGuid != remoteGuid)
                {
                    ClearMembers(db, run.Scope, localId);
                    db.Execute("DELETE FROM RemoteSyncOperation WHERE AccountKey=? AND LocalId=? AND Kind NOT IN ('TrackChoice','Favorite')",
                        run.Scope, localId);
                }
                db.Execute("INSERT OR IGNORE INTO RemoteSyncPlaylistKnown(AccountKey,RemoteGuid) VALUES(?,?)", run.Scope, remoteGuid);
                DeleteOperation(db, run.Scope, "Create", localId, "");
                if (pending) RecordVerificationIssue(db, run.Scope, localId, remoteGuid, local.Name);
                db.Execute("DELETE FROM RemoteSyncPlaylistCreateIntent WHERE SourceId=? AND LocalId=?", sourceId, localId);
                int remainingLocal = db.ExecuteScalar<int>("""
                    SELECT COUNT(*) FROM PlayList p WHERE p.Name=? COLLATE BINARY AND NOT EXISTS(
                        SELECT 1 FROM RemoteSyncPlaylistBinding b WHERE b.AccountKey=? AND b.LocalId=p.Id)
                    """, local.Name, run.Scope);
                if (remainingLocal == 0)
                    DeleteOperation(db, run.Scope, "SameName", 0, local.Name);
            }).ConfigureAwait(false);
        }, requireIdentity: true, token);

    public Task PublishPlaylistAsync(int sourceId, int localId, CancellationToken token = default) =>
        ChangePlaylistAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            if (db.Find<PlayList>(localId) is null) throw new InvalidOperationException();
            var old = FindBinding(db, run.Scope, localId);
            if (old is { Detached: false }) return;
            ClearMembers(db, run.Scope, localId);
            db.Execute("""
                INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId) VALUES(?,?)
                ON CONFLICT(AccountKey,LocalId) DO UPDATE SET RemoteGuid='',BaseName=NULL,DesiredName=NULL,
                    Detached=0,DeleteRequested=0,DeleteSnapshot='',CreatedRemotely=0,VerificationPending=0,AddPermission=0
                """, run.Scope, localId);
        }), requireIdentity: false, token);

    public Task ImportPlaylistAsync(int sourceId, string remoteGuid, CancellationToken token = default) =>
        PullPlaylistsCoreAsync(sourceId, [remoteGuid], null, token);

    public Task<int> PullPlaylistsAsync(int sourceId, IReadOnlyList<string> remoteGuids, string expectedAccountKey,
        CancellationToken token = default) =>
        PullPlaylistsCoreAsync(sourceId, remoteGuids, expectedAccountKey, token);

    private async Task<int> PullPlaylistsCoreAsync(int sourceId, IReadOnlyList<string> remoteGuids, string? expectedAccountKey,
        CancellationToken token)
    {
        int imported = 0;
        string[] selected = remoteGuids.Distinct(StringComparer.Ordinal).ToArray();
        if (selected.Length == 0) return imported;

        await ChangeAccountStateAsync(sourceId, async run =>
        {
            if (expectedAccountKey is not null &&
                (expectedAccountKey.Length == 0 || !string.Equals(run.Settings.AccountKey, expectedAccountKey, StringComparison.Ordinal)))
                throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);

            var unavailable = await ReadUnavailablePullGuidsAsync(run).ConfigureAwait(false);
            try
            {
                foreach (string guid in selected)
                {
                    run.Token.ThrowIfCancellationRequested();
                    if (unavailable.Contains(guid)) continue;
                    var snapshot = await _api.GetPlaylistAsync(run.Source, guid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
                    if (!string.Equals(snapshot.Playlist.Guid, guid, StringComparison.Ordinal))
                        throw new RemoteSyncException(RemoteSyncFailure.InvalidResponse);
                    if (await ImportPlaylistSnapshotAsync(run, snapshot, copyIfReadOnly: true).ConfigureAwait(false)) imported++;
                }
            }
            finally
            {
                // Publish committed playlists even if a later read fails or the settings page closes.
                if (imported != 0 && !_stop.IsCancellationRequested)
                    await _database.PublishRemoteSyncChangesAsync(_stop.Token).ConfigureAwait(false);
            }
        }, requireIdentity: true, requirePlaylists: true, token, requestSync: false).ConfigureAwait(false);
        return imported;
    }

    private async Task<HashSet<string>> ReadUnavailablePullGuidsAsync(SyncRun run)
    {
        var blocked = await Db.QueryAsync<RemoteSyncPlaylistBinding>(UnavailablePullGuidsSql, run.Scope).ConfigureAwait(false);
        return blocked.Select(item => item.RemoteGuid).ToHashSet(StringComparer.Ordinal);
    }

    public Task DetachPlaylistAsync(int sourceId, int localId, bool deleteRemote, CancellationToken token = default) =>
        ChangePlaylistAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            if (deleteRemote) throw new ArgumentException(nameof(deleteRemote));
            if (FindBinding(db, run.Scope, localId) is not { Detached: false }) return;
            DetachPlaylistBinding(db, run.Scope, localId);
        }), requireIdentity: false, token);

    public Task DetachPlaylistPairAsync(int sourceId, int localId, string expectedRemoteGuid, string expectedAccountKey,
        CancellationToken token = default) =>
        ChangePlaylistAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            if (expectedAccountKey.Length == 0 || !string.Equals(run.Settings.AccountKey, expectedAccountKey, StringComparison.Ordinal))
                throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
            if (expectedRemoteGuid.Length == 0 || FindBinding(db, run.Scope, localId) is not { Detached: false } binding ||
                !string.Equals(binding.RemoteGuid, expectedRemoteGuid, StringComparison.Ordinal))
                throw new RemoteSyncException(RemoteSyncFailure.NotFound);
            DetachPlaylistBinding(db, run.Scope, localId);
        }), requireIdentity: false, token);

    private static void DetachPlaylistBinding(SQLiteConnection db, string scope, int localId)
    {
        db.Execute("UPDATE RemoteSyncPlaylistBinding SET Detached=1,DeleteRequested=0,DeleteSnapshot='' WHERE AccountKey=? AND LocalId=?",
            scope, localId);
        db.Execute("DELETE FROM RemoteSyncOperation WHERE AccountKey=? AND LocalId=? AND Kind NOT IN ('TrackChoice','Favorite')",
            scope, localId);
    }

    public Task DeletePlaylistPairAsync(int sourceId, int localId, string expectedRemoteGuid, string expectedAccountKey,
        CancellationToken cancellationToken = default) =>
        ChangePlaylistAsync(sourceId, async run =>
        {
            if (expectedAccountKey.Length == 0 || !string.Equals(run.Settings.AccountKey, expectedAccountKey, StringComparison.Ordinal))
                throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
            RemoteSyncPlaylistBinding? binding = null;
            string? deleteSnapshot = null;
            await InTransactionAsync(run, db =>
            {
                binding = FindBinding(db, run.Scope, localId);
                deleteSnapshot = RemoteSyncStore.ComputePlaylistDeleteSnapshot(db, localId);
            }).ConfigureAwait(false);
            if (expectedRemoteGuid.Length == 0 || binding is not { Detached: false } ||
                !string.Equals(binding.RemoteGuid, expectedRemoteGuid, StringComparison.Ordinal) ||
                deleteSnapshot is null)
                throw new RemoteSyncException(RemoteSyncFailure.NotFound);
            var snapshot = await _api.GetPlaylistAsync(run.Source, expectedRemoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (snapshot.Playlist.Guid != expectedRemoteGuid || !CanDelete(run, binding, snapshot))
                throw new RemoteSyncException(RemoteSyncFailure.Forbidden);
            string remoteDeleteSnapshot = snapshot.GetDeleteFingerprint();
            await InTransactionAsync(run, db =>
            {
                if (FindBinding(db, run.Scope, localId) is not { Detached: false } current || current.RemoteGuid != expectedRemoteGuid)
                    throw new RemoteSyncException(RemoteSyncFailure.NotFound);
                if (current.DeleteRequested && current.DeleteSourceId != 0 && current.DeleteSourceId != run.Source.Id)
                    throw new RemoteSyncException(RemoteSyncFailure.Forbidden);
                if (!string.Equals(RemoteSyncStore.ComputePlaylistDeleteSnapshot(db, localId), deleteSnapshot, StringComparison.Ordinal))
                    throw new RemoteSyncException(RemoteSyncFailure.Rejected);
                db.Execute("""
                    UPDATE RemoteSyncPlaylistBinding SET DeleteRequested=1,DeleteSnapshot=?,DeleteSourceId=?,
                        DeleteSourceRevision=?,DeleteAutoRevision=?,DeleteRemoteSnapshot=? WHERE AccountKey=? AND LocalId=?
                    """, deleteSnapshot, run.Source.Id, run.Source.ConfigurationRevision,
                    run.Settings.AutoPushEnabled ? run.Settings.Revision : -1, remoteDeleteSnapshot, run.Scope, localId);
                if (ReadOperation(db, run.Scope, "Delete", localId, expectedRemoteGuid) is { Attempted: false })
                    DeleteOperation(db, run.Scope, "Delete", localId, expectedRemoteGuid);
            }).ConfigureAwait(false);
        }, requireIdentity: true, cancellationToken);

    private Task ChangePlaylistAsync(int sourceId, Func<SyncRun, Task> action, bool requireIdentity, CancellationToken token) =>
        ChangeAccountStateAsync(sourceId, action, requireIdentity, requirePlaylists: true, token);

    private async Task ChangeAccountStateAsync(int sourceId, Func<SyncRun, Task> action, bool requireIdentity,
        bool requirePlaylists, CancellationToken token, bool requestSync = true)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        var worker = await GetWorkerAsync(sourceId, linked.Token).ConfigureAwait(false);
        await worker.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var run = await OpenSyncRunAsync(worker, linked.Token, requireIdentity, requirePlaylists).ConfigureAwait(false);
            var accountGate = GetAccountGate(run.Settings.AccountKey);
            await accountGate.WaitAsync(run.Token).ConfigureAwait(false);
            try { await action(run).ConfigureAwait(false); }
            finally { accountGate.Release(); }
        }
        finally { worker.Gate.Release(); }
        if (requestSync) RequestSync(sourceId);
    }

    private async Task<SyncRun> OpenSyncRunAsync(SourceWorker worker, CancellationToken token, bool requireIdentity = true,
        bool requirePlaylists = true)
    {
        var settings = worker.Settings;
        if (!settings.Enabled || requirePlaylists && !settings.PlaylistsEnabled)
            throw new RemoteSyncException(RemoteSyncFailure.Forbidden);
        var source = await GetSourceAsync(settings.SourceId).ConfigureAwait(false);
        if (requireIdentity)
        {
            var identity = await _api.GetIdentityAsync(source, token).ConfigureAwait(false);
            settings = await VerifyOrEnrollAsync(worker, source, identity, token).ConfigureAwait(false);
        }
        if (settings.AccountKey.Length == 0) throw new RemoteSyncException(RemoteSyncFailure.Authentication);
        return new(settings, source, Capabilities(source.Kind), RemoteSyncStore.Scope(settings), token);
    }

    private static bool CanDelete(SyncRun run, RemoteSyncPlaylistBinding binding, RemotePlaylistSnapshot snapshot) =>
        snapshot.Playlist.CanDeleteFor(run.Capabilities, binding.CreatedRemotely) && snapshot.NonAudioEntryCount == 0;

    private static bool CanWrite(RemotePlaylist playlist, bool ownCreation) =>
        !playlist.WriteDenied && (playlist.CanEdit || ownCreation);

    private static PlaylistCreationOrigin CreationOrigin(RemoteSourceKind kind) => kind switch
    {
        RemoteSourceKind.FeiNiu => PlaylistCreationOrigin.FeiNiu,
        RemoteSourceKind.Jellyfin => PlaylistCreationOrigin.Jellyfin,
        RemoteSourceKind.Navidrome => PlaylistCreationOrigin.Navidrome,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private Task<List<RemoteSyncPlaylistBinding>> ReadBindingsAsync(SyncRun run) =>
        Db.QueryAsync<RemoteSyncPlaylistBinding>("SELECT * FROM RemoteSyncPlaylistBinding WHERE AccountKey=? AND Detached=0 ORDER BY LocalId", run.Scope);

    private static RemoteSyncPlaylistBinding? FindBinding(SQLiteConnection db, string scope, int localId) =>
        db.FindWithQuery<RemoteSyncPlaylistBinding>("SELECT * FROM RemoteSyncPlaylistBinding WHERE AccountKey=? AND LocalId=?", scope, localId);

    private static void ClearMembers(SQLiteConnection db, string scope, int localId)
    {
        db.Execute("DELETE FROM RemoteSyncPlaylistMember WHERE AccountKey=? AND LocalId=?", scope, localId);
        db.Execute("DELETE FROM RemoteSyncPlaylistEntry WHERE AccountKey=? AND LocalId=?", scope, localId);
    }

    private async Task<bool> ImportPlaylistSnapshotAsync(SyncRun run, RemotePlaylistSnapshot snapshot, bool copyIfReadOnly)
    {
        bool created = false;
        await InTransactionAsync(run, db =>
        {
            bool bind = CanWrite(snapshot.Playlist, false);
            if (!bind && !copyIfReadOnly) return;
            if (db.ExecuteScalar<int>("SELECT 1 FROM (" + UnavailablePullGuidsSql + ") WHERE RemoteGuid=?2 LIMIT 1",
                run.Scope, snapshot.Playlist.Guid) != 0) return;
            var playlist = new PlayList
            {
                Name = snapshot.Playlist.Name,
                CreationOrigin = bind ? CreationOrigin(run.Source.Kind) : PlaylistCreationOrigin.Local,
                SortOrder = db.ExecuteScalar<int>("SELECT COALESCE(MAX(SortOrder),0)+1 FROM PlayList")
            };
            db.Insert(playlist);
            if (bind)
            {
                db.Execute("INSERT OR REPLACE INTO RemoteSyncPlaylistNameOrigin(PlaylistId,AccountKey) VALUES(?,?)", playlist.Id, run.Scope);
                db.Execute("INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId,RemoteGuid,BaseName) VALUES(?,?,?,?)",
                    run.Scope, playlist.Id, snapshot.Playlist.Guid, snapshot.Playlist.Name);
            }
            var catalog = RemoteTrackEligibility.ReadPlaylistTracks(db, run.Source.Id, snapshot.Entries);
            int order = snapshot.Entries.Count;
            foreach (var track in snapshot.Entries)
            {
                string guid = track.TrackGuid;
                catalog.TryGetValue(guid, out var song);
                var entry = InsertRemoteEntry(db, run, playlist.Id, guid, song, order--);
                if (bind)
                {
                    LinkEntry(db, run.Scope, playlist.Id, entry.Id, guid);
                    SaveBaseMember(db, run.Scope, playlist.Id, guid);
                }
            }
            db.Execute("""
                INSERT INTO RemoteSyncPlaylistKnown(AccountKey,RemoteGuid,ImportedCopyId) VALUES(?,?,?)
                ON CONFLICT(AccountKey,RemoteGuid) DO UPDATE SET ImportedCopyId=excluded.ImportedCopyId
                """, run.Scope, snapshot.Playlist.Guid, bind ? (int?)null : playlist.Id);
            RemoteSyncStore.AdvanceRevision(db);
            run.NeedsPublication = true;
            created = true;
        }).ConfigureAwait(false);
        return created;
    }

    private static PlayListMusic InsertRemoteEntry(SQLiteConnection db, SyncRun run, int playlistId, string guid, RemoteTrackCandidate? song, int order)
    {
        var entry = new PlayListMusic
        {
            PlayListId = playlistId, MusicId = song?.MusicId ?? 0, SongId = song?.SongId ?? 0,
            Order = order, RemoteTrackGuid = guid, RemoteSourceId = run.Source.Id, RemoteAccountKey = run.Settings.AccountKey
        };
        db.Insert(entry);
        return entry;
    }

    private static void LinkEntry(SQLiteConnection db, string scope, int localId, int entryId, string guid) =>
        db.Execute("INSERT OR IGNORE INTO RemoteSyncPlaylistEntry(AccountKey,LocalId,EntryId,TrackGuid) VALUES(?,?,?,?)",
            scope, localId, entryId, guid);

    private static void SaveBaseMember(SQLiteConnection db, string scope, int localId, string guid) =>
        db.Execute("INSERT OR IGNORE INTO RemoteSyncPlaylistMember(AccountKey,LocalId,TrackGuid) VALUES(?,?,?)", scope, localId, guid);

    private sealed class PlaylistTrackTitle
    {
        public string Title { get; set; } = "";
    }
}

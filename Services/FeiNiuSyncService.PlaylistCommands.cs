using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed partial class FeiNiuSyncService
{
    public async Task<FeiNiuSyncPlaylists> GetPlaylistsAsync(int sourceId, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        token = linked.Token;
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        await worker.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var local = await Db.QueryAsync<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id").ConfigureAwait(false);
            if (!worker.Settings.PlaylistsEnabled)
                return new(local.Select(playlist => new FeiNiuLocalPlaylist(playlist.Id, playlist.Name, false, playlist.CreationOrigin)).ToArray(), []);
            var run = await OpenSyncRunAsync(worker, token).ConfigureAwait(false);
            var bindings = await ReadBindingsAsync(run).ConfigureAwait(false);
            var remote = await _api.GetPlaylistsAsync(run.Source, token, run.Settings.AccountKey).ConfigureAwait(false);
            var localBound = bindings.ToDictionary(binding => binding.LocalId);
            var remoteBound = bindings.Where(binding => binding.RemoteGuid.Length != 0)
                .ToDictionary(binding => binding.RemoteGuid, StringComparer.Ordinal);
            return new(local.Select(playlist =>
                {
                    localBound.TryGetValue(playlist.Id, out var association);
                    return new FeiNiuLocalPlaylist(playlist.Id, playlist.Name, association is not null, playlist.CreationOrigin,
                        association?.RemoteGuid == "", association?.RemoteGuid is { Length: > 0 } guid ? guid : null);
                }).ToArray(),
                remote.Select(playlist =>
                {
                    remoteBound.TryGetValue(playlist.Guid, out var binding);
                    bool proof = binding?.CreatedRemotely == true;
                    return new FeiNiuRemotePlaylist(playlist.Guid, playlist.Name, binding is not null,
                        !playlist.WriteDenied && (playlist.Owned || proof), CanWrite(playlist, proof), !playlist.WriteDenied);
                }).ToArray(), run.Settings.AccountKey);
        }
        finally { worker.Gate.Release(); }
    }

    public async Task<FeiNiuPlaylistPreview> PreviewPlaylistAsync(int sourceId, int localId, string remoteGuid, CancellationToken token = default)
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
            var remote = await Db.QueryAsync<FeiNiuTrackCandidate>("""
                SELECT r.Href AS TrackGuid,m.Title FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId
                WHERE r.SourceId=?
                """, run.Source.Id).ConfigureAwait(false);
            var titles = remote.ToDictionary(item => item.TrackGuid, item => item.Title, StringComparer.Ordinal);
            return new(local.Select(item => item.Title).ToArray(),
                snapshot.TrackGuids.Select(id => titles.GetValueOrDefault(id) ?? "").ToArray());
        }
        finally { worker.Gate.Release(); }
    }

    public Task BindPlaylistAsync(int sourceId, int localId, string remoteGuid, string? chosenName, CancellationToken token = default) =>
        ChangePlaylistAsync(sourceId, async run =>
        {
            var snapshot = await _api.GetPlaylistAsync(run.Source, remoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (snapshot.Playlist.WriteDenied)
                throw new FeiNiuSyncException(FeiNiuSyncFailure.Forbidden);
            bool pending = !CanWrite(snapshot.Playlist, false);
            await InTransactionAsync(run, db =>
            {
                var local = db.Find<PlayList>(localId) ?? throw new InvalidOperationException();
                var old = FindBinding(db, run.Scope, localId);
                if (old is { Detached: false } && old.RemoteGuid.Length != 0 && old.RemoteGuid != remoteGuid)
                    throw new InvalidOperationException();
                if (chosenName is null && local.Name != snapshot.Playlist.Name)
                    throw new ArgumentException(nameof(chosenName));
                var taken = db.ExecuteScalar<int>("SELECT COUNT(*) FROM FeiNiuPlaylistBinding WHERE AccountKey=? AND RemoteGuid=? AND LocalId<>? AND Detached=0",
                    run.Scope, remoteGuid, localId);
                if (taken != 0) throw new InvalidOperationException();
                db.Execute("""
                    INSERT INTO FeiNiuPlaylistBinding(AccountKey,LocalId,RemoteGuid,DesiredName,VerificationPending,AddPermission) VALUES(?,?,?,?,?,?)
                    ON CONFLICT(AccountKey,LocalId) DO UPDATE SET RemoteGuid=excluded.RemoteGuid,DesiredName=excluded.DesiredName,
                        BaseName=NULL,Detached=0,DeleteRequested=0,DeleteRevision=0,VerificationPending=excluded.VerificationPending,
                        AddPermission=CASE WHEN FeiNiuPlaylistBinding.RemoteGuid=excluded.RemoteGuid AND FeiNiuPlaylistBinding.AddPermission>=2
                            THEN FeiNiuPlaylistBinding.AddPermission ELSE excluded.AddPermission END,
                        CreatedRemotely=CASE WHEN FeiNiuPlaylistBinding.RemoteGuid=excluded.RemoteGuid
                            THEN FeiNiuPlaylistBinding.CreatedRemotely ELSE 0 END
                    """, run.Scope, localId, remoteGuid, chosenName ?? local.Name, pending,
                    pending ? FeiNiuPlaylistAddPermission.UserApproved : FeiNiuPlaylistAddPermission.Unverified);
                if (old?.RemoteGuid != remoteGuid)
                {
                    ClearMembers(db, run.Scope, localId);
                    db.Execute("DELETE FROM FeiNiuSyncOperation WHERE AccountKey=? AND LocalId=? AND Kind NOT IN ('TrackChoice','Favorite')",
                        run.Scope, localId);
                }
                db.Execute("INSERT OR IGNORE INTO FeiNiuPlaylistKnown(AccountKey,RemoteGuid) VALUES(?,?)", run.Scope, remoteGuid);
                DeleteOperation(db, run.Scope, "Create", localId, "");
                if (pending) RecordVerificationIssue(db, run.Scope, localId, remoteGuid, local.Name);
                db.Execute("DELETE FROM FeiNiuPlaylistCreateIntent WHERE SourceId=? AND LocalId=?", sourceId, localId);
                int remainingLocal = db.ExecuteScalar<int>("""
                    SELECT COUNT(*) FROM PlayList p WHERE p.Name=? COLLATE BINARY AND NOT EXISTS(
                        SELECT 1 FROM FeiNiuPlaylistBinding b WHERE b.AccountKey=? AND b.LocalId=p.Id)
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
                INSERT INTO FeiNiuPlaylistBinding(AccountKey,LocalId) VALUES(?,?)
                ON CONFLICT(AccountKey,LocalId) DO UPDATE SET RemoteGuid='',BaseName=NULL,DesiredName=NULL,
                    Detached=0,DeleteRequested=0,CreatedRemotely=0,VerificationPending=0,AddPermission=0
                """, run.Scope, localId);
        }), requireIdentity: false, token);

    public Task ImportPlaylistAsync(int sourceId, string remoteGuid, CancellationToken token = default) =>
        ChangePlaylistAsync(sourceId, async run =>
        {
            var snapshot = await _api.GetPlaylistAsync(run.Source, remoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (await ImportPlaylistSnapshotAsync(run, snapshot, copyIfReadOnly: true).ConfigureAwait(false))
                await _database.PublishFeiNiuChangesAsync(run.Token).ConfigureAwait(false);
        }, requireIdentity: true, token);

    public Task DetachPlaylistAsync(int sourceId, int localId, bool deleteRemote, CancellationToken token = default) =>
        ChangePlaylistAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            if (deleteRemote) throw new ArgumentException(nameof(deleteRemote));
            if (FindBinding(db, run.Scope, localId) is not { Detached: false }) return;
            db.Execute("UPDATE FeiNiuPlaylistBinding SET Detached=1,DeleteRequested=0 WHERE AccountKey=? AND LocalId=?",
                run.Scope, localId);
            db.Execute("DELETE FROM FeiNiuSyncOperation WHERE AccountKey=? AND LocalId=? AND Kind NOT IN ('TrackChoice','Favorite')",
                run.Scope, localId);
        }), requireIdentity: false, token);

    public Task DeletePlaylistPairAsync(int sourceId, int localId, string expectedRemoteGuid, string expectedAccountKey,
        CancellationToken cancellationToken = default) =>
        ChangePlaylistAsync(sourceId, run => InTransactionAsync(run, db =>
        {
            if (expectedAccountKey.Length == 0 || !string.Equals(run.Settings.AccountKey, expectedAccountKey, StringComparison.Ordinal))
                throw new FeiNiuSyncException(FeiNiuSyncFailure.AccountChanged);
            var binding = FindBinding(db, run.Scope, localId);
            if (expectedRemoteGuid.Length == 0 || binding is not { Detached: false } ||
                !string.Equals(binding.RemoteGuid, expectedRemoteGuid, StringComparison.Ordinal))
                throw new FeiNiuSyncException(FeiNiuSyncFailure.NotFound);
            db.Execute("UPDATE FeiNiuPlaylistBinding SET DeleteRequested=1,DeleteRevision=? WHERE AccountKey=? AND LocalId=?",
                ReadLibraryRevision(db), run.Scope, localId);
        }), requireIdentity: true, cancellationToken);

    private Task ChangePlaylistAsync(int sourceId, Func<SyncRun, Task> action, bool requireIdentity, CancellationToken token) =>
        ChangeAccountStateAsync(sourceId, action, requireIdentity, requirePlaylists: true, token);

    private async Task ChangeAccountStateAsync(int sourceId, Func<SyncRun, Task> action, bool requireIdentity,
        bool requirePlaylists, CancellationToken token)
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
        RequestSync(sourceId);
    }

    private async Task<SyncRun> OpenSyncRunAsync(SourceWorker worker, CancellationToken token, bool requireIdentity = true,
        bool requirePlaylists = true)
    {
        var settings = worker.Settings;
        if (!settings.Enabled || requirePlaylists && !settings.PlaylistsEnabled)
            throw new FeiNiuSyncException(FeiNiuSyncFailure.Forbidden);
        var source = await GetSourceAsync(settings.SourceId).ConfigureAwait(false);
        if (requireIdentity)
        {
            var identity = await _api.GetIdentityAsync(source, token).ConfigureAwait(false);
            settings = await VerifyOrEnrollAsync(worker, source, identity, token).ConfigureAwait(false);
        }
        if (settings.AccountKey.Length == 0) throw new FeiNiuSyncException(FeiNiuSyncFailure.Authentication);
        return new(settings, source, FeiNiuSyncStore.Scope(settings), token);
    }

    private static bool CanWrite(FeiNiuPlaylist playlist, bool ownCreation) =>
        !playlist.WriteDenied && (playlist.Owned && playlist.CanEdit || ownCreation);

    private Task<List<FeiNiuPlaylistBinding>> ReadBindingsAsync(SyncRun run) =>
        Db.QueryAsync<FeiNiuPlaylistBinding>("SELECT * FROM FeiNiuPlaylistBinding WHERE AccountKey=? AND Detached=0 ORDER BY LocalId", run.Scope);

    private static FeiNiuPlaylistBinding? FindBinding(SQLiteConnection db, string scope, int localId) =>
        db.FindWithQuery<FeiNiuPlaylistBinding>("SELECT * FROM FeiNiuPlaylistBinding WHERE AccountKey=? AND LocalId=?", scope, localId);

    private static void ClearMembers(SQLiteConnection db, string scope, int localId)
    {
        db.Execute("DELETE FROM FeiNiuPlaylistMember WHERE AccountKey=? AND LocalId=?", scope, localId);
        db.Execute("DELETE FROM FeiNiuPlaylistEntry WHERE AccountKey=? AND LocalId=?", scope, localId);
    }

    private async Task<bool> ImportPlaylistSnapshotAsync(SyncRun run, FeiNiuPlaylistSnapshot snapshot, bool copyIfReadOnly)
    {
        bool created = false;
        await InTransactionAsync(run, db =>
        {
            bool bind = CanWrite(snapshot.Playlist, false);
            if (!bind && !copyIfReadOnly) return;
            if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM FeiNiuPlaylistBinding WHERE AccountKey=? AND RemoteGuid=?",
                run.Scope, snapshot.Playlist.Guid) != 0) return;
            var playlist = new PlayList
            {
                Name = snapshot.Playlist.Name,
                CreationOrigin = bind ? PlaylistCreationOrigin.FeiNiu : PlaylistCreationOrigin.Local,
                SortOrder = db.ExecuteScalar<int>("SELECT COALESCE(MAX(SortOrder),0)+1 FROM PlayList")
            };
            db.Insert(playlist);
            if (bind)
            {
                db.Execute("INSERT OR REPLACE INTO FeiNiuPlaylistNameOrigin(PlaylistId,AccountKey) VALUES(?,?)", playlist.Id, run.Scope);
                db.Execute("INSERT INTO FeiNiuPlaylistBinding(AccountKey,LocalId,RemoteGuid,BaseName) VALUES(?,?,?,?)",
                    run.Scope, playlist.Id, snapshot.Playlist.Guid, snapshot.Playlist.Name);
            }
            var catalog = FeiNiuTrackEligibility.ReadSource(db, run.Source.Id).ToDictionary(track => track.TrackGuid, StringComparer.Ordinal);
            int order = snapshot.TrackGuids.Count;
            foreach (string guid in snapshot.TrackGuids)
            {
                catalog.TryGetValue(guid, out var song);
                var entry = InsertRemoteEntry(db, run, playlist.Id, guid, song, order--);
                if (bind)
                {
                    LinkEntry(db, run.Scope, playlist.Id, entry.Id, guid);
                    SaveBaseMember(db, run.Scope, playlist.Id, guid);
                }
            }
            db.Execute("INSERT OR IGNORE INTO FeiNiuPlaylistKnown(AccountKey,RemoteGuid) VALUES(?,?)",
                run.Scope, snapshot.Playlist.Guid);
            FeiNiuSyncStore.AdvanceRevision(db);
            run.NeedsPublication = true;
            created = true;
        }).ConfigureAwait(false);
        return created;
    }

    private static PlayListMusic InsertRemoteEntry(SQLiteConnection db, SyncRun run, int playlistId, string guid, FeiNiuTrackCandidate? song, int order)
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
        db.Execute("INSERT OR IGNORE INTO FeiNiuPlaylistEntry(AccountKey,LocalId,EntryId,TrackGuid) VALUES(?,?,?,?)",
            scope, localId, entryId, guid);

    private static void SaveBaseMember(SQLiteConnection db, string scope, int localId, string guid) =>
        db.Execute("INSERT OR IGNORE INTO FeiNiuPlaylistMember(AccountKey,LocalId,TrackGuid) VALUES(?,?,?)", scope, localId, guid);

    private sealed class PlaylistTrackTitle
    {
        public string Title { get; set; } = "";
    }
}

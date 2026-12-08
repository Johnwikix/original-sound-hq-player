using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed partial class RemoteSyncService
{
    private const string UnboundLocalPlaylistsSql = """
        SELECT p.* FROM PlayList p WHERE p.Id>0 AND COALESCE(p.CreationOrigin,0) IN (0,4)
            AND NOT EXISTS(SELECT 1 FROM RemoteSyncPlaylistBinding b WHERE b.AccountKey=?1 AND b.LocalId=p.Id)
            AND NOT EXISTS(SELECT 1 FROM RemoteSyncPlaylistNameOrigin o WHERE o.PlaylistId=p.Id AND o.AccountKey<>?1)
            AND NOT EXISTS(SELECT 1 FROM RemoteSyncPlaylistCreateIntent i WHERE i.SourceId=?2 AND i.LocalId=p.Id
                AND i.AccountKey<>'' AND i.AccountKey<>?3)
            AND NOT EXISTS(SELECT 1 FROM RemoteSyncOperation o WHERE o.AccountKey=?1 AND o.Kind='Create'
                AND (o.LocalId=p.Id OR (o.Attempted=1 AND o.Title=p.Name COLLATE BINARY)))
            AND NOT EXISTS(SELECT 1 FROM PlayList other WHERE other.Id<>p.Id AND other.Name=p.Name COLLATE BINARY)
        """;

    private async Task<bool> SyncPlaylistsAsync(SyncRun run)
    {
        var remote = await _api.GetPlaylistIndexAsync(run.Source, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
        var visible = remote.ToDictionary(item => item.Guid, StringComparer.Ordinal);
        bool changed = await DiscoverPlaylistsAsync(run, remote).ConfigureAwait(false);
        var remoteNames = remote.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        await InTransactionAsync(run, db =>
        {
            db.Execute("""
                DELETE FROM RemoteSyncPlaylistCreateIntent WHERE SourceId=? AND EXISTS(
                    SELECT 1 FROM RemoteSyncPlaylistBinding b WHERE b.AccountKey=? AND b.LocalId=RemoteSyncPlaylistCreateIntent.LocalId)
                """, run.Source.Id, run.Scope);
            if (!run.AllowPush) return;
            var queued = db.Query<PlayList>("""
                SELECT p.* FROM RemoteSyncPlaylistCreateIntent i JOIN PlayList p ON p.Id=i.LocalId
                WHERE i.SourceId=? AND (i.AccountKey='' OR i.AccountKey=?) AND COALESCE(p.CreationOrigin,0) IN (0,4)
                    AND NOT EXISTS(SELECT 1 FROM PlayList other WHERE other.Id<>p.Id AND other.Name=p.Name COLLATE BINARY)
                """, run.Source.Id, run.Settings.AccountKey);
            foreach (var local in queued)
            {
                if (remoteNames.Contains(local.Name)) continue;
                db.Execute("INSERT OR IGNORE INTO RemoteSyncPlaylistBinding(AccountKey,LocalId) VALUES(?,?)", run.Scope, local.Id);
                db.Execute("DELETE FROM RemoteSyncPlaylistCreateIntent WHERE SourceId=? AND LocalId=?", run.Source.Id, local.Id);
            }
        }).ConfigureAwait(false);
        await InTransactionAsync(run, db =>
        {
            if (!RestorePlaceholders(db, run)) return;
            changed = true;
            run.NeedsPublication = true;
        }).ConfigureAwait(false);
        var bindings = await ReadBindingsAsync(run).ConfigureAwait(false);
        List<PlayList> backfill = [];
        if (run.IsManual && run.AllowPush)
        {
            await InTransactionAsync(run, db =>
                backfill = db.Query<PlayList>(UnboundLocalPlaylistsSql + " ORDER BY p.Id", run.Scope, run.Source.Id,
                    run.Settings.AccountKey)).ConfigureAwait(false);
            backfill.RemoveAll(local => remoteNames.Contains(local.Name) || string.IsNullOrWhiteSpace(local.Name) ||
                local.Name.Length > run.Capabilities.MaxPlaylistNameLength || local.Name.Any(char.IsControl));
        }
        PlaylistCatalog? catalog = null;
        if (bindings.Count != 0 || backfill.Count != 0)
            await InTransactionAsync(run, db => catalog = ReadPlaylistCatalog(db, run)).ConfigureAwait(false);
        foreach (var binding in bindings)
        {
            run.Token.ThrowIfCancellationRequested();
            var local = await Db.FindAsync<PlayList>(binding.LocalId).ConfigureAwait(false);
            if (local is null) continue;
            if (binding.RemoteGuid.Length == 0)
            {
                if (!run.AllowPush) continue;
                var created = await CreateRemotePlaylistAsync(run, local, remoteNames).ConfigureAwait(false);
                if (created is not null)
                {
                    remoteNames.Add(local.Name);
                    if (run.IsManual)
                        changed |= await SyncBoundPlaylistAsync(run, created, local, catalog!).ConfigureAwait(false);
                }
                continue;
            }

            if (binding.DeleteRequested && !CanRunPlaylistDelete(run, binding))
            {
                if (binding.DeleteSourceId == 0 || binding.DeleteSourceId == run.Source.Id && binding.DeleteSourceRevision != run.Source.ConfigurationRevision)
                    await SaveIssueAsync(run, "Delete", local.Id, binding.RemoteGuid, local.Name).ConfigureAwait(false);
                else if (binding.DeleteSourceId == run.Source.Id)
                    run.ReconciliationPending = true;
                continue;
            }

            if (!visible.ContainsKey(binding.RemoteGuid))
            {
                await SaveIssueAsync(run, binding.DeleteRequested ? "Delete" : "Unavailable", local.Id, binding.RemoteGuid, local.Name)
                    .ConfigureAwait(false);
                continue;
            }
            changed |= await SyncBoundPlaylistAsync(run, binding, local, catalog!).ConfigureAwait(false);
        }
        foreach (var local in backfill)
        {
            var created = await CreateRemotePlaylistAsync(run, local, remoteNames,
                db => CanBackfillPlaylist(db, run, local, catalog!)).ConfigureAwait(false);
            if (created is null) continue;
            remoteNames.Add(local.Name);
            changed |= await SyncBoundPlaylistAsync(run, created, local, catalog!).ConfigureAwait(false);
        }
        return changed;
    }

    private static bool CanBackfillPlaylist(SQLiteConnection db, SyncRun run, PlayList local, PlaylistCatalog catalog)
    {
        // Save intent and the first write attempt together, after checking the current library state.
        if (db.FindWithQuery<PlayList>(UnboundLocalPlaylistsSql + " AND p.Id=?4", run.Scope, run.Source.Id,
            run.Settings.AccountKey, local.Id)?.Name != local.Name) return false;
        var projection = ReadPlaylistProjection(db, run, local.Id, catalog);
        return projection.EntryCount == 0 || projection.Local.Any(member => !projection.InvalidLinks.Contains(member.Key) &&
            catalog.ByGuid.ContainsKey(member.Key) && member.Value.Any(entry => IsCurrentMember(db, run, entry, member.Key)));
    }

    private async Task<bool> SyncBoundPlaylistAsync(SyncRun run, RemoteSyncPlaylistBinding binding, PlayList local,
        PlaylistCatalog catalog, bool sameNameOnly = false)
    {
        RemotePlaylistSnapshot snapshot;
        try { snapshot = await _api.GetPlaylistAsync(run.Source, binding.RemoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false); }
        catch (RemoteSyncException error) when (error.Failure is RemoteSyncFailure.Forbidden or RemoteSyncFailure.NotFound)
        {
            await SaveIssueAsync(run, "Unavailable", local.Id, binding.RemoteGuid, local.Name).ConfigureAwait(false);
            return false;
        }
        if (sameNameOnly && (binding.DeleteRequested || snapshot.Playlist.Name != local.Name)) return false;
        if (binding.DeleteRequested)
        {
            if (!CanRunPlaylistDelete(run, binding)) return false;
            return await DeleteRemotePlaylistAsync(run, binding, local, snapshot).ConfigureAwait(false);
        }

        bool changed = await ReconcileFeiNiuMirrorsAsync(run, binding, local, snapshot, catalog, sameNameOnly).ConfigureAwait(false);
        bool canWrite = CanWrite(snapshot.Playlist, binding.CreatedRemotely);
        if (binding.VerificationPending && !snapshot.Playlist.WriteDenied &&
            (canWrite || run.Capabilities.SupportsUnverifiedPlaylistAdd))
        {
            var partial = await SyncPartiallyAuthorizedPlaylistAsync(run, binding, local, snapshot, catalog, canWrite)
                .ConfigureAwait(false);
            changed |= partial.Changed;
            if (!canWrite || partial.Unsettled) return changed;
        }
        else if (!canWrite)
        {
            await InTransactionAsync(run, db => DeleteOperation(db, run.Scope, "Verification", local.Id, binding.RemoteGuid))
                .ConfigureAwait(false);
            await SaveIssueAsync(run, "Unavailable", local.Id, binding.RemoteGuid, local.Name).ConfigureAwait(false);
            return changed;
        }

        await InTransactionAsync(run, db =>
        {
            DeleteOperation(db, run.Scope, "Unavailable", local.Id, binding.RemoteGuid);
            if (binding.VerificationPending)
            {
                db.Execute("UPDATE RemoteSyncPlaylistBinding SET VerificationPending=0 WHERE AccountKey=? AND LocalId=?",
                    run.Scope, local.Id);
                DeleteOperation(db, run.Scope, "Verification", local.Id, binding.RemoteGuid);
            }
        }).ConfigureAwait(false);

        if (!sameNameOnly) changed |= await SyncPlaylistNameAsync(run, binding, local, snapshot.Playlist.Name).ConfigureAwait(false);
        changed |= await SyncPlaylistMembersAsync(run, binding, local, snapshot, catalog, sameNameOnly).ConfigureAwait(false);
        return changed;
    }

    private async Task<bool> ReconcileFeiNiuMirrorsAsync(SyncRun run, RemoteSyncPlaylistBinding binding, PlayList local,
        RemotePlaylistSnapshot snapshot, PlaylistCatalog catalog, bool sameNameOnly)
    {
        if (run.Source.Kind != RemoteSourceKind.FeiNiu || snapshot.Entries.Count == 0) return false;

        bool changed = false;
        await InTransactionAsync(run, db =>
        {
            if (FindBinding(db, run.Scope, local.Id) is not { Detached: false, DeleteRequested: false } current ||
                current.RemoteGuid != binding.RemoteGuid || snapshot.Playlist.Guid != current.RemoteGuid) return;
            if (sameNameOnly && db.Find<PlayList>(local.Id)?.Name != local.Name) return;
            if (db.ExecuteScalar<int>("""
                SELECT 1 FROM PlayListMusic mirror WHERE mirror.PlayListId=? AND mirror.RemoteSourceId=?
                AND mirror.RemoteAccountKey=? AND mirror.RemoteTrackGuid<>'' AND mirror.RequestedMusicId IS NULL
                AND EXISTS(SELECT 1 FROM PlayListMusic original WHERE original.PlayListId=mirror.PlayListId AND original.SongId=mirror.SongId
                    AND original.Id<mirror.Id AND original.[Order]>mirror.[Order] AND original.RemoteSourceId IS NULL AND original.RequestedMusicId IS NULL)
                LIMIT 1
                """, local.Id, run.Source.Id, run.Settings.AccountKey) == 0) return;

            var remoteCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string guid in snapshot.TrackGuids) remoteCounts[guid] = remoteCounts.GetValueOrDefault(guid) + 1;
            var plan = ReadPlaylistProjection(db, run, local.Id, catalog);
            foreach (var (guid, entries) in plan.Local)
            {
                run.Token.ThrowIfCancellationRequested();
                if (entries.Count != 2 || remoteCounts.GetValueOrDefault(guid) != 1 || plan.InvalidLinks.Contains(guid) ||
                    !plan.Base.Contains(guid) || plan.Operations.ContainsKey(guid) ||
                    !catalog.ByGuid.TryGetValue(guid, out var track)) continue;

                var original = entries[0];
                var mirror = entries[1];
                if (original.RemoteSourceId is not null) (original, mirror) = (mirror, original);
                if (original.Id >= mirror.Id || original.Order <= mirror.Order || original.RemoteSourceId is not null ||
                    !string.IsNullOrEmpty(original.RemoteTrackGuid) || !string.IsNullOrEmpty(original.RemoteAccountKey) ||
                    original.RequestedMusicId is not null || mirror.RequestedMusicId is not null ||
                    mirror.RemoteSourceId != run.Source.Id || mirror.RemoteAccountKey != run.Settings.AccountKey ||
                    mirror.RemoteTrackGuid != guid || mirror.MusicId != track.MusicId || original.SongId != track.SongId ||
                    mirror.SongId != track.SongId || !plan.PairedEntries.Contains(mirror.Id)) continue;

                // Retire an imported mirror only when its original local occurrence and its current account link still exist.
                if (db.ExecuteScalar<int>("""
                    SELECT 1 FROM Music WHERE Id=? AND SongId=? AND SourceId=0 AND IsMissing=0 AND IsDetached=0
                    AND EXISTS(SELECT 1 FROM RemoteSyncPlaylistEntry WHERE AccountKey=?3 AND LocalId=?4 AND EntryId=?5 AND TrackGuid=?6 AND DeletedLocally=0)
                    AND NOT EXISTS(SELECT 1 FROM RemoteSyncPlaylistEntry WHERE LocalId=?4 AND EntryId=?5 AND (AccountKey<>?3 OR TrackGuid<>?6))
                    AND NOT EXISTS(SELECT 1 FROM RemoteSyncOperation WHERE AccountKey=?3 AND LocalId=?4 AND Kind='VerificationAdd' AND ItemKey=?6)
                    """, original.MusicId, track.SongId, run.Scope, local.Id, mirror.Id, guid) == 0) continue;
                LinkEntry(db, run.Scope, local.Id, original.Id, guid);
                db.Execute("DELETE FROM RemoteSyncPlaylistEntry WHERE AccountKey=? AND LocalId=? AND EntryId=? AND TrackGuid=?",
                    run.Scope, local.Id, mirror.Id, guid);
                db.Execute("DELETE FROM PlayListMusic WHERE PlayListId=? AND Id=?", local.Id, mirror.Id);
                changed = true;
            }
            if (changed)
            {
                RemoteSyncStore.AdvanceRevision(db);
                run.NeedsPublication = true;
            }
        }).ConfigureAwait(false);
        return changed;
    }

    private async Task<(bool Changed, bool Unsettled)> SyncPartiallyAuthorizedPlaylistAsync(SyncRun run,
        RemoteSyncPlaylistBinding binding, PlayList local, RemotePlaylistSnapshot snapshot, PlaylistCatalog catalog, bool canWrite)
    {
        string guid = snapshot.Playlist.Guid;
        var counts = snapshot.TrackGuids.GroupBy(track => track, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        bool unsettled = false;
        var capability = binding.AddPermission;
        await InTransactionAsync(run, db =>
        {
            foreach (var operation in db.Query<RemoteSyncOperation>("""
                SELECT * FROM RemoteSyncOperation WHERE AccountKey=? AND Kind='VerificationAdd' AND LocalId=?
                """, run.Scope, local.Id))
            {
                if (counts.GetValueOrDefault(operation.ItemKey) != 1)
                {
                    unsettled = true;
                    continue;
                }
                if (operation.RequestAcknowledged && capability != RemoteSyncPlaylistAddPermission.Denied)
                {
                    capability = RemoteSyncPlaylistAddPermission.Confirmed;
                    db.Execute("UPDATE RemoteSyncPlaylistBinding SET AddPermission=? WHERE AccountKey=? AND LocalId=? AND RemoteGuid=?",
                        capability, run.Scope, local.Id, guid);
                }
                SaveBaseMember(db, run.Scope, local.Id, operation.ItemKey);
                DeleteOperation(db, run.Scope, "VerificationAdd", local.Id, operation.ItemKey);
            }
        }).ConfigureAwait(false);
        if (unsettled) run.ReconciliationPending = true;
        if (canWrite) return (false, unsettled);

        bool changed = await PullUnverifiedMembersAsync(run, local, snapshot, catalog).ConfigureAwait(false);
        if (!run.AllowPush || unsettled || capability is not (RemoteSyncPlaylistAddPermission.UserApproved or RemoteSyncPlaylistAddPermission.Confirmed))
            return (changed, unsettled);

        PlaylistMemberProjection? plan = null;
        await InTransactionAsync(run, db => plan = ReadPlaylistProjection(db, run, local.Id, catalog)).ConfigureAwait(false);
        if (plan is null) return (changed, false);
        foreach (var (track, entries) in plan.Local)
        {
            if (counts.ContainsKey(track) || plan.InvalidLinks.Contains(track) || !catalog.ByGuid.ContainsKey(track) ||
                plan.Operations.GetValueOrDefault(track) is { Attempted: true } or { Conflict: true }) continue;
            if (!await MarkAttemptAsync(run, "VerificationAdd", local.Id, track, local.Name, "0", "1",
                db => ReadLibraryRevision(db) == plan.Revision &&
                    FindBinding(db, run.Scope, local.Id) is { Detached: false, DeleteRequested: false, VerificationPending: true } current &&
                    current.RemoteGuid == guid && current.AddPermission == capability &&
                    entries.Any(entry => IsCurrentMember(db, run, entry, track)),
                db =>
                {
                    if (capability == RemoteSyncPlaylistAddPermission.UserApproved)
                        db.Execute("UPDATE RemoteSyncPlaylistBinding SET AddPermission=? WHERE AccountKey=? AND LocalId=?",
                            RemoteSyncPlaylistAddPermission.Attempted, run.Scope, local.Id);
                    foreach (var entry in entries) LinkEntry(db, run.Scope, local.Id, entry.Id, track);
                }).ConfigureAwait(false))
            {
                if (!run.IsExplicitPush) continue;
                run.ReconciliationPending = true;
                return (changed, true);
            }
            try
            {
                run.Token.ThrowIfCancellationRequested();
                await _api.SetPlaylistTrackAsync(run.Source, run.Settings.AccountKey, guid,
                    new(track, Included: true, AllowUnverifiedAdd: true), run.Token).ConfigureAwait(false);
                run.RemoteChanges = true;
                await InTransactionAsync(run, db => db.Execute("""
                    UPDATE RemoteSyncOperation SET RequestAcknowledged=1
                    WHERE AccountKey=? AND Kind='VerificationAdd' AND LocalId=? AND ItemKey=?
                    """, run.Scope, local.Id, track)).ConfigureAwait(false);
            }
            catch (RemoteSyncException error) when (error.Failure is RemoteSyncFailure.Forbidden or RemoteSyncFailure.Rejected)
            {
                await InTransactionAsync(run, db =>
                {
                    db.Execute("UPDATE RemoteSyncPlaylistBinding SET AddPermission=? WHERE AccountKey=? AND LocalId=?",
                        RemoteSyncPlaylistAddPermission.Denied, run.Scope, local.Id);
                    DeleteOperation(db, run.Scope, "VerificationAdd", local.Id, track);
                }).ConfigureAwait(false);
                run.RecordProblem(error.Failure);
                return (changed, true);
            }
            if (!run.IsExplicitPush)
            {
                RequestSync(run.Source.Id);
                return (changed, true);
            }

            var confirmed = await _api.GetPlaylistAsync(run.Source, guid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (confirmed.Playlist.Guid != guid || confirmed.Playlist.Name != snapshot.Playlist.Name ||
                confirmed.Playlist.CreatedAt != snapshot.Playlist.CreatedAt || confirmed.Playlist.WriteDenied ||
                confirmed.NonAudioEntryCount != snapshot.NonAudioEntryCount ||
                confirmed.Entries.Count != snapshot.Entries.Count + 1 ||
                confirmed.TrackGuids.Count(key => key == track) != 1 ||
                !confirmed.TrackGuids.Where(key => key != track).SequenceEqual(snapshot.TrackGuids, StringComparer.Ordinal))
            {
                // The attempt remains in the database so a later read can reconcile it without repeating the write.
                run.ReconciliationPending = true;
                return (changed, true);
            }

            await InTransactionAsync(run, db =>
            {
                SaveBaseMember(db, run.Scope, local.Id, track);
                DeleteOperation(db, run.Scope, "VerificationAdd", local.Id, track);
                db.Execute("UPDATE RemoteSyncPlaylistBinding SET AddPermission=? WHERE AccountKey=? AND LocalId=? AND RemoteGuid=?",
                    RemoteSyncPlaylistAddPermission.Confirmed, run.Scope, local.Id, guid);
            }).ConfigureAwait(false);
            capability = RemoteSyncPlaylistAddPermission.Confirmed;
            counts[track] = 1;
            snapshot = confirmed;
        }
        return (changed, false);
    }

    private async Task<bool> PullUnverifiedMembersAsync(SyncRun run, PlayList local, RemotePlaylistSnapshot snapshot,
        PlaylistCatalog catalog)
    {
        bool changed = false;
        await InTransactionAsync(run, db =>
        {
            var plan = ReadPlaylistProjection(db, run, local.Id, catalog);
            int order = NextAppendOrder(db, local.Id);
            foreach (var group in snapshot.TrackGuids.GroupBy(guid => guid, StringComparer.Ordinal))
            {
                if (plan.Local.ContainsKey(group.Key) || plan.ExplicitlyRemoved.Contains(group.Key)) continue;
                catalog.ByGuid.TryGetValue(group.Key, out var candidate);
                foreach (var guid in group)
                {
                    var entry = InsertRemoteEntry(db, run, local.Id, guid, candidate, order--);
                    LinkEntry(db, run.Scope, local.Id, entry.Id, guid);
                }
                changed = true;
            }
            if (changed)
            {
                RemoteSyncStore.AdvanceRevision(db);
                run.NeedsPublication = true;
            }
            RecordVerificationIssue(db, run.Scope, local.Id, snapshot.Playlist.Guid, local.Name);
        }).ConfigureAwait(false);
        return changed;
    }

    private async Task<bool> DiscoverPlaylistsAsync(SyncRun run, IReadOnlyList<RemotePlaylist> remote)
    {
        List<string> known = [];
        bool initialized = false;
        HashSet<string> uncertainNames = [];
        await InTransactionAsync(run, db =>
        {
            initialized = db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistListState WHERE AccountKey=?", run.Scope) != 0;
            if (initialized)
            {
                known = db.Query<RemoteSyncPlaylistBinding>("SELECT RemoteGuid FROM RemoteSyncPlaylistKnown WHERE AccountKey=?", run.Scope)
                    .Select(row => row.RemoteGuid).ToList();
                uncertainNames = db.Query<RemoteSyncOperation>("SELECT Title FROM RemoteSyncOperation WHERE AccountKey=? AND Kind='Create' AND Attempted=1",
                    run.Scope).Select(row => row.Title).ToHashSet(StringComparer.Ordinal);
                foreach (var playlist in db.Query<PlayList>("SELECT Name FROM PlayList")) uncertainNames.Add(playlist.Name);
            }
            else
            {
                foreach (var item in remote)
                    db.Execute("INSERT OR IGNORE INTO RemoteSyncPlaylistKnown(AccountKey,RemoteGuid) VALUES(?,?)", run.Scope, item.Guid);
                db.Execute("INSERT OR IGNORE INTO RemoteSyncPlaylistListState(AccountKey,Initialized) VALUES(?,1)", run.Scope);
            }
        }).ConfigureAwait(false);
        if (!initialized) return false;

        bool changed = false;
        var knownGuids = known.ToHashSet(StringComparer.Ordinal);
        foreach (var item in remote)
        {
            if (knownGuids.Contains(item.Guid) || uncertainNames.Contains(item.Name)) continue;
            if (!item.PermissionsKnown || CanWrite(item, false))
            {
                var snapshot = await _api.GetPlaylistAsync(run.Source, item.Guid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
                if (CanWrite(snapshot.Playlist, false))
                {
                    changed |= await ImportPlaylistSnapshotAsync(run, snapshot, copyIfReadOnly: false).ConfigureAwait(false);
                    continue;
                }
            }
            await InTransactionAsync(run, db => db.Execute(
                "INSERT OR IGNORE INTO RemoteSyncPlaylistKnown(AccountKey,RemoteGuid) VALUES(?,?)", run.Scope, item.Guid)).ConfigureAwait(false);
        }
        return changed;
    }

    private async Task<RemoteSyncPlaylistBinding?> CreateRemotePlaylistAsync(SyncRun run, PlayList local, HashSet<string> remoteNames,
        Func<SQLiteConnection, bool>? canBackfill = null)
    {
        var attempt = await ReadPlaylistOperationAsync(run, "Create", local.Id, "").ConfigureAwait(false);
        bool nameTaken = remoteNames.Contains(local.Name);
        if (attempt is { Attempted: true, Resolution: 0 } || nameTaken && attempt is not null)
        {
            await SaveIssueAsync(run, "Create", local.Id, "", local.Name).ConfigureAwait(false);
            return null;
        }
        if (nameTaken) return null;
        if (!await MarkAttemptAsync(run, "Create", local.Id, "", local.Name, "", local.Name,
            canBackfill ?? (db => db.Find<PlayList>(local.Id)?.Name == local.Name &&
                FindBinding(db, run.Scope, local.Id) is { Detached: false, RemoteGuid.Length: 0 }),
            canBackfill is null ? null : db => db.Execute(
                "INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId) VALUES(?,?)", run.Scope, local.Id)).ConfigureAwait(false))
            return null;

        try
        {
            string guid = await _api.CreatePlaylistAsync(run.Source, run.Settings.AccountKey, local.Name, run.Token).ConfigureAwait(false);
            run.RemoteChanges = true;
            RemoteSyncPlaylistBinding? binding = null;
            await InTransactionAsync(run, db =>
            {
                db.Execute("INSERT OR IGNORE INTO RemoteSyncPlaylistKnown(AccountKey,RemoteGuid) VALUES(?,?)", run.Scope, guid);
                db.Execute("""
                    UPDATE RemoteSyncPlaylistBinding SET RemoteGuid=?,BaseName=?,CreatedRemotely=1
                    WHERE AccountKey=? AND LocalId=? AND RemoteGuid=''
                    """, guid, local.Name, run.Scope, local.Id);
                DeleteOperation(db, run.Scope, "Create", local.Id, "");
                binding = FindBinding(db, run.Scope, local.Id);
            }).ConfigureAwait(false);
            RequestSync(run.Source.Id);
            return binding;
        }
        catch (RemoteSyncException error) when (error.Failure is RemoteSyncFailure.UnknownWriteOutcome or
            RemoteSyncFailure.Rejected or RemoteSyncFailure.Forbidden)
        {
            run.RecordProblem(error.Failure);
            await SaveIssueAsync(run, "Create", local.Id, "", local.Name).ConfigureAwait(false);
            return null;
        }
    }

    private async Task<bool> DeleteRemotePlaylistAsync(SyncRun run, RemoteSyncPlaylistBinding binding, PlayList local,
        RemotePlaylistSnapshot snapshot)
    {
        if (!CanDelete(run, binding, snapshot) ||
            snapshot.GetDeleteFingerprint() != binding.DeleteRemoteSnapshot)
        {
            await SaveIssueAsync(run, "Delete", local.Id, binding.RemoteGuid, local.Name).ConfigureAwait(false);
            return false;
        }
        var attempt = await ReadPlaylistOperationAsync(run, "Delete", local.Id, binding.RemoteGuid).ConfigureAwait(false);
        if (attempt is { Attempted: true, Resolution: 0 })
        {
            await SaveIssueAsync(run, "Delete", local.Id, binding.RemoteGuid, local.Name).ConfigureAwait(false);
            return false;
        }

        if (!await MarkAttemptAsync(run, "Delete", local.Id, binding.RemoteGuid, local.Name, snapshot.Playlist.Name, "", db =>
        {
            if (FindBinding(db, run.Scope, local.Id) is not { Detached: false, DeleteRequested: true } current ||
                current.RemoteGuid != binding.RemoteGuid || !CanRunPlaylistDelete(run, current) ||
                current.DeleteSnapshot != binding.DeleteSnapshot || current.DeleteRemoteSnapshot != binding.DeleteRemoteSnapshot)
                return false;

            // Validate the local snapshot in the transaction that records the remote attempt.
            if (current.BaseName == snapshot.Playlist.Name && BaseMembers(db, run.Scope, local.Id).SetEquals(snapshot.TrackGuids) &&
                IsPlaylistDeleteUnchanged(db, current))
                return true;

            SaveIssue(db, run.Scope, "Delete", local.Id, binding.RemoteGuid, local.Name);
            return false;
        }).ConfigureAwait(false))
        {
            run.ReconciliationPending = true;
            return false;
        }
        try
        {
            run.Token.ThrowIfCancellationRequested();
            await _api.DeletePlaylistAsync(run.Source, run.Settings.AccountKey, binding.RemoteGuid, binding.DeleteRemoteSnapshot,
                run.Token, binding.CreatedRemotely)
                .ConfigureAwait(false);
            run.RemoteChanges = true;
            await InTransactionAsync(run, db =>
            {
                db.Execute("UPDATE RemoteSyncPlaylistBinding SET Detached=1,DeleteRequested=0,DeleteSnapshot='' WHERE AccountKey=? AND LocalId=?",
                    run.Scope, local.Id);
                // The remote delete is acknowledged. A new local edit made during the request owns the surviving local copy.
                if (IsPlaylistDeleteUnchanged(db, binding))
                {
                    db.Execute("DELETE FROM PlayListMusic WHERE PlayListId=?", local.Id);
                    db.Execute("DELETE FROM RemoteSyncPlaylistCreateIntent WHERE LocalId=?", local.Id);
                    db.Execute("DELETE FROM RemoteSyncPlaylistNameOrigin WHERE PlaylistId=?", local.Id);
                    db.Execute("UPDATE RemoteSyncPlaylistBinding SET Detached=1,DeleteRequested=0,DeleteSnapshot='' WHERE LocalId=?", local.Id);
                    db.Execute("DELETE FROM PlayList WHERE Id=?", local.Id);
                }
                ClearMembers(db, run.Scope, local.Id);
                DeleteOperation(db, run.Scope, "Delete", local.Id, binding.RemoteGuid);
                RemoteSyncStore.AdvanceRevision(db);
                run.NeedsPublication = true;
            }).ConfigureAwait(false);
            return true;
        }
        catch (RemoteSyncException error) when (error.Failure == RemoteSyncFailure.PlaylistChanged)
        {
            // The provider found a newer playlist before sending a DELETE. Preserve both copies
            // and mark a conflict without suggesting an uncertain remote write.
            run.ReconciliationPending = true;
            await InTransactionAsync(run, db =>
                db.Execute("""
                    UPDATE RemoteSyncOperation SET Conflict=1,Resolution=0,Attempted=0
                    WHERE AccountKey=? AND Kind='Delete' AND LocalId=? AND ItemKey=?
                    """, run.Scope, local.Id, binding.RemoteGuid)).ConfigureAwait(false);
            return false;
        }
        catch (RemoteSyncException error) when (error.Failure is RemoteSyncFailure.UnknownWriteOutcome or
            RemoteSyncFailure.Rejected or RemoteSyncFailure.Forbidden or RemoteSyncFailure.NotFound)
        {
            run.RecordProblem(error.Failure);
            await SaveIssueAsync(run, "Delete", local.Id, binding.RemoteGuid, local.Name).ConfigureAwait(false);
            return false;
        }
    }

    private static bool CanRunPlaylistDelete(SyncRun run, RemoteSyncPlaylistBinding binding) =>
        run.AllowPush && binding.AccountKey == run.Scope && binding.DeleteSourceId == run.Source.Id &&
        binding.DeleteSourceRevision == run.Source.ConfigurationRevision && binding.DeleteRemoteSnapshot.Length != 0 &&
        (run.IsExplicitPush || binding.DeleteAutoRevision == run.Settings.Revision);

    private static bool IsPlaylistDeleteUnchanged(SQLiteConnection db, RemoteSyncPlaylistBinding binding) =>
        binding.DeleteSnapshot.Length != 0 &&
        string.Equals(RemoteSyncStore.ComputePlaylistDeleteSnapshot(db, binding.LocalId), binding.DeleteSnapshot, StringComparison.Ordinal);

    private async Task<bool> SyncPlaylistNameAsync(SyncRun run, RemoteSyncPlaylistBinding binding, PlayList local, string remoteName)
    {
        var attempt = await ReadPlaylistOperationAsync(run, "Rename", local.Id, "").ConfigureAwait(false);
        if (attempt is { Conflict: true, Resolution: 0 }) return false;
        string? baseline = binding.BaseName;
        string? origin = await Db.ExecuteScalarAsync<string?>(
            "SELECT AccountKey FROM RemoteSyncPlaylistNameOrigin WHERE PlaylistId=?", local.Id).ConfigureAwait(false);
        bool fromAnotherSource = origin is { Length: > 0 } && origin != run.Scope;
        if (attempt is { Attempted: true } && attempt.Desired == remoteName) baseline = remoteName;
        bool initial = baseline is null;
        string localComparison = fromAnotherSource ? baseline ?? remoteName : local.Name;
        string desired = binding.DesiredName ?? localComparison;
        if (attempt?.Resolution == RemoteIssueResolution.UseRemote)
            desired = remoteName;
        else if (!initial && baseline == localComparison && attempt?.Resolution != RemoteIssueResolution.KeepLocal)
            desired = remoteName;
        else if (!initial && baseline != remoteName && localComparison != remoteName &&
            attempt?.Resolution != RemoteIssueResolution.KeepLocal)
        {
            await SaveIssueAsync(run, "Rename", local.Id, "", local.Name).ConfigureAwait(false);
            return false;
        }

        if (desired != remoteName)
        {
            if (!run.AllowPush) return false;
            var fresh = await _api.GetPlaylistAsync(run.Source, binding.RemoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (fresh.Playlist.Name != remoteName) return false;
            if (!await MarkAttemptAsync(run, "Rename", local.Id, "", local.Name, remoteName, desired,
                db => db.Find<PlayList>(local.Id)?.Name == local.Name &&
                    FindBinding(db, run.Scope, local.Id) is { Detached: false, DeleteRequested: false }).ConfigureAwait(false))
                return false;
            try
            {
                await _api.RenamePlaylistAsync(run.Source, run.Settings.AccountKey, binding.RemoteGuid, desired, run.Token,
                    binding.CreatedRemotely).ConfigureAwait(false);
                run.RemoteChanges = true;
                RequestSync(run.Source.Id);
            }
            catch (RemoteSyncException error) when (error.Failure is RemoteSyncFailure.Forbidden or RemoteSyncFailure.Rejected)
            {
                run.RecordProblem(error.Failure);
                await SaveIssueAsync(run, "Rename", local.Id, "", local.Name).ConfigureAwait(false);
            }
            return false;
        }

        bool changed = false;
        await InTransactionAsync(run, db =>
        {
            if (db.Find<PlayList>(local.Id)?.Name != local.Name) return;
            bool remoteNameChanged = !initial && baseline != remoteName;
            if (local.Name != desired && (!fromAnotherSource || remoteNameChanged || attempt?.Resolution == RemoteIssueResolution.UseRemote))
            {
                db.Execute("UPDATE PlayList SET Name=? WHERE Id=?", desired, local.Id);
                db.Execute("INSERT OR REPLACE INTO RemoteSyncPlaylistNameOrigin(PlaylistId,AccountKey) VALUES(?,?)", local.Id, run.Scope);
                RemoteSyncStore.AdvanceRevision(db);
                run.NeedsPublication = true;
                changed = true;
            }
            db.Execute("UPDATE RemoteSyncPlaylistBinding SET BaseName=?,DesiredName=NULL WHERE AccountKey=? AND LocalId=?",
                desired, run.Scope, local.Id);
            DeleteOperation(db, run.Scope, "Rename", local.Id, "");
        }).ConfigureAwait(false);
        return changed;
    }

    private async Task<bool> SyncPlaylistMembersAsync(SyncRun run, RemoteSyncPlaylistBinding binding, PlayList local,
        RemotePlaylistSnapshot snapshot, PlaylistCatalog catalog, bool sameNameOnly)
    {
        PlaylistMemberProjection? projection = null;
        bool changed = false;
        await InTransactionAsync(run, db =>
        {
            if (!sameNameOnly || db.Find<PlayList>(local.Id)?.Name == local.Name)
                projection = ReadPlaylistProjection(db, run, local.Id, catalog);
        }).ConfigureAwait(false);
        if (projection is null) return false;
        var plan = projection;
        var remote = snapshot.TrackGuids.GroupBy(guid => guid, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        if (plan.Base.Any(guid => !remote.ContainsKey(guid)))
        {
            var check = await _api.GetPlaylistAsync(run.Source, binding.RemoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
            if (check.Playlist != snapshot.Playlist || check.NonAudioEntryCount != snapshot.NonAudioEntryCount ||
                !check.Entries.SequenceEqual(snapshot.Entries))
                return changed;
        }

        int budget = 24;
        // Forward reads preserve the server's visible order for newly imported occurrences.
        var keys = snapshot.TrackGuids.Concat(plan.Local.Keys).Concat(plan.Base).Distinct(StringComparer.Ordinal);
        var schedule = keys.Select(guid =>
        {
            int remoteCount = remote.GetValueOrDefault(guid);
            bool wasPresent = plan.Base.Contains(guid) || remoteCount != 0 &&
                plan.Operations.GetValueOrDefault(guid) is { Attempted: true, Desired: "1" };
            plan.Local.TryGetValue(guid, out var entries);
            return new MemberPlan(guid, wasPresent, remoteCount, entries ?? [], plan.ExplicitlyRemoved.Contains(guid));
        }).ToArray();
        foreach (var queued in schedule)
        {
            run.Token.ThrowIfCancellationRequested();
            var member = queued;
            var op = plan.Operations.GetValueOrDefault(member.Guid);
            bool targetObserved = op is { Attempted: true } && (op.Desired == "1" ? member.RemoteCount == 1 : member.RemoteCount == 0);
            if (op is { Conflict: true, Resolution: 0 } && !targetObserved) continue;
            if (targetObserved)
            {
                bool additionConfirmed = op!.Desired == "1";
                await InTransactionAsync(run, db =>
                {
                    if (additionConfirmed) SaveBaseMember(db, run.Scope, local.Id, member.Guid);
                    else
                    {
                        db.Execute("DELETE FROM RemoteSyncPlaylistMember WHERE AccountKey=? AND LocalId=? AND TrackGuid=?", run.Scope, local.Id, member.Guid);
                        db.Execute("DELETE FROM RemoteSyncPlaylistEntry WHERE AccountKey=? AND LocalId=? AND TrackGuid=? AND DeletedLocally=1",
                            run.Scope, local.Id, member.Guid);
                    }
                    DeleteOperation(db, run.Scope, "Member", local.Id, member.Guid);
                }).ConfigureAwait(false);
                member = member with { InBase = additionConfirmed };
                op = null;
            }
            bool localPresent = member.LocalEntries.Count != 0;
            bool eligible = plan.Catalog.ContainsKey(member.Guid) && !plan.InvalidLinks.Contains(member.Guid);
            bool remotePresent = member.RemoteCount != 0;
            bool remoteDuplicate = member.RemoteCount > 1;
            bool forceRemote = op?.Resolution == RemoteIssueResolution.UseRemote;
            bool forceLocal = op?.Resolution == RemoteIssueResolution.KeepLocal;
            bool localRemoved = member.ExplicitlyRemoved && !localPresent;
            if (member.InBase && !eligible && !forceRemote) continue;
            if (op is { Attempted: true, Resolution: 0 } && !targetObserved)
            {
                // A complete snapshot may lag an accepted request. Membership POSTs have no idempotency key.
                await SaveIssueAsync(run, "Member", local.Id, member.Guid, local.Name).ConfigureAwait(false);
                continue;
            }

            bool shouldWrite = !forceRemote && (forceLocal ? eligible && localPresent != remotePresent :
                (!member.InBase && localPresent && !remotePresent || member.InBase && localRemoved && remotePresent) && eligible);
            if (shouldWrite)
            {
                if (!run.AllowPush) continue;
                if (remoteDuplicate)
                {
                    await SaveIssueAsync(run, "Member", local.Id, member.Guid, local.Name).ConfigureAwait(false);
                    continue;
                }
                if (!run.IsManual && budget-- == 0) { RequestSync(run.Source.Id); break; }
                var latest = await _api.GetPlaylistAsync(run.Source, binding.RemoteGuid, run.Token, run.Settings.AccountKey).ConfigureAwait(false);
                RemotePlaylistTrackEntry? removal = null;
                int matching = 0;
                foreach (var entry in latest.Entries)
                {
                    if (!string.Equals(entry.TrackGuid, member.Guid, StringComparison.Ordinal)) continue;
                    matching++;
                    removal = entry;
                }
                if (!CanWrite(latest.Playlist, binding.CreatedRemotely) || matching != member.RemoteCount ||
                    sameNameOnly && latest.Playlist.Name != local.Name) continue;
                var removeMode = run.Capabilities.PlaylistRemoveMode;
                bool removeByIndex = !localPresent && removeMode == RemotePlaylistRemoveMode.ByIndex;
                if (!localPresent && (removeMode == RemotePlaylistRemoveMode.ByEntryId && removal?.EntryId is not { Length: > 0 } ||
                    removeByIndex &&
                        (removal?.Index is not >= 0 || latest.Playlist.UpdatedAt != snapshot.Playlist.UpdatedAt ||
                         latest.Playlist.UpdatedAt <= 0 || !latest.Entries.SequenceEqual(snapshot.Entries)))) continue;
                if (!await MarkAttemptAsync(run, "Member", local.Id, member.Guid, local.Name, remotePresent ? "1" : "0",
                    localPresent ? "1" : "0", db => ReadLibraryRevision(db) == plan.Revision &&
                        RemoteTrackEligibility.IsEligible(db, run.Source.Id, member.Guid) &&
                        (!localPresent || member.LocalEntries.Any(entry => IsCurrentMember(db, run, entry, member.Guid))), db =>
                        {
                            foreach (var entry in member.LocalEntries) LinkEntry(db, run.Scope, local.Id, entry.Id, member.Guid);
                        }).ConfigureAwait(false)) continue;
                try
                {
                    await _api.SetPlaylistTrackAsync(run.Source, run.Settings.AccountKey, binding.RemoteGuid,
                        new(member.Guid, localPresent, removal?.EntryId, removal?.Index, latest.Playlist.UpdatedAt,
                            ProvenCreatedByAccount: binding.CreatedRemotely), run.Token).ConfigureAwait(false);
                    run.RemoteChanges = true;
                    RequestSync(run.Source.Id);
                }
                catch (RemoteSyncException error) when (error.Failure is RemoteSyncFailure.Forbidden or RemoteSyncFailure.Rejected)
                {
                    run.RecordProblem(error.Failure);
                    await SaveIssueAsync(run, "Member", local.Id, member.Guid, local.Name).ConfigureAwait(false);
                    if (removeByIndex) break;
                    continue;
                }
                if (removeByIndex)
                {
                    if (!run.IsManual) break;
                    var confirmed = await _api.GetPlaylistAsync(run.Source, binding.RemoteGuid, run.Token, run.Settings.AccountKey)
                        .ConfigureAwait(false);
                    // Continue only when the full list changed by exactly the requested removal.
                    if (confirmed.Playlist.UpdatedAt <= 0 || confirmed.Playlist.Name != latest.Playlist.Name ||
                        confirmed.NonAudioEntryCount != latest.NonAudioEntryCount ||
                        !confirmed.TrackGuids.SequenceEqual(latest.TrackGuids.Where((_, index) => index != removal?.Index),
                            StringComparer.Ordinal)) break;
                    snapshot = confirmed;
                }
                continue;
            }

            if (!eligible && member.InBase) continue;
            bool import = remotePresent && !localPresent && (!member.InBase || forceRemote);
            bool remove = !remotePresent && localPresent && (member.InBase || forceRemote);
            if (remove && !forceRemote && (member.LocalEntries.Count != 1 ||
                !plan.PairedEntries.Contains(member.LocalEntries[0].Id)))
            {
                await SaveIssueAsync(run, "Member", local.Id, member.Guid, local.Name).ConfigureAwait(false);
                continue;
            }
            if (localPresent != remotePresent && !import && !remove) continue;
            if (op is null && member.InBase && remotePresent && !import &&
                member.LocalEntries.All(entry => plan.PairedEntries.Contains(entry.Id))) continue;

            await InTransactionAsync(run, db =>
            {
                if (ReadLibraryRevision(db) != plan.Revision) return;
                if (remove && member.LocalEntries.Any(entry => !IsCurrentMember(db, run, entry, member.Guid))) return;
                if (import)
                {
                    int order = NextAppendOrder(db, local.Id);
                    plan.Catalog.TryGetValue(member.Guid, out var track);
                    for (int index = 0; index < member.RemoteCount; ++index)
                    {
                        var entry = InsertRemoteEntry(db, run, local.Id, member.Guid, track, order--);
                        LinkEntry(db, run.Scope, local.Id, entry.Id, member.Guid);
                    }
                    plan.Revision = RemoteSyncStore.AdvanceRevision(db);
                    run.NeedsPublication = true;
                    changed = true;
                }
                if (remove)
                {
                    foreach (var entry in member.LocalEntries)
                        db.Execute("DELETE FROM PlayListMusic WHERE PlayListId=? AND Id=?", local.Id, entry.Id);
                    plan.Revision = RemoteSyncStore.AdvanceRevision(db);
                    run.NeedsPublication = true;
                    changed = true;
                }
                if (remotePresent)
                {
                    SaveBaseMember(db, run.Scope, local.Id, member.Guid);
                    foreach (var entry in member.LocalEntries) LinkEntry(db, run.Scope, local.Id, entry.Id, member.Guid);
                }
                else
                {
                    db.Execute("DELETE FROM RemoteSyncPlaylistMember WHERE AccountKey=? AND LocalId=? AND TrackGuid=?", run.Scope, local.Id, member.Guid);
                    db.Execute("DELETE FROM RemoteSyncPlaylistEntry WHERE AccountKey=? AND LocalId=? AND TrackGuid=?", run.Scope, local.Id, member.Guid);
                }
                DeleteOperation(db, run.Scope, "Member", local.Id, member.Guid);
            }).ConfigureAwait(false);
        }
        return changed;
    }

    private static bool RestorePlaceholders(SQLiteConnection db, SyncRun run)
    {
        int restored = db.Execute("""
            UPDATE PlayListMusic AS p SET MusicId=m.Id,SongId=m.SongId
            FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId AND m.SourceId=r.SourceId
            JOIN Song s ON s.Id=m.SongId AND s.MergedIntoSongId IS NULL
            WHERE p.MusicId=0 AND p.RemoteSourceId=? AND p.RemoteAccountKey=?
                AND r.SourceId=p.RemoteSourceId AND r.Href=p.RemoteTrackGuid AND r.Missing=0
                AND m.IsMissing=0 AND m.IsDetached=0
            """, run.Source.Id, run.Settings.AccountKey);
        if (restored != 0) RemoteSyncStore.AdvanceRevision(db);
        return restored != 0;
    }

    private static bool IsCurrentMember(SQLiteConnection db, SyncRun run, PlayListMusic previous, string guid)
    {
        if (db.Find<PlayListMusic>(previous.Id) is not { } entry || entry.PlayListId != previous.PlayListId) return false;
        int songId = entry.RequestedMusicId is int pinned
            ? db.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=?", pinned) : entry.SongId;
        return songId != 0 && RemoteTrackEligibility.IsEligible(db, run.Source.Id, guid, songId);
    }

    private static int NextAppendOrder(SQLiteConnection db, int localId)
    {
        int first = db.ExecuteScalar<int>("SELECT COALESCE(MIN([Order]),1) FROM PlayListMusic WHERE PlayListId=?", localId);
        return first - 1;
    }

    private static long ReadLibraryRevision(SQLiteConnection db) =>
        db.ExecuteScalar<long>("SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1");

    private static HashSet<string> BaseMembers(SQLiteConnection db, string scope, int localId) =>
        db.Query<RemoteSyncPlaylistEntry>("SELECT TrackGuid FROM RemoteSyncPlaylistMember WHERE AccountKey=? AND LocalId=?", scope, localId)
            .Select(row => row.TrackGuid).ToHashSet(StringComparer.Ordinal);

    private static PlaylistCatalog ReadPlaylistCatalog(SQLiteConnection db, SyncRun run)
    {
        var tracks = RemoteTrackEligibility.ReadSource(db, run.Source.Id);
        return new(tracks.ToDictionary(track => track.TrackGuid, StringComparer.Ordinal),
            tracks.GroupBy(track => track.SongId).ToDictionary(group => group.Key, group => group.ToArray()),
            db.Query<RemoteSyncFavoritePair>("SELECT SongId,TrackGuid FROM RemoteSyncTrackSelection WHERE AccountKey=?", run.Scope)
                .ToDictionary(row => row.SongId, row => row.TrackGuid));
    }

    private static PlaylistMemberProjection ReadPlaylistProjection(SQLiteConnection db, SyncRun run, int localId,
        PlaylistCatalog catalog)
    {
        var entries = db.Query<PlayListMusic>(RemoteSyncStore.PlaylistEntriesSql, localId);
        var baseMembers = BaseMembers(db, run.Scope, localId);
        var linked = db.Query<RemoteSyncPlaylistEntry>("SELECT * FROM RemoteSyncPlaylistEntry WHERE AccountKey=? AND LocalId=?", run.Scope, localId);
        var linkedEntries = linked.ToDictionary(entry => entry.EntryId);
        var operations = db.Query<RemoteSyncOperation>("SELECT * FROM RemoteSyncOperation WHERE AccountKey=? AND LocalId=? AND Kind='Member'",
                run.Scope, localId).ToDictionary(op => op.ItemKey, StringComparer.Ordinal);
        var local = new Dictionary<string, List<PlayListMusic>>(StringComparer.Ordinal);
        var removed = linked.GroupBy(entry => entry.TrackGuid, StringComparer.Ordinal)
            .Where(group => group.All(entry => entry.DeletedLocally)).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var invalidLinks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.RemoteSourceId is not null && entry.RemoteAccountKey != run.Settings.AccountKey)
                continue;
            int songId = entry.RequestedMusicId is int pinned
                ? db.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=?", pinned) : entry.SongId;
            string? guid = linkedEntries.GetValueOrDefault(entry.Id)?.TrackGuid ?? entry.RemoteTrackGuid;
            if (!string.IsNullOrEmpty(guid))
            {
                if (entry.MusicId > 0 && (!catalog.ByGuid.TryGetValue(guid, out var target) || target.SongId != songId))
                    invalidLinks.Add(guid);
            }
            else
            {
                if (!catalog.BySong.TryGetValue(songId, out var candidates)) continue;
                // MusicId may only be the representative that was displayed when the song was added.
                var track = RemoteTrackEligibility.FindPreferred(candidates, entry.RequestedMusicId.GetValueOrDefault(),
                    catalog.Selected.GetValueOrDefault(songId)) ?? RemoteTrackEligibility.ChooseBest(candidates);
                if (track is null) continue;
                guid = track.TrackGuid;
            }
            if (!local.TryGetValue(guid, out var sameGuid)) local.Add(guid, sameGuid = []);
            sameGuid.Add(entry);
        }
        long revision = ReadLibraryRevision(db);
        return new(local, catalog.ByGuid, baseMembers, linkedEntries.Keys.ToHashSet(), removed, invalidLinks, operations, revision, entries.Count);
    }

    private Task<RemoteSyncOperation> ReadPlaylistOperationAsync(SyncRun run, string kind, int localId, string key) =>
        Db.FindWithQueryAsync<RemoteSyncOperation>(
            "SELECT * FROM RemoteSyncOperation WHERE AccountKey=? AND Kind=? AND LocalId=? AND ItemKey=?", run.Scope, kind, localId, key);

    private sealed record PlaylistCatalog(Dictionary<string, RemoteTrackCandidate> ByGuid,
        Dictionary<int, RemoteTrackCandidate[]> BySong, Dictionary<int, string> Selected);

    private sealed record MemberPlan(string Guid, bool InBase, int RemoteCount, List<PlayListMusic> LocalEntries, bool ExplicitlyRemoved);
    private sealed record PlaylistMemberProjection(Dictionary<string, List<PlayListMusic>> Local,
        Dictionary<string, RemoteTrackCandidate> Catalog, HashSet<string> Base, HashSet<int> PairedEntries,
        HashSet<string> ExplicitlyRemoved, HashSet<string> InvalidLinks, Dictionary<string, RemoteSyncOperation> Operations, long InitialRevision, int EntryCount)
    {
        public long Revision { get; set; } = InitialRevision;
    }
}

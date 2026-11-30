using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed record RemoteSameNameSyncResult(int Paired, int AlreadyPaired, int NeedsChoice, int Skipped, int AwaitingPermission = 0);

public sealed partial class RemoteSyncService
{
    public async Task<RemoteSameNameSyncResult> SyncSameNamePlaylistsAsync(int sourceId, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        token = linked.Token;
        var worker = await GetWorkerAsync(sourceId, token).ConfigureAwait(false);
        await worker.Gate.WaitAsync(token).ConfigureAwait(false);
        RemoteSameNameSyncResult result;
        SemaphoreSlim? acquiredAccountGate = null;
        try
        {
            var run = await OpenSyncRunAsync(worker, token).ConfigureAwait(false);
            var accountGate = GetAccountGate(run.Settings.AccountKey);
            await accountGate.WaitAsync(token).ConfigureAwait(false);
            acquiredAccountGate = accountGate;
            var remote = await _api.GetPlaylistsAsync(run.Source, token, run.Settings.AccountKey).ConfigureAwait(false);
            if (remote.Select(playlist => playlist.Guid).Distinct(StringComparer.Ordinal).Count() != remote.Count)
                throw new RemoteSyncException(RemoteSyncFailure.InvalidResponse);

            var remoteByName = remote.Where(playlist => !string.IsNullOrWhiteSpace(playlist.Name))
                .ToLookup(playlist => playlist.Name, StringComparer.Ordinal);
            var remoteById = remote.ToDictionary(playlist => playlist.Guid, StringComparer.Ordinal);
            int paired = 0, alreadyPaired = 0, needsChoice = 0, skipped = 0, awaitingPermission = 0;
            await InTransactionAsync(run, db =>
            {
                var local = db.Query<PlayList>("SELECT * FROM PlayList");
                var localById = local.ToDictionary(playlist => playlist.Id);
                var bindings = db.Query<RemoteSyncPlaylistBinding>("SELECT * FROM RemoteSyncPlaylistBinding");
                var scopeBindings = bindings.Where(binding => binding.AccountKey == run.Scope).ToArray();
                // A cloud mirror remains with its account. An authored local playlist can join another account explicitly.
                var reservedLocal = bindings.Where(binding => binding.AccountKey == run.Scope)
                    .Select(binding => binding.LocalId).ToHashSet();
                foreach (var item in local)
                    if (item.CreationOrigin != PlaylistCreationOrigin.Local) reservedLocal.Add(item.Id);
                var reservedRemote = scopeBindings.Select(binding => binding.RemoteGuid).ToHashSet(StringComparer.Ordinal);
                var existingPairsByName = scopeBindings.Where(binding => !binding.Detached && binding.RemoteGuid.Length != 0 &&
                        localById.TryGetValue(binding.LocalId, out var l) && remoteById.TryGetValue(binding.RemoteGuid, out var r) &&
                        string.Equals(l.Name, r.Name, StringComparison.Ordinal))
                    .ToLookup(binding => localById[binding.LocalId].Name, StringComparer.Ordinal);
                var priorIssues = db.Query<RemoteSyncOperation>("""
                    SELECT Id,ItemKey FROM RemoteSyncOperation WHERE AccountKey=? AND Kind='SameName'
                    """, run.Scope).ToDictionary(operation => operation.ItemKey, StringComparer.Ordinal);

                foreach (var group in local.Where(playlist => !string.IsNullOrWhiteSpace(playlist.Name))
                    .GroupBy(playlist => playlist.Name, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    string name = group.Key;
                    var cloud = remoteByName[name];
                    if (!cloud.Any()) continue;
                    var existingBindings = existingPairsByName[name];
                    int existing = existingBindings.Count();
                    alreadyPaired += existing;
                    if (existing == 1 && group.Count() == 1 && cloud.Count() == 1)
                    {
                        var binding = existingBindings.Single();
                        var pairedRemote = cloud.Single();
                        if (run.Capabilities.SupportsUnverifiedPlaylistAdd && !binding.CreatedRemotely && !pairedRemote.WriteDenied && !CanWrite(pairedRemote, false) &&
                            binding.AddPermission == RemoteSyncPlaylistAddPermission.Unverified)
                        {
                            db.Execute("""
                                UPDATE RemoteSyncPlaylistBinding SET VerificationPending=1,AddPermission=?
                                WHERE AccountKey=? AND LocalId=? AND RemoteGuid=?
                                """, RemoteSyncPlaylistAddPermission.UserApproved, run.Scope, binding.LocalId, pairedRemote.Guid);
                            RecordVerificationIssue(db, run.Scope, binding.LocalId, pairedRemote.Guid, name);
                            awaitingPermission++;
                        }
                    }

                    var localCandidates = group.Where(playlist => !reservedLocal.Contains(playlist.Id)).ToArray();
                    var remoteCandidates = cloud.Where(playlist => !reservedRemote.Contains(playlist.Guid)).ToArray();
                    if (localCandidates.Length == 0 || remoteCandidates.Length == 0)
                    {
                        if (existing == 0) skipped++;
                        continue;
                    }
                    if (remoteCandidates.All(playlist => playlist.WriteDenied ||
                        !playlist.CanEdit && !run.Capabilities.SupportsUnverifiedPlaylistAdd))
                    {
                        skipped++;
                        continue;
                    }
                    if (group.Count() != 1 || cloud.Count() != 1)
                    {
                        needsChoice++;
                        priorIssues.Remove(name);
                        db.Execute("""
                            INSERT OR IGNORE INTO RemoteSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Conflict)
                            VALUES(?,'SameName',0,?,?,1)
                            """, run.Scope, name, name);
                        continue;
                    }
                    var remoteCandidate = remoteCandidates[0];
                    int localId = localCandidates[0].Id;
                    bool pending = !CanWrite(remoteCandidate, false);
                    db.Execute("""
                        INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId,RemoteGuid,BaseName,VerificationPending,AddPermission) VALUES(?,?,?,?,?,?)
                        """, run.Scope, localId, remoteCandidate.Guid, name, pending,
                        pending ? RemoteSyncPlaylistAddPermission.UserApproved : RemoteSyncPlaylistAddPermission.Unverified);
                    if (pending)
                    {
                        RecordVerificationIssue(db, run.Scope, localId, remoteCandidate.Guid, name);
                        awaitingPermission++;
                    }
                    db.Execute("INSERT OR IGNORE INTO RemoteSyncPlaylistKnown(AccountKey,RemoteGuid) VALUES(?,?)",
                        run.Scope, remoteCandidate.Guid);
                    db.Execute("DELETE FROM RemoteSyncPlaylistCreateIntent WHERE SourceId=? AND LocalId=?", sourceId, localId);
                    paired++;
                }
                foreach (var resolved in priorIssues.Values)
                    db.Execute("DELETE FROM RemoteSyncOperation WHERE Id=?", resolved.Id);
            }).ConfigureAwait(false);
            result = new(paired, alreadyPaired, needsChoice, skipped, awaitingPermission);
        }
        finally
        {
            acquiredAccountGate?.Release();
            worker.Gate.Release();
        }
        RequestSync(sourceId);
        return result;
    }

    private static void RecordVerificationIssue(SQLiteConnection db, string scope, int localId, string guid, string title) =>
        db.Execute("""
            INSERT OR IGNORE INTO RemoteSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Conflict)
            VALUES(?,'Verification',?,?,?,1)
            """, scope, localId, guid, title);
}

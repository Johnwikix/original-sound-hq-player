using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

internal static class M3u8ImportStore
{
    internal sealed record Version(int PlaylistId, string Name, string FileHash, string ImportedMembers,
        string CurrentMembers, string RemoteBindings, M3u8ImportConflictReason RemoteBlock);
    internal sealed record Snapshot(Version Version, List<PlayListMusic> Members, List<PlayListMusic> Unavailable)
    {
        internal int EntryCount => Members.Count;
    }
    internal readonly record struct Change(M3u8ImportStatus Status, int PlaylistId, int EntryCount, int UnavailableCount,
        M3u8ImportConflictReason ConflictReason = M3u8ImportConflictReason.None);

    internal static Task InitializeAsync(SQLiteAsyncConnection database) => database.RunInTransactionAsync(db =>
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS M3u8ImportSource(
                PathKey TEXT PRIMARY KEY NOT NULL, PlaylistId INTEGER NOT NULL UNIQUE,
                FileHash TEXT NOT NULL, ImportedMembers TEXT NOT NULL)
            """);
        db.Execute("""
            CREATE TRIGGER IF NOT EXISTS M3u8ImportSource_PlaylistDeleted AFTER DELETE ON PlayList
            BEGIN DELETE FROM M3u8ImportSource WHERE PlaylistId=OLD.Id; END
            """);
    });

    internal static async Task<Snapshot?> ReadAsync(SQLiteAsyncConnection database, string pathKey)
    {
        Snapshot? result = null;
        await database.RunInTransactionAsync(db => result = Read(db, pathKey)).ConfigureAwait(false);
        return result;
    }

    internal static async Task<Change> ApplyAsync(SQLiteAsyncConnection database, string pathKey, string name,
        string fileHash, Snapshot? expected, IReadOnlyList<MusicPlaylistFile.Entry> entries,
        IReadOnlyDictionary<string, List<MusicPlaylistFile.Entry>> cueExpansions,
        Func<SQLiteConnection, MusicPlaylistFile.Entry, int?, Music?> resolve, CancellationToken token,
        Func<SQLiteConnection, int, bool>? isRemoteCached = null)
    {
        Change result = default;
        await database.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            var current = Read(db, pathKey, isRemoteCached);
            if (current?.Version.FileHash == fileHash)
            {
                // A second caller may already have applied the same file. Healing only modifies retained unavailable rows.
                result = current.Version == expected?.Version && current.Version.RemoteBlock == M3u8ImportConflictReason.None
                    ? RestoreUnavailable(db, pathKey, current, cueExpansions, resolve, token)
                    : new(M3u8ImportStatus.Unchanged, current.Version.PlaylistId, current.EntryCount, current.Unavailable.Count);
                token.ThrowIfCancellationRequested();
                return;
            }

            var block = current?.Version.RemoteBlock ?? M3u8ImportConflictReason.None;
            if (current?.Version != expected?.Version || block != M3u8ImportConflictReason.None)
            {
                if (block == M3u8ImportConflictReason.None) block = M3u8ImportConflictReason.ChangedDuringImport;
                result = new(M3u8ImportStatus.Conflict, current?.Version.PlaylistId ?? 0,
                    current?.EntryCount ?? 0, current?.Unavailable.Count ?? 0, block);
                return;
            }

            int id;
            if (current is null)
            {
                var playlist = new PlayList
                {
                    Name = name, CreationOrigin = PlaylistCreationOrigin.M3u8,
                    SortOrder = db.ExecuteScalar<int>("SELECT COALESCE(MAX(SortOrder),0)+1 FROM PlayList")
                };
                db.Insert(playlist);
                id = playlist.Id;
                RemoteSyncStore.RecordPlaylistInsert(db, playlist);
            }
            else
            {
                id = current.Version.PlaylistId;
                if (current.Version.RemoteBindings.Length > 0)
                    foreach (var member in current.Members) RemoteSyncStore.RecordPlaylistRemoval(db, id, member.Id);
                db.Execute("DELETE FROM PlayListMusic WHERE PlayListId=?", id);
                RemoteSyncStore.AdvanceRevision(db);
            }

            int unavailable = 0;
            List<PlayListMusic> members = new(entries.Count);
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var music = resolve(db, entry, null);
                if (music is null) unavailable++;
                var row = MakeMember(id, entries.Count - members.Count, entry, music);
                db.Insert(row);
                members.Add(row);
            }

            db.Execute("""
                INSERT INTO M3u8ImportSource(PathKey,PlaylistId,FileHash,ImportedMembers) VALUES(?,?,?,?)
                ON CONFLICT(PathKey) DO UPDATE SET FileHash=excluded.FileHash,ImportedMembers=excluded.ImportedMembers
                """, pathKey, id, fileHash, Fingerprint(members));
            token.ThrowIfCancellationRequested();
            result = new(current is null ? M3u8ImportStatus.Imported : M3u8ImportStatus.Updated, id, entries.Count, unavailable);
        }).ConfigureAwait(false);
        return result;
    }

    private static Change RestoreUnavailable(SQLiteConnection db, string pathKey, Snapshot current,
        IReadOnlyDictionary<string, List<MusicPlaylistFile.Entry>> cueExpansions,
        Func<SQLiteConnection, MusicPlaylistFile.Entry, int?, Music?> resolve, CancellationToken token)
    {
        int id = current.Version.PlaylistId;
        int count = current.EntryCount;
        int unavailable = current.Unavailable.Count;
        bool changed = false;
        Dictionary<int, int[]>? insertedAfter = null;
        // Recover explicitly retained whole-file entries before new CUE tracks can claim their audio sources.
        foreach (var row in current.Unavailable)
        {
            token.ThrowIfCancellationRequested();
            var entry = MusicPlaylistFile.Entry.From(row);
            if (IsWholeLocalFile(entry)) RestoreTrack(row, entry);
        }
        foreach (var row in current.Unavailable)
        {
            token.ThrowIfCancellationRequested();
            var entry = MusicPlaylistFile.Entry.From(row);
            if (IsWholeLocalFile(entry)) continue;
            if (row.RequestedMusicId is null && entry.IsCueSheet && cueExpansions.TryGetValue(entry.Path, out var tracks) && tracks.Count > 0)
            {
                // Keep the original occurrence ID at the start of the expansion. Other song and playlist IDs stay put.
                int[] added = new int[tracks.Count - 1];
                unavailable--;
                for (int i = 0; i < tracks.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var track = tracks[i];
                    var music = resolve(db, track, null);
                    if (music is null) unavailable++;
                    var member = MakeMember(id, row.Order, track, music);
                    if (i == 0)
                    {
                        db.Execute("""
                            UPDATE PlayListMusic SET MusicId=?,SongId=?,RequestedMusicId=?,M3u8Path=?,M3u8ExtInfo=?,M3u8Cue=?,
                                M3u8CueStart=?,M3u8CueStop=? WHERE Id=? AND PlayListId=?
                            """, member.MusicId, member.SongId, member.RequestedMusicId, member.M3u8Path, member.M3u8ExtInfo,
                            member.M3u8Cue, member.M3u8CueStart, member.M3u8CueStop, row.Id, id);
                    }
                    else
                    {
                        db.Insert(member);
                        added[i - 1] = member.Id;
                    }
                }
                if (added.Length > 0)
                {
                    (insertedAfter ??= []).Add(row.Id, added);
                    count += added.Length;
                }
                changed = true;
            }
            else RestoreTrack(row, entry);
        }
        if (insertedAfter is not null)
        {
            int order = count;
            foreach (var member in current.Members)
            {
                token.ThrowIfCancellationRequested();
                SetOrder(member.Id, order--);
                if (insertedAfter.TryGetValue(member.Id, out var added))
                    foreach (int addedId in added) SetOrder(addedId, order--);
            }
        }
        if (changed)
        {
            // Recovery must not hide a pre-existing hand edit from later change confirmation.
            if (current.Version.ImportedMembers == current.Version.CurrentMembers)
                db.Execute("UPDATE M3u8ImportSource SET ImportedMembers=? WHERE PathKey=?",
                    Fingerprint(ReadMembers(db, id)), pathKey);
            RemoteSyncStore.AdvanceRevision(db);
        }
        return new(changed ? M3u8ImportStatus.Updated : M3u8ImportStatus.Unchanged, id, count, unavailable);

        static bool IsWholeLocalFile(MusicPlaylistFile.Entry entry) =>
            entry.Cue is null && !entry.IsCueSheet && !MusicPlaylistFile.IsRemote(entry.Path);

        void RestoreTrack(PlayListMusic row, MusicPlaylistFile.Entry entry)
        {
            if (resolve(db, entry, row.RequestedMusicId) is not { } music ||
                row.RequestedMusicId is int requested && requested != music.Id) return;

            db.Execute("UPDATE PlayListMusic SET MusicId=?,SongId=?,RequestedMusicId=? WHERE Id=? AND PlayListId=?",
                music.Id, music.SongId, music.Id, row.Id, id);
            unavailable--;
            changed = true;
        }

        void SetOrder(int memberId, int order) =>
            db.Execute("UPDATE PlayListMusic SET [Order]=? WHERE Id=? AND [Order]<>?", order, memberId, order);
    }

    private static PlayListMusic MakeMember(int playlistId, int order, MusicPlaylistFile.Entry entry, Music? music) => new()
    {
        PlayListId = playlistId, Order = order, MusicId = music?.Id ?? 0,
        SongId = music?.SongId ?? 0, RequestedMusicId = music?.Id,
        M3u8Path = entry.Path, M3u8ExtInfo = entry.ExtInfo, M3u8Cue = entry.Cue,
        M3u8CueStart = entry.CueStart, M3u8CueStop = entry.CueStop
    };

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(SourceRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ImportedMember))]
    private static Snapshot? Read(SQLiteConnection db, string pathKey, Func<SQLiteConnection, int, bool>? isRemoteCached = null)
    {
        var source = db.FindWithQuery<SourceRow>("""
            SELECT p.Id AS PlaylistId,p.Name,i.FileHash,i.ImportedMembers
            FROM M3u8ImportSource i JOIN PlayList p ON p.Id=i.PlaylistId WHERE i.PathKey=?
            """, pathKey);
        if (source is null) return null;
        int id = source.PlaylistId;
        var members = ReadMembers(db, id);
        List<PlayListMusic> unavailable = [];
        foreach (var row in db.Query<ImportedMember>("""
            SELECT p.*,m.IsMissing AS VersionMissing,m.SourceId AS VersionSourceId,
                m.StartSample,m.EndSample,m.SampleRate,
                (m.Id IS NULL OR m.IsDetached=1 OR m.IsCueContainer=1 OR (m.CueTrackNo>0 AND m.CueMappingActive=0)) AS InvalidVersion
            FROM PlayListMusic p LEFT JOIN Music m ON m.Id=p.RequestedMusicId
            WHERE p.PlayListId=? AND p.M3u8Path IS NOT NULL
                AND (m.Id IS NULL OR m.IsMissing=1 OR m.IsDetached=1 OR m.IsCueContainer=1 OR (m.CueTrackNo>0 AND m.CueMappingActive=0)
                    OR (p.M3u8Cue IS NOT NULL AND (p.M3u8CueStart IS NOT NULL OR p.M3u8CueStop IS NOT NULL)))
            ORDER BY p.[Order] DESC,p.Id
            """, id))
        {
            if (row.InvalidVersion ||
                row.VersionMissing && (row.VersionSourceId == 0 || isRemoteCached?.Invoke(db, row.RequestedMusicId!.Value) != true) ||
                row.M3u8Cue is not null && !MusicPlaylistFile.MatchesCueRange(row.M3u8CueStart, row.M3u8CueStop,
                    row.StartSample, row.EndSample, row.SampleRate))
                unavailable.Add(row);
        }
        string bindings = db.ExecuteScalar<string?>("""
            SELECT group_concat(binding,'|') FROM (
                SELECT hex(AccountKey)||':'||hex(RemoteGuid) AS binding
                FROM RemoteSyncPlaylistBinding WHERE LocalId=? AND Detached=0 AND RemoteGuid<>''
                ORDER BY AccountKey,RemoteGuid)
            """, id) ?? "";
        var remoteBlock = ReadRemoteBlock(db, id);
        return new(new(id, source.Name, source.FileHash, source.ImportedMembers, Fingerprint(members), bindings, remoteBlock),
            members, unavailable);
    }

    private static M3u8ImportConflictReason ReadRemoteBlock(SQLiteConnection db, int id)
    {
        // A create intent or an empty binding has no remote members yet. Only an active write or a
        // binding without full write access prevents the replacement from using normal sync semantics.
        bool pending = db.ExecuteScalar<int>("""
            SELECT EXISTS(SELECT 1 FROM RemoteSyncPlaylistBinding b WHERE b.LocalId=?1 AND b.DeleteRequested=1)
                OR EXISTS(SELECT 1 FROM RemoteSyncOperation o JOIN RemoteSyncPlaylistBinding b
                    ON b.LocalId=o.LocalId AND b.AccountKey=o.AccountKey
                    WHERE o.LocalId=?1 AND b.Detached=0 AND o.Attempted=1 AND o.Resolution=0
                        AND o.Kind IN ('Create','Member','VerificationAdd','Delete'))
            """, id) != 0;
        if (pending) return M3u8ImportConflictReason.RemoteOperationPending;
        bool unavailable = db.ExecuteScalar<int>("""
            SELECT EXISTS(SELECT 1 FROM RemoteSyncPlaylistBinding b
                WHERE b.LocalId=?1 AND b.Detached=0 AND b.RemoteGuid<>''
                    AND (b.VerificationPending=1 OR b.AddPermission=?2 OR EXISTS(
                        SELECT 1 FROM RemoteSyncOperation o WHERE o.AccountKey=b.AccountKey AND o.LocalId=b.LocalId
                        AND o.Kind='Unavailable')))
            """, id, (int)RemoteSyncPlaylistAddPermission.Denied) != 0;
        return unavailable ? M3u8ImportConflictReason.RemoteUnavailable : M3u8ImportConflictReason.None;
    }

    private static List<PlayListMusic> ReadMembers(SQLiteConnection db, int id) => db.Query<PlayListMusic>(
        """
        SELECT Id,[Order],MusicId,RequestedMusicId FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id
        """, id);

    private static string Fingerprint(List<PlayListMusic> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[16];
        foreach (var row in rows)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, row.Id);
            BinaryPrimitives.WriteInt32LittleEndian(buffer[4..], row.Order);
            BinaryPrimitives.WriteInt32LittleEndian(buffer[8..], row.MusicId);
            BinaryPrimitives.WriteInt32LittleEndian(buffer[12..], row.RequestedMusicId.GetValueOrDefault());
            hash.AppendData(buffer);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class ImportedMember : PlayListMusic
    {
        public bool InvalidVersion { get; set; }
        public bool VersionMissing { get; set; }
        public int VersionSourceId { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public int SampleRate { get; set; }
    }

    private sealed class SourceRow
    {
        public int PlaylistId { get; set; }
        public string Name { get; set; } = "";
        public string FileHash { get; set; } = "";
        public string ImportedMembers { get; set; } = "";
    }
}

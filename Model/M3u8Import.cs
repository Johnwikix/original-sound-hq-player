namespace WinUIMusicPlayer.Model;

public enum M3u8ImportStatus { Imported, Updated, Unchanged, Declined, Conflict, Failed }

public sealed record M3u8ImportConflict(string SourcePath, string PlaylistName, bool HasLocalChanges);

public enum M3u8ImportConflictReason { None, ChangedDuringImport, RemoteUnavailable, RemoteOperationPending }

public sealed record M3u8ImportResult(string SourcePath, string PlaylistName, M3u8ImportStatus Status,
    int EntryCount = 0, int UnavailableCount = 0, M3u8ImportConflictReason ConflictReason = M3u8ImportConflictReason.None);

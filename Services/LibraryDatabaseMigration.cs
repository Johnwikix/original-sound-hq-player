using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>曲库的唯一迁移入口。新增大规模结构或数据改写时递增 CurrentVersion。</summary>
internal static partial class LibraryDatabaseMigration
{
    // 已使用过 v16 的曲库仍受支持，早期版本留下的徽标列由 SQLite 原样保留。
    internal const int CurrentVersion = 20;
    internal const string ActiveFile = "MusicDatabase.song-v1.db";
    internal const string LegacyFile = "MusicDatabase.db";
    private const string CheckpointTable = "LibraryMigrationCheckpoint";

    private const int BackupLimit = 5;

    internal readonly record struct DatabaseVersion(int? SourceVersion, int TargetVersion)
    {
        internal bool Upgrading => SourceVersion != TargetVersion;

        internal bool Includes(int version) => SourceVersion < version && version <= TargetVersion;
    }

    internal readonly record struct StorageMigration(int Version, Action<SQLiteConnection> Migrate,
        Func<SQLiteAsyncConnection, Action<Exception>?, Task>? AfterCommit = null);

    internal static IReadOnlyList<StorageMigration> StorageMigrations { get; } =
        [new(20, MigrateStorageV20, ReclaimMigrationFreePagesAsync)];

    [GeneratedRegex(@"\AMusicDatabase\.v[0-9]+-to-v[0-9]+\.[0-9A-F]{64}\.db\z")]
    private static partial Regex BackupFileName();

    internal static Task<SQLiteAsyncConnection> OpenAsync(string? documentsDirectory, string localDirectory,
        Func<SQLiteAsyncConnection, bool, Task> initializeSchema, Action<string> backupReady, Action<Exception>? cleanupWarning = null,
        Action<Exception>? compactionWarning = null) => OpenAsync(documentsDirectory, localDirectory, backupReady,
            (database, version) => initializeSchema(database, version.Upgrading), cleanupWarning, compactionWarning);

    internal static Task<SQLiteAsyncConnection> OpenAsync(string? documentsDirectory, string localDirectory, Action<string> backupReady,
        Func<SQLiteAsyncConnection, DatabaseVersion, Task> initializeSchema, Action<Exception>? cleanupWarning = null,
        Action<Exception>? compactionWarning = null) => OpenAsync(documentsDirectory, localDirectory, CurrentVersion, StorageMigrations,
            initializeSchema, backupReady, cleanupWarning, compactionWarning);

    internal static async Task<SQLiteAsyncConnection> OpenAsync(string? documentsDirectory, string localDirectory,
        int targetVersion, IReadOnlyList<StorageMigration> migrations, Func<SQLiteAsyncConnection, DatabaseVersion, Task> initializeSchema,
        Action<string> backupReady, Action<Exception>? cleanupWarning = null,
        Action<Exception>? compactionWarning = null)
    {
        // 启动方在 UI 线程。定位、SQLite 在线备份和完整性检查全部在工作线程完成。
        var prepared = await Task.Run(() =>
        {
            var result = Prepare(documentsDirectory, localDirectory, targetVersion, backupReady);
            PruneBackups(result.Path, result.Backup, cleanupWarning);
            return result;
        }).ConfigureAwait(false);
        var database = new SQLiteAsyncConnection(prepared.Path);
        try
        {
            await initializeSchema(database, prepared.Version).ConfigureAwait(false);
            if (prepared.Version.Upgrading)
            {
                foreach (var step in migrations.Where(step => prepared.Version.Includes(step.Version)).OrderBy(step => step.Version))
                {
                    await database.RunInTransactionAsync(step.Migrate).ConfigureAwait(false);
                    if (step.AfterCommit is { } afterCommit)
                        await afterCommit(database, compactionWarning).ConfigureAwait(false);
                }
                await database.RunInTransactionAsync(db =>
                {
                    CheckIntegrity(db);
                    db.Execute($"PRAGMA main.user_version={prepared.Version.TargetVersion}");
                    if (HasTable(db, CheckpointTable)) db.Execute("DELETE FROM LibraryMigrationCheckpoint");
                }).ConfigureAwait(false);
            }
            return database;
        }
        catch
        {
            await database.CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static (string Path, DatabaseVersion Version, string? Backup) Prepare(string? documentsDirectory, string localDirectory,
        int targetVersion, Action<string> backupReady)
    {
        var (active, source) = LocateDatabase(documentsDirectory, localDirectory);
        if (source is null) return (active, new DatabaseVersion(null, targetVersion), null);
        bool importing = !string.Equals(source, active, StringComparison.OrdinalIgnoreCase);
        // 打开已有活动库时允许 SQLite 回滚上次崩溃留下的热日志。旧库始终只读。
        using var original = new SQLiteConnection(source, importing ? SQLiteOpenFlags.ReadOnly : SQLiteOpenFlags.ReadWrite);
        int previous = original.ExecuteScalar<int>("PRAGMA main.user_version");
        int pendingTarget = HasTable(original, CheckpointTable)
            ? original.ExecuteScalar<int>("SELECT COALESCE(MAX(TargetVersion),0) FROM LibraryMigrationCheckpoint WHERE TargetVersion>?", previous)
            : 0;
        if (previous < 0 || previous > targetVersion || pendingTarget > targetVersion ||
            (HasTable(original, "SongVersionSchema") &&
             original.ExecuteScalar<int>("SELECT Version FROM SongVersionSchema WHERE Id=1") > SongVersionSchemaRecord.CurrentVersion))
            throw new InvalidDataException($"此曲库需要更新版本的播放器：{source}");
        DatabaseVersion version = new(previous, targetVersion);
        if (!version.Upgrading && !importing) return (active, version, null);

        if (original.ExecuteScalar<int>("PRAGMA main.page_count") == 0)
        {
            if (!importing && (Exists(Path.Combine(Path.GetDirectoryName(active)!, LegacyFile)) ||
                Exists(Path.Combine(localDirectory, LegacyFile))))
                throw new InvalidDataException($"活动曲库为空，旧曲库仍在。请先移走空库再重试：{active}");
            return (active, new DatabaseVersion(null, targetVersion), null);
        }

        string backupDirectory = Path.Combine(Path.GetDirectoryName(active)!, "Backups");
        // 后续版本接手中断的迁移时，最早的目标仍用于定位原始快照，不能备份已部分迁移的数据。
        int backupTarget = pendingTarget == 0 ? targetVersion : original.ExecuteScalar<int>(
            "SELECT MIN(TargetVersion) FROM LibraryMigrationCheckpoint WHERE TargetVersion>?", previous);
        string? checkpoint = pendingTarget != 0
            ? original.ExecuteScalar<string>("SELECT Sha256 FROM LibraryMigrationCheckpoint WHERE TargetVersion=?", backupTarget)
            : null;
        string prefix = Path.Combine(backupDirectory, $"MusicDatabase.v{previous}-to-v{backupTarget}.");
        string backup;
        string digest;
        try
        {
            if (pendingTarget == 0)
            {
                Directory.CreateDirectory(backupDirectory);
                digest = CreateSnapshot(original, prefix, previous);
            }
            else
            {
                // 校验实际字节，不能把同名但已被替换的有效 SQLite 文件当作原始恢复点。
                if (checkpoint is not { Length: 64 } || !checkpoint.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("曲库中的备份校验值无效。");
                digest = checkpoint;
                VerifyDigest(prefix + digest + ".db", digest);
            }
            backup = prefix + digest + ".db";
        }
        catch (Exception ex)
        {
            throw new IOException($"无法创建或验证迁移前备份，曲库迁移已停止。\n{backupDirectory}\n{ex.Message}", ex);
        }
        backupReady(backup);

        if (importing)
        {
            // 只复制已经关闭并校验过的独立快照；旧程序仍可使用原路径。
            string temporary = active + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(backup, temporary);
                File.Move(temporary, active);
            }
            finally { File.Delete(temporary); }
        }
        if (version.Upgrading && pendingTarget < targetVersion)
        {
            using var writable = new SQLiteConnection(active, SQLiteOpenFlags.ReadWrite);
            writable.RunInTransaction(() =>
            {
                writable.Execute("CREATE TABLE IF NOT EXISTS LibraryMigrationCheckpoint(TargetVersion INTEGER PRIMARY KEY, Sha256 TEXT NOT NULL)");
                writable.Execute("INSERT INTO LibraryMigrationCheckpoint(TargetVersion,Sha256) VALUES(?,?)", targetVersion, digest);
            });
        }
        return (active, version, backup);
    }

    private static void PruneBackups(string active, string? verifiedBackup, Action<Exception>? cleanupWarning)
    {
        var directory = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(active)!, "Backups"));
        string? protectedName = Path.GetFileName(verifiedBackup);
        try
        {
            // 保证迁移中断后仍能用原快照重试，即使恢复文件时保留了较早的时间戳。
            var expired = directory.EnumerateFiles("MusicDatabase.v*.db")
                .Where(file => BackupFileName().IsMatch(file.Name))
                .OrderByDescending(file => string.Equals(file.Name, protectedName, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.Ordinal)
                .Skip(BackupLimit);
            foreach (var file in expired)
            {
                try { file.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { cleanupWarning?.Invoke(ex); }
            }
        }
        catch (DirectoryNotFoundException) { } // 首次迁移前没有备份目录。
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { cleanupWarning?.Invoke(ex); }
    }

    private static (string Active, string? Source) LocateDatabase(string? documentsDirectory, string localDirectory)
    {
        string directory = documentsDirectory ?? localDirectory;
        string active = Path.Combine(directory, ActiveFile);
        if (Exists(active)) return (active, active);
        string localActive = Path.Combine(localDirectory, ActiveFile);
        if (Exists(localActive)) return (localActive, localActive);

        string legacy = Path.Combine(directory, LegacyFile);
        if (!Exists(legacy)) legacy = Path.Combine(localDirectory, LegacyFile);
        try { Directory.CreateDirectory(directory); }
        catch (Exception ex) when (directory != localDirectory && (ex is IOException or UnauthorizedAccessException))
        {
            active = localActive;
        }
        if (Exists(active + "-wal") || Exists(active + "-shm") || Exists(active + "-journal"))
            throw new IOException($"曲库主文件缺失，请先恢复数据库：{active}");
        return (active, Exists(legacy) ? legacy : null);
    }

    private static string CreateSnapshot(SQLiteConnection source, string prefix, int version)
    {
        string temporary = prefix + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // 固定读事务，页数与在线备份取自同一已提交视图（包括 WAL）。
            int pages = 0;
            source.RunInTransaction(() =>
            {
                pages = source.ExecuteScalar<int>("PRAGMA main.page_count");
                source.Backup(temporary);
            });
            using (var copy = new SQLiteConnection(temporary, SQLiteOpenFlags.ReadWrite))
            {
                if (copy.ExecuteScalar<string>("PRAGMA main.journal_mode=DELETE") != "delete" ||
                    copy.ExecuteScalar<int>("PRAGMA main.page_count") != pages)
                    throw new InvalidDataException("备份未生成完整的独立数据库。");
                VerifySnapshot(copy, version);
            }
            string digest = FileDigest(temporary);
            string destination = prefix + digest + ".db";
            if (Exists(destination)) VerifyDigest(destination, digest);
            else File.Move(temporary, destination);
            return digest;
        }
        finally { File.Delete(temporary); }
    }

    private static string FileDigest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void VerifyDigest(string path, string expected)
    {
        if (!string.Equals(FileDigest(path), expected, StringComparison.Ordinal))
            throw new InvalidDataException($"备份 SHA-256 不匹配：{path}");
    }

    private static void VerifySnapshot(SQLiteConnection db, int version)
    {
        if (new FileInfo(db.DatabasePath).Length == 0 || db.ExecuteScalar<int>("PRAGMA main.user_version") != version)
            throw new InvalidDataException("备份为空或版本不匹配。");
        CheckIntegrity(db);
    }

    private static void CheckIntegrity(SQLiteConnection db)
    {
        string result = db.ExecuteScalar<string>("PRAGMA main.quick_check(1)");
        if (result != "ok") throw new InvalidDataException($"曲库完整性检查失败：{result}");
    }

    private static bool HasTable(SQLiteConnection db, string name) =>
        db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=?)", name) != 0;

    // File.Exists 将拒绝访问也当作不存在，此处不能因此改选旧库或创建空库。
    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}

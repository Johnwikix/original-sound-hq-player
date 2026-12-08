using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using SQLite;

const int oldVersion = 19;
const int musicId = 141, songId = 241, playlistId = 341, entryId = 441, orphanEntry = 442, playId = 541;
const string injectedFailure = "published fixture interrupted during storage migration";
const string storedLyrics = "[00:02.00]Published fixture lyrics";
const string oldLyric = "Legacy text from the old Music row";
const string activeName = "MusicDatabase.song-v1.db";
const string legacyName = "MusicDatabase.db";
const string archiveName = "LegacyMusicLyricsArchive";
const string checkpointName = "LibraryMigrationCheckpoint";
if (args.Length != 2 || !int.TryParse(args[1], out int currentVersion) || currentVersion <= oldVersion)
    throw new ArgumentException("Supply the new fixture directory and production schema generation.");

var directory = AppContext.BaseDirectory;
RequireLocal(typeof(object).Assembly.Location, "System.Private.CoreLib.dll");
RequireLocal(typeof(SQLiteConnection).Assembly.Location, "SQLite-net.dll");
foreach (string module in new[] { "coreclr.dll", "hostpolicy.dll" })
{
    var path = new StringBuilder(4096);
    Check(Native.GetModuleFileName(Native.GetModuleHandle(module), path, path.Capacity) != 0, "resolve " + module);
    RequireLocal(path.ToString(), module);
}
Check(AppContext.TryGetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", out bool reflection) && !reflection,
    "trimmed product runtime configuration");
Assembly app = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, "Sincerus.dll"));
RequireLocal(app.Location, "Sincerus.dll");

const BindingFlags internalStatic = BindingFlags.Static | BindingFlags.NonPublic;
const BindingFlags internalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
Type migration = app.GetType("WinUIMusicPlayer.Services.LibraryDatabaseMigration", throwOnError: true)!;
Type serviceType = app.GetType("WinUIMusicPlayer.Services.MusicDatabaseService", throwOnError: true)!;
Type parserType = app.GetType("WinUIMusicPlayer.Services.Lyrics.LyricsParser", throwOnError: true)!;
MethodInfo? entryPoint = null;
foreach (var method in migration.GetMethods(internalStatic))
{
    if (method.Name == "OpenAsync" && method.GetParameters()[2].ParameterType == typeof(Action<string>))
    {
        entryPoint = method;
        break;
    }
}
var open = entryPoint ?? throw new InvalidOperationException("The production migration entry point was not present.");
var initialize = serviceType.GetMethod("InitializeSchemaAsync", internalInstance)!;
// The normal top-level service initialization chooses the user's paths and starts UI services.
// Only the real schema callback is needed here. Its analysis cache attachment is lazy.
object service = RuntimeHelpers.GetUninitializedObject(serviceType);
serviceType.GetField("_lyricsParser", internalInstance)!.SetValue(service, Activator.CreateInstance(parserType));
Delegate schema = initialize.CreateDelegate(open.GetParameters()[3].ParameterType, service);

string root = Path.GetFullPath(args[0]);
Check(!Directory.Exists(root) && !File.Exists(root), "fixture directory is fresh");
string preferred = Directory.CreateDirectory(Path.Combine(root, "preferred")).FullName;
string local = Directory.CreateDirectory(Path.Combine(root, "fallback")).FullName;
string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
string seedPath = Path.Combine(seed, activeName);
string oldPath = Path.Combine(preferred, legacyName);
string activePath = Path.Combine(preferred, activeName);
string trackPath = Path.Combine(root, "fixture.flac");

var fresh = OpenLibrary(seed, local, path => throw new InvalidOperationException("Unexpected backup for fresh library " + path));
fresh.CloseAsync().GetAwaiter().GetResult();
using (var source = new SQLiteConnection(seedPath))
{
    Check(ReadVersion(source) == currentVersion, "new product library uses the declared generation");
    source.Execute("""
        INSERT INTO Music(Id,Title,Author,Album,Path,SourceId,SongId,MetadataRevision,IsMissing,IsDetached,IsCueContainer)
        VALUES(?, 'Published fixture title', 'Published fixture artist', 'Published fixture album', ?, 0, ?, 7, 0, 0, 0)
        """, musicId, trackPath, songId);
    source.Execute("""
        INSERT INTO Song(Id,Title,Artist,Album,Revision,PreferredMusicId,LyricsSourceMusicId)
        VALUES(?, 'Published fixture title', 'Published fixture artist', 'Published fixture album', 3, ?, ?)
        """, songId, musicId, musicId);
    source.Execute("INSERT INTO PlayList(Id,Name,SortOrder) VALUES(?,'Published fixture playlist',4)", playlistId);
    source.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,[Order]) VALUES(?,?,?,?,?)",
        entryId, playlistId, musicId, songId, 9);
    source.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,[Order]) VALUES(?,?,9999,0,10)", orphanEntry, playlistId);
    source.Execute("INSERT INTO PlaybackHistory(Id,MusicId,SongIdAtPlay,Title,DurationPlayedMs) VALUES(?,?,0,'Prior title',9876)", playId, musicId);
    source.Execute("INSERT INTO MusicLyrics(MusicId,Lyrics) VALUES(?,?)", musicId, storedLyrics);
    source.Execute("INSERT INTO WebDavSource(Id,Kind,Name,Enabled) VALUES(1,1,'Published fixture sync',1)");
    source.Execute("""
        INSERT INTO RemoteSyncSource(SourceId,AccountKey,FavoritesEnabled,PlaylistsEnabled,PlaybackEnabled,Revision,LastSuccessUnixMs,PlaybackRevision)
        VALUES(1,'jellyfin:fixture',1,1,1,5,123,5)
        """);
    source.Execute("ALTER TABLE RemoteSyncSource DROP COLUMN SyncMode");
    source.Execute("ALTER TABLE RemoteSyncPlaylistBinding DROP COLUMN DeleteSnapshot");
    foreach (string column in new[] { "DeleteSourceId", "DeleteSourceRevision", "DeleteAutoRevision", "DeleteRemoteSnapshot" })
        source.Execute($"ALTER TABLE RemoteSyncPlaylistBinding DROP COLUMN {column}");
    source.Execute("""
        INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId,RemoteGuid,DeleteRequested,DeleteRevision)
        VALUES('1/jellyfin:fixture',?,'historical-delete',1,8)
        """, playlistId);
    source.Execute("ALTER TABLE Music ADD COLUMN Lyrics TEXT");
    source.Execute("UPDATE Music SET Lyrics=? WHERE Id=?", oldLyric, musicId);
    source.Execute("CREATE INDEX Music_SongId ON Music(SongId)");
    source.Execute($"PRAGMA main.user_version={oldVersion}");
    source.Execute($"""
        CREATE TRIGGER InterruptPublishedMigration BEFORE UPDATE OF Lyrics ON Music
        BEGIN
          SELECT RAISE(ABORT, '{injectedFailure}');
        END
        """);
}
File.Move(seedPath, oldPath);
string oldHash = Hash(oldPath);
using (var db = new SQLiteConnection(oldPath, SQLiteOpenFlags.ReadOnly))
{
    Report("legacy source", db);
    CheckVersionAndHealth(db, oldVersion);
    CheckIdentity(db, historicalSongId: 0);
}

string? backup = null;
try
{
    var unexpectedlyOpen = OpenLibrary(preferred, local, path => backup = path);
    unexpectedlyOpen.CloseAsync().GetAwaiter().GetResult();
    throw new InvalidOperationException("The fixture failed to interrupt production migration.");
}
catch (SQLiteException error) when (error.Message.Contains(injectedFailure, StringComparison.Ordinal)) { }
string snapshot = backup ?? throw new InvalidOperationException("Migration did not report a verified backup.");
Check(Path.GetDirectoryName(snapshot) == Path.Combine(preferred, "Backups"), "backup belongs to the isolated destination");
Check(Path.GetFileName(snapshot).StartsWith($"MusicDatabase.v{oldVersion}-to-v{currentVersion}.", StringComparison.Ordinal),
    "backup filename names the source and target generations");

using (var failed = new SQLiteConnection(activePath, SQLiteOpenFlags.ReadWrite))
{
    Report("failed active destination", failed);
    CheckVersionAndHealth(failed, oldVersion);
    CheckIdentity(failed, historicalSongId: songId);
    Check(failed.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name=?", archiveName) == 0 &&
        failed.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name='Music_SongId'") == 1 &&
        failed.ExecuteScalar<int>($"SELECT count(*) FROM {checkpointName} WHERE TargetVersion=?", currentVersion) == 1,
        "storage changes rolled back while the pre-migration checkpoint was retained");
    failed.Execute("DROP TRIGGER InterruptPublishedMigration");
}

string backupHash = Hash(snapshot);
string recoveryDirectory = Directory.CreateDirectory(Path.Combine(root, "independent-restore")).FullName;
string recovery = Path.Combine(recoveryDirectory, "restored.db");
File.Copy(snapshot, recovery);
using (var restored = new SQLiteConnection(recovery, SQLiteOpenFlags.ReadOnly))
{
    Report("independent backup restore", restored);
    CheckVersionAndHealth(restored, oldVersion);
    CheckIdentity(restored, historicalSongId: 0);
    Check(restored.ExecuteScalar<string>("SELECT Lyrics FROM Music WHERE Id=?", musicId) == oldLyric &&
        restored.ExecuteScalar<int>("SELECT count(*) FROM PlayListMusic WHERE Id=?", orphanEntry) == 1 &&
        restored.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name=?", checkpointName) == 0 &&
        restored.ExecuteScalar<int>("SELECT DeleteRequested FROM RemoteSyncPlaylistBinding WHERE LocalId=?", playlistId) == 1 &&
        restored.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('RemoteSyncPlaylistBinding') WHERE name='DeleteSourceId'") == 0,
        "standalone backup contains pre-upgrade lyrics and playlist entries");
}
Console.WriteLine($"Verified backup {snapshot} | version={oldVersion} | bytes={new FileInfo(snapshot).Length} | SHA256={backupHash}");

string? retryBackup = null;
var upgraded = OpenLibrary(preferred, local, path => retryBackup = path);
try
{
    var db = upgraded.GetConnection();
    Report("migrated active destination", db);
    Check(retryBackup == snapshot, "retry reported the same verified backup");
    Check(Path.GetFullPath(db.DatabasePath) == activePath, "product opened the expected active database");
    CheckVersionAndHealth(db, currentVersion);
    CheckIdentity(db, historicalSongId: songId);
    Check(db.ExecuteScalar<string>($"SELECT Value FROM {archiveName} WHERE SourceTable='Music' AND MusicId=? AND Field='Lyrics'", musicId) == oldLyric &&
        db.ExecuteScalar<int>("SELECT count(*) FROM Music WHERE Id=? AND Lyrics IS NULL", musicId) == 1,
        "distinct old lyrics were archived and removed from the legacy field");
    Check(db.ExecuteScalar<int>("SELECT count(*) FROM PlayListMusic WHERE Id=?", orphanEntry) == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name='Music_SongId'") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM Music INDEXED BY IX_Music_SongId WHERE SongId=?", songId) == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('RemoteSyncSource') WHERE name='SyncMode'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('RemoteSyncPlaylistBinding') WHERE name='DeleteSnapshot'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM RemoteSyncSource WHERE SourceId=1 AND FavoritesEnabled=1 AND PlaylistsEnabled=1 AND PlaybackEnabled=1 AND Revision=5 AND SyncMode=0") == 1 &&
        db.ExecuteScalar<int>("""
            SELECT count(*) FROM RemoteSyncPlaylistBinding WHERE LocalId=? AND RemoteGuid='historical-delete'
                AND DeleteRequested=1 AND DeleteSourceId=0 AND DeleteAutoRevision=-1 AND DeleteRemoteSnapshot=''
            """, playlistId) == 1 &&
        db.ExecuteScalar<int>($"SELECT count(*) FROM {checkpointName}") == 0,
        "completed v20 cleanup, v21 sync mode defaults and v22 unapproved legacy deletion");
}
finally { upgraded.CloseAsync().GetAwaiter().GetResult(); }

var same = OpenLibrary(preferred, local, path => throw new InvalidOperationException("Unexpected same-generation backup " + path));
try
{
    var db = same.GetConnection();
    Check(Path.GetFullPath(db.DatabasePath) == activePath, "same-generation reopen used the migrated database");
    CheckVersionAndHealth(db, currentVersion);
    CheckIdentity(db, historicalSongId: songId);
}
finally { same.CloseAsync().GetAwaiter().GetResult(); }
string[] backups = Directory.GetFiles(Path.Combine(preferred, "Backups"), "*.db");
Check(backups.Length == 1 && backups[0] == snapshot && Hash(snapshot) == backupHash &&
    Hash(oldPath) == oldHash && !Directory.EnumerateFiles(local).Any(),
    "same generation creates no backup; legacy source and verified backup remain intact with no fallback write");

Console.WriteLine("PASS published migration, injected interruption, verified backup reuse, independent restore and same-generation reopen.");
return;

// The probe uses the product's trimmed framework, whose conventional async method builder may be absent.
SQLiteAsyncConnection OpenLibrary(string documents, string fallback, Action<string> onBackup)
{
    Action<Exception> unexpectedWarning = error => throw new InvalidOperationException("Unexpected migration maintenance failure.", error);
    var pending = (Task<SQLiteAsyncConnection>)open.Invoke(null, new object[] { documents, fallback, onBackup, schema, unexpectedWarning, unexpectedWarning })!;
    return pending.GetAwaiter().GetResult();
}

void CheckIdentity(SQLiteConnection db, int historicalSongId)
{
    Check(db.ExecuteScalar<int>("""
        SELECT count(*) FROM Music m JOIN Song s ON s.Id=m.SongId
        JOIN PlayListMusic e ON e.MusicId=m.Id AND e.SongId=s.Id JOIN PlayList p ON p.Id=e.PlayListId
        WHERE m.Id=? AND s.Id=? AND e.Id=? AND p.Id=? AND m.Path=? AND m.Title='Published fixture title'
          AND m.MetadataRevision=7 AND s.PreferredMusicId=m.Id AND s.LyricsSourceMusicId=m.Id
          AND e.[Order]=9 AND p.Name='Published fixture playlist'
        """, musicId, songId, entryId, playlistId, trackPath) == 1 &&
        db.ExecuteScalar<string>("SELECT Lyrics FROM MusicLyrics WHERE MusicId=?", musicId) == storedLyrics &&
        db.ExecuteScalar<int>("""
            SELECT count(*) FROM PlaybackHistory WHERE Id=? AND MusicId=? AND SongIdAtPlay=?
                AND Title='Prior title' AND DurationPlayedMs=9876
            """, playId, musicId, historicalSongId) == 1, "music, song/preferred version, lyrics, history and playlist identities survived");
}

void RequireLocal(string actual, string file)
{
    Check(string.Equals(actual, Path.Combine(directory, file), StringComparison.OrdinalIgnoreCase), "unexpected runtime path " + actual);
    Console.WriteLine("Published module " + actual);
}

static int ReadVersion(SQLiteConnection db) => db.ExecuteScalar<int>("PRAGMA main.user_version");
static void CheckVersionAndHealth(SQLiteConnection db, int version)
{
    Check(ReadVersion(db) == version && db.ExecuteScalar<string>("PRAGMA main.integrity_check") == "ok" &&
        db.ExecuteScalar<int>("SELECT count(*) FROM pragma_foreign_key_check") == 0, "generation, SQLite integrity and foreign keys");
    Check(db.ExecuteScalar<int>("SELECT count(*) FROM pragma_database_list WHERE name NOT IN ('main','temp')") == 0,
        "only the requested fixture database was attached");
}
static void Report(string label, SQLiteConnection db) =>
    Console.WriteLine($"{label}: {db.DatabasePath} | version={ReadVersion(db)} | bytes={new FileInfo(db.DatabasePath).Length}");
static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}
static void Check(bool result, string message)
{
    if (!result) throw new InvalidOperationException(message);
}

internal static class Native
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr GetModuleHandle(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint GetModuleFileName(IntPtr module, StringBuilder path, int size);
}

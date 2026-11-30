using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService(SQLiteAsyncConnection db, Task? initialization = null)
{
    private readonly SQLiteAsyncConnection _dbConnection = db;

    internal Task WhenInitialized => initialization ?? Task.CompletedTask;
    internal SQLiteAsyncConnection GetDbConnection() => _dbConnection;
    internal event Action? RemoteSyncDataChanged;
    internal void PublishLocalEdit() => RemoteSyncDataChanged?.Invoke();
    internal Task PublishRemoteSyncChangesAsync(CancellationToken token) => Task.CompletedTask;

    partial void RegisterRemoteSyncSource(SQLiteConnection db, WebDavSource source) => RemoteSyncStore.RegisterNewSource(db, source);
    partial void RemoveRemoteSyncSource(SQLiteConnection db, int sourceId) => RemoteSyncStore.RemoveSource(db, sourceId);

    // The song ownership insert is real. Automatic cross-version matching has its own regression project.
    private static Task<int> ApplyAutomaticSongLinksAsync(IReadOnlyList<Music> batch) => Task.FromResult(0);
}

using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Model
{
    internal sealed class SongVersionSchemaRecord
    {
        internal const int CurrentVersion = 5;
    }
}

namespace WinUIMusicPlayer.Services
{
    public sealed class MusicDatabaseService(SQLiteAsyncConnection db)
    {
        internal Task WhenInitialized => Task.CompletedTask;
        internal SQLiteAsyncConnection GetDbConnection() => db;
        internal async Task<WebDavSource?> GetRemoteSourceAsync(int id) => await db.FindAsync<WebDavSource>(id);
        internal event Action? RemoteSyncDataChanged;
        internal void PublishLocalEdit() => RemoteSyncDataChanged?.Invoke();
        internal Task PublishRemoteSyncChangesAsync(CancellationToken token) => Task.CompletedTask;
    }

    public sealed class WebDavLibraryService
    {
        internal event Action? SourcesChanged;
        internal void PublishSourcesChanged() => SourcesChanged?.Invoke();
    }
}

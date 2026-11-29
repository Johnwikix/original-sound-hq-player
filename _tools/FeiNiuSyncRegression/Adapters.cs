using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Model
{
    public enum PlaylistCreationOrigin { Local, FeiNiu }

    public sealed class PlayList
    {
        [PrimaryKey, AutoIncrement] public int Id { get; set; }
        public string Name { get; set; } = "";
        public int SortOrder { get; set; }
        public PlaylistCreationOrigin CreationOrigin { get; set; }
    }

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
        internal event Action? FeiNiuDataChanged;
        internal void PublishLocalEdit() => FeiNiuDataChanged?.Invoke();
        internal Task PublishFeiNiuChangesAsync(CancellationToken token) => Task.CompletedTask;
    }

    public sealed class WebDavLibraryService
    {
        internal event Action? SourcesChanged;
        internal void PublishSourcesChanged() => SourcesChanged?.Invoke();
    }
}

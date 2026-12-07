using SQLite;
using System.Windows.Input;
using WinUIMusicPlayer.Model;

namespace AnimatedWin2dControls.Messages { }

namespace WinUIMusicPlayer.Services
{
    internal static class MusicCommands
    {
        public static ICommand PlayCommand => throw new NotSupportedException();
        public static ICommand PlayPlaylistEntryCommand => throw new NotSupportedException();
        public static ICommand UpdateFavouriteCommand => throw new NotSupportedException();
        public static ICommand AddToPlayListCommand => throw new NotSupportedException();
        public static ICommand OpenSourceCommand => throw new NotSupportedException();
        public static void OnLyricsOffsetChanged(Music music, int value) { }
    }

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

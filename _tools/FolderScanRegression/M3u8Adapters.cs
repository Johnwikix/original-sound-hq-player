using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.ViewModel
{
    public partial class AppViewModel
    {
        public List<PlayList> AllPlayList { get; } = [];
        public int PlaylistRefreshes { get; private set; }

        public void RefreshPlayListSummaries() { }
        public Task RefreshPlayListSongMapping()
        {
            PlaylistRefreshes++;
            return Task.CompletedTask;
        }
        public void ApplyLibrarySnapshot(List<Music> songs, bool preserveRows)
        {
            if (!preserveRows) throw new InvalidOperationException("Expected preservation of existing library rows.");
            SongsSource.Clear();
            SongsSource.AddRange(songs);
        }
    }
}

namespace WinUIMusicPlayer.Services
{
    public partial class MusicDatabaseService
    {
        private readonly SemaphoreSlim _libraryPublishGate = new(1, 1);
        public event Action? RemoteSyncDataChanged;
        public ViewModel.AppViewModel PlaylistPublication => AppViewModel;
        public WebDav.RemoteAudioCache PlaylistAudioCache => _playlistAudioCache;
        public void EnablePlaylistPublication() => AppViewModel = new();
        private void PublishRecommendationPreferencesChanged() { }
        private static void LocalizeUnknownTags(List<Music> songs) { }
    }

    internal sealed class LibraryQueries
    {
        public Music? FindById(int id) => throw new NotSupportedException();
        public Music? FindDisplayVersion(int id) => throw new NotSupportedException();
    }

    internal enum RemoteSyncPlaylistAddPermission { Unverified, UserApproved, Attempted, Confirmed, Denied }

    internal static class RemoteSyncStore
    {
        public static void AdvanceRevision(SQLiteConnection db) { }
        public static void RecordPlaylistInsert(SQLiteConnection db, PlayList playlist) { }
        public static void RecordPlaylistRemoval(SQLiteConnection db, int playlistId, int entryId) { }

        internal static async Task CreateFixtureTablesAsync(SQLiteAsyncConnection database)
        {
            await database.ExecuteAsync("CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistBinding(LocalId INTEGER, Detached INTEGER, DeleteRequested INTEGER, AccountKey TEXT NOT NULL DEFAULT '', RemoteGuid TEXT NOT NULL DEFAULT '', VerificationPending INTEGER NOT NULL DEFAULT 0, AddPermission INTEGER NOT NULL DEFAULT 0)");
            await database.ExecuteAsync("CREATE TABLE IF NOT EXISTS RemoteSyncPlaylistCreateIntent(LocalId INTEGER)");
            await database.ExecuteAsync("CREATE TABLE IF NOT EXISTS RemoteSyncOperation(LocalId INTEGER, Kind TEXT, AccountKey TEXT NOT NULL DEFAULT '', Attempted INTEGER NOT NULL DEFAULT 0, Resolution INTEGER NOT NULL DEFAULT 0, Conflict INTEGER NOT NULL DEFAULT 0)");
        }
    }

    internal static class MusicCommands
    {
        public static System.Windows.Input.ICommand PlayPlaylistEntryCommand => throw new NotSupportedException();
    }
}

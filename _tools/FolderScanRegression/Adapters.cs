using WinUIMusicPlayer.Model;
using Windows.Storage;

// Platform adapters only: the linked scanner, SQLite transactions, VM and commands are production code.
namespace Microsoft.UI.Xaml
{
    public enum Visibility { Visible, Collapsed }
}
namespace Microsoft.UI { public readonly record struct WindowId(ulong Value); }
namespace WinUIMusicPlayer.Model
{
    public static class AppData
    {
        public static IntPtr HWnd => new(1);
        public static List<PlayListMusic> AllPlayListMusics { get; set; } = [];
    }
}
namespace WinUIMusicPlayer.Model { public sealed class FolderBrowserNode { public bool IsExpanded { get; set; } } }
namespace WinRT.Interop
{
    public static class InitializeWithWindow
    {
        public static void Initialize(object picker, IntPtr owner)
        {
            if (owner == IntPtr.Zero) throw new InvalidOperationException("Missing owner");
        }
    }
}
namespace Windows.Storage.Pickers
{
    public class FolderPicker
    {
        public List<string> FileTypeFilter { get; } = [];
        public static Func<Task<StorageFolder?>> Pick = () => Task.FromResult<StorageFolder?>(null);
        public Task<StorageFolder?> PickSingleFolderAsync()
        {
            if (!FileTypeFilter.Contains("*")) throw new InvalidOperationException("Missing filter");
            return Pick();
        }
    }
}
namespace CommunityToolkit.WinUI
{
    public static class DispatcherExtensions
    {
        public static Task EnqueueAsync(this TestDispatcher dispatcher, Func<Task> action)
        {
            dispatcher.RunBeforeNextEnqueue();
            return action();
        }
        public static Task EnqueueAsync(this TestDispatcher dispatcher, Action action)
        {
            dispatcher.RunBeforeNextEnqueue();
            action();
            return Task.CompletedTask;
        }
    }
    public class TestDispatcher
    {
        public Action? BeforeNextEnqueue;
        internal void RunBeforeNextEnqueue() => Interlocked.Exchange(ref BeforeNextEnqueue, null)?.Invoke();
        public bool HasThreadAccess => true;
        public bool TryEnqueue(Action action) { action(); return true; }
    }
}
namespace Microsoft.Windows.Storage.Pickers
{
    public class PickFolderResult { public string Path { get; init; } = ""; }
    public class FolderPicker(Microsoft.UI.WindowId id)
    {
        public static Func<Task<PickFolderResult?>> Pick = () => Task.FromResult<PickFolderResult?>(null);
        public Task<PickFolderResult?> PickSingleFolderAsync() => Pick();
    }
}
namespace Windows.UI.ViewManagement { public enum ViewSizePreference { UseMore } }
namespace Windows.System
{
    public class FolderLauncherOptions { public UI.ViewManagement.ViewSizePreference DesiredRemainingView { get; set; } }
    public static class Launcher
    {
        public static Task<bool> LaunchFolderPathAsync(string path) => Task.FromResult(true);
        public static Task LaunchFolderAsync(StorageFolder folder, FolderLauncherOptions options) => Task.CompletedTask;
    }
}
namespace WinUIMusicPlayer
{
    public class TestWindow
    {
        public CommunityToolkit.WinUI.TestDispatcher DispatcherQueue { get; } = new();
        public TestWindow AppWindow => this;
        public View.MainPage Content { get; } = new();
        public Microsoft.UI.WindowId Id => new(1);
    }
}
namespace WinUIMusicPlayer.View { public class MainPage { public object XamlRoot { get; } = new(); } }
namespace WinUIMusicPlayer.Helper
{
    public static class DialogHelper
    {
        public static Func<Task<bool>> Confirm = () => Task.FromResult(true);
        public static int Calls;
        public static Task<bool> ShowConfirmAsync(object root, string key) { Calls++; return Confirm(); }
    }
}
namespace WinUIMusicPlayer.ViewModel
{
    public sealed class FolderViewModel
    {
        public void CollapseFolder(FolderBrowserNode node) => node.IsExpanded = false;
        public void ExpandFolder(FolderBrowserNode node) => node.IsExpanded = true;
    }
    public partial class AppViewModel : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public bool IsFolderWatchEnabled
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                PropertyChanged?.Invoke(this, new(nameof(IsFolderWatchEnabled)));
            }
        }
        public bool IsInitialized => true;
        public int DsdPcmFreq => 0;
        public int DsdGain => 0;
        public string InfoBarTitle { get; set; } = "";
        public string InfoBarMessage { get; set; } = "";
        public bool InfoBarIsOpen { get; set; }
        public int FullRefreshes { get; private set; }
        public bool IsPlaybackEngineReady => false;
        public bool CanPublishState => true;
        public bool IsPlaying { get; set; }
        public event Action<long>? CurrentPlayingTimeChanged;
        public ProgressCenter Progress { get; } = new();
        public List<Music> SongsSource { get; } = [];
        public Music? FindById(int id) => SongsSource.Find(music => music.Id == id);
        public int SourceNotifications { get; private set; }
        public event Action? SongsSourceChanged;
        public void NotifySongsSourceChanged()
        {
            SourceNotifications++;
            SongsSourceChanged?.Invoke();
        }
        public event Action<IReadOnlyList<Music>>? BatchApplied;
        public void AppendSongsBatch(IReadOnlyList<Music> batch)
        {
            SongsSource.AddRange(batch);
            BatchApplied?.Invoke(batch);
        }
        public Task RefreshLibraryChangesAsync() => RefreshSongsSourceAsync();
        public async Task RefreshSongsSourceAsync()
        {
            FullRefreshes++;
            var database = (Services.MusicDatabaseService)App.Services.GetService(typeof(Services.MusicDatabaseService))!;
            var songs = await database.GetMusicListAsync();
            SongsSource.Clear();
            SongsSource.AddRange(songs);
        }
    }
}
namespace WinUIMusicPlayer.Services
{
    public partial class MusicDatabaseService
    {
        private readonly Microsoft.Extensions.Logging.ILogger<MusicDatabaseService> _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<MusicDatabaseService>.Instance;
        public Task<LyricsDocument> GetLyricsDocumentAsync(Music music) => Task.FromResult(LyricsDocument.Empty);
        internal int WatchPublications;
        internal Task PublishLibraryChangesAsync(CancellationToken token = default)
        {
            Interlocked.Increment(ref WatchPublications);
            return Task.CompletedTask;
        }
        public SQLite.SQLiteAsyncConnection Connection => _dbConnection;
        public SQLite.SQLiteAsyncConnection GetDbConnection() => _dbConnection;
        private readonly SQLite.SQLiteAsyncConnection _dbConnection;
        private readonly AddFolderService addFolderService = new();
        private readonly SemaphoreSlim _rescanfolderSemaphore = new(4, 4);
        public Task<Music?> FindMusicByPathAsync(string path) => _dbConnection.FindWithQueryAsync<Music>(
            "SELECT * FROM Music WHERE IsDetached=0 AND COALESCE(CueTrackNo,0)=0 AND Path = ? COLLATE NOCASE LIMIT 1", path)!;
        public Lyrics.LyricsRepository Lyrics { get; }
        public SongVersionStore Versions { get; set; } = null!;
        private ViewModel.AppViewModel AppViewModel { get; set; } = null!;
        public MusicDatabaseService(string path)
        {
            _dbConnection = new(path);
            _playlistAudioCache = new();
            Lyrics = new(_dbConnection, new Lyrics.LyricsParser());
        }
        public async Task InitializeAsync()
        {
            await _dbConnection.CreateTableAsync<Music>();
            await CueLibrarySchema.InitializeAsync(_dbConnection);
            await CueMetadataOverrides.EnsureSchemaAsync(_dbConnection);
            await _dbConnection.CreateTableAsync<PendingMetadataWrite>();
            await EnsurePendingMetadataRetryIndexAsync(_dbConnection);
            await _dbConnection.CreateTableAsync<Folder>();
            await _dbConnection.CreateTableAsync<SubFolder>();
            await _dbConnection.CreateTableAsync<MusicLyrics>();
            await Lyrics.InitializeAsync();
            await _dbConnection.ExecuteAsync("CREATE INDEX IX_Music_Path_NoCase ON Music(Path COLLATE NOCASE)");
            await _dbConnection.ExecuteAsync(LocalFolderQuery.CreateIndexSql);
            await _dbConnection.ExecuteAsync("CREATE INDEX IX_Music_LocalLocatorKey ON Music(LocalLocatorKey)");
            await _dbConnection.ExecuteAsync("CREATE INDEX IX_Music_CueLocatorKey ON Music(CueLocatorKey)");
        }
        public Task<List<Folder>> GetFolders() => _dbConnection.Table<Folder>().ToListAsync();
        public Task<List<Music>> GetMusicListAsync() => _dbConnection.Table<Music>().Where(m => !m.IsDetached).ToListAsync();
        public Task InsertSubFolders(List<SubFolder> folders) => _dbConnection.InsertAllAsync(folders);
    }
}

namespace WinUIMusicPlayer.Services
{
    public sealed class NotificationService
    {
        public static int Count;
        public void SendNotification(string title, string message) => Count++;
    }
}

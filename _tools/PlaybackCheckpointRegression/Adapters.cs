using Microsoft.Extensions.Logging;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;
using static WinUIMusicPlayer.Utils.ToolUtils;

namespace WinUIMusicPlayer.Extensions { }

namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        public enum PlayMode { SingleLoop, ListLoop, RandomLoop, RepeatOff }
    }
}

namespace WinUIMusicPlayer.Model
{
    public sealed class Music
    {
        [PrimaryKey] public int Id { get; set; }
        public int SongId { get; set; }
        public string Path { get; set; } = "";
        internal bool IsMissing => false;
        internal string LocalTrackKey => Path;
    }
}

namespace Microsoft.UI.Dispatching
{
    internal sealed class DispatcherQueue
    {
        public static DispatcherQueue GetForCurrentThread() => new();
        public bool HasThreadAccess => true;
        public bool TryEnqueue(Action handler) { handler(); return true; }
    }
}

namespace Microsoft.UI.Windowing
{
    public enum AppWindowPresenterKind { FullScreen, Overlapped }
    public enum OverlappedPresenterState { Restored, Minimized, Maximized }
    public class AppWindowPresenter { public AppWindowPresenterKind Kind { get; set; } }
    public sealed class OverlappedPresenter : AppWindowPresenter { public OverlappedPresenterState State { get; set; } }
    public sealed class AppWindow
    {
        public AppWindowPresenter? Presenter { get; set; }
        public (int X, int Y) Position { get; set; }
        public (int Width, int Height) Size { get; set; }
    }
}

namespace WinUIMusicPlayer
{
    public sealed class MainWindow
    {
        public Microsoft.UI.Windowing.AppWindow AppWindow { get; } = new();
        public (int X, int Y, int Width, int Height) TrackedBounds { get; set; }
        public bool HasTrackedBounds { get; set; }
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    public sealed class AppViewModel(PlaybackQueueState queue)
    {
        public FixtureState State { get; } = new(queue);
        public PlayMode CurrentPlayMode => State.Queue.Mode;
        internal Music? CurrentPlayingMusic { get; set; }
        internal IEnumerable<Music> SequentialPlayingList => State.Queue.Sequential;
        public double Volume { get; set; }
        public FixtureSort? SelectedSortOption { get; set; }
    }

    public sealed record FixtureState(PlaybackQueueState Queue);
    public sealed record FixtureSort(string Tag);
}

namespace WinUIMusicPlayer.Services
{
#if LEGACY_PLAYBACK
    public sealed partial class MusicDatabaseService(SQLiteAsyncConnection database, string statePath, ILogger<MusicDatabaseService> logger)
    {
        private readonly SQLiteAsyncConnection _dbConnection = database;
        private readonly SemaphoreSlim _playStateIoGate = new(1, 1);
        private readonly ILogger<MusicDatabaseService> _logger = logger;
        private readonly string PlayStatePath = statePath;
        private SavePlayState? _currentPlayState;
        public SavePlayState? CurrentPlayState => _currentPlayState;
    }
#else
    public sealed class MusicDatabaseService(string statePath, SavePlayState state)
    {
        internal PlaybackCheckpointStore PlaybackCheckpoints { get; } = new(statePath);
        internal bool IsStartupPlaybackRestored { get; set; }
        internal SavePlayState CurrentPlayState => state;
        internal SavePlayState? GetRestoredQueueCheckpoint(long version) => null;
    }
#endif
}

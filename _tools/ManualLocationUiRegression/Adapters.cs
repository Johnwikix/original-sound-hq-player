global using WinUIMusicPlayer.Utils;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using System.Collections.ObjectModel;
using System.Windows.Input;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.View;

// These adapters replace playback, disk I/O, cover decoding and unrelated shell chrome.
// The location path uses actual production ViewModels, pages, bindings, bulk collections,
// navigation boundary and WinUI virtualization. No adapter scrolls or dispatches location.
namespace WinUIMusicPlayer
{
    public static class App
    {
        public static IServiceProvider Services = null!;
        public static Window MainWindow = null!;
        public static ILogger<T> GetLogger<T>() => NullLogger<T>.Instance;
    }
}
namespace WinUIMusicPlayer.State
{
    public sealed record PlaybackSelection(Music Music, long EntryId);
    public sealed class FixturePlaybackState { public PlaybackSelection? PendingSelection { get; set; } }
    public sealed class AppState
    {
        public PlaybackQueueState Queue { get; } = new();
        public FixturePlaybackState Playback { get; } = new();
        public BrowseState Browse { get; } = new();
        public ShellState Shell { get; } = new();
        public LibraryViewState LibraryViews { get; } = new();
    }
}
namespace AnimatedWin2dControls.Messages { }
namespace WinUIMusicPlayer.Reader { public static class Placeholder { } }
namespace WinUIMusicPlayer.Model
{
    public sealed class Music : ObservableObject
    {
        public string LocalTrackKey => Path;
#if LIBRARY_COVER_CHECK
        public Music? ArtistTileSource { get; set => SetProperty(ref field, value); }
        public ICommand? PlayAlbumCommand => null;
        public ICommand? PlayArtistCommand => null;
        public string ImageHash { get; set => SetProperty(ref field, value); } = "";
        public string CoverSourceStamp { get; set; } = "";
        public string CoverOverridePath { get; set; } = "";
        public long CoverAudioWriteTicks { get; set; }
        public string Extension { get; set; } = ".flac";
        public string CuePath { get; set; } = "";
        public int CueTrackNo { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public int SampleRate { get; set; }
        public int Year { get; set; }
        public DateTime CreateTime { get; set; }
        public DateTime UpdateTime { get; set; }
        public bool IsPlayable => true;
        public bool IsLocal => !IsRemote;
        public bool IsRemoteOffline => false;
        public bool IsRemoteCached => false;
        public int IsExistOnDevice => 0;
        public int DiskNumber => 0;
        public int TrackNumber => 0;
        public ICommand? PlayCommand => null;
        public ICommand? UpdateFavouriteCommand => null;
        public ICommand? AddMusicToCurrentPlayListCommand => null;
        public ICommand? OpenSourceCommand => null;
#endif
        public bool IsCueContainer { get; set; }
        public bool CanEditFile => !IsRemote && !IsCueContainer;
        public bool IsMissing { get; set; }
        public int SongId { get; set; }
        public TimeSpan Duration { get; set; }
        private int _id;
        internal static long IdentityReads;
        public int Id { get { Interlocked.Increment(ref IdentityReads); return _id; } set => _id = value; }
        public string Title { get; set; } = "";
        public string Album { get; set; } = "Album";
        public string Author { get; set; } = "Artist";
        public string Path { get; set; } = "";
        public string FolderPath { get; set; } = "";
        public int SourceId { get; set; }
        public bool IsRemote => SourceId != 0;
        public string LastLevelFolderPath { get; set; } = "Folder";
        public bool IsFavorite { get; set; }
        public int Order { get; set; }
    }
    public sealed class PlayListMusicItem
    {
        public int EntryId { get; set; }
        public int? RequestedMusicId { get; set; }
        public bool IsUnavailable { get; set; }
        public Music Music { get; set; } = null!;
    }
    public enum PlaylistCreationOrigin { Local, FeiNiu, Jellyfin, Navidrome, M3u8 }
    public sealed class PlayList
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public PlaylistCreationOrigin CreationOrigin { get; set; }
    }
    public sealed class SortOption { public string Tag { get; set; } = "DefaultOrder"; public string DisplayText { get; set; } = ""; public string UidKey { get; set; } = ""; }
    public sealed class UsbSendTarget { public object? Device { get; set; } public string Format { get; set; } = ""; public int BitrateKbps { get; set; } }
    public enum PlayMode { SingleLoop, ListLoop, RandomLoop, RepeatOff }

}
namespace WinUIMusicPlayer.Utils { public static class AppData { public static Type CurrentPage { get; set; } = typeof(SongListPage); } }
namespace WinUIMusicPlayer.DesktopLyrics { public sealed class DesktopLyricsViewModel { } }
namespace WinUIMusicPlayer.Services
{
    public sealed class MusicDatabaseService
    {
        internal void RefreshLegacyWaveMetadata(Music music) { }
        public Task AddMusicListToPlayList(IEnumerable<Music> songs, int id) => Task.CompletedTask;
        internal Func<IReadOnlyList<LastFm.LastFmFavoriteOrder>, Task>? TestFavoriteOrder { get; set; }
        public Task SaveFavoriteOrderAsync(IReadOnlyList<LastFm.LastFmFavoriteOrder> orders) =>
            TestFavoriteOrder?.Invoke(orders) ?? Task.CompletedTask;
        public Task AddToFavourite(Music music) => Task.CompletedTask;
        public Task UpdateLyricsOffsetAsync(int id, int value) => Task.CompletedTask;
        public Task RemoveMusic(int id) => Task.CompletedTask;
    }
    public sealed class BassPlayerCommandService { public void UpdateSettings() { } }
    public sealed class SystemMediaControlsService { public void UpdateTimelineProperties(TimeSpan position, TimeSpan duration) { } }
    public sealed class UsbDeviceService
    {
#if LIBRARY_COVER_CHECK
        public IReadOnlyList<UsbStorageDevice> Devices { get; } = [];
        public UsbStorageDevice? SelectedDevice { get; set; }
        public Visibility DevicesVisibility => Visibility.Collapsed;
#endif
    }
    public sealed class CoverPresentationService
    {
        public Task UpdatePlayBar(Music music, CancellationToken token = default) => Task.CompletedTask;
        public void ThemeChangedUpdateCover() { }
    }
    public sealed class PlaybackCoordinator
    {
        public event Action<Music, long, CancellationToken>? TrackStarted;
        public Music? LastMusic;
        public long LastEntryId;
        public bool LastExactVersion;
        public Task PlayAsync(Music music, long entryId = 0, bool exactVersion = false)
        {
            LastMusic = music;
            LastEntryId = entryId;
            LastExactVersion = exactVersion;
            TrackStarted?.Invoke(music, 0, default);
            return Task.CompletedTask;
        }
    }
    public sealed class PlaybackCommands
    {
        public IRelayCommand ToggleCommand { get; } = new RelayCommand(() => { });
        public IRelayCommand NextCommand { get; } = new RelayCommand(() => { });
        public IRelayCommand PreviousCommand { get; } = new RelayCommand(() => { });
    }
    public sealed class ApplicationTasks { public Task RunCommittedAsync(Func<Task> operation) => operation(); }
    public static class OffsetMsBus { public static void Publish(int value) { } }
}
namespace WinUIMusicPlayer.ViewModel
{
    public sealed class AppViewModel : ObservableObject
    {
        public WinUIMusicPlayer.State.AppState State { get; } = new();
        public BulkObservableCollection<Music> ListSongs => State.LibraryViews.ListSongs;
        public BulkObservableCollection<PlayListMusicItem> PlayListSongs { get; } = [];
        public bool IsInitialized => false;
        public Microsoft.UI.Xaml.Visibility LibraryEmptyVisibility
        {
            get => field;
            set => SetProperty(ref field, value);
        } = Microsoft.UI.Xaml.Visibility.Collapsed;
        public void AddToFavoriteSongs(Music song) => FavoriteSongs.Add(song);
        public void RemoveFromFavoriteSongs(Music song) => FavoriteSongs.Remove(song);
        public void RemoveFromPlayListSongs(Music song) { }
        public void AddMusicToCurrentPlayList(Music song, bool exactFiles = false) => CurrentPlayingList.Add(song);
        public BulkObservableCollection<Music> FavoriteSongs { get; set => SetProperty(ref field, value); } = [];
        public WinUIMusicPlayer.State.PlaybackQueueState Queue => State.Queue;
        public long PendingEntryId { get; set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(SelectedPlaybackMusic)); } }
        public long TransitionEntryId { get; set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(SelectedPlaybackMusic)); } }
        public long SelectedPlaybackEntryId => PendingEntryId != 0 ? PendingEntryId : TransitionEntryId != 0 ? TransitionEntryId : Queue.CurrentEntryId;
        public BulkObservableCollection<Music> CurrentPlayingList => Queue.Playing;
        public int GetSelectedPlaybackIndex()
        {
            if (PendingEntryId != 0 || TransitionEntryId != 0)
            {
                for (int i = 0; i < CurrentPlayingList.Count; i++)
                    if (Queue.EntryIdAt(i) == SelectedPlaybackEntryId) return i;
                return -1;
            }
            return Queue.IndexOf(SelectedPlaybackMusic);
        }
        public AppViewModel()
        {
            Queue.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(Queue.Sequential)) OnPropertyChanged(nameof(SequentialPlayingList));
                if (e.PropertyName == nameof(Queue.Playing)) OnPropertyChanged(nameof(CurrentPlayingList));
            };
        }
        public BulkObservableCollection<Music> SequentialPlayingList
        {
            get => Queue.Sequential;
            set => Queue.Replace(value);
        }
        public List<Music> SongsSource { get; } = [];
        public Music? FindById(int id) => SongsSource.FirstOrDefault(m => m.Id == id);
        public void SetBrowseQueue(BulkObservableCollection<Music> songs, bool exactFiles = false, int? sourceScope = null)
        {
            Queue.Replace(songs, sourceScope ?? State.Browse.SourceFilterId, exactFiles);
        }
        public IReadOnlyList<Music> FindVersions(int songId) => SongsSource.Where(music => music.SongId == songId).ToArray();
        internal void ApplyManualFavoriteOrder(Music music, int order) => music.Order = order;
        public string InfoBarTitle { get; set; } = "";
        public string InfoBarMessage { get; set; } = "";
        public bool InfoBarIsOpen { get; set; }
        public void NotifyIdIndexChanged() { }
        public void NotifySharedFavoriteChanged() { }
        public void RefreshAllViews() { }
        internal void PrepareDefaultSongTitleSort() { }
        internal void CancelSongCollectionRefresh(BulkObservableCollection<Music> target) { }
        public ObservableCollection<PlayList> AllPlayList { get; } = [];
        public ObservableCollection<SortOption> SortOptions { get; } = [];
        public SortOption SelectedSortOption { get; set; } = new();
        public Music? SelectedPlaybackMusic { get; set => SetProperty(ref field, value); }
        public Music? CurrentPlayingMusic => SelectedPlaybackMusic;
        public Music? DisplayedPlaybackMusic => CurrentPlayingMusic;
        public Music? CurrentAlbumObj { get; set; }
        public Music? CurrentArtistObj { get; set; }
        public Music? CurrentFolderObj { get; set; }
        public bool IsBackBtnEnable { get; set; }
        public bool CanStartPlayback => true;
        public bool CanPublishState => true;
        public string PageType { get; set; } = "song";
        public Microsoft.UI.Xaml.Data.CollectionViewSource AlbumPageSource { get; } = new() { IsSourceGrouped = true };
        public Microsoft.UI.Xaml.Data.CollectionViewSource ArtistPageSource { get; } = new() { IsSourceGrouped = true };
        public Microsoft.UI.Xaml.Data.CollectionViewSource FolderPageSource { get; } = new() { IsSourceGrouped = true };
        public BulkObservableCollection<Music> AlbumSongs { get; } = [];
        public BulkObservableCollection<Music> ArtistSongs { get; } = [];
        public BulkObservableCollection<Music> FolderSongs { get; } = [];
        public string DefaultPlayListComboBoxTag { get; set; } = "song";
        public PlayMode CurrentPlayMode { get; set; }
        public Visibility FavoriteEmptyVisibility => Visibility.Collapsed;
        public List<object> UILyrics { get; set; } = [];
        public int RefreshCount { get; private set; }
        public void RefreshDataSource() => RefreshCount++;
        public void LoadLyricsToUI(Music song) { }
        public Music? FindFirstByAlbum(string name) => SongsSource.FirstOrDefault(m => m.Album == name);
        public Music? FindFirstByArtist(string name) => SongsSource.FirstOrDefault(m => m.Author == name);
        public void RemoveFromSongsSource(Music song) => throw new NotSupportedException("No disk writes in fixture");
        public void AddMusicRangeToCurrentPlayList(IEnumerable<Music> songs, bool exactFiles = false) { }
        public Task ReGetLyrics(IEnumerable<Music> songs, Music selected) => Task.CompletedTask;
        public Task TransmitFileToUsb(IEnumerable<Music> songs, object device, string format, int bitrate) => Task.CompletedTask;
    }
    public sealed class AddFolderViewModel : ObservableObject
    {
        public bool IsScanning => false;
        public Task AddFolderWithLoadingAsync() => Task.CompletedTask;
        public Task DropFoldersAsync(IReadOnlyList<Windows.Storage.IStorageItem> items) => Task.CompletedTask;
    }
    public sealed class WebDavSourcesViewModel
    {
#if LIBRARY_COVER_CHECK
        public IReadOnlyList<object> Choices { get; } = [];
        public object? SelectedSource { get; set; }
#endif
    }
    public sealed class AudioConversionViewModel { public Task ConvertAsync(IEnumerable<Music> music, string? tag) => Task.CompletedTask; }
}
namespace WinUIMusicPlayer.Utils
{
#if !LIBRARY_COVER_CHECK
    public static class ArtistHelper { public static string[] GetArtistNames(string value) => value.Split(';'); }
#endif
    public static class ToolUtils
    {
        public static bool OpenFileInExplorer(string path) => true;
        public static T? FindVisualChild<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
        {
            for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T typed && match(typed)) return typed;
                if (FindVisualChild(child, match) is { } found) return found;
            }
            return null;
        }
        public static string GetString(string key) => key;
        public static Task<bool> DeleteFileFromDiskAsync(Music music) => throw new NotSupportedException("No disk writes in fixture");
        public static ObservableCollection<MenuModel> BuildConvertMenuChildren(ICommand command) => [];
        public static void UpdateMusicMenuAvailability(IEnumerable<MenuModel> menus, List<Music> selected, Music song) { }
        public static void UpdateUsbSendMenu(IEnumerable<MenuModel> menus, ICommand command) { }
    }
}
namespace WinUIMusicPlayer.Helper
{
    public static class DialogHelper
    {
        public static Task ShowThemedAsync(this ContentDialog dialog, XamlRoot root) => Task.CompletedTask;
        public static Task<bool> ShowConfirmAsync(XamlRoot root, string key) => Task.FromResult(false);
        public static Task<string?> ShowArtistPickerAsync(XamlRoot root, IReadOnlyList<string> names) => Task.FromResult<string?>(names[0]);
    }
}
namespace WinUIMusicPlayer.View.SubView { public sealed class MusicDetailsWindow(Music music) : Window { } }
#if !LIBRARY_COVER_CHECK
namespace WinUIMusicPlayer.View
{
    // The lightweight folder has no subscriptions, but follows the production return policy.
    public sealed partial class FolderBrowsePage : Page, IBrowsePage
    {
        public FolderBrowsePage() => InitializeComponent();
        bool IBrowsePage.ReuseOnReturn => true;
        void IBrowsePage.Release() { }
    }
}
namespace WinUIMusicPlayer.View.Controls
{
    public sealed class MusicListRowControl : ContentControl
    {
        public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(nameof(Music), typeof(Music), typeof(MusicListRowControl), new PropertyMetadata(null, (owner, args) =>
        {
            var row = (MusicListRowControl)owner;
            var music = (Music)args.NewValue;
            row.Content = music.Title;
            row.Height = music.Id % 3 == 0 ? 76 : 44;
        }));
        public Music Music { get => (Music)GetValue(MusicProperty); set => SetValue(MusicProperty, value); }
        public void StopAutoScroll() { }
        public FrameworkElement CoverElement => this;
        public FrameworkElement TitleElement => this;
        public event EventHandler<Music>? SongInvoked;
        public event EventHandler<Music>? ArtistInvoked;
        public event EventHandler<Music>? AlbumInvoked;
    }
}
#endif
namespace WinUIMusicPlayer.Services.LastFm
{
    public readonly record struct LastFmFavoriteOrder(int MusicId, int Order);
}

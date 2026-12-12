#if LIBRARY_COVER_CHECK
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.View.Controls
{
    public sealed class EmptyLibraryControl : ContentControl { }
    public sealed class TrackBadges : ContentControl
    {
        public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(nameof(Music), typeof(Music), typeof(TrackBadges), new PropertyMetadata(null));
        public Music Music { get => (Music)GetValue(MusicProperty); set => SetValue(MusicProperty, value); }
        public Thickness BadgePadding { get; set; }
    }
}

namespace WinUIMusicPlayer.Model
{
    internal static class AppSettings
    {
        internal static string[] ArtistSplitters { get; } = [" & "];
    }
}

namespace WinUIMusicPlayer.Utils
{
    public static class BindUtils
    {
        public static string AlbumSongsConverter(string value) => "";
        public static bool BoolToBoolReConverter(bool value) => !value;
        public static double BoolToOpacityReConverter(bool value) => value ? 0 : 1;
        public static double BoolToOpacityConverter(bool value) => value ? 1 : 0;
        public static Visibility BoolToVisibilityReConverter(bool value) => BoolToVisibilityConverter(!value);
        public static Visibility VisiblilityToVisibilityConverter(Visibility value) => BoolToVisibilityReConverter(value == Visibility.Visible);
        public static Visibility BoolAndVisibilityToVisibilityConverter(bool value, Visibility visibility) => value ? visibility : Visibility.Collapsed;
        public static Thickness FolderRowIndent(int depth) => new(depth * 20, 0, 0, 0);
        public static string FolderChevronGlyph(bool expanded) => expanded ? "\uE70D" : "\uE76C";
        public static double MusicRowOpacity(bool value) => value ? 1 : .45;
        public static string IsExistOnDeviceGlyphConverter(int value) => "";
        public static string FavouriteGlyphConverter(bool value) => value ? "\uEB51" : "\uEB52";
        public static Visibility BoolToVisibilityConverter(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        public static string TimeSpanToTextConverter(TimeSpan value) => value.ToString();
        public static string MusicSourceGlyph(bool remote, bool offline, bool cached) => "\uE8B7";
    }

    // The visibility fixture never reads a cache or a file. CoverRequest still captures the real version.
    internal static class LocalCoverSource
    {
        internal static bool IsWatchedCacheCurrent(string path, string stamp, long ticks, string cache) => false;
        internal static bool IsKnownCacheCurrent(string path, string stamp, long ticks) => false;
        internal static object GetAudioState(string path) => throw new NotSupportedException();
        internal static object GetDirectoryState(string directory, bool verifyContent, CancellationToken token) =>
            throw new NotSupportedException();
        internal static bool IsCacheCurrent(object audio, object directory, string stamp, long ticks, string cache) =>
            throw new NotSupportedException();
    }

    internal static class CoverLoadQueue
    {
        internal readonly record struct RequestEvent(long Timestamp, int Id, int Size, string Action, string Hash);
        internal static readonly List<RequestEvent> Events = [];
        internal static bool Hold { get; set; }
        internal static readonly List<CancellationToken> HeldTokens = [];
        internal readonly record struct CoverArtwork(ImageSource? Source, Windows.UI.Color EdgeColor, CoverRequest? Version, bool IsFallback = false);
        internal static event Action? CoverSizeChanged { add { } remove { } }
        internal static int CoverSize => 24;
        internal static int GetPhysicalSize(double width, double height, double scale, int minimum) =>
            Math.Max(minimum, (int)Math.Ceiling(Math.Max(width, height) * scale));

        internal static async Task<CoverArtwork> EnqueueVisibleAsync(CoverRequest version, DispatcherQueue queue,
            CancellationToken token, int size, bool prioritize, bool readColor, bool foreground = false)
        {
            Events.Add(new(Stopwatch.GetTimestamp(), version.Id, size, "request", version.ImageHash));
            if (Hold) HeldTokens.Add(token);
            try
            {
                await Task.Delay(Hold ? Timeout.Infinite : 95, token);
                // A cold cover read must match the metadata of the persisted song when it updates its cover revision.
                if (version.CoverSourceStamp == "fixture:no-cover" ||
                    version.Music.ArtistTileSource is { } original && version.Author != original.Author && version.ImageHash.Length == 0)
                    return default;

                var source = new WriteableBitmap(size, size);
                using var pixels = source.PixelBuffer.AsStream();
                var data = new byte[size * size * 4];
                Array.Fill(data, (byte)216);
                data[0] = (byte)(version.Id % 251);
                for (int i = 3; i < data.Length; i += 4) data[i] = 255;
                pixels.Write(data);
                source.Invalidate();
                Events.Add(new(Stopwatch.GetTimestamp(), version.Id, size, "complete", version.ImageHash));
                return new CoverArtwork(source, Colors.Red, version);
            }
            catch (OperationCanceledException)
            {
                Events.Add(new(Stopwatch.GetTimestamp(), version.Id, size, "cancel", version.ImageHash));
                throw;
            }
        }
    }
}

namespace WinUIMusicPlayer.Services
{
    internal static class FolderCommands
    {
        internal static IRelayCommand ToggleFolderCommand { get; } = new RelayCommand(() => { });
    }
    internal static class MusicGroupCommands
    {
        internal static IList<MenuModel> CreateMenu(Music group, bool isArtist) => [];
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    // The real heading, tree, layout, transitions and row templates run with isolated delayed song projections.
    public sealed class FolderViewModel : ObservableObject
    {
        private bool _active;
        internal Dictionary<FolderBrowserNode, Music[]> Projection { get; } = [];
        public AppViewModel AppViewModel { get; }
        public MusicBrowseViewModel MusicBrowseViewModel { get; }
        public BulkObservableCollection<FolderBrowserNode> VisibleNodes { get; } = [];
        public FolderBrowserNode? SelectedNode { get; private set => SetProperty(ref field, value); }
        public GridLength FolderColumnWidth { get; set => SetProperty(ref field, value); } = new(1, GridUnitType.Star);
        public GridLength SongsColumnWidth { get; set => SetProperty(ref field, value); } = new(3, GridUnitType.Star);
        public string PageTitle => "Folders";
        public string Title => SelectedNode?.Name ?? "Folders";
        public string CurrentPath => SelectedNode?.Path ?? "";
        public string Summary => "";
        public string Error => "";
        public string ResizePanesLabel => "Resize panes";
        public string EmptyTitle => "Select a folder";
        public string EmptyHint => "";
        public string RetryLabel => "Retry";
        public bool IsBusy { get; private set => SetProperty(ref field, value); }
        public bool IsEmpty => !HasSongs && !IsBusy;
        public bool ShowAddFolder => false;
        public bool HasSongs
        {
            get => field;
            private set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(IsEmpty)); }
        }
        public IAsyncRelayCommand<FolderBrowserNode> SelectFolderCommand { get; }
        public IRelayCommand NavigateIntoFolderCommand { get; } = new RelayCommand(() => { }, () => false);
        public IRelayCommand NavigateOutOfFolderCommand { get; } = new RelayCommand(() => { }, () => false);
        public IRelayCommand RetryCommand { get; } = new RelayCommand(() => { }, () => false);

        public FolderViewModel(AppViewModel app, MusicBrowseViewModel browser)
        {
            AppViewModel = app;
            MusicBrowseViewModel = browser;
            SelectFolderCommand = new AsyncRelayCommand<FolderBrowserNode>(SelectFolderAsync);
        }

        public Task ActivateAsync()
        {
            _active = true;
            return SelectedNode is { } selected ? SelectFolderAsync(selected) : Task.CompletedTask;
        }

        public void Deactivate()
        {
            _active = false;
            HasSongs = false;
            AppViewModel.FolderSongs.Clear();
        }

        private async Task SelectFolderAsync(FolderBrowserNode? node)
        {
            if (node is null || !_active || !Projection.TryGetValue(node, out var songs)) return;
            SelectedNode = node;
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(CurrentPath));
            IsBusy = true;
            HasSongs = false;
            AppViewModel.FolderSongs.Clear();
            await Task.Delay(40);
            if (!_active || !ReferenceEquals(SelectedNode, node)) return;
            await AppViewModel.FolderSongs.ReplaceAllAsync(songs);
            IsBusy = false;
            HasSongs = songs.Length > 0;
        }
    }
}
#endif

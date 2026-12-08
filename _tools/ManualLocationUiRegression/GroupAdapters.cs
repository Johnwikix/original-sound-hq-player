using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Utils
{
    public static class FixtureBinds
    {
        public static bool Not(bool value) => !value;
        public static double Opacity(bool detail) => detail ? 0 : 1;
        public static Visibility Detail(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    // UI fixture only: the production page code-behind is linked verbatim.
    // Playback, menu actions and database business remain isolated.
    public abstract class GroupFixtureViewModel(AppViewModel app, string kind) : ObservableObject
    {
        public AppViewModel AppViewModel { get; } = app;
        public Music? SelectedItem { get; set; }
        public bool IsInDetailMode { get; set => SetProperty(ref field, value); }
        private Music? Current => kind switch { "album" => app.CurrentAlbumObj, "artist" => app.CurrentArtistObj, _ => app.CurrentFolderObj };
        private void SetCurrent(Music? music)
        {
            if (kind == "album") app.CurrentAlbumObj = music;
            else if (kind == "artist") app.CurrentArtistObj = music;
            else app.CurrentFolderObj = music;
        }
        public void ReceiveNavigation()
        {
            IsInDetailMode = Current is not null;
            AppViewModel.PageType = IsInDetailMode ? kind : kind + "Browse";
            AppViewModel.IsBackBtnEnable = IsInDetailMode;
        }
        public void EnterDetailFromCrossLink() => ReceiveNavigation();
        internal void LeaveNavigation() { }
        public void CollapseDetail() { SetCurrent(null); IsInDetailMode = false; }
        protected void Enter(ItemClickEventArgs args) { SetCurrent((Music)args.ClickedItem); IsInDetailMode = true; }
        public void RefreshDetailView() { }
    }
    public sealed class AlbumViewModel(AppViewModel app) : GroupFixtureViewModel(app, "album")
    {
        public void AlbumGridView_ItemClick(object sender, ItemClickEventArgs args) => Enter(args);
    }
    public sealed class ArtistViewModel(AppViewModel app) : GroupFixtureViewModel(app, "artist")
    {
        public void ArtistGridView_ItemClick(object sender, ItemClickEventArgs args) => Enter(args);
    }
#if !LIBRARY_COVER_CHECK
    public sealed class FolderViewModel(AppViewModel app) : GroupFixtureViewModel(app, "folder")
    {
        public void FolderGridView_ItemClick(object sender, ItemClickEventArgs args) => Enter(args);
    }
#endif
}

namespace WinUIMusicPlayer.View.Controls
{
    public sealed class FixtureDetailViewModel : ObservableObject
    {
        public bool IsClosingForTransition { get; set; }
        public BulkObservableCollection<Music>? Songs { get; set => SetProperty(ref field, value); }
        public void RefreshFromAppState() { }
#if LIBRARY_COVER_CHECK
        public AppViewModel AppViewModel => App.Services.GetRequiredService<AppViewModel>();
        public System.Windows.Input.ICommand? PrepareMenuCommand => null;
        public IList<MenuModel> MenuOptions { get; } = [];
        public Music? CoverSource { get; set => SetProperty(ref field, value); }
        public CornerRadius CoverCornerRadius => new(8);
        public string CoverGlyph => "";
        public string Title => "";
        public string SecondTitle => "";
        public string ThirdTitle => "";
        public System.Windows.Input.ICommand? PlayAllCommand => null;
        public System.Windows.Input.ICommand? AlbumInfoChangedCommand => null;
        public Visibility IsAlbumDetail => Visibility.Collapsed;
        public Music? SelectedMusic { get; set; }
        public bool CanLocateCurrentTrack(Music? music, int count) => false;
#endif
    }
    public sealed partial class MusicGroupDetailControl : UserControl
    {
        public FixtureDetailViewModel ViewModel { get; } = new();
#if LIBRARY_COVER_CHECK
        public string DetailKind { get; set; } = "";
        public string PlaySourceTag { get; set; } = "";
        public bool ShowHeader { get; set; } = true;
        internal void ResetScrollPosition()
        {
            WinUIMusicPlayer.Behaviors.ListViewCentering.ResetScrollPosition(MusicListView);
            SongColumnsViewport.ChangeView(0, null, null, true);
        }
        private double SongColumnsWidth(double viewportWidth) => Math.Max(704, viewportWidth);
        private void AutoScrollHover_PointerCanceled(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) { }
        private void AutoScrollHover_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) { }
        private void AutoScrollHover_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) { }
        private void AddToPlayListBtn_Click(object sender, RoutedEventArgs e) { }
        private void LocateCurrentTrackButton_Click(object sender, RoutedEventArgs e) { }
        private void MusicListView_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e) { }
        private void MusicListView_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e) { }
        private void MusicRow_SongInvoked(object sender, Music music) { }
        private void MusicRow_ArtistInvoked(object sender, Music music) { }
        private void MusicRow_AlbumInvoked(object sender, Music music) { }
#else
        public Border DetailCoverBorder => CoverBorder;
#endif
        public MusicGroupDetailControl()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                var app = App.Services.GetRequiredService<WinUIMusicPlayer.ViewModel.AppViewModel>();
#if LIBRARY_COVER_CHECK
                ViewModel.Songs = DetailKind switch { "Album" => app.AlbumSongs, "Artist" => app.ArtistSongs, _ => app.FolderSongs };
#else
                ViewModel.Songs = Tag?.ToString() switch { "album" => app.AlbumSongs, "artist" => app.ArtistSongs, _ => app.FolderSongs };
#endif
            };
        }
    }
}

namespace WinUIMusicPlayer.Helper { public static class Constants { public static class Time { public static TimeSpan AnimationDuration => TimeSpan.FromMilliseconds(300); } } }

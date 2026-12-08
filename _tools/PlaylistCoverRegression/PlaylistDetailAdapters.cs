using System.Collections;
using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.ViewModel.Controls
{
    // The fixture supplies the rendered detail with the same observable cover contract.
    public sealed class PlaylistDetailViewModel : ObservableObject
    {
        public Music? CoverSource { get; set => SetProperty(ref field, value); }
        public PlayList? DisplayedPlayList { get; set => SetProperty(ref field, value); }
        public AppViewModel AppViewModel { get; } = new();
        public CornerRadius CoverCornerRadius => new(5);
        public string CoverGlyph => "\\uE93C";
        public string SecondTitle => "";
        public ICommand? PlayAllCommand => null;
        public ICommand? ExportCommand => null;
        public ICommand? PrepareMenuCommand => null;
        public ObservableCollection<PlayListMusicItem> Songs { get; } = [];
        public IEnumerable? MenuOptions => null;
        public PlayListMusicItem? SelectedMusic { get; set; }
        public bool CanLocateCurrentTrack(Music? music, int count) => false;
    }
}

namespace WinUIMusicPlayer.View.Controls
{
    public sealed partial class PlaylistDetailControl : UserControl
    {
        public PlaylistDetailViewModel ViewModel { get; } = new();
        public string? PlaySourceTag { get; set; }
        public PlaylistDetailControl() => InitializeComponent();
        private void AutoScrollHover_PointerCanceled(object sender, PointerRoutedEventArgs args) { }
        private void AutoScrollHover_PointerEntered(object sender, PointerRoutedEventArgs args) { }
        private void AutoScrollHover_PointerExited(object sender, PointerRoutedEventArgs args) { }
        private void EditPlaylistNameBtn_Click(object sender, RoutedEventArgs args) { }
        private void MusicListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args) { }
        private void MusicListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) { }
        private void MusicListView_RightTapped(object sender, RightTappedRoutedEventArgs args) { }
        private void MusicRow_SongInvoked(object sender, Music music) { }
        private void MusicRow_ArtistInvoked(object sender, Music music) { }
        private void MusicRow_AlbumInvoked(object sender, Music music) { }
        private void LocateCurrentTrackButton_Click(object sender, RoutedEventArgs args) { }
    }

    public sealed class MusicListRowControl : UserControl
    {
        public Music? Music { get; set; }
        public ICommand? RowPlayCommand { get; set; }
        public object? RowPlayParameter { get; set; }
        public event EventHandler<Music>? SongInvoked { add { } remove { } }
        public event EventHandler<Music>? ArtistInvoked { add { } remove { } }
        public event EventHandler<Music>? AlbumInvoked { add { } remove { } }
    }
}

namespace WinUIMusicPlayer.Controls
{
    public sealed class AutoScrollView : ContentControl
    {
        public bool IsPlaying { get; set; }
    }
}

namespace WinUIMusicPlayer.Extensions
{
    public static class MenuFlyoutExtensions
    {
        public static ICommand? GetPrepareCommand(DependencyObject target) => null;
        public static void SetPrepareCommand(DependencyObject target, ICommand? command) { }
        public static IEnumerable? GetItemsSource(DependencyObject target) => null;
        public static void SetItemsSource(DependencyObject target, IEnumerable? items) { }
    }
}

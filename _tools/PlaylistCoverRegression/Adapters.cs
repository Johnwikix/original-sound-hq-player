using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Model;

// Only unrelated navigation, file I/O and application services are substituted.
// The card XAML, observable playlist, projection, index and image behavior are production files.
namespace WinUIMusicPlayer.Model
{
    public sealed class Music
    {
        public int SongId { get; set; }
        public int? SongPreferredMusicId { get; set; }
        public bool IsCueContainer { get; set; }
        public bool IsCueTrack { get; set; }
        public bool CueMappingActive { get; set; }
        public bool IsMissing { get; set; }
        public bool IsDetached { get; set; }
        public bool IsRemoteCached { get; set; }
        public string Title { get; set; } = "";
        public string CodecId { get; set; } = "";
        public string Extension { get; set; } = "";
        public int BitDepth { get; set; }
        public string Path { get; set; } = "";
        public bool? TitleFromFileName { get; set; }
        public int EncodingKind { get; set; }
        public string CuePath { get; set; } = "";
        public int CueTrackNo { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public TimeSpan Duration { get; set; }
        public int SampleRate { get; set; }
        public int Channel { get; set; }
        public int BitRate { get; set; }
        public int Id { get; set; }
        public string Album { get; set; } = "";
        public string Author { get; set; } = "";
        public string LastLevelFolderPath { get; set; } = "";
        public int SourceId { get; set; }
        public bool IsRemote => SourceId != 0;
        public ImageSource? Cover { get; set; }
    }
    public static class AppData { public static Type? CurrentPage { get; set; } }
}
namespace WinUIMusicPlayer.Services
{
    internal static class MusicCommands
    {
        public static System.Windows.Input.ICommand PlayPlaylistEntryCommand => throw new NotSupportedException();
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    public sealed class AppViewModel
    {
        public ObservableCollection<PlayList> AllPlayList { get; } = [];
        public string PageType { get; set; } = "";
        public PlayList? CurrentPlayList { get; set; }
        public int CurrentPlayListId { get; set; }
    }
    public sealed class PlayListViewModel : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
    {
        public AppViewModel AppViewModel { get; } = new();
        public bool IsInDetailMode => false;
        public bool CanAddPlayList => true;
        public bool IsPlaylistNoticeOpen { get; set => SetProperty(ref field, value); }
        public string PlaylistNoticeTitle { get; set => SetProperty(ref field, value); } = "";
        public string PlaylistNoticeMessage { get; set => SetProperty(ref field, value); } = "";
        public InfoBarSeverity PlaylistNoticeSeverity => InfoBarSeverity.Informational;
        public bool HasPlayLists => AppViewModel.AllPlayList.Count != 0;
        public bool CanReorderPlayLists => false;
        public bool IsEditMode => false;
        public bool CanDeleteSelectedPlayLists => false;
        public string EditModeText => "";
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        public static string GetString(string key) => key switch
        {
            "PlaylistOriginLocal" => "Created locally",
            "PlaylistOriginFeiNiu" => "Created in FeiNiu Music",
            "PlaylistOriginM3u8" => "Imported from an M3U8 file",
            "PlaylistAccessibleName" => "{0} ({1})",
            "FlyoutPlayItem" => "Play",
            "WebDavMoreAction" => "More actions",
            _ => throw new System.ArgumentException(nameof(key))
        };
    }

    public static class BindUtils
    {
        public static Visibility BoolToVisibilityConverter(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        public static Visibility BoolToVisibilityReConverter(bool value) => BoolToVisibilityConverter(!value);
        public static bool BoolToBoolReConverter(bool value) => !value;
        public static double BoolToOpacityReConverter(bool value) => value ? 0 : 1;
        public static double BoolToOpacityConverter(bool value) => value ? 1 : 0;
        // Used only when comparing the original production XAML: data arrives after initial binding.
        public static Music? PlayListCoverMusicConverter(int id) => App.LegacyCoverLookup?.Invoke(id);
    }
    public static class CoverLoadQueue
    {
        public static async Task<ImageSource?> EnqueueAsync(Music music, CancellationToken token, bool prioritize = false)
        {
            await Task.Delay(20, token);
            return music.Cover!;
        }
    }
    public static class ArtistHelper
    {
        public static string[] GetArtistNames(string name) => [name];
        public static Music CreateArtistTile(Music music, string name) => music;
    }
}
namespace WinUIMusicPlayer.View.Controls
{
    public sealed class PlaylistDetailControl : UserControl { public string? PlaySourceTag { get; set; } }
}
namespace WinUIMusicPlayer.View
{
    public sealed partial class PlayListPage : Page
    {
        public ViewModel.PlayListViewModel ViewModel { get; } = new();
        public GridView TestGrid => PlayListGridView;
        public PlayListPage() => InitializeComponent();
        private void EditModeButton_Click(object sender, RoutedEventArgs e) { }
        private void SelectAllPlayListsButton_Click(object sender, RoutedEventArgs e) { }
        private void DeleteSelectedPlayListsButton_Click(object sender, RoutedEventArgs e) { }
        private void PlayListGridView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) { }
        private void PlayListGridView_DragItemsStarting(object sender, DragItemsStartingEventArgs args) { }
        private void AddPlayList_Click(object sender, RoutedEventArgs e) { }
        private void PlayListGridView_ItemClick(object sender, ItemClickEventArgs e) { }
        private void PlayListGridView_RightTapped(object sender, RightTappedRoutedEventArgs e) { }
        private void OnPlaylistActionsOpening(object sender, object args) { }
        private void OnPlaylistActionsClosed(object sender, object args) { }
        private void PlayPlayList_Click(object sender, RoutedEventArgs e) { }
        private void EditPlayListNameButton_Click(object sender, RoutedEventArgs e) { }
        private void ExportPlayList_Click(object sender, RoutedEventArgs e) { }
        private void RemovePlayListButton_Click(object sender, RoutedEventArgs e) { }
    }
}
namespace WinUIMusicPlayer.Converters { }
namespace WinUIMusicPlayer.Helper { }
namespace CommunityToolkit.WinUI { }

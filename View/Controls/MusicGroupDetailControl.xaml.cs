using WinUIMusicPlayer.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Extensions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.View.Controls
{
    public sealed partial class MusicGroupDetailControl : UserControl
    {
        public MusicGroupDetailViewModel ViewModel { get; }
        private readonly ListViewCentering _centering;
        private readonly PlaybackSelectionTracker _playbackSelection;
        private readonly Music?[] _selectedBuffer = new Music?[256];

        public static readonly DependencyProperty PlaySourceTagProperty =
            DependencyProperty.Register(
                nameof(PlaySourceTag),
                typeof(string),
                typeof(MusicGroupDetailControl),
                new PropertyMetadata("SongsSourceView"));

        public string PlaySourceTag
        {
            get => (string)GetValue(PlaySourceTagProperty);
            set => SetValue(PlaySourceTagProperty, value);
        }

        public static readonly DependencyProperty DetailKindProperty =
            DependencyProperty.Register(
                nameof(DetailKind),
                typeof(MusicGroupDetailViewModel.GroupKind),
                typeof(MusicGroupDetailControl),
                new PropertyMetadata(MusicGroupDetailViewModel.GroupKind.None));

        public MusicGroupDetailViewModel.GroupKind DetailKind
        {
            get => (MusicGroupDetailViewModel.GroupKind)GetValue(DetailKindProperty);
            set => SetValue(DetailKindProperty, value);
        }

        public static readonly DependencyProperty ShowHeaderProperty =
            DependencyProperty.Register(nameof(ShowHeader), typeof(bool), typeof(MusicGroupDetailControl), new PropertyMetadata(true));

        /// <summary>目录浏览复用歌曲列表时隐藏专辑式封面与标题栏。</summary>
        public bool ShowHeader
        {
            get => (bool)GetValue(ShowHeaderProperty);
            set => SetValue(ShowHeaderProperty, value);
        }

        public MusicGroupDetailControl()
        {
            // 控件拥有此实例；避免根 DI 容器长期保留 transient IDisposable。
            ViewModel = new MusicGroupDetailViewModel(
                App.Services.GetRequiredService<MusicBrowseViewModel>(),
                App.Services.GetRequiredService<AppViewModel>(),
                App.Services.GetRequiredService<MusicDatabaseService>(),
                App.Services.GetRequiredService<ILogger<MusicGroupDetailViewModel>>(),
                App.Services.GetRequiredService<ApplicationTasks>());
            this.InitializeComponent();
            _centering = new ListViewCentering(MusicListView);
            _playbackSelection = new PlaybackSelectionTracker(MusicListView, ViewModel.AppViewModel);
            this.Loaded += OnLoaded;
            this.Unloaded += OnUnloaded;
        }

        internal void ResetScrollPosition()
        {
            ListViewCentering.ResetScrollPosition(MusicListView);
            if (SongColumnsViewport.HorizontalOffset != 0)
                SongColumnsViewport.ChangeView(0, null, null, disableAnimation: true);
        }

        // 文件夹分栏缩窄时保留盘轨号、长时长、徽标和来源按钮所需的宽度，由外层视口提供横向滚动。
        private double SongColumnsWidth(double viewportWidth) => Math.Max(704, viewportWidth);

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Bindings.Initialize();
            ViewModel.Activate();
            ViewModel.SetPageKind(DetailKind);
            ViewModel.RefreshFromAppState();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) DispatcherQueue.TryEnqueue(DetachIfUnloaded);
            else DetachIfUnloaded();
        }

        private void DetachIfUnloaded()
        {
            if (IsLoaded) return;
            _centering.Cancel();
            Bindings.StopTracking();
            ViewModel.Dispose();
        }

        private async void LocateCurrentTrackButton_Click(object sender, RoutedEventArgs e)
            => await _centering.LocateAsync(ViewModel.LocateCurrentTrack());

        private void MusicListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (ListViewInteraction.IsAction(e.OriginalSource as DependencyObject, MusicListView)) return;
            int index = ListViewInteraction.IndexFromSource(e.OriginalSource as DependencyObject, MusicListView);
            if (index < 0 || index >= MusicListView.Items.Count || MusicListView.Items[index] is not Music music) return;
            e.Handled = true;
            ViewModel.MusicListView_DoubleTapped(music);
        }

        private void MusicRow_SongInvoked(object sender, Music music)
        {
            var row = sender as MusicListRowControl;
            App.Services.GetRequiredService<LibraryNavigationService>()
                .ShowSongDetails(ViewModel.CreateDetailsRequest(music), row?.CoverElement, row?.TitleElement);
        }

        private void MusicRow_ArtistInvoked(object sender, Music music)
            => ViewModel.AuthorTextBlock_Tapped(music.Author);

        private void MusicRow_AlbumInvoked(object sender, Music music)
            => ViewModel.AlbumTextBlock_Tapped(music.Album);

        private void MusicListView_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var frameworkElement = e.OriginalSource as FrameworkElement;
            ViewModel.SelectedMusics.Clear();
            if (frameworkElement?.DataContext is not Music clickedItem)
            {
                e.Handled = true;
                return;
            }

            var selectedItems = MusicListView.SelectedItems;
            int n = selectedItems.Count;
            var buffer = _selectedBuffer.AsSpan();
            int written = 0;
            int clickedId = clickedItem.Id;
            bool isCurrentItemSelected = false;
            for (int i = 0; i < n && written < buffer.Length; i++)
            {
                if (selectedItems[i] is Music m)
                {
                    buffer[written++] = m;
                    if (m.Id == clickedId) isCurrentItemSelected = true;
                }
            }

            if (!isCurrentItemSelected)
            {
                selectedItems.Clear();
                ViewModel.SelectedMusic = clickedItem;
                ViewModel.SelectedMusics.Add(clickedItem);
            }
            else
            {
                for (int i = 0; i < written; i++)
                {
                    if (buffer[i] is { } sel) ViewModel.SelectedMusics.Add(sel);
                }
            }
            e.Handled = true;
        }

        private async void AddToPlayListBtn_Click(object sender, RoutedEventArgs e)
        {
            PlayList.Items.Clear();
            var db = App.Services.GetRequiredService<MusicDatabaseService>();
            var list = ViewModel.Songs;
            foreach (var playlist in ViewModel.AppViewModel.AllPlayList)
            {
                var menuItem = new MenuFlyoutItem
                {
                    Text = playlist.Name
                };
                MenuFlyoutExtensions.ApplyPlaylistOrigin(menuItem, playlist.CreationOrigin);
                menuItem.Click += async (s, args) =>
                {
                    await db.AddMusicListToPlayList(list, playlist.Id);
                };
                PlayList.Items.Add(menuItem);
            }
        }

        private void AutoScrollHover_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is AutoScrollView autoScrollView)
            {
                autoScrollView.IsPlaying = true;
            }
        }

        private void AutoScrollHover_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (sender is AutoScrollView autoScrollView)
            {
                autoScrollView.IsPlaying = false;
            }
        }

        private void AutoScrollHover_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is AutoScrollView autoScrollView)
            {
                autoScrollView.IsPlaying = false;
            }
        }
    }
}

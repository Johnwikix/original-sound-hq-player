using WinUIMusicPlayer.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Threading.Tasks;
using Windows.Foundation;
using WinUIEx;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.NavigationService;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Pages;
using ZLinq;
using static WinUIMusicPlayer.Utils.ToolUtils;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinUIMusicPlayer.View
{
    /// <summary>
    /// An empty page that can be used on its own or navigated to within a Frame.
    /// </summary>
    public sealed partial class MainPage : Page
    {
        public MainViewModel ViewModel { get; }
        // 首次打开时才创建并缓存，某个对话框加载失败时也可在下次打开时重试。
        public EqualizerDialog EqualizerDialog { get => field ??= CreateEqualizerDialog(); set; }
        public SettingsDialog SettingsDialog { get => field ??= new SettingsDialog(ViewModel.AppViewModel); set; }
        public AddPlayListDialog AddPlayListDialog { get => field ??= new AddPlayListDialog(); set; }
        /// <summary>系统文本缩放绑定根：ActualHeight 无变更通知，经此 INPC 服务随系统设置联动。</summary>
        public TextScaleService TextScale => TextScaleService.Instance;
        private readonly PlaybackOverlay _playingNavigation;
        private bool _isPageTransitioning = false;

        private readonly ListViewCentering _queueCentering;
        private readonly PlaybackSelectionTracker _playbackSelection;
        internal MusicBrowsePage? CurrentLibraryPage => MainFrame.Content as MusicBrowsePage;

        public bool IsPlayingDetailVisible => PlaybackHost.Visibility == Visibility.Visible;
        public MainPage(MainViewModel viewModel)
        {
            InitializeComponent();
            WinUIMusicPlayer.Services.UiLayoutDiagnostics.Track(this);
            WinUIMusicPlayer.Services.UiLayoutDiagnostics.TrackShell(NavigationViewControl);
            ViewModel = viewModel;
            DataContext = this;
            var input = new PlaybackBarInput(viewModel);
            input.Attach(ProgressSlider, VolumeButton, VolumeSlider);
            _playingNavigation = new PlaybackOverlay(PlaybackHost,
                () => new PlayingDetailControl(App.Services.GetRequiredService<PlayingDetailViewModel>(), input, OpenQueue),
                App.GetLogger<PlaybackOverlay>(), BrowseSurface);
            MainFrame.CreatePage = CreateBrowsePage;
            MainFrame.ReportError = static error => App.GetLogger<BrowseHost>().LogWarning(error, "浏览导航动画或清理失败");
            _detailsPresenter = new MusicDetailsPresenter(MainFrame);
            MainFrame.Navigating += _detailsPresenter.Dismiss;
            var shutdown = App.Services.GetRequiredService<ShutdownCoordinator>();
            shutdown.RegisterCleanup(MainFrame.Shutdown);
            shutdown.RegisterCleanup(_detailsPresenter.Dispose);
            shutdown.RegisterCleanup(_playingNavigation.Dispose);
            _queueCentering = new ListViewCentering(CurrentPlayListView);
            _playbackSelection = new PlaybackSelectionTracker(CurrentPlayListView, ViewModel.AppViewModel, queue: true);
            Loaded += MainPage_Loaded;
            Unloaded += MainPage_Unloaded;
        }

        private void DesktopLyricsButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.DesktopLyrics.IsEnabled = !ViewModel.DesktopLyrics.IsEnabled;
        }

        private void AppTitleBar_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (!ViewModel.AppViewModel.IsPlayingDetailVisible) return;
            ViewModel.AppViewModel.IsPointerOverTitleBar = true;
        }

        private void AppTitleBar_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (!ViewModel.AppViewModel.IsPlayingDetailVisible) return;
            ViewModel.AppViewModel.IsPointerOverTitleBar = false;
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            App.MainWindow?.Minimize();
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            var window = App.MainWindow;
            if (window?.AppWindow.Presenter is OverlappedPresenter overlapped)
            {
                if (overlapped.State == OverlappedPresenterState.Maximized)
                    window.Restore();
                else
                    window.Maximize();
            }
            ViewModel.AppViewModel.UpdateMaximizeState();
        }

        private void FullscreenTitleBarButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.AppViewModel.ToggleFullScreen();
        }

        private void CloseTitleBarButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.MainWindow is null) return;
            if (AppSettings.IsRunningBackend)
            {
                App.MainWindow.Hide();
            }
            else
            {
                _ = App.Current_Exit();
            }
        }

        private EqualizerDialog CreateEqualizerDialog()
        {
            var dialog = new EqualizerDialog();
            dialog.EqualizerCommitted += (s, e) => ViewModel.PlayerCommandService.EqUpdate();
            return dialog;
        }

        private static Page CreateBrowsePage(Type type)
        {
            if (type == typeof(HomePage)) return new HomePage();
            if (type == typeof(AddFolderPage)) return new AddFolderPage();
            if (type == typeof(MusicBrowsePage)) return new MusicBrowsePage();
            if (type == typeof(FolderBrowsePage)) return new FolderBrowsePage();
            if (type == typeof(PlayListPage)) return new PlayListPage();
            if (type == typeof(StatsPage)) return new StatsPage();
            if (type == typeof(ListeningReportPage)) return new ListeningReportPage();
            if (type == typeof(SettingsPage)) return new SettingsPage();
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        private void NavigateToStartupEntry(string entry)
        {
            foreach (var item in NavigationViewControl.MenuItems)
            {
                if (item is NavigationViewItem navigationViewItem && navigationViewItem.Tag?.ToString() == entry)
                {
                    NavigationViewControl.SelectedItem = navigationViewItem;
                    break;
                }
            }
            var pageType = entry switch
            {
                "AddFolder" => typeof(AddFolderPage),
                "MusicBrowse" => typeof(MusicBrowsePage),
                "Folders" => typeof(FolderBrowsePage),
                "PlayLists" => typeof(PlayListPage),
                "Stats" => typeof(StatsPage),
                _ => typeof(HomePage)
            };
            if (!NavigateTo(pageType))
                throw new InvalidOperationException($"Navigation to {pageType.Name} failed.");
        }

        public void NavigateToSettingsPage()
        {
            if (IsPlayingDetailVisible) NavigatebackToMusicBrowsePage();
            if (MainFrame.Content is not SettingsPage)
            {
                NavigationViewControl.SelectedItem = NavigationViewControl.SettingsItem;
                NavigateTo(typeof(SettingsPage));
            }
        }

        private void NavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            Type? targetType = null;

            if (args.IsSettingsInvoked)
            {
                targetType = typeof(SettingsPage);
            }
            else
            {
                targetType = args.InvokedItemContainer.Tag.ToString() switch
                {
                    "Home" => typeof(HomePage),
                    "AddFolder" => typeof(AddFolderPage),
                    "MusicBrowse" => typeof(MusicBrowsePage),
                    "Folders" => typeof(FolderBrowsePage),
                    "PlayLists" => typeof(PlayListPage),
                    "Stats" => typeof(StatsPage),
                    _ => null
                };
            }

            if (targetType is not null) PrepareForBrowseNavigation();
            if (targetType == typeof(StatsPage) && MainFrame.Content is ListeningReportPage report && report.CanNavigateBack)
            {
                report.NavigateBack();
                return;
            }

            if (targetType is not null && MainFrame.Content?.GetType() != targetType)
            {
                NavigateTo(targetType);
            }
        }

        private void Search_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            if (MainFrame.Content is not HomePage || string.IsNullOrWhiteSpace(args.QueryText)) return;
            ViewModel.AppViewModel.State.Browse.SourceFilterId = -1;
            ViewModel.AppViewModel.SearchText = args.QueryText;
            NavigateToMusicBrowsePage();
            if (MainFrame.Content is MusicBrowsePage browse) browse.SelectBarItem("song");
        }

        public void NavigateToPlayingDetailPage()
        {
            if (_isPageTransitioning) return;
            _isPageTransitioning = true;

            if (PlaybackHost.Visibility is Visibility.Collapsed)
            {
                CloseQueue();
                var app = ViewModel.AppViewModel;
                void OnShowCompleted()
                {
                    app.ResumeBrowsePublication();
                    if (PlaybackHost.Visibility == Visibility.Collapsed)
                    {
                        NavigationViewControl.Visibility = Visibility.Visible;
                        ViewModel.AppViewModel.IsPlayingDetailVisible = false;
                        ViewModel.AppViewModel.IsPointerOverTitleBar = true;
                    }
                    _isPageTransitioning = false;
                    OpenPendingDetails();
                }
                app.IsPlayingDetailVisible = true;
                app.IsPointerOverTitleBar = false;
                _playingNavigation.Show(280, onCompleted: OnShowCompleted,
                    onRevealing: () => NavigationViewControl.Visibility = Visibility.Collapsed,
                    onEntranceStarted: app.ResumeBrowsePublication, onPreparingHdr: app.PauseBrowsePublication);
            }
            else
            {
                _isPageTransitioning = false;
            }
        }

        private void CloseQueue()
        {
            if (!CurrentPlayListTeachingTip.IsOpen && CurrentPlayListTeachingTip.Target is null) return;
            CurrentPlayListTeachingTip.IsOpen = false;
            CurrentPlayListTeachingTip.Target = null;
            _queueCentering.Cancel();
            ViewModel.AppViewModel.State.Queue.EndReorder(CurrentPlayListView);
        }

        public void NavigatebackToMusicBrowsePage()
        {
            CloseQueue();
            bool cancellingEntrance = _playingNavigation.IsPreparingShow;
            if (_isPageTransitioning && !cancellingEntrance) return;
            _isPageTransitioning = true;

            if (PlaybackHost.Visibility is Visibility.Visible)
            {
                void OnDismissed()
                {
                    _isPageTransitioning = false;
                    OpenPendingDetails();
                }
                NavigationViewControl.Visibility = Visibility.Visible;
                ViewModel.AppViewModel.IsPlayingDetailVisible = false;
                ViewModel.AppViewModel.IsPointerOverTitleBar = true;
                _playingNavigation.Dismiss(200, onCompleted: cancellingEntrance ? null : OnDismissed);
            }
            else
            {
                _isPageTransitioning = false;
            }
        }

        public void HandleBackNavigation()
        {
            if (IsPlayingDetailVisible)
            {
                NavigatebackToMusicBrowsePage();
                return;
            }
            if (_detailsPresenter.IsOpen)
            {
                CloseMusicDetails();
                return;
            }
            if (MainFrame.Content is ListeningReportPage reportPage)
            {
                if (reportPage.CanNavigateBack) reportPage.NavigateBack();
                return;
            }
            if (MainFrame.Content is HomePage homePage && homePage.ViewModel.IsInDetailMode)
            {
                homePage.CollapseDetail();
                return;
            }
            if (MainFrame.Content is PlayListPage playListPage && playListPage.ViewModel.IsInDetailMode)
            {
                playListPage.CollapseDetail();
                return;
            }
            // 返回键/全局热键在任意主页面都会进入这里；只让当前曲库页处理，
            // 避免单例 ViewModel 保留的详情状态影响其他主页面。
            if (MainFrame.Content is MusicBrowsePage)
            {
                App.Services.GetRequiredService<MusicBrowseViewModel>().BackButton();
            }
        }

        private void NavigationViewControl_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
        {
            HandleBackNavigation();
        }

        private void CurrentPlayListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (ListViewInteraction.IsAction(e.OriginalSource as DependencyObject, CurrentPlayListView)) return;
            int index = ListViewInteraction.IndexFromSource(e.OriginalSource as DependencyObject, CurrentPlayListView);
            if (index < 0 || index >= CurrentPlayListView.Items.Count) return;
            e.Handled = true;
            _ = App.Services.GetRequiredService<PlaybackCoordinator>().PlayAtAsync(index);
        }

        private void CurrentPlayListView_DragItemsStarting(object sender, DragItemsStartingEventArgs args)
            => ViewModel.AppViewModel.State.Queue.BeginReorder(CurrentPlayListView);

        private void CurrentPlayListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
            => ViewModel.AppViewModel.State.Queue.EndReorder(CurrentPlayListView);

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

        private void CurrentPlayListButton_Click(object sender, RoutedEventArgs e) => OpenQueue(CurrentPlayListButton);

        private void OpenQueue(Button target)
        {
            CurrentPlayListTeachingTip.Target = target;
            CurrentPlayListTeachingTip.IsOpen = true;
        }

        private void CurrentPlayListTeachingTipCloseButton_Click(object sender, RoutedEventArgs e)
        {
            CurrentPlayListTeachingTip.IsOpen = false;
        }

        private async void LocateCurrentTrackButton_Click(object sender, RoutedEventArgs e)
        {
            if (!CurrentPlayListTeachingTip.IsOpen) return;
            int index = ViewModel.LocateCurrentTrack();
            if (index < 0 || index >= CurrentPlayListView.Items.Count) return;
            CurrentPlayListView.SelectedIndex = index;
            await _queueCentering.LocateIndexAsync(index);
        }

        private void CurrentPlayListTeachingTip_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
        {
            CurrentPlayListTeachingTip.Target = null;
            // 弹层可能在拖拽未完成时关闭，提交兜底避免队列一直冻结在重排中。
            ViewModel.AppViewModel.State.Queue.EndReorder(CurrentPlayListView);
            _queueCentering.Cancel();
        }

        private void CancelPlayingDetailButton_Click(object sender, RoutedEventArgs e)
        {
            NavigatebackToMusicBrowsePage();
        }
    }
}

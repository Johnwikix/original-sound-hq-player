using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using System;
using System.ComponentModel;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;
using ScrollAnchor = WinUIMusicPlayer.ViewModel.MusicBrowseViewModel.ScrollAnchor;

namespace WinUIMusicPlayer.View
{
    internal readonly record struct LibraryTabViews(ListViewBase List, SemanticZoom? Zoom = null,
        ListViewBase? Index = null, MusicGroupDetailControl? Detail = null, int? DetailId = null)
    {
        internal MusicBrowseViewModel.TabPosition Capture() => new(
            Anchor(List), Zoom?.IsZoomedInViewActive == false, Anchor(Index), DetailId,
            Detail is { Visibility: Visibility.Visible } ? Anchor(Detail.TrackList) : default);

        private static ScrollAnchor Anchor(ListViewBase? list)
        {
            if (list is null || ListViewCentering.FindScrollViewer(list) is not { VerticalOffset: > 0 } scroll)
                return default;
            int index = list.ItemsPanelRoot switch
            {
                ItemsStackPanel stack => stack.FirstVisibleIndex,
                ItemsWrapGrid grid => grid.FirstVisibleIndex,
                _ => -1
            };
            if (index >= 0 && list.ContainerFromIndex(index) is FrameworkElement element)
                return new(scroll.VerticalOffset, index, element.TransformToVisual(scroll).TransformPoint(default).Y);
            return new(scroll.VerticalOffset, -1, 0);
        }

        internal void Restore(MusicBrowseViewModel.TabPosition position)
        {
            if (Zoom is not null && position.ZoomedOut) Zoom.IsZoomedInViewActive = false;
            Scroll(List, position.List);
            if (position.ZoomedOut) Scroll(Index, position.Index);
            if (DetailId is not null && DetailId == position.DetailId) Scroll(Detail?.TrackList, position.Detail);
        }

        private static void Scroll(ListViewBase? list, ScrollAnchor anchor)
        {
            if (anchor.Offset <= 0 || list is not { IsLoaded: true } ||
                ListViewCentering.FindScrollViewer(list) is not { VerticalOffset: 0, ScrollableHeight: > 0 } scroll)
                return;
            if (anchor.ItemIndex < 0 || anchor.ItemIndex >= list.Items.Count)
            {
                scroll.ChangeView(null, Math.Min(anchor.Offset, scroll.ScrollableHeight), null, true);
                return;
            }

            // Virtualization estimates the extent of unrealized rows. The same absolute
            // offset can be several songs off when a new panel measures its first batch.
            if (list.ContainerFromIndex(anchor.ItemIndex) is FrameworkElement { ActualHeight: > 0 })
            {
                Align();
                return;
            }
            scroll.ViewChanged += OnScrolled;
            list.Unloaded += Cancel;
            list.ScrollIntoView(list.Items[anchor.ItemIndex], ScrollIntoViewAlignment.Leading);

            void OnScrolled(object? sender, ScrollViewerViewChangedEventArgs args)
            {
                if (args.IsIntermediate) return;
                Detach();
                list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Align);
            }

            void Cancel(object sender, RoutedEventArgs args) => Detach();

            void Detach()
            {
                list.Unloaded -= Cancel;
                scroll.ViewChanged -= OnScrolled;
            }

            void Align()
            {
                if (!list.IsLoaded || anchor.ItemIndex >= list.Items.Count ||
                    list.ContainerFromIndex(anchor.ItemIndex) is not FrameworkElement item) return;
                var top = item.TransformToVisual(scroll).TransformPoint(default).Y;
                var offset = Math.Clamp(scroll.VerticalOffset + top - anchor.Top, 0, scroll.ScrollableHeight);
                scroll.ChangeView(null, offset, null, true);
            }
        }
    }

    internal interface ILibraryTab
    {
        LibraryTabViews Views { get; }
        void Activate();
        void Deactivate();
        void Release();
    }

    /// <summary>曲库页签宿主。页签视图按需创建，并在当前曲库实例内复用。</summary>
    public sealed partial class MusicBrowsePage : Page, IBrowsePage
    {
        private readonly DispatcherQueueTimer _idle;
        private bool _active;
        private bool _navigatedAway;
        private bool _applyingSelectorSelection;
        private bool _selectorCommitQueued;
        private string? _pendingSelectorTag;

        public MusicBrowseViewModel ViewModel { get; }

        internal Page? ActiveTabPage => _active ? TabPresenter.Content as Page : null;

        // 空库占位覆盖整个内容区；收藏在仍有曲目时继续显示。
        public static Visibility GetEmptyVisibility(Visibility libraryEmpty, string tab, int favoriteCount) =>
            tab == "favourite" && favoriteCount > 0 ? Visibility.Collapsed : libraryEmpty;

        public static Visibility InvertVisibility(Visibility value) =>
            value == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

        public MusicBrowsePage()
        {
            ViewModel = App.Services.GetRequiredService<MusicBrowseViewModel>();
            InitializeComponent();
            _idle = DispatcherQueue.CreateTimer();
            _idle.Interval = TimeSpan.FromSeconds(8);
            _idle.IsRepeating = false;
            _idle.Tick += OnIdle;
            UiLayoutDiagnostics.Track(this);
            selectPage.Loaded += OnSelectorLoaded;
            Loaded += OnPageLoaded;
            Unloaded += OnPageUnloaded;
        }

        bool IBrowsePage.ReuseOnReturn => true;

        void IBrowsePage.Enter(BrowseHost host, bool returning)
        {
            _navigatedAway = false;
            ActivateView();
        }

        void IBrowsePage.Leave()
        {
            _navigatedAway = true;
            DeactivateView();
        }

        void IBrowsePage.Release()
        {
            selectPage.Loaded -= OnSelectorLoaded;
            Loaded -= OnPageLoaded;
            Unloaded -= OnPageUnloaded;
            _idle.Stop();
            _idle.Tick -= OnIdle;
            TabPresenter.Value = null;
            ReleaseInactiveTabs();
        }

        private void OnIdle(DispatcherQueueTimer sender, object args)
        {
            if (_active && !sender.IsRunning) ReleaseInactiveTabs();
        }

        private void ReleaseInactiveTabs()
        {
            foreach (CommunityToolkit.WinUI.Controls.Case tab in TabPresenter.SwitchCases)
            {
                if (tab.Content is not Page page || ReferenceEquals(page, ActiveTabPage)) continue;
                page.Loaded -= RestoreTabPosition;
                tab.Content = null;
                ((ILibraryTab)page).Release();
                page.DataContext = null;
                page.Content = null;
            }
        }

        private void OnPageLoaded(object sender, RoutedEventArgs e)
        {
            if (!_navigatedAway) ActivateView();
        }

        private void OnPageUnloaded(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) DeactivateView();
        }

        private void ActivateView()
        {
            if (_active) return;
            ViewModel.InitializeSelectedPage();
            _active = true;
            if (TabPresenter.Value is not null) _idle.Start();
            ViewModel.PropertyChanged += OnBrowsePropertyChanged;
            ShowSelectedTab();
            Bindings.Initialize();
            RestoreSelectorSelection();
        }

        private void DeactivateView()
        {
            if (!_active) return;
            _idle.Stop();
            if (ActiveTabPage is { } page) DeactivateTab(page);
            _pendingSelectorTag = null;
            _active = false;
            ViewModel.PropertyChanged -= OnBrowsePropertyChanged;
            Bindings.StopTracking();
        }

        private void DeactivateTab(Page page)
        {
            var tab = (ILibraryTab)page;
            if (page.IsLoaded && TabPresenter.Value is string tag)
                ViewModel.TabPositions[tag] = tab.Views.Capture();
            LibraryCoverScope.SetActive(page, false);
            tab.Deactivate();
        }

        private void RestoreTabPosition(object sender, RoutedEventArgs args)
        {
            var page = (Page)sender;
            page.Loaded -= RestoreTabPosition;
            // Wait for the first arrange. Never override a locate request or a newer visit.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (page.IsLoaded && ReferenceEquals(ActiveTabPage, page) && TabPresenter.Value is string tag &&
                    ViewModel.TabPositions.TryGetValue(tag, out var position))
                    ((ILibraryTab)page).Views.Restore(position);
            });
        }

        private void OnBrowsePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ViewModel.SelectedPageTag)) ShowSelectedTab();
        }

        private void ShowSelectedTab()
        {
            var tag = ViewModel.SelectedPageTag;
            string? previousTag = TabPresenter.Value as string;
            UiLayoutDiagnostics.RecordTab(this, "Showing", previousTag, tag);
            var selected = tag switch
            {
                "album" => AlbumTab,
                "artist" => ArtistTab,
                "favourite" => FavouriteTab,
                _ => SongTab
            };
            // SwitchPresenter snapshots Case.Content when Value changes. Populate each case
            // on its first visit so it attaches only the selected page and reuses that page later.
            bool created = selected.Content is null;
            var page = (Page)(selected.Content ??= tag switch
            {
                "album" => new AlbumPage(),
                "artist" => new ArtistPage(),
                "favourite" => new FavouritePlayListPage(),
                _ => new SongListPage()
            });

            if (ActiveTabPage is { } previous && !ReferenceEquals(previous, page))
            {
                DeactivateTab(previous);
                _idle.Stop();
                _idle.Start();
            }

            if (created && ViewModel.TabPositions.ContainsKey(tag)) page.Loaded += RestoreTabPosition;
            LibraryCoverScope.SetActive(page, true);

            AppData.CurrentPage = page.GetType();
            if (tag is "song" or "favourite")
                ViewModel.AppViewModel.PageType = tag;
            ((ILibraryTab)page).Activate();
            TabPresenter.Value = tag;
            ViewModel.AppViewModel.RefreshDataSource();
            UiLayoutDiagnostics.RecordTab(this, "Shown", previousTag, tag);
        }

        private void SelectPage_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (!_active || _navigatedAway || _applyingSelectorSelection || !sender.IsLoaded) return;
            _pendingSelectorTag = sender.SelectedItem?.Tag as string;
            UiLayoutDiagnostics.RecordTab(this, "SelectionChanged", TabPresenter.Value as string, _pendingSelectorTag);
            if (_pendingSelectorTag is null || _pendingSelectorTag == ViewModel.SelectedPageTag || _selectorCommitQueued) return;

            // WinUI can raise several selections in one dispatch. Intermediate tabs do not need a visual tree or a library refresh.
            _selectorCommitQueued = DispatcherQueue.TryEnqueue(CommitSelectorSelection);
        }

        private void CommitSelectorSelection()
        {
            _selectorCommitQueued = false;
            var pending = _pendingSelectorTag;
            _pendingSelectorTag = null;
            if (_active && !_navigatedAway && selectPage.IsLoaded && pending is not null &&
                Equals(selectPage.SelectedItem?.Tag, pending))
                ViewModel.SelectedPageTag = pending;
        }

        private void OnSelectorLoaded(object sender, RoutedEventArgs e) => RestoreSelectorSelection();

        private void RestoreSelectorSelection()
        {
            if (!_active || _navigatedAway || !selectPage.IsLoaded
                || SelectorItem(ViewModel.SelectedPageTag) is not { } item
                || (selectPage.SelectedItem == item && item.IsSelected))
                return;

            // A cached SelectorBar can retain SelectedItem while its template still highlights the old item.
            _applyingSelectorSelection = true;
            try
            {
                selectPage.SelectedItem = null;
                selectPage.SelectedItem = item;
            }
            finally { _applyingSelectorSelection = false; }
        }

        public SelectorBarItem? SelectorItem(string tag)
        {
            foreach (var item in selectPage.Items)
                if (Equals(item.Tag, tag)) return item;
            return null;
        }

        public void SelectBarItem(string name)
        {
            if (!MusicBrowseViewModel.IsLibraryTab(name)) return;
            _pendingSelectorTag = null;
            ViewModel.SelectedPageTag = name;
            RestoreSelectorSelection();
        }

        public void SelectBarAlbum(string Album)
        {
            ViewModel.AppViewModel.PageType = "album";
            ViewModel.AppViewModel.CurrentAlbumObj = ViewModel.AppViewModel.FindFirstByAlbum(Album);
            if (ActiveTabPage is AlbumPage albumPage)
                albumPage.EnterDetailFromCrossLink();
            SelectBarItem("album");
        }

        public void SelectBarArtist(string artist)
        {
            ViewModel.AppViewModel.PageType = "artist";
            ViewModel.AppViewModel.CurrentArtistObj = ViewModel.AppViewModel.FindFirstByArtist(artist);
            if (ActiveTabPage is ArtistPage artistPage)
                artistPage.EnterDetailFromCrossLink();
            SelectBarItem("artist");
        }

        public void BackButton()
        {
            if (ActiveTabPage is AlbumPage albumPage && albumPage.ViewModel.IsInDetailMode)
            {
                albumPage.CollapseDetail();
                return;
            }
            if (ActiveTabPage is ArtistPage artistPage && artistPage.ViewModel.IsInDetailMode)
            {
                artistPage.CollapseDetail();
                return;
            }
        }
    }
}

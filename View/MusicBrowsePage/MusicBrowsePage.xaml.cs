using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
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
    }

    // A recreated tab can arrange at the top before the virtualizing panel realizes
    // the saved item. Reveal only the lists being restored, once their coordinates settle.
    internal sealed class LibraryScrollRestore
    {
        private const int MaxFrames = 8;
        private readonly List<Target> _targets = new(3);
        private Page? _page;
        private int _frames;

        internal bool Pending => _page is not null;

        internal void Start(Page page, MusicBrowseViewModel.TabPosition position, bool interrupted)
        {
            var views = ((ILibraryTab)page).Views;
            if (views.Zoom is not null && position.ZoomedOut) views.Zoom.IsZoomedInViewActive = false;
            Add(views.List, position.List);
            if (position.ZoomedOut) Add(views.Index, position.Index);
            if (views.DetailId is not null && views.DetailId == position.DetailId)
                Add(views.Detail?.TrackList, position.Detail);
            if (_targets.Count == 0) return;

            _page = page;
            _frames = 0;
            // The first realized batch belongs to the top of the list. Don't decode
            // its artwork while bringing a different viewport into view.
            LibraryCoverScope.SetActive(page, false);
            CompositionTarget.Rendering += OnRendering;

            void Add(ListViewBase? list, ScrollAnchor anchor)
            {
                if (list is null || anchor.Offset <= 0) return;
                _targets.Add(new Target(list, anchor, interrupted));
                list.Opacity = 0;
            }
        }

        private void OnRendering(object? sender, object args)
        {
            // Empty/changed collections, a collapsed zoom view or an unrealized
            // container must never keep the tab transparent or subscribed indefinitely.
            if (_page is not { } page) return;
            if (++_frames <= MaxFrames)
            {
                for (int i = _targets.Count - 1; i >= 0; i--)
                {
                    var target = _targets[i];
                    if (!target.TryAlign()) continue;
                    _targets.RemoveAt(i);
                    target.Show();
                }
                if (_targets.Count > 0) return;
            }
            Stop();
            LibraryCoverScope.SetActive(page, true);
        }

        internal void Stop()
        {
            if (!Pending) return;
            _page = null;
            CompositionTarget.Rendering -= OnRendering;
            foreach (var target in _targets) target.Show();
            _targets.Clear();
        }

        private sealed class Target(ListViewBase list, ScrollAnchor anchor, bool interrupted)
        {
            private ScrollViewer? _viewer;
            private object? _item;
            private bool _adjusted;

            internal void Show() => list.ClearValue(UIElement.OpacityProperty);

            internal bool TryAlign()
            {
                if (!list.IsLoaded) return false;
                int index = anchor.ItemIndex;
                if (_viewer is null)
                {
                    // SemanticZoom realizes its inner viewer after the page's Loaded event.
                    if (ListViewCentering.FindScrollViewer(list) is not { ScrollableHeight: > 0 } viewer)
                        return false;
                    // An interrupted ScrollIntoView can leave an intermediate offset on a reused tab.
                    if (!interrupted && viewer.VerticalOffset != 0) return true;
                    _viewer = viewer;
                    if (index < 0 || index >= list.Items.Count)
                    {
                        viewer.ChangeView(null, Math.Min(anchor.Offset, viewer.ScrollableHeight), null, true);
                        _adjusted = true;
                        return false;
                    }
                    _item = list.Items[index];
                    list.ScrollIntoView(_item, ScrollIntoViewAlignment.Leading);
                    return false;
                }

                // Never chase a moving target after a refresh or a manual scroll.
                if (_adjusted || index >= list.Items.Count || !ReferenceEquals(list.Items[index], _item)) return true;
                if (list.ContainerFromIndex(index) is not FrameworkElement { ActualHeight: > 0 } item) return false;
                double top = item.TransformToVisual(_viewer).TransformPoint(default).Y;
                if (Math.Abs(top) > _viewer.ViewportHeight) return false;
                double offset = Math.Clamp(_viewer.VerticalOffset + top - anchor.Top, 0, _viewer.ScrollableHeight);
                if (Math.Abs(offset - _viewer.VerticalOffset) < .5) return true;
                _adjusted = true;
                _viewer.ChangeView(null, offset, null, true);
                return false;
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
        internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(8);
        private readonly DispatcherQueueTimer _idle;
        private readonly LibraryScrollRestore _scrollRestore = new();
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
            _idle.Interval = IdleTimeout;
            _idle.IsRepeating = false;
            _idle.Tick += OnIdle;
            UiLayoutDiagnostics.Track(this);
            selectPage.Loaded += OnSelectorLoaded;
            Loaded += OnPageLoaded;
            Unloaded += OnPageUnloaded;
        }

        TimeSpan? IBrowsePage.RetainAcrossNavigationFor => IdleTimeout;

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
            _scrollRestore.Stop();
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
                page.Loaded -= ResumeTabPosition;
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
            if (_scrollRestore.Pending)
            {
                // A rapid switch must keep the previous anchor, not the temporary leading alignment.
                _scrollRestore.Stop();
                page.Loaded += ResumeTabPosition;
            }
            else if (page.IsLoaded && TabPresenter.Value is string tag)
                ViewModel.TabPositions[tag] = tab.Views.Capture();
            LibraryCoverScope.SetActive(page, false);
            tab.Deactivate();
        }

        private void RestoreTabPosition(object sender, RoutedEventArgs args) => RestoreTab((Page)sender, false);

        private void ResumeTabPosition(object sender, RoutedEventArgs args) => RestoreTab((Page)sender, true);

        private void RestoreTab(Page page, bool interrupted)
        {
            if (!ReferenceEquals(ActiveTabPage, page)) return;
            page.Loaded -= RestoreTabPosition;
            page.Loaded -= ResumeTabPosition;
            if (TabPresenter.Value is string tag && ViewModel.TabPositions.TryGetValue(tag, out var position))
                _scrollRestore.Start(page, position, interrupted);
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

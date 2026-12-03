using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System.ComponentModel;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View
{
    internal interface ILibraryTab
    {
        void Activate();
        void Deactivate();
    }

    /// <summary>曲库页签宿主。页签视图按需创建，并在当前曲库实例内复用。</summary>
    public sealed partial class MusicBrowsePage : Page
    {
        private bool _active;
        private bool _navigatedAway;
        private bool _applyingSelectorSelection;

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
            selectPage.Loaded += OnSelectorLoaded;
            Loaded += OnPageLoaded;
            Unloaded += OnPageUnloaded;
            NavigationCacheMode = NavigationCacheMode.Enabled;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _navigatedAway = false;
            ActivateView();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            _navigatedAway = true;
            DeactivateView();
            base.OnNavigatedFrom(e);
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
            ViewModel.PropertyChanged += OnBrowsePropertyChanged;
            ShowSelectedTab();
            Bindings.Initialize();
            RestoreSelectorSelection();
        }

        private void DeactivateView()
        {
            if (!_active) return;
            if (ActiveTabPage is ILibraryTab tab) tab.Deactivate();
            _active = false;
            ViewModel.PropertyChanged -= OnBrowsePropertyChanged;
            Bindings.StopTracking();
        }

        private void OnBrowsePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ViewModel.SelectedPageTag)) ShowSelectedTab();
        }

        private void ShowSelectedTab()
        {
            var tag = ViewModel.SelectedPageTag;
            var selected = tag switch
            {
                "album" => AlbumTab,
                "artist" => ArtistTab,
                "favourite" => FavouriteTab,
                _ => SongTab
            };
            // SwitchPresenter snapshots Case.Content when Value changes. Populate each case
            // on its first visit so it attaches only the selected page and reuses that page later.
            var page = (Page)(selected.Content ??= tag switch
            {
                "album" => new AlbumPage(),
                "artist" => new ArtistPage(),
                "favourite" => new FavouritePlayListPage(),
                _ => new SongListPage()
            });

            if (ActiveTabPage is ILibraryTab previous && !ReferenceEquals(previous, page))
                previous.Deactivate();

            AppData.CurrentPage = page.GetType();
            if (tag is "song" or "favourite")
                ViewModel.AppViewModel.PageType = tag;
            ((ILibraryTab)page).Activate();
            TabPresenter.Value = tag;
            ViewModel.AppViewModel.RefreshDataSource();
        }

        private void SelectPage_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (_active && !_navigatedAway && !_applyingSelectorSelection && sender.IsLoaded
                && sender.SelectedItem?.Tag is string tag)
                ViewModel.SelectedPageTag = tag;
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

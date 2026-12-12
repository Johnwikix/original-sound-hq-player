using System.Xml.Linq;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.Services;

internal sealed partial class TestWindow
{
    private async Task CheckTabPresenter()
    {
        CheckProductionPresenterXaml();
        var browser = _shell.CurrentLibraryPage!;
        var presenter = (SwitchPresenter)browser.FindName("TabPresenter");
        Check(presenter.ContentTransitions is [PopupThemeTransition], "real WinUI presenter uses one Popup transition");

        // Use a fresh browser so the action can also run after another action opened all tabs.
        var replacement = new MusicBrowsePage();
        var replacementPresenter = (SwitchPresenter)replacement.FindName("TabPresenter");
        Check(replacementPresenter.SwitchCases.OfType<Case>().All(c => c.Content is null), "building the outer browser creates no tab pages");
        browser.SelectBarItem("song");
        _shell.ShellFrame.Content = replacement;
        await Wait(() => ActiveTab is SongListPage { IsLoaded: true });
        Check(replacementPresenter.SwitchCases.OfType<Case>().Count(c => c.Content is Page) == 1, "opening a fresh library creates only the chosen song tab");
        var seen = new Dictionary<string, Page>();
        foreach (string tag in new[] { "song", "album", "artist", "favourite" })
        {
            Page page = await Open(tag);
            seen.Add(tag, page);
            int unloads = 0;
            void CountUnload(object sender, RoutedEventArgs args) => unloads++;
            page.Unloaded += CountUnload;
            int refreshes = _app.RefreshCount;
            try
            {
                replacement.SelectBarItem(tag);
                await Task.Delay(100);
                Check(ReferenceEquals(ActiveTab, page) && unloads == 0 && _app.RefreshCount == refreshes,
                    tag + " repeat click neither detaches the active page nor refreshes its source");
                Check(replacementPresenter.SwitchCases.OfType<Case>().Count(c => c.Content is Page) == seen.Count, tag + " creates no unopened tabs");
            }
            finally { page.Unloaded -= CountUnload; }
        }

        var focusedSelector = Selector.SelectedItem!;
        Check(focusedSelector.Focus(FocusState.Programmatic), "background test can focus a tab selector item");
        foreach (string tag in new[] { "song", "album", "artist", "favourite", "artist", "song" })
            replacement.SelectBarItem(tag);
        await Wait(() => ActiveTab is SongListPage { IsLoaded: true });
        Check(ReferenceEquals(seen["song"], ActiveTab) && Equals(Selector.SelectedItem?.Tag, "song"),
            "rapid switching preserves the final tab and original page identity");
        await Wait(() => seen.Where(pair => pair.Key != "song").All(pair => !pair.Value.IsLoaded &&
            VisualTreeHelper.GetParent(pair.Value) is null));
        Check(seen.Where(pair => pair.Key != "song").All(pair => !pair.Value.IsLoaded &&
            VisualTreeHelper.GetParent(pair.Value) is null), "rapid switching detaches every inactive tab from the visual tree");
        Check(FocusManager.GetFocusedElement(Selector.XamlRoot) is SelectorBarItem,
            "switching tab content does not move focus out of the selector");
        foreach (var (tag, page) in seen)
            Check(ReferenceEquals(page, await Open(tag)), tag + " reuses the first page instance");

        int refreshesForSelectorBurst = _app.RefreshCount;
        for (int index = 0; index < 24; index++)
            Selector.SelectedItem = Selector.Items[index % Selector.Items.Count];
        Selector.SelectedItem = Selector.Items[0];
        await Wait(() => ActiveTab is SongListPage { IsLoaded: true });
        Check(_app.RefreshCount == refreshesForSelectorBurst + 1 && ReferenceEquals(seen["song"], ActiveTab),
            "real SelectorBar events from one dispatcher turn commit and refresh only the last tab");
        await Open("favourite");

        _shell.ShellFrame.Content = browser;
        await Wait(() => browser.IsLoaded && ActiveTab is FavouritePlayListPage { IsLoaded: true });
        Check(ReferenceEquals(_shell.CurrentLibraryPage, browser) && !ReferenceEquals(ActiveTab, seen["favourite"]),
            "returning to a different outer browser activates its own selected tab");
        _shell.NavigateToFoldersPage();
        await Task.Delay(150);
        Check(browser.ActiveTabPage is null && seen.Values.All(page => !page.IsLoaded), "leaving the library leaves no active tab on either browser");
        int refreshesBeforeReentry = _app.RefreshCount;
        _shell.NavigateToMusicBrowsePage();
        await Wait(() => _shell.CurrentLibraryPage?.IsLoaded == true && ActiveTab is FavouritePlayListPage { IsLoaded: true });
        Check(ReferenceEquals(_shell.CurrentLibraryPage, browser), "sidebar return reuses the cached outer browser");
        Check(_app.RefreshCount > refreshesBeforeReentry, "sidebar reentry refreshes the active source");
    }

    private async Task CheckRestoredFrames(string tag, int index, double expectedTop, Action navigate, bool reused = false)
    {
        int frames = 0;
        int hidden = 0;
        double maxError = 0;
#if LIBRARY_COVER_CHECK
        int firstRequest = WinUIMusicPlayer.Utils.CoverLoadQueue.Events.Count;
#endif
        void OnRendered(object? sender, object args)
        {
            if (ActiveTab is not Page { IsLoaded: true } page ||
                _shell.CurrentLibraryPage?.ViewModel.SelectedPageTag != tag) return;
            var list = ((ILibraryTab)page).Views.List;
            if (list.Opacity == 0)
            {
                hidden++;
                return;
            }
            if (list.ItemsPanelRoot is not { ActualHeight: > 0 }) return;
            double top = Top(list, index);
            frames++;
            maxError = Math.Max(maxError, Math.Abs(top - expectedTop));
        }

        CompositionTarget.Rendered += OnRendered;
        try
        {
            navigate();
            await Wait(() => frames > 0);
            await Task.Delay(450);
        }
        finally { CompositionTarget.Rendered -= OnRendered; }

        Check(frames > 0 && hidden <= (reused ? 0 : 8) && maxError < 1.5,
            $"{tag} restored frames={frames}, hidden={hidden}, max anchor error={maxError} DIP");
#if LIBRARY_COVER_CHECK
        var events = WinUIMusicPlayer.Utils.CoverLoadQueue.Events.Skip(firstRequest);
        int id = ((WinUIMusicPlayer.Model.Music)((ILibraryTab)ActiveTab!).Views.List.Items[index]).Id;
        Check(events.Any(e => e.Action == "complete" && e.Id == id), $"{tag} resumes covers at the saved position");
        Check(!events.Any(e => e.Action == "request" && (e.Id == 1 || e.Id == _tiles[0].Id)),
            $"{tag} skips cover requests for the temporary top rows");
#endif
    }

    private static readonly TimeSpan LibraryExpiryWait = MusicBrowsePage.IdleTimeout + TimeSpan.FromMilliseconds(600);

    private async Task CheckWarmReturn()
    {
        var browser = _shell.CurrentLibraryPage!;
        var song = await Open("song");
        double songTop = await Position(Songs(song), 520);
        var album = await Open("album");
        double gridTop = await Position(((ILibraryTab)album).Views.List, 636);
        _shell.NavigateToFoldersPage();
        await Task.Delay(3000);
        Check(!album.IsLoaded && browser.ActiveTabPage is null && album.Content is not null,
            "the detached library survives the ordinary browser timeout without an active tab");

        var host = _shell.ShellFrame;
        var folder = host.Content;
        host.Navigate(typeof(Page));
        await Task.Delay(150);
        host.Navigate(typeof(FolderBrowsePage));
        Check(ReferenceEquals(host.Content, folder), "the most recent folder remains reusable during a library visit");
        await Task.Delay(150);
        await CheckRestoredFrames("album", 636, gridTop, _shell.NavigateToMusicBrowsePage, reused: true);
        Check(ReferenceEquals(browser, _shell.CurrentLibraryPage) && ReferenceEquals(album, ActiveTab),
            "returning through multiple pages reuses the library and selected grid");
        await CheckRestoredFrames("song", 520, songTop, () => browser.SelectBarItem("song"), reused: true);
        Check(ReferenceEquals(song, ActiveTab), "the detached song list is reused too");
    }

    private void CheckLibraryShutdown()
    {
        var host = _shell.ShellFrame;
        var browser = _shell.CurrentLibraryPage!;
        var song = ActiveTab!;
        _shell.NavigateToFoldersPage();
        var folder = (FolderBrowsePage)host.Content;
        host.Navigate(typeof(Page));
        Check(browser.Content is not null && folder.Content is not null && host.HasPendingPage,
            "shutdown starts with two detached trees");
        host.Shutdown();
        host.Shutdown();
        Check(browser.Content is null && song.Content is null && folder.Content is null &&
            !host.HasPendingPage && host.Content is null, "shutdown releases both trees and their tabs once");
    }

    private async Task CheckColdReturn()
    {
        await CheckWarmReturn();
        var song = await Open("song");
        double top = await Position(Songs(song), 520);
        await Open("album");
        await Task.Delay(LibraryExpiryWait);
        Check(song.Content is null, "inactive song tab is released while the library stays open");
        await CheckRestoredFrames("song", 520, top, () => _shell.CurrentLibraryPage!.SelectBarItem("song"));
        var replacement = (SongListPage)ActiveTab!;
        Check(!ReferenceEquals(song, replacement), "return after idle creates a fresh tab");
        CheckTop(Songs(replacement), 520, top, "song list after idle");
        _shell.NavigateToFoldersPage();
        var detour = TimeSpan.FromSeconds(3);
        await Task.Delay(detour);
        _shell.ShellFrame.Navigate(typeof(Page));
        await Task.Delay(LibraryExpiryWait - detour);
        Check(replacement.Content is null && !_shell.ShellFrame.HasPendingPage,
            "intermediate navigation does not renew the library or extend the ordinary page timeout");
        await CheckRestoredFrames("song", 520, top, _shell.NavigateToMusicBrowsePage);
        CheckTop(Songs(ActiveTab!), 520, top, "song list after browser expiry");

        double favoriteTop = await Position(((ILibraryTab)await Open("favourite")).Views.List, 760);
        double artistTop = await Position(((ILibraryTab)await Open("artist")).Views.List, 612);
        double gridTop = await Position(((ILibraryTab)await Open("album")).Views.List, 636);
        await Open("song");
        _shell.NavigateToFoldersPage();
        await Task.Delay(LibraryExpiryWait);
        _shell.NavigateToMusicBrowsePage();
        await Wait(() => ActiveTab is SongListPage { IsLoaded: true });
        await CheckRestoredFrames("album", 636, gridTop, () => _shell.CurrentLibraryPage!.SelectBarItem("album"));
        await CheckRestoredFrames("artist", 612, artistTop, () => _shell.CurrentLibraryPage!.SelectBarItem("artist"));
        await CheckRestoredFrames("favourite", 760, favoriteTop, () => _shell.CurrentLibraryPage!.SelectBarItem("favourite"));
        await CheckRestoredFrames("song", 520, top, () => _shell.CurrentLibraryPage!.SelectBarItem("song"));

        _app.CurrentAlbumObj = _tiles[64];
        var album = (AlbumPage)await Open("album");
        Check(((ILibraryTab)album).Views.Detail is { IsLoaded: true }, "selected album activates its deferred detail");
        _shell.NavigateToFoldersPage();
        await Task.Delay(LibraryExpiryWait);
        Check(album.Content is null, "the expired album releases its detail with the rest of the tab");
        _shell.NavigateToMusicBrowsePage();
        await Wait(() => ActiveTab is AlbumPage { IsLoaded: true } restored &&
            ((ILibraryTab)restored).Views.Detail is { IsLoaded: true });
        Check(!ReferenceEquals(ActiveTab, album) && ReferenceEquals(_app.CurrentAlbumObj, _tiles[64]) &&
            _app.IsBackBtnEnable, "cold return reconstructs the selected album with back navigation");
        ((AlbumPage)ActiveTab!).CollapseDetail();
        await Open("song");
    }

    private async Task CheckSelectorLayoutStressAsync()
    {
        var navigation = _shell.ShellNavigation;
        var root = (FrameworkElement)Content;
        var sizes = new List<Windows.Foundation.Size>();
        var originalPosition = AppWindow.Position;
        var originalSize = AppWindow.Size;
        // The manual test toolbar can occupy the entire client area when testing
        // fractional scaling at 420x300, starving the virtualizing list of a viewport.
        var toolbar = _root.Children[0];
        var previousVisibility = toolbar.Visibility;
        toolbar.Visibility = Visibility.Collapsed;
        double scale = await SelectorStress.PreferFractionalDisplayAsync(this, root);
        _shell.Content = null;
        navigation.Content = _shell.ShellFrame;
        navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
        _shell.Content = navigation;
        UiLayoutDiagnostics.TrackShell(navigation);
        try
        {
            await Wait(() => Selector.IsLoaded && ActiveTab is { IsLoaded: true });
            for (int batch = 0; batch < 16; batch++)
            {
                int previousRefreshes = _app.RefreshCount;
                int index = batch;
                string previous = (string)Selector.SelectedItem!.Tag;
                var items = Selector.Items;
                var target = items[(items.IndexOf(Selector.SelectedItem) + 1) % items.Count];
                await SelectorStress.ObserveFrameAsync(root, () =>
                {
                    navigation.IsPaneOpen = index % 2 == 0;
                    if (index % 2 == 0) SelectorStress.Resize(this, root, 1170.4, 912);
                    else SelectorStress.Resize(this, root, 1152, 1998.4);
                    for (int step = 0; step < 15; step++) Selector.SelectedItem = items[step % items.Count];
                    Selector.SelectedItem = target;
                });
                string expected = (string)target.Tag;
                await Wait(() => _shell.CurrentLibraryPage!.ViewModel.SelectedPageTag == expected && ActiveTab is { IsLoaded: true });
                Check(_app.RefreshCount == previousRefreshes + 1 && Selector.SelectedItem == target && target.IsSelected && expected != previous,
                    $"selector burst {index + 1} renders the requested tab with one refresh");
                sizes.Add(root.XamlRoot.Size);
                Check(root.XamlRoot.RasterizationScale == scale, "library stress keeps the selected monitor DPI");
            }
            Check(sizes.Distinct().Count() >= 2,
                $"240 library selections with pane changes and live UI/render probes at {scale:F2}x DPI; " +
                $"observed window sizes {string.Join(", ", sizes.Distinct().Select(size => $"{size.Width:F1}x{size.Height:F1} DIP"))}");
        }
        finally
        {
            _shell.Content = null;
            navigation.Content = null;
            _shell.Content = _shell.ShellFrame;
            AppWindow.Move(originalPosition);
            AppWindow.Resize(originalSize);
            toolbar.Visibility = previousVisibility;
        }
    }

    private void CheckProductionPresenterXaml()
    {
        using var stream = typeof(TestWindow).Assembly.GetManifestResourceStream("ProductionMusicBrowsePage.xaml")!;
        var production = XDocument.Load(stream);
        var presenter = production.Descendants().Single(node => node.Name.LocalName == "SwitchPresenter");
        var transitions = presenter.Elements().Single(node => node.Name.LocalName == "SwitchPresenter.ContentTransitions");
        Check(transitions.Descendants().Count(node => node.Name.LocalName == nameof(PopupThemeTransition)) == 1,
            "production library XAML declares the Popup transition");
        Check(!production.Descendants().Any(node => node.Name.LocalName is "Frame" or "EntranceNavigationTransitionInfo" or "EntranceThemeTransition"),
            "production library XAML has no nested Frame or entrance transition");
    }

    private async Task CheckEmptyAndFavourite()
    {
        var browser = _shell.CurrentLibraryPage!;
        var placeholder = (FrameworkElement)browser.FindName("EmptyLibraryGrid");
        try
        {
            _app.LibraryEmptyVisibility = Visibility.Visible;
            await Open("song");
            await Wait(() => placeholder.Visibility == Visibility.Visible);
            await Open("favourite");
            await Wait(() => placeholder.Visibility == Visibility.Collapsed);
            Check(_app.FavoriteSongs.Count > 0, "favorites override the empty-library prompt when populated");
            await _app.FavoriteSongs.ReplaceAllAsync([]);
            await Wait(() => placeholder.Visibility == Visibility.Visible);
            Check(ActiveTab is FavouritePlayListPage, "clearing favorites shows the empty prompt without replacing the active page");
            await _app.FavoriteSongs.ReplaceAllAsync(_all);
            await Wait(() => placeholder.Visibility == Visibility.Collapsed);
        }
        finally
        {
            _app.LibraryEmptyVisibility = Visibility.Collapsed;
            await _app.FavoriteSongs.ReplaceAllAsync(_all);
        }
    }
}
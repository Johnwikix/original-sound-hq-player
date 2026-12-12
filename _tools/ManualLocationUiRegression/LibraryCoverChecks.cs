#if LIBRARY_COVER_CHECK
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using Windows.Foundation;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

internal sealed partial class TestWindow
{
    private bool _coverWindowClosed;

    private async Task CheckLibraryCovers()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("LIBRARY_COVER_SCALE_PERCENT"), out int scale))
        {
            MoveCoverFixtureToDisplay(_hwnd, scale);
            await Wait(() => (int)Math.Round(_root.XamlRoot.RasterizationScale * 100) == scale);
            Check(true, $"fixture is running on a display at {scale}% scale");
        }
        double windowScale = _root.XamlRoot.RasterizationScale;
        AppWindow.ResizeClient(new((int)Math.Ceiling(860 * windowScale), (int)Math.Ceiling(850 * windowScale)));
        _app.SelectedPlaybackMusic = _all[1];
        var songList = Songs(ActiveTab!);
        await VerifyFirstCoverRows(songList, "initial songs");
        await CheckExplicitCoverBehaviorRemoval(songList);
        await CheckNestedFolderRows();

        await CheckGroupCoverGrid<AlbumPage>("album", "AlbumGridView", _app.AlbumPageSource);
        await CheckGroupCoverGrid<ArtistPage>("artist", "ArtistsGridView", _app.ArtistPageSource);
        var favoritesPage = await SelectCoverTab<FavouritePlayListPage>("favourite");
        var list = Songs(favoritesPage);
        var port = Find<ScrollContentPresenter>(list);
        var scroll = Find<ScrollViewer>(list);

        Check(list.Items.Count == 0, "favorites can activate before the collection arrives");
        await _app.FavoriteSongs.ReplaceAllAsync(_all);
        await VerifyFirstCoverRows(list, "initial favorites with delayed items");

        await SelectCoverTab<SongListPage>("song");
        await Wait(() => !favoritesPage.IsLoaded && CoverImage(list, 0)?.Source is null);
        Check(ReferenceEquals(favoritesPage, await SelectCoverTab<FavouritePlayListPage>("favourite")),
            "favorites reuses the detached page");
        await VerifyFirstCoverRows(list, "cached favorites before any scroll");
        Check(scroll.VerticalOffset == 0, "initial and cached favorites load at zero offset");

        var previousImage = CoverImage(list, 0)!;
        var previousSource = previousImage.Source;
        int firstScrollEvent = CoverLoadQueue.Events.Count;
        Check(scroll.ChangeView(null, 18000, null, true), "favorites can scroll to a distant set of rows");
        await Wait(() => Math.Abs(scroll.VerticalOffset - 18000) < 1);
        int[] distant = [300, 301, 302];
        await VerifyCoverRows(list, distant, "distant favorites");
        Check(!ReferenceEquals(previousImage.Source, previousSource), "scrolling out of view releases the old cover from the recycled or detached image");
        int[] cacheCandidates = Enumerable.Range(288, 36).ToArray();
        await Wait(() => cacheCandidates.Any(IsOutside));
        var offscreen = cacheCandidates.Where(IsOutside).ToArray();
        Check(offscreen.All(i => !CoverLoadQueue.Events.Skip(firstScrollEvent).Any(e => e.Id == _all[i].Id) &&
            CoverImage(list, i)?.Source is null), "realized offscreen cache rows never request covers");

        bool IsOutside(int index)
        {
            if (CoverFrame(list, index) is not { IsLoaded: true, ActualHeight: > 0 } frame) return false;
            double y = frame.TransformToVisual(port).TransformPoint(default).Y;
            return y >= port.ActualHeight || y + frame.ActualHeight <= 0;
        }

        await SelectCoverTab<ArtistPage>("artist");
        await Wait(() => !favoritesPage.IsLoaded && CoverImage(list, 300)?.Source is null);
        Check(ReferenceEquals(favoritesPage, await SelectCoverTab<FavouritePlayListPage>("favourite")),
            "returning after scrolling reuses favorites");
        await VerifyCoverRows(list, distant, "cached favorites at saved offset");
        Check(Math.Abs(scroll.VerticalOffset - 18000) < 1, "cached covers load at the saved nonzero offset");

        Check(scroll.ChangeView(null, 0, null, true), "favorites can scroll to the top");
        await Wait(() => scroll.VerticalOffset == 0);
        await VerifyFirstCoverRows(list, "favorites after scrolling back");

        CoverLoadQueue.Hold = true;
        int holdEvent = CoverLoadQueue.Events.Count;
        try
        {
            _all[1].ImageHash = "revision-after-scroll";
            await Wait(() => CoverLoadQueue.Events.Skip(holdEvent).Any(e => e.Id == _all[1].Id && e.Action == "request"));
            var browser = _shell.CurrentLibraryPage!;
            browser.SelectBarItem("album");
            browser.SelectBarItem("artist");
            browser.SelectBarItem("song");
            Check(CoverLoadQueue.HeldTokens.Count > 0 && CoverLoadQueue.HeldTokens.All(token => token.IsCancellationRequested) &&
                favoritesPage.IsLoaded && CoverImage(list, 0)?.Source is not null && CoverImage(list, 1)?.Source is not null,
                "fast tab changes synchronously cancel old cover requests while retaining covers before Unloaded");
            await Wait(() => CoverLoadQueue.Events.Skip(holdEvent).Any(e => e.Id == _all[1].Id && e.Action == "cancel"));
        }
        finally
        {
            CoverLoadQueue.Hold = false;
        }

        await Wait(() => ActiveTab is SongListPage { IsLoaded: true });
        await SelectCoverTab<FavouritePlayListPage>("favourite");
        await VerifyFirstCoverRows(list, "favorites after rapid tab changes");

        for (int round = 0; round < 3; round++)
        {
            var browser = _shell.CurrentLibraryPage!;
            var retainedRow0 = CoverImage(list, 0)?.Source;
            browser.SelectBarItem("song");
            browser.SelectBarItem("favourite");
            Check(retainedRow0 is not null && ReferenceEquals(CoverImage(list, 0)?.Source, retainedRow0),
                $"stationary same-turn switch preserves settled row 0 cover immediately {round + 1}");
            await VerifyFirstCoverRows(list, $"favorites after a stationary same-turn switch {round + 1}");
            Check(ReferenceEquals(CoverImage(list, 0)?.Source, retainedRow0),
                $"stationary same-turn switch reuses settled row 0 cover without reloading {round + 1}");
        }

        // Retained covers let the rapid switch checks above finish synchronously before WinUI
        // drains queued Unloaded/Loaded callbacks; let the canceled revision settle before holding.
        await Wait(() => favoritesPage.IsLoaded &&
            CoverImage(list, 1)?.Source is WriteableBitmap &&
            CoverLoadQueue.Events.Skip(holdEvent).Any(e => e.Id == _all[1].Id && e.Hash == "revision-after-scroll" && e.Action == "complete"));

        CoverLoadQueue.Hold = true;
        int sameTurnHoldEvent = CoverLoadQueue.Events.Count;
        int beforeSwitch;
        try
        {
            _all[1].ImageHash = "revision-same-turn";
            await Wait(() => CoverLoadQueue.Events.Skip(sameTurnHoldEvent)
                .Any(e => e.Id == _all[1].Id && e.Hash == "revision-same-turn" && e.Action == "request"));
            var previousRow1 = CoverImage(list, 1)?.Source;
            beforeSwitch = CoverLoadQueue.Events.Count;
            var browser = _shell.CurrentLibraryPage!;
            browser.SelectBarItem("song");
            browser.SelectBarItem("favourite");
            int uncanceled = CoverLoadQueue.HeldTokens.Count(token => !token.IsCancellationRequested);
            var currentRow1 = CoverImage(list, 1)?.Source;
            Check(CoverLoadQueue.HeldTokens.Count > 0 && uncanceled == 0,
                $"same-turn switch during an in-flight revision cancels held requests (held={CoverLoadQueue.HeldTokens.Count}, uncanceled={uncanceled})");
            Check(previousRow1 is not null,
                $"row 1 has an existing cover before same-turn switch (loaded={favoritesPage.IsLoaded}, events={string.Join(", ", CoverLoadQueue.Events.TakeLast(10).Select(e => $"{e.Id}:{e.Hash}:{e.Action}"))})");
            Check(ReferenceEquals(currentRow1, previousRow1),
                $"same-turn switch during an in-flight revision retains the existing cover (loaded={favoritesPage.IsLoaded}, currentNull={currentRow1 is null})");
        }
        finally
        {
            // Release the gate before yielding. The next dispatcher turn can already
            // enqueue fresh work, and a held fixture request only ends on cancellation.
            CoverLoadQueue.Hold = false;
        }
        await Wait(() => CoverLoadQueue.Events.Skip(beforeSwitch)
            .Any(e => e.Id == _all[1].Id && e.Hash == "revision-same-turn" && e.Action == "cancel"));
        int sameTurnCancelIndex = CoverLoadQueue.Events.FindIndex(beforeSwitch,
            e => e.Id == _all[1].Id && e.Hash == "revision-same-turn" && e.Action == "cancel");
        await Wait(() => CoverLoadQueue.Events.Skip(sameTurnCancelIndex + 1)
            .Any(e => e.Id == _all[1].Id && e.Hash == "revision-same-turn" && e.Action == "request"));
        await VerifyFirstCoverRows(list, "favorites after same-turn switch during revision");

        LibraryCoverScope.SetActive(favoritesPage, false);
        Check(favoritesPage.IsLoaded && CoverImage(list, 0)?.Source is not null,
            "deactivating a page scope retains displayed covers while waiting to unload");
        try
        {
            _shell.ShellFrame.Visibility = Visibility.Collapsed;
            await Wait(() => CoverImage(list, 0)?.Source is null);
            Check(true, "collapsing the host clears deferred scope covers immediately");
        }
        finally
        {
            _shell.ShellFrame.Visibility = Visibility.Visible;
            LibraryCoverScope.SetActive(favoritesPage, true);
        }
        await VerifyFirstCoverRows(list, "favorites after deferred scope clear on collapse");

        var beforeLeave = CoverImage(list, 0)?.Source;
        bool retainedAtDeactivation = false;
        var scope = LibraryCoverScope.Find(favoritesPage)!;
        void CheckLeaving()
        {
            if (!scope.IsActive && favoritesPage.IsLoaded)
                retainedAtDeactivation = beforeLeave is not null && ReferenceEquals(CoverImage(list, 0)?.Source, beforeLeave);
        }
        // ContentControl may unload synchronously, so observe the boundary while the view is still attached.
        scope.Changed += CheckLeaving;
        try { _shell.NavigateToFoldersPage(); }
        finally { scope.Changed -= CheckLeaving; }
        Check(retainedAtDeactivation && (!favoritesPage.IsLoaded || ReferenceEquals(CoverImage(list, 0)?.Source, beforeLeave)),
            "navigating away from library browse keeps displayed covers until Unloaded");
        await Wait(() => !favoritesPage.IsLoaded && CoverImage(list, 0)?.Source is null);
        Check(true, "leaving library browse clears covers after the page unloads");
        _shell.NavigateToMusicBrowsePage();
        await Wait(() => ActiveTab is FavouritePlayListPage { IsLoaded: true });
        await VerifyFirstCoverRows(list, "favorites after returning from folders");

        await CheckAncestorCollapseRecovery(favoritesPage, list);
        await CheckWindowHideRestoreRecovery(favoritesPage, list);
        await CheckWindowMinimizeRestoreRecovery(favoritesPage, list);
        await CheckCoverWindowClose(favoritesPage, list);
    }

    private async Task CheckAncestorCollapseRecovery(Page favoritesPage, ListView list)
    {
        var host = _shell.ShellFrame;
        var scroller = Find<ScrollViewer>(list);
        double offset = scroller.VerticalOffset;
        await Task.Delay(600);
        host.Visibility = Visibility.Collapsed;
        await Wait(() => CoverImage(list, 0)?.Source is null &&
            CoverImage(list, 1)?.Source is null &&
            CoverImage(list, 2)?.Source is null);
        host.Visibility = Visibility.Visible;
        await VerifyFirstCoverRows(list, "favorites after ancestor visibility restore without scrolling");
        Check(favoritesPage.IsLoaded && Math.Abs(scroller.VerticalOffset - offset) < 1,
            "restoring collapsed ancestor visibility reloads covers without scrolling");
    }

    private async Task CheckWindowHideRestoreRecovery(Page favoritesPage, ListView list)
    {
        var scroller = Find<ScrollViewer>(list);
        double offset = scroller.VerticalOffset;
        AppWindow.Hide();
        await Wait(() => CoverImage(list, 0)?.Source is null &&
            CoverImage(list, 1)?.Source is null &&
            CoverImage(list, 2)?.Source is null);
        AppWindow.Show(false);
        await VerifyFirstCoverRows(list, "favorites after AppWindow hide and Show(false) without scrolling");
        Check(favoritesPage.IsLoaded && Math.Abs(scroller.VerticalOffset - offset) < 1 && _foregroundViolations == 0,
            "restoring hidden window reloads covers in background without scrolling");
    }

    private async Task CheckWindowMinimizeRestoreRecovery(Page favoritesPage, ListView list)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var scroller = Find<ScrollViewer>(list);
        double offset = scroller.VerticalOffset;
        presenter.Minimize();
        await Wait(() => presenter.State == OverlappedPresenterState.Minimized);
        await Wait(() => CoverImage(list, 0)?.Source is null &&
            CoverImage(list, 1)?.Source is null &&
            CoverImage(list, 2)?.Source is null);
        presenter.Restore(false);
        await Wait(() => presenter.State != OverlappedPresenterState.Minimized);
        await VerifyFirstCoverRows(list, "favorites after OverlappedPresenter minimize and restore without scrolling");
        Check(favoritesPage.IsLoaded && Math.Abs(scroller.VerticalOffset - offset) < 1 && _foregroundViolations == 0,
            "restoring minimized window reloads covers in background without scrolling");
    }

    private async Task CheckNestedFolderRows()
    {
        var vm = WinUIMusicPlayer.App.Services.GetRequiredService<FolderViewModel>();
        var folder = new FolderBrowserNode(new(0, @"C:\fixture\folder", "Cover files"), null);
        var other = new FolderBrowserNode(new(0, @"C:\fixture\other", "Other files"), null);
        var folderSongs = Enumerable.Range(0, 10).Select(i => new Music
        {
            Id = 4000 + i,
            Title = "Duplicate title",
            Path = System.IO.Path.Combine(folder.Path, $"file{i}.flac"),
            FolderPath = folder.Path,
            CoverSourceStamp = i == 7 ? "fixture:no-cover" : ""
        }).ToArray();
        vm.Projection.Add(folder, folderSongs);
        vm.Projection.Add(other, [new Music { Id = 4200, Title = folderSongs[0].Title, FolderPath = other.Path }]);
        vm.VisibleNodes.Add(folder);
        vm.VisibleNodes.Add(other);
        _shell.NavigateToFoldersPage();
        var folderPage = (FolderBrowsePage)_shell.ShellFrame.Content;
        var tree = (ListView)folderPage.FindName("FolderTree");
        var detail = (MusicGroupDetailControl)folderPage.FindName("DetailView");
        var list = (ListView)detail.FindName("MusicListView");
        var outer = (ScrollViewer)detail.FindName("SongColumnsViewport");
        await Wait(() => tree.ContainerFromIndex(1) is ListViewItem { IsLoaded: true });
        tree.SelectedIndex = 0;
        await Wait(() => list.Items.Count == folderSongs.Length && list.IsLoaded && detail.Visibility == Visibility.Visible);
        var inner = Find<ScrollViewer>(list);
        var port = Find<ScrollContentPresenter>(outer);
        Check(!ReferenceEquals(inner, outer) && list.ItemsPanelRoot is ItemsStackPanel &&
            outer.ScrollableWidth > 0, "folder detail uses a horizontal clip around the virtualized vertical list in the right pane");
        await VerifyFolderRows("initial folder rows");
        Check(inner.VerticalOffset == 0 && inner.ScrollableHeight == 0,
            "all ten folder rows fit without a vertical scroll");

        var firstFrame = CoverFrame(list, 0)!;
        double hideCoversBy = firstFrame.TransformToVisual(port).TransformPoint(default).X + firstFrame.ActualWidth + 4;
        Check(outer.ChangeView(hideCoversBy, null, null, true), "the folder pane can scroll its art outside the horizontal clip");
        await Wait(() => Math.Abs(outer.HorizontalOffset - hideCoversBy) < 1 &&
            Enumerable.Range(0, folderSongs.Length).All(i => CoverImage(list, i) is { Source: null }));
        Check(outer.ChangeView(0, null, null, true) && inner.VerticalOffset == 0,
            "scrolling the folder columns back leaves the vertical list stationary");
        await VerifyFolderRows("folder rows after horizontal scrolling back");

        tree.SelectedIndex = 1;
        await Wait(() => list.Items.Count == 1 && ((Music)list.Items[0]).Id == 4200);
        tree.SelectedIndex = 0;
        await Wait(() => list.Items.Count == folderSongs.Length);
        await VerifyFolderRows("folder rows after changing nodes");

        for (int round = 1; round <= 3; round++)
        {
            await ReturnToLibraryFromFolder();
            _shell.NavigateToFoldersPage();
            await Wait(() => folderPage.IsLoaded && list.Items.Count == folderSongs.Length);
            Check(ReferenceEquals(folderPage, _shell.ShellFrame.Content) && ReferenceEquals(tree.SelectedItem, folder),
                "cached folder navigation restores the prior tree selection");
            await VerifyFolderRows($"cached folder rows at the restored node, visit {round}");
        }
        await ReturnToLibraryFromFolder();

        async Task ReturnToLibraryFromFolder()
        {
            _shell.NavigateToMusicBrowsePage();
            await Wait(() => _shell.CurrentLibraryPage is { IsLoaded: true } && !folderPage.IsLoaded);
        }

        async Task VerifyFolderRows(string stage)
        {
            int[] missing = [];
            try
            {
                await Wait(() =>
                {
                    missing = Enumerable.Range(0, folderSongs.Length).Where(i => !IsExpectedCover(i)).ToArray();
                    return missing.Length == 0;
                });
            }
            catch (TimeoutException)
            {
                var descriptions = missing.Select(index => CoverImage(list, index) is { } image
                    ? $"{index}: {image.Source?.GetType().Name ?? "no source"}, opacity {image.Opacity}"
                    : $"{index}: missing Image");
                throw new InvalidOperationException($"{stage} missing or incorrect covers at rows {string.Join(", ", descriptions)}");
            }
            Check(true, $"{stage} show the nine correct distinct file covers and leave one genuine empty cover");

            bool IsExpectedCover(int index)
            {
                if (CoverFrame(list, index) is not { IsLoaded: true } frame || TryFind<Image>(frame) is not { IsLoaded: true } image)
                    return false;
                Point location = frame.TransformToVisual(port).TransformPoint(default);
                if (location.X < 0 || location.Y < 0 || location.X + frame.ActualWidth > port.ActualWidth ||
                    location.Y + frame.ActualHeight > port.ActualHeight) return false;
                if (index == 7) return image.Source is null;
                if (image is not { Source: WriteableBitmap art, Visibility: Visibility.Visible, Opacity: >= 0.99 }) return false;
                using var pixels = art.PixelBuffer.AsStream();
                return pixels.ReadByte() == folderSongs[index].Id % 251;
            }
        }
    }

    private void MoveCoverFixtureToDisplay(nint hwnd, int wantedScale)
    {
        var displays = DisplayArea.FindAll();
        for (int index = 0; index < displays.Count; index++)
        {
            var bounds = displays[index].WorkArea;
            var rect = new RectInt32(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y + bounds.Height);
            nint monitor = MonitorFromRect(in rect, 0);
            if (monitor == 0 || GetScaleFactorForMonitor(monitor, out int scale) != 0 || scale != wantedScale) continue;

            // A real monitor supplies WinUI's scale. Keep the test window invisible and nonactivating there.
            nint region = CreateRectRgn(0, 0, 0, 0);
            if (region == 0 || SetWindowRgn(hwnd, region, false) == 0)
            {
                if (region != 0) DeleteObject(region);
                throw new InvalidOperationException("Could not clip the cover fixture window");
            }

            AppWindow.MoveAndResize(new(bounds.X + 16, bounds.Y + 16, 1060, 780));
            return;
        }

        throw new InvalidOperationException($"No connected display is at {wantedScale}% scale");
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromRect(in RectInt32 rect, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetScaleFactorForMonitor(nint monitor, out int factor);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);

    private async Task CheckExplicitCoverBehaviorRemoval(ListView list)
    {
        var image = CoverImage(list, 0)!;
        var behaviors = Interaction.GetBehaviors(image);
        var behavior = (AlbumCoverBehavior)behaviors[0];
        CoverLoadQueue.Hold = true;
        try
        {
            int index = CoverLoadQueue.HeldTokens.Count;
            _all[0].ImageHash = "before-explicit-removal";
            await Wait(() => CoverLoadQueue.HeldTokens.Count > index);
            behaviors.Remove(behavior);
            Check(image.IsLoaded && behavior.AssociatedObject is null && image.Source is null &&
                CoverLoadQueue.HeldTokens[index].IsCancellationRequested,
                "explicitly removing an active behavior detaches it and cancels its request");
        }
        finally
        {
            CoverLoadQueue.Hold = false;
            behaviors.Add(behavior);
        }
        await VerifyFirstCoverRows(list, "songs after replacing the explicitly removed behavior");
    }

    private async Task CheckCoverWindowClose(Page favoritesPage, ListView list)
    {
        // Keep the UI dispatcher alive while WinUI sends the closing window's Unloaded events.
        var keeper = new Window();
        nint keeperHwnd = WinRT.Interop.WindowNative.GetWindowHandle(keeper);
        Native.SetWindowLongPtr(keeperHwnd, -20, (nint)((Native.GetWindowLongPtr(keeperHwnd, -20).ToInt64() | 0x08000000L | 0x80L) & ~0x40000L));
        // WS_EX_TOOLWINDOW already hides the helper window from switchers when SetShownInSwitchers returns E_NOTIMPL.
        try { keeper.AppWindow.IsShownInSwitchers = false; }
        catch (Exception ex) when (ex is NotImplementedException or COMException) { }
        keeper.AppWindow.Move(new(-20000, -20000));
        keeper.AppWindow.Show(false);
        var dispatcher = DispatcherQueue;
        CoverLoadQueue.Hold = true;
        try
        {
            int index = CoverLoadQueue.HeldTokens.Count;
            _all[1].ImageHash = "before-window-close";
            await Wait(() => CoverLoadQueue.HeldTokens.Count > index);
            _coverWindowClosed = true;
            Close();
            await Wait(() => CoverLoadQueue.HeldTokens[index].IsCancellationRequested &&
                !favoritesPage.IsLoaded && CoverImage(list, 1)?.Source is null);
            Check(true, "closing the live window cancels pending cover work and releases its art");
        }
        finally
        {
            CoverLoadQueue.Hold = false;
            dispatcher.TryEnqueue(() => keeper.Close());
        }
    }

    private async Task<T> SelectCoverTab<T>(string tag) where T : Page
    {
        Selector.SelectedItem = _shell.CurrentLibraryPage!.SelectorItem(tag);
        await Wait(() => ActiveTab is T { IsLoaded: true } && Equals(Selector.SelectedItem?.Tag, tag));
        return (T)ActiveTab!;
    }

    private async Task CheckGroupCoverGrid<T>(string tag, string gridName, CollectionViewSource source) where T : Page
    {
        var groups = source.Source;
        source.Source = null;
        var page = await SelectCoverTab<T>(tag);
        var zoom = (SemanticZoom)page.FindName("BrowseZoom");
        var grid = (GridView)zoom.ZoomedInView;
        Check(grid.Name == gridName && zoom.IsZoomedInViewActive && grid.IsActiveView && grid.Items.Count == 0,
            $"the actual {tag} GridView is active before its grouped items are published");

        source.Source = groups;
        await VerifyCoverTiles(grid, $"{tag} initial grid");
        var scroll = Find<ScrollViewer>(grid);
        Check(scroll.VerticalOffset == 0, $"{tag} first screen covers loaded without scrolling");

        await SelectCoverTab<SongListPage>("song");
        Check(ReferenceEquals(page, await SelectCoverTab<T>(tag)), $"{tag} reuses its cached grid page");
        await VerifyCoverTiles(grid, $"{tag} cached grid at zero offset");
        Check(scroll.VerticalOffset == 0, $"{tag} tab switch preserves the initial scroll position");

        var first = CoverTile(grid, 0)!.Value;
        var representative = first.Card.Music!;
        Check(((ILibraryTab)page).Views.Detail is null && TryFind<Button>(first.Card) is null,
            $"{tag} browsing creates neither detail nor inactive card buttons");
        // Drive the same action state used by focus, hover and touch without
        // activating the off-screen window during the minimize/restore test.
        first.Card.SetActionsActive(true);
        await Wait(() => TryFind<Button>(first.Card) is { IsTabStop: true });
        var play = (Button)first.Card.FindName("PlayBtn");
        var more = (Button)first.Card.FindName("MoreBtn");
        Check(ReferenceEquals(play.CommandParameter, representative) && more.Flyout is MenuFlyout && more.IsTabStop,
            $"{tag} first activation reveals the correct play target and menu");
        first.Card.SetActionsActive(false);
        await Wait(() => !play.IsTabStop && !more.IsTabStop);
        var realSong = representative.ArtistTileSource ?? representative;
        string hash = "cover-revision-" + tag;
        int revisionEvent = CoverLoadQueue.Events.Count;
        realSong.ImageHash = hash;
        await Wait(() => CoverLoadQueue.Events.Skip(revisionEvent).Any(e => e.Id == realSong.Id &&
            e.Hash == hash && e.Action == "complete"));
        Check(true, $"{tag} observes a cover revision on the actual representative song");

        zoom.IsZoomedInViewActive = false;
        await Wait(() => ((GridView)zoom.ZoomedOutView).IsActiveView);
        zoom.IsZoomedInViewActive = true;
        await Wait(() => grid.IsActiveView);
        await VerifyCoverTiles(grid, $"{tag} after returning from its letter index");

        Check(scroll.ChangeView(null, 1610, null, true), $"{tag} grid can scroll beyond its first screen");
        await Wait(() => Math.Abs(scroll.VerticalOffset - 1610) < 1);
        int firstVisible = await VerifyCoverTiles(grid, $"{tag} distant grid");
        Check(firstVisible >= 16, $"{tag} validates recycled grid containers");

        // Repeated viewport-sized jumps must resume the final visible covers even if no
        // further layout, scroll, or navigation event fires after the burst.
        foreach (double offset in new[] { 0d, 1610d, 0d, 1610d })
        {
            Check(scroll.ChangeView(null, offset, null, true), $"{tag} accepts a rapid jump to {offset}");
            await Wait(() => Math.Abs(scroll.VerticalOffset - offset) < 1);
            await Task.Delay(32);
        }
        await VerifyCoverTiles(grid, $"{tag} after a burst of rapid jumps");
        await SelectCoverTab<SongListPage>("song");
        await Wait(() => !page.IsLoaded);
        Check(ReferenceEquals(page, await SelectCoverTab<T>(tag)), $"{tag} detaches and reattaches the same scrolled page");
        await VerifyCoverTiles(grid, $"{tag} cached grid at a nonzero offset");
        Check(Math.Abs(scroll.VerticalOffset - 1610) < 1, $"{tag} cached grid preserves its scrolling position");

        Check(((ILibraryTab)page).Views.Detail is null, $"{tag} scrolling and zooming leave detail uncreated");
        switch (page)
        {
            case AlbumPage album:
                _app.CurrentAlbumObj = representative;
                album.EnterDetailFromCrossLink();
                break;
            case ArtistPage artist:
                _app.CurrentArtistObj = representative;
                artist.EnterDetailFromCrossLink();
                break;
        }
        var detail = ((ILibraryTab)page).Views.Detail ?? throw new InvalidOperationException($"{tag} missed detail creation");
        var image = (Image)detail.FindName("DetailCoverImage");
        detail.ViewModel.CoverSource = realSong;
        await Wait(() => detail.Opacity == 1 && MatchesCover(image, realSong.Id));
        Check(true, $"{tag} detail displays the representative artwork in its fixed header on entry");

        var host = _shell.ShellFrame;
        await Task.Delay(600);
        host.Visibility = Visibility.Collapsed;
        await Wait(() => image.Source is null);
        host.Visibility = Visibility.Visible;
        await Wait(() => detail.Opacity == 1 && MatchesCover(image, realSong.Id));
        Check(true, $"{tag} detail restores its fixed header artwork after shell collapse without scrolling");

        var next = CoverTile(grid, firstVisible)!.Value.Card.Music!;
        var nextSong = next.ArtistTileSource ?? next;
        detail.ViewModel.CoverSource = nextSong;
        await Wait(() => MatchesCover(image, nextSong.Id));
        Check(true, $"{tag} detail updates its header when its representative changes");
        detail.ViewModel.CoverSource = null;
        await Wait(() => image.Source is null);
        if (page is AlbumPage albumPage) albumPage.CollapseDetail();
        if (page is ArtistPage artistPage) artistPage.CollapseDetail();

        static bool MatchesCover(Image image, int musicId)
        {
            if (image.Source is not WriteableBitmap bitmap) return false;
            using var pixels = bitmap.PixelBuffer.AsStream();
            return pixels.ReadByte() == musicId % 251;
        }
    }

    private async Task<int> VerifyCoverTiles(GridView grid, string stage)
    {
        var elapsed = Stopwatch.StartNew();
        await Wait(() => grid.ItemsPanelRoot is ItemsWrapGrid { FirstVisibleIndex: >= 0 });
        var panel = (ItemsWrapGrid)grid.ItemsPanelRoot;
        var port = Find<ScrollContentPresenter>(grid);
        var positions = new List<Point>();
        var missing = new List<int>();
        try
        {
            await Wait(() =>
            {
                positions.Clear();
                missing.Clear();
                for (int index = panel.FirstVisibleIndex; index >= 0 && index <= panel.LastVisibleIndex; index++)
                {
                    if (CoverTile(grid, index) is not { } tile || tile.Frame.ActualWidth == 0)
                    {
                        missing.Add(index);
                        continue;
                    }
                    var bounds = tile.Frame.TransformToVisual(port)
                        .TransformBounds(new Rect(0, 0, tile.Frame.ActualWidth, tile.Frame.ActualHeight));
                    if (bounds.Right <= 0 || bounds.Bottom <= 0 || bounds.X >= port.ActualWidth || bounds.Y >= port.ActualHeight) continue;
                    positions.Add(new(bounds.X, bounds.Y));
                    if (tile.Image.Source is not WriteableBitmap bitmap || tile.Card.Music is not { } music ||
                        bitmap.PixelWidth != (int)Math.Ceiling(158 * grid.XamlRoot.RasterizationScale))
                    {
                        missing.Add(index);
                        continue;
                    }
                    using var pixels = bitmap.PixelBuffer.AsStream();
                    if (pixels.ReadByte() != music.Id % 251) missing.Add(index);
                }
                return missing.Count == 0 && positions.Select(point => point.X).Distinct().Count() >= 2 &&
                    positions.Select(point => point.Y).Distinct().Count() >= 2;
            });
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException($"{stage} shows {positions.Count} cover frames but is missing indexes {string.Join(", ", missing)}");
        }

        Check(positions.Select(point => point.X).Distinct().Count() >= 2 && positions.Select(point => point.Y).Distinct().Count() >= 2,
            $"{stage} loads the correct cover for all {positions.Count} visible cards across rows and columns");
        _measurements.Add(new { Stage = stage, CoverMs = elapsed.Elapsed.TotalMilliseconds, Scale = grid.XamlRoot.RasterizationScale });
        return panel.FirstVisibleIndex;
    }

    private static (MusicGroupGridCardControl Card, FrameworkElement Frame, Image Image)? CoverTile(GridView grid, int index) =>
        grid.ContainerFromIndex(index) is GridViewItem { IsLoaded: true } item &&
        TryFind<MusicGroupGridCardControl>(item) is { } card && TryFind<Image>(card) is { } image &&
        VisualTreeHelper.GetParent(image) is FrameworkElement frame ? (card, frame, image) : null;

    private Task VerifyFirstCoverRows(ListView list, string stage) => VerifyCoverRows(list, [0, 1, 2], stage);

    private async Task VerifyCoverRows(ListView list, int[] indexes, string stage)
    {
        var elapsed = Stopwatch.StartNew();
        await Wait(() => indexes.All(i => CoverImage(list, i) is not null));
        double realizedMs = elapsed.Elapsed.TotalMilliseconds;
        var frame = CoverFrame(list, indexes[0])!;
        double scale = frame.XamlRoot.RasterizationScale;
        int expectedPixels = (int)Math.Ceiling(52 * scale);
        try
        {
            await Wait(() => indexes.All(i => (CoverImage(list, i)?.Source as WriteableBitmap)?.PixelWidth == expectedPixels));
        }
        catch (TimeoutException)
        {
            var requests = CoverLoadQueue.Events.TakeLast(30).Select(e => $"{e.Id}/{e.Size}/{e.Action}");
            throw new InvalidOperationException($"{stage} timed out at offset {Find<ScrollViewer>(list).VerticalOffset}, events {string.Join(", ", requests)}");
        }

        Check(indexes.All(i => CoverFrame(list, i)!.ActualWidth == 52),
            $"{stage} has the expected images and sizing");
        _measurements.Add(new { Stage = stage, RealizedMs = realizedMs, CoverMs = elapsed.Elapsed.TotalMilliseconds, Scale = scale, Pixels = expectedPixels });
    }

    private static FrameworkElement? CoverFrame(ListView list, int index) =>
        list.ContainerFromIndex(index) is ListViewItem item && TryFind<MusicListRowControl>(item) is { } row
            ? row.CoverElement : null;

    private static Image? CoverImage(ListView list, int index) =>
        CoverFrame(list, index) is { } frame ? TryFind<Image>(frame) : null;
}
#endif

#if LIBRARY_COVER_CHECK
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;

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
        _app.SelectedPlaybackMusic = _all[1];
        var songList = Songs(ActiveTab!);
        await VerifyFirstCoverRows(songList, "initial songs");
        await CheckExplicitCoverBehaviorRemoval(songList);

        await VerifyFirstCoverTile(await SelectCoverTab<AlbumPage>("album"), "AlbumGridView", "albums");
        await VerifyFirstCoverTile(await SelectCoverTab<ArtistPage>("artist"), "ArtistsGridView", "artists");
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
            Check(CoverLoadQueue.HeldTokens.Count > 0 && CoverLoadQueue.HeldTokens.All(token => token.IsCancellationRequested),
                "fast tab changes synchronously cancel old cover requests before Unloaded");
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
            browser.SelectBarItem("song");
            browser.SelectBarItem("favourite");
            await VerifyFirstCoverRows(list, $"favorites after a stationary same-turn switch {round + 1}");
        }

        await CheckCoverWindowClose(favoritesPage, list);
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
        keeper.AppWindow.IsShownInSwitchers = false;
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

    private async Task VerifyFirstCoverTile(Page page, string gridName, string stage)
    {
        var grid = (GridView)page.FindName(gridName);
        var stopwatch = Stopwatch.StartNew();
        await Wait(() => grid.ContainerFromIndex(0) is GridViewItem item &&
            TryFind<MusicGroupGridCardControl>(item) is { } card && TryFind<Image>(card)?.Source is WriteableBitmap);
        Check(true, $"{stage} loads the first grid cover without scrolling");
        _measurements.Add(new { Stage = stage, CoverMs = stopwatch.Elapsed.TotalMilliseconds, Scale = grid.XamlRoot.RasterizationScale });
    }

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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;

namespace WinUIMusicPlayer;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(parameters =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
    }
}

public sealed partial class App : Application
{
    public static IServiceProvider Services { get; } = new ServiceCollection().BuildServiceProvider();
    public static ILogger<T> GetLogger<T>() => NullLogger<T>.Instance;
    internal static Func<int, Music?>? LegacyCoverLookup;
    public static Window MainWindow { get; private set; } = null!;
    private readonly string _resultPath = Path.Combine(AppContext.BaseDirectory, "result.txt");

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            File.AppendAllText(_resultPath, "UNHANDLED: " + args.Exception);
            Environment.Exit(1);
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        File.WriteAllText(_resultPath, "STARTED\n");
        try
        {
            string fixture = Path.Combine(AppContext.BaseDirectory, "cover-fixture");
            Directory.CreateDirectory(fixture);
            AppSettings.MusicCoverCache = Path.Combine(fixture, "cache");
            var library = new LibraryState();
            var queries = new LibraryQueries(library);
            var page = new PlayListPage();
            var playlists = page.ViewModel.AppViewModel.AllPlayList;
            var playlist = new PlayList { Id = 1, Name = "Existing playlist", SongCount = 2 };
            var empty = new PlayList { Id = 2, Name = "Empty playlist" };
            var imported = new PlayList { Id = 4, Name = "Offline M3U8", CreationOrigin = PlaylistCreationOrigin.M3u8 };
            playlists.Add(playlist);
            playlists.Add(empty);
            playlists.Add(imported);
            LegacyCoverLookup = id => playlists.FirstOrDefault(p => p.Id == id)?.CoverMusic;
            var host = new Grid();
            host.Children.Add(page);
            MainWindow = new Window { Content = host, Title = "Playlist cover regression" };
            MainWindow.AppWindow.Resize(new Windows.Graphics.SizeInt32(700, 500));
            MainWindow.AppWindow.Move(new Windows.Graphics.PointInt32(-10000, -10000));
            MainWindow.Activate();
            await Until(() => CoverImage(page.TestGrid, playlist) != null, "card renders before library and mappings");
            Check(CoverImage(page.TestGrid, playlist)!.Source == null, "initial placeholder is empty");

            // Prime the empty index, then deliver the library/mapping asynchronously like startup.
            queries.FindById(1);
            var first = new Music { Id = 1, Path = await CreateCoverAsync(fixture, "first", 2, blue: 20, green: 210, red: 30) };
            var second = new Music { Id = 2, Path = await CreateCoverAsync(fixture, "second", 3, blue: 220, green: 40, red: 30) };
            var mappings = await Task.Run(() => new List<PlayListMusic>
            {
                new() { PlayListId = 1, MusicId = 1, Order = 1 },
                new() { PlayListId = 1, MusicId = 2, Order = 2 },
                new() { PlayListId = 1, MusicId = 999, Order = 3 },
            });
            library.Replace([first, second]);
            int uiThread = Environment.CurrentManagedThreadId;
            int coverChanges = 0;
            playlist.PropertyChanged += (_, e) =>
            {
                Check(Environment.CurrentManagedThreadId == uiThread, "property notification stays on UI thread");
                if (e.PropertyName == nameof(PlayList.CoverMusic)) coverChanges++;
            };
            PlaylistSummaryProjection.Refresh(playlists, mappings, queries);
            await UntilGridCoverColorAsync(() => CoverImage(page.TestGrid, playlist), blue: 220, green: 40, red: 30,
                "late mapping updates existing card without changing Id or persisted SongCount");
            Check(playlist.SongCount == 2 && empty.CoverMusic == null, "missing tracks and empty playlists are handled");
            Check(coverChanges == 1, "cover change is notified independently of song count");

            var initialGridSource = CoverImage(page.TestGrid, playlist)!.Source!;
            mappings[0].Order = 4;
            PlaylistSummaryProjection.Refresh(playlists, mappings, queries);
            await UntilGridCoverColorAsync(() => CoverImage(page.TestGrid, playlist), blue: 20, green: 210, red: 30,
                "reorder updates cover with unchanged count", previousSource: initialGridSource);
            var reorderedGridSource = CoverImage(page.TestGrid, playlist)!.Source!;
            library.Replace([second]);
            PlaylistSummaryProjection.Refresh(playlists, mappings, queries);
            await UntilGridCoverColorAsync(() => CoverImage(page.TestGrid, playlist), blue: 220, green: 40, red: 30,
                "library deletion selects remaining track", previousSource: reorderedGridSource);
            Check(playlist.SongCount == 1, "deleted library track leaves count consistent");
            await CheckDetailCoverAsync(host, page, playlist, first, second);

            var newlyAdded = new PlayList { Id = 3, Name = "New playlist" };
            playlists.Add(newlyAdded);
            mappings.Add(new() { PlayListId = 3, MusicId = 2, Order = 1 });
            PlaylistSummaryProjection.Refresh(playlists, mappings, queries);
            await UntilGridCoverColorAsync(() => CoverImage(page.TestGrid, newlyAdded), blue: 220, green: 40, red: 30,
                "new playlist gets cover");
            var offline = new PlayListMusic { PlayListId = imported.Id, M3u8Path = "offline.wav", Order = 1 };
            mappings.Add(offline);
            PlaylistSummaryProjection.Refresh(playlists, mappings, queries);
            Grid? ImportedCard() => (page.TestGrid.ContainerFromItem(imported) as GridViewItem)?.ContentTemplateRoot as Grid;
            bool PlayEnabled() => ImportedCard()?.FindName("PlayBtn") is Button { IsEnabled: true };
            await Until(() => ImportedCard()?.FindName("PlayBtn") is Button { IsEnabled: false } &&
                imported.SongCount == 1 && imported.CoverMusic is null, "offline-only imported playlist keeps its count and disables the card's play button");
            Check(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(ImportedCard()!).Contains("Imported from an M3U8 file"),
                "M3U8 source is visible to assistive technology");

            offline.RequestedMusicId = second.Id;
            offline.M3u8Path = second.Path;
            PlaylistSummaryProjection.Refresh(playlists, mappings, queries);
            await Until(() => PlayEnabled() && imported.SongCount == 1,
                "recovered media re-enables the card's play button without changing occurrence count");

            page.ViewModel.PlaylistNoticeTitle = "M3U8 import results";
            page.ViewModel.PlaylistNoticeMessage = "2 imported";
            page.ViewModel.IsPlaylistNoticeOpen = true;
            var pageGrid = (Grid)page.Content;
            var notice = pageGrid.Children.OfType<InfoBar>().Single();
            await Until(() => notice.IsOpen && notice.Message == "2 imported", "import results reach the actual page InfoBar");
            notice.IsOpen = false;
            await Until(() => !page.ViewModel.IsPlaylistNoticeOpen, "closing results resets the ViewModel notification state");
            File.AppendAllText(_resultPath, "PASS: M3U8 card plays only after recovery, source accessibility and the import results InfoBar.\n");

            mappings.Clear();
            PlaylistSummaryProjection.Refresh(playlists, mappings, queries);
            await Until(() => CoverImage(page.TestGrid, playlist)?.Source == null && playlist.SongCount == 0, "removing all members clears cover");

            var table = new SQLite.TableMapping(typeof(PlayList));
            Check(table.Columns.All(c => c.Name != nameof(PlayList.CoverMusic)), "cover projection is not a database column");
            await CheckHoverLifecycleAsync(host, page, playlist);
            await PlaylistOrderChecks.RunAsync(page, _resultPath);
            File.AppendAllText(_resultPath, "PASS: real card XAML, image behavior, late data, reorder, library removal, new/empty playlists, notifications and SQLite Ignore.\n");
            File.AppendAllText(_resultPath, "PASS: hover survives rapid reentry and resets on actual unload and container recycle.\n");
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 1;
            File.AppendAllText(_resultPath, "FAIL: " + ex);
        }
        finally
        {
            MainWindow?.Close();
            await CoverLoadQueue.ShutdownAsync();
            Exit();
        }
    }

    private static async Task CheckDetailCoverAsync(Grid host, PlayListPage page, PlayList playlist, Music first, Music second)
    {
        var detail = new PlaylistDetailControl();
        detail.ViewModel.DisplayedPlayList = playlist;
        detail.ViewModel.CoverSource = first;
        var image = (Image)detail.FindName("DetailCoverImage");
        host.Children.Remove(page);
        host.Children.Add(detail);
        await Until(() => HasCover(image, 2), "fixed playlist detail header displays the first cover without scrolling");
        detail.ViewModel.CoverSource = second;
        await Until(() => HasCover(image, 3), "fixed playlist detail header updates after a cover replacement");
        detail.ViewModel.CoverSource = null;
        await Until(() => image.Source is null, "fixed playlist detail header clears when no song can supply a cover");
        host.Children.Remove(detail);
        host.Children.Add(page);
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "result.txt"),
            "PASS: production PlaylistDetailControl XAML renders, replaces and clears its fixed header cover.\n");
    }

    private static async Task CheckHoverLifecycleAsync(Grid host, PlayListPage page, PlayList playlist)
    {
        var grid = page.TestGrid;
        var tracker = CoverGridItemHover.For(grid);
        GridViewItem? Item() => grid.ContainerFromItem(playlist) as GridViewItem;
        Border Background(GridViewItem item) => (Border)((Grid)item.ContentTemplateRoot).FindName("CoverGridHoverBackground");

        var first = Item()!;
        Check(CoverGridItemHover.GetIsEnabled(first), "the native item style installs the shared pointer handlers");
        var card = (Grid)first.ContentTemplateRoot;
        Check(Background(first).OpacityTransition is null
            && card.FindName("CoverHoverTint") is Border { OpacityTransition: null }
            && card.FindName("ActionOverlay") is Grid { OpacityTransition: null },
            "the hover background, cover tint and playlist actions change without a fade");
        tracker.Enter(first);
        Check(Background(first).Opacity == 1, "a realized card highlights");

        var next = (GridViewItem)grid.ContainerFromIndex(1);
        tracker.Enter(next);
        tracker.Leave(first);
        Check(Background(first).Opacity == 0 && Background(next).Opacity == 1, "hover switches cards in the same UI turn");
        tracker.Enter(first);

        // Reattach the same visual before Windows dispatches all pending load notifications.
        var otherPage = new Grid();
        host.Children.Remove(page);
        host.Children.Add(otherPage);
        host.Children.Remove(otherPage);
        host.Children.Add(page);
        await Until(() => Item() is { IsLoaded: true, ContentTemplateRoot: Grid }, "reentry restores the cached card");
        var current = Item()!;
        tracker.Enter(current);
        await Task.Delay(150);
        Check(CoverGridItemHover.GetIsEnabled(current) && ReferenceEquals(tracker.Card, current.ContentTemplateRoot)
            && Background(current).Opacity == 1, "a queued unload cannot clear the card highlighted after rapid A to B to A");

        host.Children.Remove(page);
        await Until(() => !grid.IsLoaded && tracker.Card is null, "detaching the grid releases its active card");
        Check(Background(current).Opacity == 0, "the departing template no longer carries hover opacity");

        host.Children.Add(page);
        await Until(() => Item() is { IsLoaded: true, ContentTemplateRoot: Grid }, "fresh attachment restores the item container");
        current = Item()!;
        tracker.Enter(current);
        Check(Background(current).Opacity == 1, "hover recovers after a full detach and reattach");
        page.ViewModel.AppViewModel.AllPlayList.Remove(playlist);
        await Until(() => tracker.Card is null, "native container recycling clears the hovered item");
    }

    private static async Task<string> CreateCoverAsync(string directory, string name, int size, byte blue, byte green, byte red)
    {
        string path = Path.Combine(directory, name + ".png");
        using var stream = File.Create(path);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
        var pixels = new byte[size * size * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = blue;
            pixels[i + 1] = green;
            pixels[i + 2] = red;
            pixels[i + 3] = 255;
        }
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)size, (uint)size, 96, 96, pixels);
        await encoder.FlushAsync();
        return path;
    }

    private static async Task UntilGridCoverColorAsync(
        Func<Image?> getImage, byte blue, byte green, byte red, string message, ImageSource? previousSource = null)
    {
        string lastState = "no-image";
        long end = Environment.TickCount64 + 10_000;
        while (Environment.TickCount64 < end)
        {
            var image = getImage();
            if (image is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0, Opacity: >= 0.99, Source: SoftwareBitmapSource current } &&
                (previousSource is null || !ReferenceEquals(current, previousSource)))
            {
                try
                {
                    var rendered = new RenderTargetBitmap();
                    await rendered.RenderAsync(image);
                    if (rendered.PixelWidth > 0 && rendered.PixelHeight > 0)
                    {
                        byte[] pixels = (await rendered.GetPixelsAsync()).ToArray();
                        int center = (rendered.PixelHeight / 2 * rendered.PixelWidth + rendered.PixelWidth / 2) * 4;
                        if (center + 3 < pixels.Length)
                        {
                            byte b = pixels[center];
                            byte g = pixels[center + 1];
                            byte r = pixels[center + 2];
                            byte a = pixels[center + 3];
                            lastState = $"{rendered.PixelWidth}x{rendered.PixelHeight} BGRA=({b},{g},{r},{a})";
                            if (a >= 240 && Math.Abs(b - blue) <= 15 &&
                                Math.Abs(g - green) <= 15 && Math.Abs(r - red) <= 15)
                                return;
                        }
                    }
                    else
                    {
                        lastState = $"rendered {rendered.PixelWidth}x{rendered.PixelHeight}";
                    }
                }
                catch (Exception ex)
                {
                    lastState = ex.GetType().Name + ": " + ex.Message;
                }
            }
            else
            {
                lastState = image is null ? "null-image"
                    : $"loaded={image.IsLoaded}, size={image.ActualWidth:F0}x{image.ActualHeight:F0}, opacity={image.Opacity:F2}, src={image.Source?.GetType().Name ?? "null"}";
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"{message} (expected BGR=({blue},{green},{red}), last={lastState})");
    }

    private static bool HasCover(Image? image, int size) =>
        image is { ActualWidth: > 0, ActualHeight: > 0, Source: WriteableBitmap bitmap } &&
        bitmap.PixelWidth == size && bitmap.PixelHeight == size;

    private static Image? CoverImage(GridView grid, PlayList playlist)
        => grid.ContainerFromItem(playlist) is DependencyObject container ? FindImage(container) : null;

    private static Image? FindImage(DependencyObject node)
    {
        if (node is Image image) return image;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindImage(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        long end = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < end) await Task.Delay(20);
        Check(condition(), message);
    }
}

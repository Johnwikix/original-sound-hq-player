using AnimatedWin2dControls.Impressionist;
using CommunityToolkit.WinUI;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer;

public sealed partial class App
{
    private static Music QueuedCover(int id, string hash = "") =>
        new() { Id = id, SourceId = 1, Path = $"fixture-{id}", ImageHash = hash };

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<bool> Canceled(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { return true; }
        return false;
    }

    private static async Task<byte[]> MakeArtwork(int width, int height, byte green)
    {
        using var stream = new MemoryStream();
        using var randomAccess = stream.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, randomAccess);
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 1] = green;
            pixels[i + 3] = 255;
        }
        pixels[7] = 0;
        pixels[5] = 0;
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        return stream.ToArray();
    }

    private async Task CheckQueueLifecycleAsync(Frame frame)
    {
        var png = await MakeArtwork(150, 150, 128);
        var otherPng = await MakeArtwork(150, 150, 64);
        string oldRoot = AppSettings.MusicCoverCache;
        AppSettings.MusicCoverCache = Path.Combine(oldRoot, Guid.NewGuid().ToString("N"));
        try
        {
            await CheckQueueCancellationAndVersionAsync(png, otherPng);
            await CheckQueueDimensionsAsync();
            await CheckQueueFullAsync(png);
            await CheckQueueCacheDuringStalledReadsAsync(png);
            await CheckQueueForegroundAsync(png);
            await CheckLegacyThumbnailAsync();
            await CheckArbitraryLegacyThumbnailAsync();
            await CheckTransientQueueFailureAsync(png);
            await CheckVisibleCoversAsync(frame, new ListView(), png, otherPng);
            await CheckVisibleCoversAsync(frame, new GridView(), png, otherPng);
            await CheckNestedScrollViewItemsRepeaterAsync(frame, png);
            await CheckFixedArtworkAsync(frame, png);
            await CheckWindowResizeRetryAfterFailureAsync(frame, png);
            await CheckQueueAllocationAsync(png);
            await CheckQueueShutdownAsync(png);
        }
        finally
        {
            ToolUtils.TestRead = null;
            AppSettings.MusicCoverCache = oldRoot;
        }
    }

    private async Task CheckQueueDimensionsAsync()
    {
        var tiny = await MakeArtwork(2, 1, 128);
        var portrait = await MakeArtwork(120, 600, 128);
        ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(
            new CoverData(request.Id == 2050 ? tiny : portrait, request));
        var small = await CoverLoadQueue.EnqueueArtworkAsync(QueuedCover(2050), default, CoverLoadQueue.CoverSize);
        var tall = await CoverLoadQueue.EnqueueArtworkAsync(QueuedCover(2051), default, CoverLoadQueue.CoverSize);
        Check(small is { Source: SoftwareBitmapSource, PixelWidth: 2, PixelHeight: 1 } &&
            tall is { Source: SoftwareBitmapSource, PixelWidth: 30, PixelHeight: 150 },
            "WIC preserves small originals and bounds portraits by their longest edge");
        (small.Source as IDisposable)?.Dispose();
        (tall.Source as IDisposable)?.Dispose();
        Check(CoverLoadQueue.GetPhysicalSize(158, 158, 2, 150) == 320 &&
            CoverLoadQueue.GetPhysicalSize(52, 52, 1.25, 24) == 80 &&
            CoverLoadQueue.GetPhysicalSize(52, 52, 1.5, 24) == 80 &&
            CoverLoadQueue.GetPhysicalSize(52, 52, 1, 200) == 200 &&
            CoverLoadQueue.GetPhysicalSize(52, 52, 1, 0) == 1536,
            "physical pixel selection accounts for DPI, configured quality and the original-size budget");
    }

    private async Task CheckQueueCancellationAndVersionAsync(byte[] png, byte[] otherPng)
    {
        var music = QueuedCover(2000);
        var started = Signal();
        var release = Signal();
        var canceledWork = Signal();
        int reads = 0;
        ToolUtils.TestRead = async (request, token) =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                using var registration = token.Register(() => canceledWork.TrySetResult());
                started.TrySetResult();
                await release.Task;
            }
            return new CoverData(png, request);
        };
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        var first = CoverLoadQueue.EnqueueAsync(music, firstCancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = CoverLoadQueue.EnqueueAsync(music, secondCancellation.Token);
        firstCancellation.Cancel();
        Check(await Canceled(first) && !canceledWork.Task.IsCompleted && reads == 1,
            "canceling one shared waiter leaves the other waiting on the same read");
        secondCancellation.Cancel();
        Check(await Canceled(second), "the last waiter can leave independently");
        await canceledWork.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var rejoined = CoverLoadQueue.EnqueueAsync(music, default);
        release.SetResult();
        var rejoinedSource = await rejoined.WaitAsync(TimeSpan.FromSeconds(5));
        Check(rejoinedSource is SoftwareBitmapSource && reads == 2,
            "a waiter can rejoin while the retired request is still unwinding");
        (rejoinedSource as IDisposable)?.Dispose();

        music.ImageHash = "stale-fixture";
        started = Signal();
        release = Signal();
        ToolUtils.TestRead = async (request, _) =>
        {
            if (request.ImageHash != "stale-fixture") return new CoverData(otherPng, request);
            started.TrySetResult();
            await release.Task;
            return new CoverData(png, request);
        };
        var obsolete = CoverLoadQueue.EnqueueAsync(music, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        music.ImageHash = "current-fixture";
        release.SetResult();
        Check(await obsolete is null && !File.Exists(CoverLoadQueue.GetThumbCachePath("stale-fixture", 150)) &&
            !File.Exists(CoverLoadQueue.GetThumbCachePath("current-fixture", 150)),
            "bytes from an obsolete cover cannot publish an image or a thumbnail");
        var changed = (SoftwareBitmapSource?)await CoverLoadQueue.EnqueueAsync(music, default);
        var changedThumb = await CoverThumbnail.TryReadAsync(CoverLoadQueue.GetThumbCachePath("current-fixture", 150), 150, default);
        Check(changed is not null && changedThumb is { Bytes.Length: >= 4 } && changedThumb.Bytes[1] == 64,
            "the replacement hash publishes its own pixels");
        changed?.Dispose();

        var unidentified = QueuedCover(2001);
        ToolUtils.TestRead = async (request, _) =>
        {
            var accepted = await MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                unidentified.ImageHash = "discovered-fixture";
                return CoverRequest.Capture(unidentified);
            });
            return new CoverData(png, accepted);
        };
        var discovered = (SoftwareBitmapSource?)await CoverLoadQueue.EnqueueAsync(unidentified, default);
        var discoveredThumb = await CoverThumbnail.TryReadAsync(CoverLoadQueue.GetThumbCachePath("discovered-fixture", 150), 150, default);
        Check(discovered is not null && discoveredThumb is { Bytes.Length: >= 4 } && discoveredThumb.Bytes[1] == 128 &&
            File.Exists(CoverLoadQueue.GetThumbCachePath("discovered-fixture", 150)),
            "the reader can explicitly resolve an empty hash to the current first version");
        discovered?.Dispose();
    }

    private async Task CheckQueueFullAsync(byte[] png)
    {
        var started = Signal();
        var release = Signal();
        var order = new ConcurrentQueue<int>();
        ToolUtils.TestRead = async (request, token) =>
        {
            order.Enqueue(request.Id);
            if (request.Id == 3000)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return new CoverData(png, request);
        };
        var blocker = CoverLoadQueue.EnqueueAsync(QueuedCover(3000), default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var background = Enumerable.Range(3100, 90).Select(id => CoverLoadQueue.EnqueueAsync(QueuedCover(id), default)).ToArray();
        var visible = Enumerable.Range(3300, 14).Select(id => CoverLoadQueue.EnqueueAsync(QueuedCover(id), default, true)).ToArray();
        release.SetResult();
        var results = await Task.WhenAll(background.Concat(visible).Append(blocker)).WaitAsync(TimeSpan.FromSeconds(15));
        int[] startedOrder = order.ToArray();
        Check(startedOrder.Skip(1).Take(4).All(id => id >= 3300) && startedOrder[5] < 3300,
            "a full lane admits newly visible covers and services background work after a foreground burst");
        Check(background.Append(blocker).All(task => task.Result is SoftwareBitmapSource) &&
            visible.All(task => task.Result is WriteableBitmap) && order.Count == results.Length,
            "full-queue backpressure eventually serves every visible and background request exactly once");
        foreach (var result in results) (result as IDisposable)?.Dispose();
    }

    private async Task CheckVisibleCoversAsync(Frame frame, ListViewBase list, byte[] png, byte[] replacement)
    {
        var tracks = Enumerable.Range(list is GridView ? 5000 : 4000, 250).Select(id => QueuedCover(id)).ToArray();
        var first = tracks[0];
        if (list is ListView) first.SourceId = 0;
        var reads = new ConcurrentDictionary<int, int>();
        ToolUtils.TestRead = async (request, _) =>
        {
            reads.AddOrUpdate(request.Id, 1, (_, count) => count + 1);
            if (request.ImageHash.StartsWith("return-", StringComparison.Ordinal))
                return new CoverData(replacement, request);
            if (request.Music != first || request.IsRemote || request.ImageHash.Length != 0)
                return new CoverData(png, request);
            var accepted = await MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                first.CoverAudioWriteTicks = 42;
                first.CoverSourceStamp = "first-revision";
                first.ImageHash = "first-origin";
                return CoverRequest.Capture(first);
            });
            return new CoverData(png, accepted);
        };
        list.Height = 250;
        list.ItemTemplate = (DataTemplate)XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Grid Width="100" Height="72">
                <Image x:Name="Artwork" HorizontalAlignment="Center" VerticalAlignment="Center" />
              </Grid>
            </DataTemplate>
            """);
        list.ContainerContentChanging += PopulateArtwork;
        list.ItemsSource = tracks;
        frame.Content = list;
        var last = tracks[^1];
        await Until(() => reads.ContainsKey(first.Id), $"{list.GetType().Name} first visible cover");
        await Until(() => ArtworkFor(list, first)?.Source is SoftwareBitmapSource,
            $"{list.GetType().Name} published first visible cover");
        var oldImage = ArtworkFor(list, first)!;
        var oldBitmap = (SoftwareBitmapSource)oldImage.Source!;
        Check(!reads.ContainsKey(last.Id), $"{list.GetType().Name} ignores rows before they enter the viewport");
        Check(reads[first.Id] == 1, $"{list.GetType().Name} displays the initial resolved version without another wait");
        list.ScrollIntoView(last, ScrollIntoViewAlignment.Leading);
        await Until(() => reads.ContainsKey(last.Id), $"{list.GetType().Name} scrolled cover");
        await Until(() => !ReferenceEquals(oldImage.Source, oldBitmap), $"{list.GetType().Name} releases scrolled-away artwork");
        await AssertDisposedAsync(oldBitmap, $"{list.GetType().Name} scroll-out");
        int oldReads = reads[first.Id];
        await Task.Run(() =>
        {
            first.ImageHash = $"return-{first.Id}";
            first.CoverSourceStamp = "updated";
        });
        await Task.Delay(75);
        Check(reads[first.Id] == oldReads && reads.Count < tracks.Length / 2,
            $"{list.GetType().Name} stops watching cover changes outside its viewport");
        list.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
        await Until(() => reads[first.Id] > oldReads &&
            ArtworkFor(list, first)?.Source is SoftwareBitmapSource,
            $"{list.GetType().Name} reclaimed cover shows replacement pixels");
        var reclaimedSource = (SoftwareBitmapSource)ArtworkFor(list, first)!.Source!;
        var reclaimedThumb = await CoverThumbnail.TryReadAsync(CoverLoadQueue.GetThumbCachePath(first.ImageHash, 150), 150, default);
        Check(reclaimedThumb is { Bytes.Length: >= 4 } && reclaimedThumb.Bytes[1] == 64,
            $"{list.GetType().Name} reclaimed cover wrote replacement pixels");
        int previous = reads[first.Id];
        await Task.Run(() =>
        {
            first.ImageHash = $"edited-{first.Id}";
            first.CoverSourceStamp = "edited again";
        });
        await Until(() => reads[first.Id] > previous &&
            ArtworkFor(list, first)?.Source is SoftwareBitmapSource current &&
            !ReferenceEquals(current, reclaimedSource),
            $"{list.GetType().Name} in-place cover update shows current pixels");
        await AssertDisposedAsync(reclaimedSource, $"{list.GetType().Name} in-place replacement");
        var editedThumb = await CoverThumbnail.TryReadAsync(CoverLoadQueue.GetThumbCachePath(first.ImageHash, 150), 150, default);
        Check(editedThumb is { Bytes.Length: >= 4 } && editedThumb.Bytes[1] == 128,
            $"{list.GetType().Name} in-place update wrote current pixels");
        await Task.Delay(75);
        Check(reads[first.Id] == previous + 1, $"{list.GetType().Name} coalesces in-place updates in a reused container");

        var beforeCollapse = (SoftwareBitmapSource)ArtworkFor(list, first)!.Source!;
        await Task.Delay(600);
        list.Visibility = Visibility.Collapsed;
        await Until(() => ArtworkFor(list, first)?.Source is null,
            $"{list.GetType().Name} clears visible artwork when collapsed");
        await AssertDisposedAsync(beforeCollapse, $"{list.GetType().Name} collapse");
        list.Visibility = Visibility.Visible;
        await Until(() => ArtworkFor(list, first)?.Source is SoftwareBitmapSource,
            $"{list.GetType().Name} reloads artwork when restored without scrolling");

        var beforeDetach = (SoftwareBitmapSource)ArtworkFor(list, first)!.Source!;
        frame.Content = null;
        await Until(() => !list.IsLoaded, $"{list.GetType().Name} unloaded");
        await AssertDisposedAsync(beforeDetach, $"{list.GetType().Name} detach");
        list.ContainerContentChanging -= PopulateArtwork;
    }

    private async Task CheckNestedScrollViewItemsRepeaterAsync(Frame frame, byte[] png)
    {
        var tracks = Enumerable.Range(5500, 12).Select(id => QueuedCover(id)).ToArray();
        ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData(png, request));
        var repeater = new ItemsRepeater
        {
            ItemsSource = tracks,
            Layout = new StackLayout { Orientation = Orientation.Horizontal },
            ItemTemplate = (DataTemplate)XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                              xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <Grid Width="100" Height="72">
                    <Image x:Name="Artwork" HorizontalAlignment="Center" VerticalAlignment="Center" />
                  </Grid>
                </DataTemplate>
                """)
        };
        Windows.Foundation.TypedEventHandler<ItemsRepeater, ItemsRepeaterElementPreparedEventArgs> onPrepared = (_, args) =>
        {
            if (args.Element is FrameworkElement root && root.FindName("Artwork") is Image image)
            {
                var behaviors = Interaction.GetBehaviors(image);
                if (behaviors.Count == 0) behaviors.Add(new AlbumCoverBehavior());
                ((AlbumCoverBehavior)behaviors[0]).Music = tracks[args.Index];
            }
        };
        Windows.Foundation.TypedEventHandler<ItemsRepeater, ItemsRepeaterElementClearingEventArgs> onClearing = (_, args) =>
        {
            if (args.Element is FrameworkElement root && root.FindName("Artwork") is Image image &&
                Interaction.GetBehaviors(image).OfType<AlbumCoverBehavior>().FirstOrDefault() is { } behavior)
            {
                behavior.Music = null;
            }
        };
        repeater.ElementPrepared += onPrepared;
        repeater.ElementClearing += onClearing;
        try
        {
            var innerScroll = new ScrollView { Width = 240, Height = 90, Content = repeater };
            var outerScroll = new ScrollViewer { Width = 300, Height = 160, Content = innerScroll };
            frame.Content = outerScroll;
            await Until(() => repeater.TryGetElement(0) is FrameworkElement item &&
                item.FindName("Artwork") is Image { Source: SoftwareBitmapSource },
                "nested ScrollView/ItemsRepeater loads visible artwork");
            var firstImage = (Image)((FrameworkElement)repeater.TryGetElement(0)!).FindName("Artwork");
            var loadedSource = (SoftwareBitmapSource)firstImage.Source!;
            await Task.Delay(600);
            outerScroll.Visibility = Visibility.Collapsed;
            await Until(() => firstImage.Source is null, "nested ScrollView/ItemsRepeater clears artwork on ancestor collapse");
            await AssertDisposedAsync(loadedSource, "nested ScrollView/ItemsRepeater collapse");
            outerScroll.Visibility = Visibility.Visible;
            await Until(() => firstImage.Source is SoftwareBitmapSource,
                "nested ScrollView/ItemsRepeater restores artwork without scrolling");
            var restoredSource = (SoftwareBitmapSource)firstImage.Source!;
            frame.Content = null;
            await Until(() => !outerScroll.IsLoaded, "nested ScrollView/ItemsRepeater detached");
            await AssertDisposedAsync(restoredSource, "nested ScrollView/ItemsRepeater detach");
            Check(true, "nested ScrollView/ItemsRepeater clears, disposes, and restores artwork across ancestor visibility changes");
        }
        finally
        {
            repeater.ElementPrepared -= onPrepared;
            repeater.ElementClearing -= onClearing;
        }
    }

    private async Task AssertDisposedAsync(SoftwareBitmapSource source, string label)
    {
        using var probe = new SoftwareBitmap(BitmapPixelFormat.Bgra8, 1, 1, BitmapAlphaMode.Premultiplied);
        var fresh = new SoftwareBitmapSource();
        await fresh.SetBitmapAsync(probe);
        string liveStatus = await ProbeSetBitmapAsync(fresh, probe);
        fresh.Dispose();
        string freshStatus = await ProbeSetBitmapAsync(fresh, probe);
        string targetStatus = await ProbeSetBitmapAsync(source, probe);
        Check(liveStatus == "OK" && freshStatus != "OK" && targetStatus == freshStatus,
            $"{label} deterministically disposed retired SoftwareBitmapSource (target={targetStatus}, live={liveStatus}, freshDisposed={freshStatus})");

        static async Task<string> ProbeSetBitmapAsync(SoftwareBitmapSource candidate, SoftwareBitmap bitmap)
        {
            try
            {
                await candidate.SetBitmapAsync(bitmap);
                return "OK";
            }
            catch (Exception ex)
            {
                return $"{ex.GetType().Name}(0x{ex.HResult:X8})";
            }
        }
    }

    private static Image? ArtworkFor(ListViewBase list, Music music) =>
        list.ContainerFromItem(music) is SelectorItem { ContentTemplateRoot: FrameworkElement root }
            ? root.FindName("Artwork") as Image
            : null;

    private static void PopulateArtwork(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement root && root.FindName("Artwork") is Image image)
        {
            var behaviors = Interaction.GetBehaviors(image);
            if (behaviors.Count == 0) behaviors.Add(new AlbumCoverBehavior());
            ((AlbumCoverBehavior)behaviors[0]).Music = args.InRecycleQueue ? null : args.Item as Music;
        }
        else if (!args.InRecycleQueue && args.Phase < 3) args.RegisterUpdateCallback(PopulateArtwork);
    }

    private async Task CheckFixedArtworkAsync(Frame frame, byte[] png)
    {
        var host = new Grid();
        frame.Content = host;
        await Until(() => host.IsLoaded, "fixed cover host loaded");
        var artwork = new Grid
        {
            Width = 96,
            Height = 96,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        var image = new Image
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        artwork.Children.Add(image);
        var behavior = new AlbumCoverBehavior { Music = QueuedCover(6200), Prioritize = true };
        Interaction.GetBehaviors(image).Add(behavior);
        ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData(png, request));
        host.Children.Add(artwork);
        await Until(() => image.Source is WriteableBitmap bitmap && ReadGreen(bitmap) == 128,
            "visible fixed cover without a scroll presenter");
        await Task.Delay(600);
        host.Visibility = Visibility.Collapsed;
        await Until(() => image.Source is null, "fixed cover clears when ancestor collapses");
        host.Visibility = Visibility.Visible;
        await Until(() => image.Source is WriteableBitmap, "fixed cover restores when ancestor becomes visible");
        host.Children.Remove(artwork);
        await Until(() => !artwork.IsLoaded && image.Source is null, "fixed cover releases the source after unload");
        Check(true, "a displayed fixed priority cover starts and releases artwork outside a scrolling template");

        var scrollContent = new Grid { Height = 480 };
        var scroll = new ScrollViewer
        {
            Width = 140,
            Height = 100,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Content = scrollContent
        };
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(new CoverData(png, request));
        };
        artwork.Margin = new Thickness(0, 160, 0, 0);
        behavior.Music = QueuedCover(6201);
        scrollContent.Children.Add(artwork);
        host.Children.Add(scroll);
        await Until(() => artwork.IsLoaded && scroll.ExtentHeight > 400, "reparented cover entered the scrolling layout");
        await Task.Delay(250);
        Check(image.Source is null && Volatile.Read(ref reads) == 0,
            "a previously fixed cover stays inactive outside its new scrolling viewport");
        scroll.ChangeView(null, 160, null, true);
        await Until(() => image.Source is WriteableBitmap && Volatile.Read(ref reads) == 1,
            "reparented cover loads when scrolled into view");
        scroll.ChangeView(null, 0, null, true);
        await Until(() => image.Source is null, "reparented cover releases artwork after scrolling out");
        scrollContent.Children.Remove(artwork);
        await Until(() => !artwork.IsLoaded, "scrolling cover detached before returning to the fixed host");
        artwork.Margin = default;
        host.Children.Add(artwork);
        await Until(() => image.Source is WriteableBitmap, "same cover loads after returning to the fixed host");
        Check(true, "reparenting switches between the fixed and scrolling visibility rules");
        frame.Content = null;
    }

    private async Task CheckWindowResizeRetryAfterFailureAsync(Frame frame, byte[] png)
    {
        var originalSize = MainWindow.AppWindow.ClientSize;
        var host = new Grid
        {
            Width = 96,
            Height = 96,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        var image = new Image
        {
            Width = 96,
            Height = 96,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var behavior = new AlbumCoverBehavior();
        Interaction.GetBehaviors(image).Add(behavior);
        host.Children.Add(image);

        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            if (Interlocked.Increment(ref reads) == 1)
                throw new IOException("transient initial cover failure");
            return Task.FromResult<CoverData?>(new CoverData(png, request));
        };

        try
        {
            frame.Content = host;
            await Until(() => host.IsLoaded && host.ActualWidth > 0, "resize retry host loaded");
            behavior.Music = QueuedCover(6250);
            await Until(() => Volatile.Read(ref reads) == 1, "initial cover read attempted");
            await Task.Delay(550);
            Check(Volatile.Read(ref reads) == 1 && image.Source is null,
                "failed initial cover stays blank past the 400 ms settle window");

            MainWindow.AppWindow.ResizeClient(new(originalSize.Width + 60, originalSize.Height + 40));
            await Until(() => Volatile.Read(ref reads) == 2 && image.Source is SoftwareBitmapSource,
                "visible cover retries a transient initial failure when the window resizes");

            MainWindow.AppWindow.ResizeClient(originalSize);
            await Task.Delay(150);
            Check(Volatile.Read(ref reads) == 2,
                "already loaded visible cover does not reread on a subsequent window resize");

            int permanentReads = 0;
            ToolUtils.TestRead = (_, _) =>
            {
                Interlocked.Increment(ref permanentReads);
                throw new IOException("persistent cover failure");
            };
            behavior.Music = QueuedCover(6251);
            await Until(() => Volatile.Read(ref permanentReads) == 1, "persistent failure initial attempt");
            await Task.Delay(550);
            Check(Volatile.Read(ref permanentReads) == 1,
                "persistent failure does not auto-retry during internal settle ticks");

            MainWindow.AppWindow.ResizeClient(new(originalSize.Width + 60, originalSize.Height + 40));
            await Until(() => Volatile.Read(ref permanentReads) >= 2,
                "persistent failure retries once when the window resizes");
            await Task.Delay(100);
            int afterResize = Volatile.Read(ref permanentReads);
            await Task.Delay(550);
            Check(Volatile.Read(ref permanentReads) == afterResize,
                "post-resize internal settle ticks do not trigger extra retries on a persistent failure");
        }
        finally
        {
            MainWindow.AppWindow.ResizeClient(originalSize);
            frame.Content = null;
            await Until(() => !host.IsLoaded, "resize retry host detached");
        }
    }

    private async Task CheckQueueAllocationAsync(byte[] artwork)
    {
        var music = QueuedCover(7000, "warm-fixture");
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(new CoverData(artwork, request));
        };
        var first = (SoftwareBitmapSource?)await CoverLoadQueue.EnqueueAsync(music, default);
        var second = (SoftwareBitmapSource?)await CoverLoadQueue.EnqueueAsync(music, default);
        var thumb = await CoverThumbnail.TryReadAsync(CoverLoadQueue.GetThumbCachePath(music.ImageHash, 150), 150, default);
        Check(first is not null && second is not null && !ReferenceEquals(first, second) &&
            thumb is { Width: 150, Height: 150 } && thumb.Bytes[1] == 128 && thumb.Bytes[1 * 4 + 3] == 0 && reads == 1,
            "warm requests preserve alpha and own separate SoftwareBitmapSource storage with one encoded read");
        first?.Dispose();
        second?.Dispose();
        const int samples = 32;
        async Task<long> MeasureAsync(bool evict)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 0; i < samples; i++)
            {
                if (evict) CoverLoadQueue.ClearMemoryCache();
                (await CoverLoadQueue.EnqueueAsync(music, default) as IDisposable)?.Dispose();
            }
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }
        long warm = await MeasureAsync(false);
        long disk = await MeasureAsync(true);
        Check(disk - warm >= samples * 75_000L && reads == 1,
            $"{samples} requests allocated {warm:N0} B warm and {disk:N0} B from the disk thumbnail");
        using (PlaybackCoverCache.BeginClear())
        {
            CoverLoadQueue.ClearMemoryCache();
            string path = CoverLoadQueue.GetThumbCachePath(music.ImageHash, 150);
            File.Delete(path);
            var clearingSource = await CoverLoadQueue.EnqueueAsync(music, default);
            Check(clearingSource is SoftwareBitmapSource && !File.Exists(path),
                "a visible cover can display during cache clear without republishing a thumbnail");
            (clearingSource as IDisposable)?.Dispose();
        }
        CoverLoadQueue.ClearMemoryCache();
        string oldRoot = AppSettings.MusicCoverCache;
        try
        {
            AppSettings.MusicCoverCache = Path.Combine(oldRoot, "relocated");
            var relocatedSource = await CoverLoadQueue.EnqueueAsync(music, default);
            Check(relocatedSource is SoftwareBitmapSource && reads == 3 &&
                File.Exists(CoverLoadQueue.GetThumbCachePath(music.ImageHash, 150)),
                "cache root changes invalidate reusable pixels and publish into the new root");
            (relocatedSource as IDisposable)?.Dispose();
        }
        finally { AppSettings.MusicCoverCache = oldRoot; }
    }

    private async Task CheckQueueShutdownAsync(byte[] png)
    {
        var release = Signal();
        int reads = 0;
        ToolUtils.TestRead = async (request, _) =>
        {
            Interlocked.Increment(ref reads);
            await release.Task;
            return new CoverData(png, request);
        };
        var running = Enumerable.Range(8000, 4).Select(id =>
            CoverLoadQueue.EnqueueAsync(new Music { Id = id, Path = id.ToString() }, default)).ToArray();
        try
        {
            await Until(() => Volatile.Read(ref reads) == 4, "all local cover workers in flight");
            var queued = CoverLoadQueue.EnqueueAsync(new Music { Id = 8500, Path = "shutdown-pending" }, default);
            var elapsed = Stopwatch.StartNew();
            var shutdown = CoverLoadQueue.ShutdownAsync();
            await Task.Delay(25);
            Check(!shutdown.IsCompleted && await Canceled(queued) &&
                await CoverLoadQueue.EnqueueAsync(QueuedCover(8600), default) is null,
                "shutdown keeps the UI responsive, cancels queued work and prevents restart");
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            Check(elapsed.Elapsed < TimeSpan.FromSeconds(5) && reads == 4,
                $"shutdown waited once for four stalled workers ({elapsed.Elapsed.TotalMilliseconds:N0} ms)");
        }
        finally { release.TrySetResult(); }
        await CoverLoadQueue.ShutdownAsync();
        Check((await Task.WhenAll(running.Select(Canceled))).All(value => value), "shutdown cancels every active waiter");
    }

    private static byte ReadGreen(WriteableBitmap bitmap)
    {
        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Position = 1;
        return (byte)stream.ReadByte();
    }
}

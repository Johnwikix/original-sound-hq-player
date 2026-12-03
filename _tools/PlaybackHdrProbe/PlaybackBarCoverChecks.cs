using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.Helper;
using Windows.Graphics;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Behaviors;

namespace PlaybackHdrProbe;

public sealed partial class ProbeApp
{
    private static async Task CheckPlaybackBarCoverAsync(Window window)
    {
        var root = new Grid { RequestedTheme = ElementTheme.Dark };
        var layer = new Grid { Width = 80, Height = 80 };
        var image = new Image { Width = 80, Height = 80, Stretch = Stretch.UniformToFill };
        var behavior = new FadeImageBehavior { Duration = TimeSpan.FromSeconds(1) };
        Interaction.GetBehaviors(image).Add(behavior);
        layer.Children.Add(image);
        root.Children.Add(layer);
        window.Content = root;
        App.MainWindow = window;
        window.AppWindow.MoveAndResize(new RectInt32(-30000, -30000, 640, 440));
        window.Activate();
        await WaitUntilAsync(() => image.IsLoaded && image.ActualWidth > 0 && image.ActualTheme == ElementTheme.Dark && image.Source is not null,
            "The dark playback bar did not load its placeholder.");
        var rendered = new RenderTargetBitmap();
        await CheckPlaceholderAsync(ElementTheme.Dark);
        Console.WriteLine("PASS dark startup uses the dark playback bar placeholder.");

        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            var old = image.Source;
            root.RequestedTheme = theme;
            await WaitUntilAsync(() => image.ActualTheme == theme && image.Source is not null && !ReferenceEquals(image.Source, old),
                $"The playback bar did not refresh its placeholder for {theme}.");
            await CheckPlaceholderAsync(theme);
            if (layer.Children.Count != 1)
                throw new InvalidOperationException("A theme change animated between two placeholders.");
        }
        Console.WriteLine("PASS playback bar updates the placeholder for light and dark window themes.");

        // A hidden or detached playback bar must release its last decoded native image,
        // then regenerate the same requested artwork when the view returns.
        root.Children.Remove(layer);
        await WaitUntilAsync(() => !image.IsLoaded && image.Source is null, "Unloaded bar retained its decoded cover.");
        root.Children.Add(layer);
        await WaitUntilAsync(() => image.IsLoaded && image.Source is not null, "Reloaded bar lost its cover.");
        Console.WriteLine("PASS unloading clears the playback bar and reloading restores the current cover.");

        int reloads = 0;
        int unloads = 0;
        void CountLoad(object sender, RoutedEventArgs args) => reloads++;
        void CountUnload(object sender, RoutedEventArgs args) => unloads++;
        image.Loaded += CountLoad;
        image.Unloaded += CountUnload;
        try
        {
            root.Children.Remove(layer);
            root.Children.Add(layer);
            await WaitUntilAsync(() => reloads > 0 && unloads > 0, "The immediate reattach did not dispatch both lifetime events.");
            await Task.Yield();
            await WaitUntilAsync(() => image.IsLoaded && image.Source is not null, "A stale Unloaded cleared the reattached cover.");
            await CheckPlaceholderAsync(ElementTheme.Dark);
        }
        finally
        {
            image.Loaded -= CountLoad;
            image.Unloaded -= CountUnload;
        }
        Console.WriteLine("PASS immediate remove/re-add leaves the current cover visible after both WinUI lifetime events.");

        await CheckHiddenTaskbarCoverAsync(root);
        if (new UISettings().AnimationsEnabled)
            await CheckTransparentCoverFadeAsync(window, root);

        var thumb = new Image { Width = 42, Height = 42, Stretch = Stretch.UniformToFill };
        var buttonLayer = new Grid();
        var hoverIcon = new FontIcon();
        var placeholder = new FontIcon();
        buttonLayer.Children.Add(placeholder);
        buttonLayer.Children.Add(thumb);
        buttonLayer.Children.Add(hoverIcon);
        root.Children.Add(buttonLayer);
        await WaitUntilAsync(() => thumb.ActualWidth > 0, "Cover presenter did not enter layout.");
        var retired = await CheckNativeOwnershipAsync(thumb, buttonLayer, hoverIcon, placeholder);
        for (int attempt = 0; attempt < 12 && retired.Any(reference => reference.IsAlive); attempt++)
        {
            await Task.Delay(75);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        if (retired.Any(reference => reference.IsAlive))
            throw new InvalidOperationException($"Retained {retired.Count(reference => reference.IsAlive)} retired software bitmap sources.");
        Console.WriteLine("PASS all 24 retired SoftwareBitmapSource weak references were collected.");
        root.Children.Remove(buttonLayer);

        async Task CheckPlaceholderAsync(ElementTheme theme)
        {
            var (shade, alpha) = await ReadCoverPixelAsync(image, rendered, sampleCorner: true);
            if (alpha < 250 || (theme == ElementTheme.Dark ? shade >= 75 : shade < 175))
                throw new InvalidOperationException($"{theme} playback bar displayed placeholder pixel {shade}.");
        }
    }

    private static async Task<(byte Shade, byte Alpha)> ReadCoverPixelAsync(Image image, RenderTargetBitmap rendered, bool sampleCorner = false)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            image.UpdateLayout();
            await rendered.RenderAsync(image);
            byte[] pixels = (await rendered.GetPixelsAsync()).ToArray();
            if (rendered.PixelWidth > 0 && rendered.PixelHeight > 0)
            {
                int x = sampleCorner ? Math.Min(5, rendered.PixelWidth - 1) : rendered.PixelWidth / 2;
                int y = sampleCorner ? Math.Min(5, rendered.PixelHeight - 1) : rendered.PixelHeight / 2;
                int offset = (y * rendered.PixelWidth + x) * 4;
                if (offset + 3 < pixels.Length) return (pixels[offset], pixels[offset + 3]);
            }
            await Task.Delay(20);
        }
        throw new InvalidOperationException("The cover did not produce a rendered pixel.");
    }

    private static async Task CheckTransparentCoverFadeAsync(Window window, Grid root)
    {
        var layer = new Grid { Width = 64, Height = 64, Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
        var image = new Image { Width = 64, Height = 64, Stretch = Stretch.Fill };
        layer.Children.Add(image);
        root.Children.Add(layer);
        using var presenter = new FadingCoverPresenter(image);
        try
        {
            await WaitUntilAsync(() => image.IsLoaded && image.ActualWidth > 0, "The transparent cover did not enter layout.");
            var oldImage = await CreateMaskAsync(opaqueOnLeft: true);
            var newImage = await CreateMaskAsync(opaqueOnLeft: false);
            presenter.Show(oldImage, TimeSpan.Zero);
            await Task.Delay(55);
            var start = ReadPair();
            if (start.Left < 220 || start.Right > 15)
                throw new InvalidOperationException($"The opacity probe did not capture the starting cover {start}.");

            presenter.Show(newImage, TimeSpan.FromMilliseconds(600));
            bool sawTwoIntermediatePixels = false;
            for (int sampleIndex = 0; sampleIndex < 8 && !sawTwoIntermediatePixels; sampleIndex++)
            {
                await Task.Delay(40);
                var sample = ReadPair();
                if (sample is { Left: > 15 and < 220, Right: > 15 and < 220 })
                {
                    sawTwoIntermediatePixels = true;
                    Console.WriteLine($"PASS rendered transparent cover mid-frame, outgoing {start.Left}->{sample.Left} and incoming {start.Right}->{sample.Right}.");
                }
            }
            if (!sawTwoIntermediatePixels)
                throw new InvalidOperationException("The transparent regions did not fade in both directions in a rendered frame.");

            await WaitUntilAsync(() => layer.Children.OfType<Image>().Count(item => item.Source is not null) == 1,
                "The transparent outgoing source was not released.");
            var settled = ReadPair();
            if (settled.Left > 15 || settled.Right < 220 || !ReferenceEquals(image.Source, newImage))
                throw new InvalidOperationException($"The incoming cover did not settle to its own alpha {settled}.");
        }
        finally
        {
            presenter.Dispose();
            root.Children.Remove(layer);
        }

        (int Left, int Right) ReadPair()
        {
            var frame = WindowCapture.ReadFrame(window);
            var origin = layer.TransformToVisual(null).TransformPoint(default);
            double scale = layer.XamlRoot.RasterizationScale;
            int y = (int)((origin.Y + 30) * scale);
            int xLeft = (int)((origin.X + 16) * scale);
            int xRight = (int)((origin.X + 48) * scale);
            return (frame.Pixels[(y * frame.Width + xLeft) * 4], frame.Pixels[(y * frame.Width + xRight) * 4]);
        }

        static async Task<SoftwareBitmapSource> CreateMaskAsync(bool opaqueOnLeft)
        {
            const int side = 32;
            using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, side, side, BitmapAlphaMode.Premultiplied);
            var pixels = new byte[side * side * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (((i / 4) % side < side / 2) != opaqueOnLeft) continue;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = pixels[i + 3] = 255;
            }
            bitmap.CopyFromBuffer(pixels.AsBuffer());
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            return source;
        }
    }

    private static async Task CheckHiddenTaskbarCoverAsync(Grid root)
    {
        var layer = new Grid { Width = 42, Height = 42 };
        var cover = new Image { Width = 42, Height = 42, Stretch = Stretch.UniformToFill };
        var behavior = new FadeImageBehavior { Duration = TimeSpan.FromSeconds(1), UseDefaultCover = false, Enable = false };
        Interaction.GetBehaviors(cover).Add(behavior);
        layer.Children.Add(cover);
        root.Children.Add(layer);
        try
        {
            var firstPath = await WriteArtworkAsync("taskbar-cover-first.png", 65);
            var nextPath = await WriteArtworkAsync("taskbar-cover-next.png", 175);
            var latestPath = await WriteArtworkAsync("taskbar-cover-latest.png", 225);
            await WaitUntilAsync(() => cover.IsLoaded && cover.ActualWidth > 0, "The cover did not enter layout.");

            behavior.ImageHash = firstPath;
            behavior.Enable = true;
            await WaitUntilAsync(() => cover.Source is not null, "A taskbar cover did not decode.");
            var firstSource = cover.Source;
            behavior.ImageHash = nextPath;
            await WaitUntilAsync(() => cover.Source is not null && !ReferenceEquals(firstSource, cover.Source),
                "The visible taskbar did not adopt the next cover.");
            if (new UISettings().AnimationsEnabled && layer.Children.OfType<Image>().Count(image => image.Source is not null) != 2)
                throw new InvalidOperationException("The prior taskbar cover was not retained during the fade.");

            behavior.Enable = false;
            if (layer.Children.Count != 1 || cover.Source is not null || behavior.ImageVisibility != Visibility.Visible)
                throw new InvalidOperationException("Hiding the taskbar retained an active or outgoing cover.");

            int priorLookups = WinUIMusicPlayer.Utils.ToolUtils.RawCoverLookups;
            behavior.ImageHash = latestPath;
            await Task.Delay(60);
            if (WinUIMusicPlayer.Utils.ToolUtils.RawCoverLookups != priorLookups || cover.Source is not null)
                throw new InvalidOperationException("A hidden taskbar looked up artwork.");

            behavior.Enable = true;
            await WaitUntilAsync(() => cover.Source is not null, "Showing the taskbar did not decode the latest cover.");
            var (shade, alpha) = await ReadCoverPixelAsync(cover, new RenderTargetBitmap());
            if (shade < 215 || alpha < 250 || behavior.ImageVisibility != Visibility.Collapsed)
                throw new InvalidOperationException("Showing the taskbar restored an outdated cover.");

            behavior.ImageHash = null;
            await WaitUntilAsync(() => cover.Source is null && behavior.ImageVisibility == Visibility.Visible,
                "Missing artwork did not settle on the taskbar's icon placeholder.");
            Console.WriteLine("PASS hiding clears both taskbar covers, a hidden hash performs no lookup, and re-enabling restores the latest image.");
        }
        finally
        {
            behavior.Enable = false;
            root.Children.Remove(layer);
        }

        static async Task<string> WriteArtworkAsync(string name, byte value)
        {
            const int side = 16;
            var pixels = new byte[side * side * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = pixels[i + 1] = pixels[i + 2] = value;
                pixels[i + 3] = 255;
            }
            string path = Path.Combine(AppContext.BaseDirectory, name);
            await using var file = File.Create(path);
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, side, side, 96, 96, pixels);
            await encoder.FlushAsync();
            return path;
        }
    }

    private static async Task<List<WeakReference>> CheckNativeOwnershipAsync(Image image, Grid parent, FontIcon hoverIcon, FontIcon placeholder)
    {
        using var presenter = new FadingCoverPresenter(image, placeholder);
        bool animate = new UISettings().AnimationsEnabled;
        var sources = new List<WeakReference>();
        for (int index = 0; index < 24; index++)
        {
            using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, 16, 16, BitmapAlphaMode.Premultiplied);
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            sources.Add(new WeakReference(source));
            presenter.Show(source, TimeSpan.FromMilliseconds(250));
            if (index == 0 && animate && placeholder.Visibility != Visibility.Visible)
                throw new InvalidOperationException("The first cover did not fade in over the placeholder.");
            if (!ReferenceEquals(image.Source, source) || parent.Children[^1] != hoverIcon ||
                parent.Children.OfType<Image>().Count(layer => layer.Source is not null) != (animate && index > 0 ? 2 : 1))
                throw new InvalidOperationException("Rapid replacement lost the current cover, retained excess sources, or covered the hover icon.");
        }
        await WaitUntilAsync(() => parent.Children.OfType<Image>().Count(layer => layer.Source is not null) == 1,
            "The outgoing native image survived the fade.");
        presenter.Show(null, TimeSpan.FromMilliseconds(250));
        if (placeholder.Visibility != Visibility.Visible || (animate && image.Source is null))
            throw new InvalidOperationException("An empty cover did not reveal the placeholder underneath the outgoing image.");
        await WaitUntilAsync(() => image.Source is null, "Fading to the placeholder retained the previous cover.");
        presenter.Dispose();
        if (parent.Children.Count != 3 || image.Source is not null)
            throw new InvalidOperationException("Disposing the presenter retained its overlay or source.");
        Console.WriteLine($"PASS 24 rapid cover swaps held at most two sources, preserved the hover icon, and faded to the placeholder (animations={animate}).");
        return sources;
    }

}

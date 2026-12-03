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

        await CheckCoverMotionBypassAsync(root);
        if (new UISettings().AnimationsEnabled)
            await CheckTransparentCoverFadeAsync(window, root);
        await CheckHiddenTaskbarCoverAsync(root);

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

    private static async Task CheckCoverMotionBypassAsync(Grid root)
    {
        var layer = new Grid { Width = 90, Height = 60 };
        var image = new Image { Width = 90, Height = 60, Stretch = Stretch.Fill };
        layer.Children.Add(image);
        root.Children.Add(layer);
        bool animationsEnabled = false;
        int motionChecks = 0;
        using var presenter = new FadingCoverPresenter(image, animationsEnabled: () =>
        {
            motionChecks++;
            return animationsEnabled;
        });
        try
        {
            await WaitUntilAsync(() => image.IsLoaded && image.ActualWidth > 0 && image.ActualHeight > 0,
                "The motion bypass cover did not enter layout.");
            presenter.Show(new WriteableBitmap(8, 8), TimeSpan.Zero);
            VerifyImmediateSwap();
            if (motionChecks != 1)
                throw new InvalidOperationException("The motion preference was not checked before the first eligible transition.");

            animationsEnabled = true;
            image.Height = 0;
            await WaitUntilAsync(() => image.ActualHeight == 0, "The cover did not shrink to zero height.");
            VerifyImmediateSwap();
            if (motionChecks != 1)
                throw new InvalidOperationException("An invalid cover size reached the animation preference check.");
            Console.WriteLine("PASS disabled motion and zero-height layout swap the cover without mounting an outgoing image or effect host.");
        }
        finally
        {
            presenter.Dispose();
            root.Children.Remove(layer);
        }

        void VerifyImmediateSwap()
        {
            var source = new WriteableBitmap(8, 8);
            presenter.Show(source, TimeSpan.FromSeconds(1));
            if (!ReferenceEquals(image.Source, source) || layer.Children.Count != 1)
                throw new InvalidOperationException("The immediate swap created an outgoing image or effect host.");
        }
    }

    private static async Task CheckTransparentCoverFadeAsync(Window window, Grid root)
    {
        var layer = new Grid { Width = 100, Height = 70, Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
        var image = new Image { Width = 90, Height = 60, Stretch = Stretch.Fill };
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
            var start = ReadBands();
            if (start.Left < 249 || start.Center < 249 || start.Right > 6)
                throw new InvalidOperationException($"The opacity probe did not capture the starting cover {start}.");

            presenter.Show(newImage, TimeSpan.FromMilliseconds(750));
            int mixedFrames = 0;
            int leastCenter = start.Center;
            var sample = start;
            var previous = start;
            for (int sampleIndex = 0; sampleIndex < 14; sampleIndex++)
            {
                await Task.Delay(35);
                var current = ReadBands();
                if (current.Left > previous.Left + 5 || current.Right < previous.Right - 5)
                    throw new InvalidOperationException($"The cover moved backwards: {previous} -> {current} at sample {sampleIndex}.");
                previous = current;
                leastCenter = Math.Min(leastCenter, current.Center);
                if (current is { Left: > 24 and < 231, Right: > 24 and < 231 })
                {
                    mixedFrames++;
                    if (Math.Abs(current.Left - 128) < Math.Abs(sample.Left - 128)) sample = current;
                }
            }
            if (mixedFrames < 2)
                throw new InvalidOperationException("The transparent regions did not fade in both directions on screen.");
            if (leastCenter < 249)
                throw new InvalidOperationException($"The opaque overlap leaked the black background. Lowest shade {leastCenter}, mixed frame {sample}.");

            await WaitUntilAsync(() => CountCoverSources(layer) == 1,
                "The transparent outgoing source was not released.");
            await Task.Delay(50);
            var settled = ReadBands();
            if (settled.Left > 6 || settled.Center < 249 || settled.Right < 249 || !ReferenceEquals(image.Source, newImage))
                throw new InvalidOperationException($"The incoming cover did not settle to its own alpha {settled}.");
            Console.WriteLine($"PASS captured {mixedFrames} mixed cover frames. Old-only {start.Left}->{sample.Left}->{settled.Left}, " +
                $"new-only {start.Right}->{sample.Right}->{settled.Right}, shared white stayed at or above {leastCenter}/255.");
        }
        finally
        {
            presenter.Dispose();
            root.Children.Remove(layer);
        }

        (int Left, int Center, int Right) ReadBands()
        {
            var frame = WindowCapture.ReadFrame(window);
            var origin = layer.TransformToVisual(null).TransformPoint(default);
            double scale = layer.XamlRoot.RasterizationScale;
            int y = (int)((origin.Y + 35) * scale);
            byte ReadShade(int x) => frame.Pixels[(y * frame.Width + (int)((origin.X + x) * scale)) * 4];
            return (ReadShade(20), ReadShade(50), ReadShade(80));
        }

        static async Task<SoftwareBitmapSource> CreateMaskAsync(bool opaqueOnLeft)
        {
            const int width = 30, height = 20;
            using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
            var pixels = new byte[width * height * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int column = i / 4 % width;
                if (opaqueOnLeft ? column >= width * 2 / 3 : column < width / 3) continue;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = pixels[i + 3] = 255;
            }
            bitmap.CopyFromBuffer(pixels.AsBuffer());
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            return source;
        }
    }

    private static int CountCoverSources(Grid layer) =>
        layer.Children.OfType<Image>().Count(image => image.Source is not null);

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
                CountCoverSources(parent) != (animate && index > 0 ? 2 : 1))
                throw new InvalidOperationException("Rapid replacement lost the current cover, retained excess sources, or covered the hover icon.");
        }
        await WaitUntilAsync(() => CountCoverSources(parent) == 1,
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

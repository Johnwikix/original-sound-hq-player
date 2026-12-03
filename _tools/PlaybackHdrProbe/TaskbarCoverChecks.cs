using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using Windows.Graphics.Imaging;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Utils;

namespace PlaybackHdrProbe;

public sealed partial class ProbeApp
{
    private static async Task CheckHiddenTaskbarCoverAsync(Grid root)
    {
        var layer = new Grid { Width = 42, Height = 42 };
        var cover = new Image { Width = 42, Height = 42, Stretch = Stretch.UniformToFill };
        var behavior = new FadeImageBehavior { Duration = TimeSpan.FromSeconds(1), UseDefaultCover = false, Enable = false };
        Interaction.GetBehaviors(cover).Add(behavior);
        layer.Children.Add(cover);
        var fixtures = Directory.CreateTempSubdirectory("playback-hdr-taskbar-");
        try
        {
            root.Children.Add(layer);
            string firstPath = await WriteArtworkAsync(fixtures.FullName, "first.png", 65);
            string nextPath = await WriteArtworkAsync(fixtures.FullName, "next.png", 175);
            string latestPath = await WriteArtworkAsync(fixtures.FullName, "latest.png", 225);
            await WaitUntilAsync(() => cover.IsLoaded && cover.ActualWidth > 0, "The cover did not enter layout.");

            behavior.ImageHash = firstPath;
            behavior.SetPresentationActive(active: true, coverReady: true);
            await WaitUntilAsync(() => cover.Source is not null, "The first taskbar cover did not decode.");
            var firstSource = cover.Source;

            behavior.SetPresentationActive(active: true, coverReady: false);
            if (!ReferenceEquals(firstSource, cover.Source))
                throw new InvalidOperationException("A visible track change lost its outgoing cover before the next image arrived.");
            behavior.ImageHash = nextPath;
            behavior.SetPresentationActive(active: true, coverReady: true);
            await WaitUntilAsync(() => cover.Source is not null && !ReferenceEquals(firstSource, cover.Source),
                "The visible taskbar did not adopt the next cover.");
            if (new UISettings().AnimationsEnabled && CountCoverSources(layer) != 2)
                throw new InvalidOperationException("The prior taskbar cover was not retained during the fade.");

            behavior.SetPresentationActive(active: false, coverReady: true);
            if (layer.Children.Count != 1 || cover.Source is not null || behavior.ImageVisibility != Visibility.Visible)
                throw new InvalidOperationException("Hiding the taskbar retained an active or outgoing cover.");

            int priorLookups = ToolUtils.RawCoverLookups;
            behavior.ImageHash = firstPath;
            behavior.ImageHash = nextPath;
            await Task.Yield();
            if (ToolUtils.RawCoverLookups != priorLookups || cover.Source is not null)
                throw new InvalidOperationException("A hidden taskbar looked up artwork.");

            // The next title is displayed first. The published hash still belongs to the previous title.
            behavior.SetPresentationActive(active: true, coverReady: false);
            await Task.Yield();
            if (ToolUtils.RawCoverLookups != priorLookups || cover.Source is not null || behavior.ImageVisibility != Visibility.Visible)
                throw new InvalidOperationException("Showing the new title before its cover was ready looked up the previous title's image.");

            behavior.ImageHash = latestPath;
            behavior.SetPresentationActive(active: true, coverReady: true);
            await WaitUntilAsync(() => cover.Source is not null, "The taskbar did not decode the new cover after it was published.");
            var (shade, alpha) = await ReadCoverPixelAsync(cover, new RenderTargetBitmap());
            if (shade < 215 || alpha < 250 || behavior.ImageVisibility != Visibility.Collapsed)
                throw new InvalidOperationException("The taskbar did not display the new track's published image.");

            behavior.ImageHash = null;
            await WaitUntilAsync(() => cover.Source is null && behavior.ImageVisibility == Visibility.Visible,
                "Missing artwork did not settle on the taskbar's icon placeholder.");
            Console.WriteLine("PASS hidden taskbar releases both covers and makes no lookup. Showing a pending track displays its note until its own cover is published.");
        }
        finally
        {
            try
            {
                behavior.Enable = false;
                root.Children.Remove(layer);
            }
            finally
            {
                // Cancellation may still be unwinding a file read on Windows.
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        fixtures.Delete(recursive: true);
                        break;
                    }
                    catch (IOException) when (attempt < 4)
                    {
                        await Task.Delay(50);
                    }
                }
            }
        }
    }

    private static async Task<string> WriteArtworkAsync(string directory, string name, byte value)
    {
        const int side = 16;
        var pixels = new byte[side * side * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = pixels[i + 1] = pixels[i + 2] = value;
            pixels[i + 3] = 255;
        }
        string path = Path.Combine(directory, name);
        await using var file = File.Create(path);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, side, side, 96, 96, pixels);
        await encoder.FlushAsync();
        return path;
    }
}

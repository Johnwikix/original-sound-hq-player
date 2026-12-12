using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Services.NavigationService;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;

namespace PlaybackHdrProbe;

public sealed partial class ProbeApp
{
    private static async Task CheckPlaybackOverlayAsync(Window window)
    {
        var model = new AppViewModel { IsFluidBackgroundEnabled = true, BackgroundShaderIndex = 2 };
        WinUIMusicPlayer.App.MainWindow = window;
        var host = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        var browser = new Grid();
        window.Content = new Grid { Children = { browser, host } };
        window.AppWindow.MoveAndResize(new(-10000, -10000, 1100, 780));
        window.AppWindow.Show(false);
        await WaitUntilAsync(() => window.Content.ActualSize.X > 0, "initial arrangement");

        int created = 0, completed = 0, revealed = 0;
        using var overlay = new PlaybackOverlay(host, Create, NullLogger<PlaybackOverlay>.Instance, browser);
        PlayingDetailControl Create()
        {
            created++;
            return new PlayingDetailControl(model);
        }

        void Open(int duration)
        {
            model.IsPlayingDetailVisible = true;
            overlay.Show(duration, () => completed++, () => revealed++);
        }

        async Task CloseAsync(int duration)
        {
            model.IsPlayingDetailVisible = false;
            bool closed = false;
            overlay.Dismiss(duration, () => closed = true);
            await WaitUntilAsync(() => closed && !overlay.IsMoving && host.Visibility == Visibility.Collapsed,
                "overlay returned to rest");
        }

        Open(280);
        await WaitUntilAsync(() => completed == 1 && host.Content is PlayingDetailControl { IsLoaded: true },
            "cold overlay");
        if (browser.IsHitTestVisible) throw new InvalidOperationException("Browser received input through playback.");
        var canvas = FindChild<CanvasAnimatedControl>((PlayingDetailControl)host.Content, "PART_Canvas")
            ?? throw new InvalidOperationException("Missing SDR renderer.");
        var times = new long[1024];
        int frames = 0;
        void Draw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
        {
            int index = Volatile.Read(ref frames);
            if (index >= times.Length) return;
            times[index] = Stopwatch.GetTimestamp();
            Volatile.Write(ref frames, index + 1);
        }
        canvas.Draw += Draw;
        try
        {
            await Task.Delay(400);
            await CloseAsync(200);
            await WaitUntilAsync(() => canvas.Paused, "hidden canvas paused");
            Open(280);
            await WaitUntilAsync(() => completed == 2 && !canvas.Paused, "warm entrance");
            await Task.Delay(800);
            await CloseAsync(0);
            if (created != 1 || revealed != 2 || !host.IsHitTestVisible || !browser.IsHitTestVisible || host.Opacity != 1)
                throw new InvalidOperationException("Unexpected warm activation or motion state.");
            int count = Volatile.Read(ref frames);
            if (count < 3) throw new InvalidOperationException("No active Win2D draw loop.");
            var gaps = Enumerable.Range(1, count - 1).Select(i => Stopwatch.GetElapsedTime(times[i - 1], times[i]).TotalMilliseconds).Order().ToArray();
            Console.WriteLine($"SDR Draw callbacks={count} p50={gaps[gaps.Length / 2]:F2}ms p95={gaps[(int)(gaps.Length * .95)]:F2}ms max={gaps[^1]:F2}ms");
        }
        finally { canvas.Draw -= Draw; }

        await WaitUntilAsync(() => host.Content is null, "expired control");
        Open(280);
        await CloseAsync(0);
        if (created != 2 || completed != 3 || revealed != 2 || overlay.IsPreparingShow)
            throw new InvalidOperationException("Entry cancellation failed.");
        Open(0);
        await WaitUntilAsync(() => completed == 4 && revealed == 3, "motion-free return after cancellation");
        await CloseAsync(0);
        overlay.Dispose();
        if (host.Content is not null) throw new InvalidOperationException("Shutdown retained content.");
        Console.WriteLine("PASS cold, warm, paused, expired, cancelled, disabled motion, shutdown");
    }
}

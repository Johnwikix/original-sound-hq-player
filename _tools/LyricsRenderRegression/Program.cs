using System.Reflection;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Messages;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Windows.Foundation;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(initialization =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new RegressionApplication();
        });
    }
}

internal sealed partial class RegressionApplication : Application, IXamlMetadataProvider
{
    private readonly IXamlMetadataProvider _metadata = new Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider();
    public IXamlType GetXamlType(Type type) => _metadata.GetXamlType(type);
    public IXamlType GetXamlType(string name) => _metadata.GetXamlType(name);
    public XmlnsDefinition[] GetXmlnsDefinitions() => [];
    private static readonly FieldInfo LinesField = typeof(LyricsRenderCoordinator).GetField("_renderLines", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static List<RenderLyricsLine> Lines(LyricsRenderCoordinator coordinator) => (List<RenderLyricsLine>)LinesField.GetValue(coordinator)!;
    private static List<LyricLine> Lyrics(string text) =>
    [new() { StartMs = 0, EndMs = 10000, Words = [new() { Word = text, StartMs = 0, DurationMs = 10000 }] }];
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        string output = Path.Combine(AppContext.BaseDirectory, "result.txt");
        File.WriteAllText(output, "RUNNING\n");
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        var canvas = new CanvasAnimatedControl();
        var coordinator = new LyricsRenderCoordinator { Canvas = canvas, LyricsRegion = new Rect(0, 0, 600, 400) };
        var window = new Window { Content = canvas, Title = "Lyrics native resource regression" };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(650, 500));
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        using var releaseFrame = new ManualResetEventSlim();
        var heldFrame = new TaskCompletionSource<RenderLyricsLine>(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderFailure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedDraw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool holdFirstFrame = true;
        int frames = 0;
        canvas.CreateResources += (_, _) => coordinator.OnCreateResources();
        canvas.Update += (sender, e) =>
        {
            try { coordinator.OnUpdate(sender, e); }
            catch (Exception ex) { renderFailure.TrySetResult(ex); }
        };
        canvas.Draw += (sender, e) =>
        {
            try
            {
                e.DrawingSession.Clear(Microsoft.UI.Colors.Transparent);
                coordinator.OnDraw(sender, e.DrawingSession);
                Interlocked.Increment(ref frames);
                if (Lines(coordinator).FirstOrDefault() is { PrimaryText: "Published while paused", CachedFill: not null })
                    pausedDraw.TrySetResult();
                if (holdFirstFrame && Lines(coordinator).FirstOrDefault()?.CachedFill is not null)
                {
                    holdFirstFrame = false;
                    heldFrame.TrySetResult(Lines(coordinator)[0]);
                    if (!releaseFrame.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("UI did not release the drawing frame");
                }
            }
            catch (Exception ex) { renderFailure.TrySetResult(ex); }
        };
        try
        {
            coordinator.Attach();
            UILyricsBus.Publish(Lyrics("Original active frame"));
            IsPlayingBus.Publish(true);
            window.Activate();
            var oldLine = await heldFrame.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(!canvas.HasGameLoopThreadAccess, "The publisher must be on the UI thread");
            UILyricsBus.Publish(Lyrics("Intermediate song"));
            UILyricsBus.Publish(Lyrics("Latest song"));
            Check(oldLine.CachedFill is not null && oldLine.PrimaryTextLayout is not null,
                "Active CanvasCommandList/text layout was disposed on the UI thread before the rendering frame finished");
            releaseFrame.Set();
            await canvas.RunOnGameLoopThreadAsync(() => { });
            await Task.Delay(100);
            await canvas.RunOnGameLoopThreadAsync(() =>
            {
                Check(Lines(coordinator).Single().PrimaryText == "Latest song", "The next frame must use the latest publication");
                Check(oldLine.CachedFill is null && oldLine.PrimaryTextLayout is null, "Retired native resources must be released");
            });
            var glyphFailures = new List<string>();
            try { await canvas.RunOnGameLoopThreadAsync(() => NeutralGlyphEffectsChecks.Run(canvas.Device)); }
            catch (Exception error) { glyphFailures.Add(error.Message); }
            try { await canvas.RunOnGameLoopThreadAsync(() => GlyphClusterChecks.Run(canvas)); }
            catch (Exception error) { glyphFailures.Add(error.Message); }
            try { await DesktopGlyphShadowChecks.RunAsync(); }
            catch (Exception error) { glyphFailures.Add(error.Message); }
            Check(glyphFailures.Count == 0, string.Join(Environment.NewLine, glyphFailures));
            await canvas.RunOnGameLoopThreadAsync(() => FirstLineFloatChecks.Run(canvas));
            var finalWordLyrics = await PlaybackTimingChecks.LoadAsync(FinalWordFloatChecks.Sample);
            await canvas.RunOnGameLoopThreadAsync(() => FinalWordFloatChecks.Run(canvas, finalWordLyrics));
            var ttmlWordLyrics = await PlaybackTimingChecks.LoadAsync(WordAnimationModeChecks.TtmlSample);
            await canvas.RunOnGameLoopThreadAsync(() => WordAnimationModeChecks.Run(canvas, finalWordLyrics, ttmlWordLyrics));
            await canvas.RunOnGameLoopThreadAsync(() => MotionChecks.Run(canvas));
            await canvas.RunOnGameLoopThreadAsync(() => ViewportTransformChecks.Run(canvas));
            await canvas.RunOnGameLoopThreadAsync(() => HdrProjectionChecks.Run(canvas));
            await canvas.RunOnGameLoopThreadAsync(() => EdgeFeatheringChecks.Run(canvas));
            var creditsLyrics = await PlaybackTimingChecks.LoadAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "lulu.qrc.txt")));
            await canvas.RunOnGameLoopThreadAsync(() => DenseCreditsChecks.Run(canvas, creditsLyrics));
            await canvas.RunOnGameLoopThreadAsync(ZeroDurationChecks.Run);
            await canvas.RunOnGameLoopThreadAsync(() => FlowWaveWordExitChecks.Run(canvas));
            var paintLyrics = await PlaybackTimingChecks.LoadAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "paint-it-black.qrc.txt")));
            await canvas.RunOnGameLoopThreadAsync(() => GlowHandoffChecks.Run(canvas, paintLyrics));
            await canvas.RunOnGameLoopThreadAsync(() => HighlightChecks.Run(canvas));
            await DesktopHighlightChecks.RunAsync();
            var timedLyrics = await PlaybackTimingChecks.LoadAsync();
            await canvas.RunOnGameLoopThreadAsync(() => FlowWaveWordExitChecks.RunSong(canvas, timedLyrics));
            await canvas.RunOnGameLoopThreadAsync(() => PlaybackTimingChecks.Run(canvas, timedLyrics));
            var emptyGroupLyrics = await PlaybackTimingChecks.LoadAsync(EmptyTimestampChecks.Sample);
            await canvas.RunOnGameLoopThreadAsync(() => EmptyTimestampChecks.Run(canvas, emptyGroupLyrics));
            for (int i = 0; i < 300; i++)
            {
                UILyricsBus.Publish(Lyrics("Switch " + i));
                if (i % 3 == 0) await Task.Delay(1);
            }
            canvas.Paused = true;
            UILyricsBus.Publish(Lyrics("Published while paused"));
            await pausedDraw.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canvas.Paused = false;
            UILyricsBus.Publish([]);
            await Task.Delay(100);
            await canvas.RunOnGameLoopThreadAsync(() => Check(!coordinator.HasLyrics, "Empty lyrics must retire the previous song"));
            UILyricsBus.Publish(Lyrics("Before close"));
            await Task.Delay(100);
            RenderLyricsLine? beforeClose = null;
            await canvas.RunOnGameLoopThreadAsync(() => beforeClose = Lines(coordinator).Single());
            UILyricsBus.Publish(Lyrics("Pending at close"));
            coordinator.PrepareForShutdown();
            coordinator.PrepareForShutdown();
            UILyricsBus.Publish(Lyrics("After close"));
            await Task.Delay(50);
            if (renderFailure.Task.IsCompleted) throw await renderFailure.Task;
            Check(beforeClose!.CachedFill is null && beforeClose.PrimaryTextLayout is null && !coordinator.HasLyrics,
                "Shutdown must release active resources and discard pending lyrics");
            Check(frames > 2, "Real Win2D drawing must have run");
            File.WriteAllText(output, $"PASS: complete native glyph motion, no stationary ink, unchanged neighbors and return to baseline for italic English, Cyrillic with combining accent, Calibri fi ligature, wrapped rows and RTL text; RTL sweep direction; long-row draw and cache retirement; desktop glyph and native soft shadow move and settle together, paint updates preserve masks, and shadow toggles release and recreate native effects; neutral scale skips and retires masks, sub-100% scale animates, and detach/reattach retires and restores native glyph resources while late callbacks stay blank; 16 first-line startup/song-switch/clock cases with same-row bidirectional seek and pause; automatic/always/never word sweep in native pixels, timed/plain/fallback lyrics and live emphasis reset; reported LRC repetition/mess final-word and last-character float with independent glow/scale hold in flow-wave and normal modes; Paint It Black complete sidecar/parser/projection with six black glow-to-inactive handoffs, real final/earlier glyph pixels, light/dark colors and 4/8ms sampling; flow-wave final-word emphasis hold and native drawing through shared delay/return, original 0/300ms word margins, long-gap settling, pause, forward/backward seek and relayout; actual The Story of Us sidecar/parser/projection with brave flow-wave visual retirement and normal Sine/Out return before 157681ms, exact musical row switch and backward seek; main and desktop gap highlight retention with real drawing, completed fill pixels, exact entrance switch, backward seek, paused gap and overlap; signed fan and perspective pixel projection across the layout boundary, viewport clipping, cross-pane hit tests, manual-scroll flattening, automatic tilt exit, upper/lower edge feathering with SDR/HDR before-after pixel checks, HDR per-row projection over a fluid cache at 144 DPI, and continuous current-row rotation through flow-wave delays, short entrances, pause and seek; shared visible-origin wave, scale/blur/opacity delay, short-line handling, seek/relayout and live CanvasAnimatedControl frame, native cache retirement, 300 rapid publications, paused redraw, empty lyrics and repeated shutdown with pending work; {frames} frames.\n");
        }
        catch (Exception ex) { File.WriteAllText(output, "FAIL: " + ex); }
        finally
        {
            releaseFrame.Set();
            canvas.Paused = true;
            canvas.RemoveFromVisualTree();
            coordinator.PrepareForShutdown();
            window.Close();
            Exit();
        }
    }
}

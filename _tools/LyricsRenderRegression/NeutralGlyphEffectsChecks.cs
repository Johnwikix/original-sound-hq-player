using System.Reflection;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Messages;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using Windows.Foundation;

internal static class NeutralGlyphEffectsChecks
{
    private static readonly FieldInfo RenderLines = typeof(LyricsRenderCoordinator)
        .GetField("_renderLines", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static void Run(CanvasDevice device)
    {
        const int width = 600, height = 360;
        var bounds = new Rect(0, 0, width, height);
        var coordinator = new LyricsRenderCoordinator { LyricsRegion = bounds, LyricsViewport = bounds };
        using var target = new CanvasRenderTarget(device, width, height, 96);

        try
        {
            coordinator.Attach();
            coordinator.OnCreateResources();
            LyricsFontSizeBus.Publish(48);
            TimeProgressBus.SetClock(static () => 4500);
            TimeProgressBus.Publish(4500);
            IsPlayingBus.Publish(true);
            UILyricsBus.Publish([GlyphClusterChecks.CreateLine("Neutral glyph scale")], animateChange: false);

            var neutral = DrawAtScale(100);
            GlyphClusterChecks.Check(neutral.PrimaryGlyphClusters.Count == 0,
                "Neutral 100% scale without lift/glow must leave the shaped glyph cache unallocated.");

            var reduced = DrawAtScale(85);
            GlyphClusterChecks.Check(reduced.PrimaryGlyphClusters.Count > 0,
                "Reducing character scale below 100% must still enable the shaped glyph animation.");

            var previousMask = reduced.PrimaryGlyphClusters[0].FillMask;
            coordinator.Detach();
            coordinator.Detach();
            GlyphClusterChecks.Check(reduced.PrimaryGlyphClusters.Count == 0,
                "Detaching the lyric presentation must release its animated glyph masks.");

            coordinator.OnUpdate(device, TimeSpan.FromSeconds(1d / 60));
            Draw();
            GlyphClusterChecks.Check(reduced.PrimaryGlyphClusters.Count == 0 && target.GetPixelColors().All(pixel => pixel.A == 0),
                "Late update and draw callbacks must leave the detached lyric presentation blank.");

            coordinator.Attach();
            var resumed = DrawAtScale(85);
            GlyphClusterChecks.Check(ReferenceEquals(resumed, reduced) && resumed.PrimaryGlyphClusters.Count > 0
                && !ReferenceEquals(resumed.PrimaryGlyphClusters[0].FillMask, previousMask),
                "Reattaching must recreate native masks for the retained lyric row.");

            var returned = DrawAtScale(100);
            GlyphClusterChecks.Check(resumed.PrimaryGlyphClusters.Count == 0 && returned.PrimaryGlyphClusters.Count == 0,
                "Returning to 100% scale must release the animated glyph masks.");
        }
        finally
        {
            TimeProgressBus.SetClock(null);
            coordinator.PrepareForShutdown();
        }

        RenderLyricsLine DrawAtScale(double scale)
        {
            LyricsSettingsBus.Publish(new("Segoe UI", CanvasHorizontalAlignment.Left, true, 1, 0,
                0, 0, scale, 500, false, false, .65, .75, 0, EasingType.Sine, EaseMode.Out,
                .4, 60, false, Colors.White, isLyricsEdgeFeatheringEffectEnabled: false,
                wordByWordEffectMode: WordByWordEffectMode.Always));
            for (int i = 0; i < 90; i++)
                coordinator.OnUpdate(device, TimeSpan.FromSeconds(1d / 60));
            Draw();

            var line = ((List<RenderLyricsLine>)RenderLines.GetValue(coordinator)!).Single();
            GlyphClusterChecks.Check(line.CachedFill is not null && target.GetPixelColors().Any(pixel => pixel.A > 128),
                "The timed row must have a native fill and visible ink at the requested scale.");
            return line;
        }

        void Draw()
        {
            using var drawing = target.CreateDrawingSession();
            drawing.Clear(Colors.Transparent);
            using var scope = CanvasDrawingSessionScope.Borrow(drawing);
            coordinator.OnDraw(device, scope.Context);
        }
    }
}

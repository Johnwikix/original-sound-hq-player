using System.Reflection;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Interop;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Windows.UI;
using WinUIMusicPlayer.DesktopLyrics;

internal static class DesktopGlyphShadowChecks
{
    private static readonly FieldInfo CurrentLine = typeof(CanvasLyricsRenderer).GetField("_currentLine", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo DrawCore = typeof(CanvasLyricsRenderer).GetMethod("DrawCore", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static async Task RunAsync()
    {
        using var desktop = new CanvasLyricsRenderer();
        var draw = DrawCore.CreateDelegate<Action<ICanvasAnimatedControl, CanvasDrawContext>>(desktop);
        var canvas = (CanvasAnimatedControl)desktop.Content;
        var window = new Window { Content = canvas, Title = "Desktop glyph shadow regression" };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(650, 400));
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        desktop.SetStyle(CreateStyle(glow: false, floatAmount: 6, scale: false, scaleAmount: 100));
        desktop.SetIsPlaying(false);
        desktop.SetLyrics([GlyphClusterChecks.CreateLine("у\u0301")]);
        desktop.SetPlaybackTime(9900);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void InspectFrame(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
        {
            if (completion.Task.IsCompleted || CurrentLine.GetValue(desktop) is not RenderLyricsLine { CachedFill: not null } line
                || line.PlayedPrimaryOpacityTransition.Value < 0.98 || line.UnplayedPrimaryOpacityTransition.Value < 0.98)
                return;

            try
            {
                Verify(sender, line, draw);
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }

        canvas.Draw += InspectFrame;
        try
        {
            window.Activate();
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            canvas.Draw -= InspectFrame;
            await VerifyZeroAmountsAsync(desktop, canvas);
            await VerifyPaintUpdatesAsync(desktop, canvas);
        }
        finally
        {
            canvas.Draw -= InspectFrame;
            canvas.Paused = true;
            canvas.RemoveFromVisualTree();
            window.Close();
        }
    }

    private static DesktopLyricsStyle CreateStyle(bool glow, double floatAmount, bool scale, double scaleAmount) =>
        new(70, "Times New Roman", Colors.White, 400,
            false, false, glow, true, scale, 1000, 0, floatAmount, scaleAmount, true, 50, WordByWordEffectMode.Always);

    private static async Task VerifyZeroAmountsAsync(CanvasLyricsRenderer desktop, CanvasAnimatedControl canvas)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void InspectFrame(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
        {
            if (completion.Task.IsCompleted || CurrentLine.GetValue(desktop) is not RenderLyricsLine { PrimaryText: "A" } line)
                return;

            var character = line.PrimaryRenderChars[0];
            if (character.ScaleTransition.Value <= 1.02) return;
            if (character.FloatTransition.Value != 0 || character.GlowTransition.Value != 0)
                completion.TrySetException(new InvalidOperationException("Desktop zero float and glow amounts must remain off while scale animates."));
            else
                completion.TrySetResult();
        }

        canvas.Draw += InspectFrame;
        try
        {
            desktop.SetStyle(CreateStyle(glow: true, floatAmount: 0, scale: true, scaleAmount: 125));
            desktop.SetPlaybackTime(500);
            desktop.SetLyrics([GlyphClusterChecks.CreateLine("A")]);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { canvas.Draw -= InspectFrame; }
    }

    private static async Task VerifyPaintUpdatesAsync(CanvasLyricsRenderer desktop, CanvasAnimatedControl canvas)
    {
        const string text = "Shadow resources";
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var appliedColor = typeof(CanvasLyricsRenderer).GetField("_color", privateInstance)!;
        var appliedShadow = typeof(CanvasLyricsRenderer).GetField("_shadowAmount", privateInstance)!;
        var glyphShadow = typeof(RenderLyricsGlyphCluster).GetField("_shadow", privateInstance)!;
        var glyphShadowTint = typeof(RenderLyricsGlyphCluster).GetField("_shadowTint", privateInstance)!;

        desktop.SetPlaybackTime(8000);
        desktop.SetLyrics([GlyphClusterChecks.CreateLine(text)]);
        var originalStyle = CreateStyle(glow: false, floatAmount: 4, scale: false, scaleAmount: 100);
        var original = await ObserveStyleAsync(originalStyle);
        GlyphClusterChecks.Check(original.Mask is not null && original.Shadow is not null,
            "The timed desktop row must create its glyph mask and native soft shadow.");

        var tintedStyle = originalStyle with { Color = Colors.Gold };
        var tinted = await ObserveStyleAsync(tintedStyle);
        CheckRetainedMask(tinted, "Changing the desktop lyric color");
        GlyphClusterChecks.Check(ReferenceEquals(tinted.Shadow, original.Shadow),
            "A desktop lyric color change must reuse the existing native soft shadow.");

        var lighterStyle = tintedStyle with { ShadowAmount = 25 };
        var lighter = await ObserveStyleAsync(lighterStyle);
        CheckRetainedMask(lighter, "Changing to a nonzero shadow strength");
        GlyphClusterChecks.Check(ReferenceEquals(lighter.Shadow, original.Shadow),
            "A nonzero shadow strength change must reuse the existing native soft shadow.");

        var unshadowedStyle = lighterStyle with { ShadowAmount = 0 };
        var unshadowed = await ObserveStyleAsync(unshadowedStyle);
        CheckRetainedMask(unshadowed, "Disabling the desktop soft shadow");
        GlyphClusterChecks.Check(unshadowed.Shadow is null && unshadowed.Tint is null,
            "Disabling the desktop soft shadow must discard both native effects.");

        var restored = await ObserveStyleAsync(lighterStyle);
        CheckRetainedMask(restored, "Re-enabling the desktop soft shadow");
        GlyphClusterChecks.Check(restored.Shadow is not null && !ReferenceEquals(restored.Shadow, original.Shadow),
            "Re-enabling the desktop soft shadow must recreate its native effects.");

        var relaid = await ObserveStyleAsync(lighterStyle with { FontSize = 60 });
        GlyphClusterChecks.Check(!ReferenceEquals(relaid.Line, original.Line)
            && original.Line.PrimaryTextLayout is null && original.Line.PrimaryGlyphClusters.Count == 0,
            "Changing desktop font size must replace the line and retire its previous glyph resources.");

        void CheckRetainedMask(
            (RenderLyricsLine Line, CanvasCommandList? Mask, object? Shadow, object? Tint) frame, string action)
        {
            GlyphClusterChecks.Check(ReferenceEquals(frame.Line, original.Line) && ReferenceEquals(frame.Mask, original.Mask),
                action + " must retain the current line and its glyph mask.");
        }

        async Task<(RenderLyricsLine Line, CanvasCommandList? Mask, object? Shadow, object? Tint)> ObserveStyleAsync(DesktopLyricsStyle style)
        {
            var completion = new TaskCompletionSource<(RenderLyricsLine Line, CanvasCommandList? Mask, object? Shadow, object? Tint)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            void InspectFrame(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
            {
                if (completion.Task.IsCompleted
                    || CurrentLine.GetValue(desktop) is not RenderLyricsLine { PrimaryText: text, CachedFill: not null } line
                    || (Color)appliedColor.GetValue(desktop)! != style.Color
                    || (double)appliedShadow.GetValue(desktop)! != style.ShadowAmount
                    || line.PrimaryTextLayout!.GetFontSize(0) != (float)style.FontSize)
                    return;
                var cluster = line.PrimaryGlyphClusters.FirstOrDefault();
                if (cluster is not null)
                    completion.TrySetResult((line, cluster.FillMask, glyphShadow.GetValue(cluster), glyphShadowTint.GetValue(cluster)));
            }

            canvas.Draw += InspectFrame;
            try
            {
                desktop.SetStyle(style);
                return await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { canvas.Draw -= InspectFrame; }
        }
    }

    private static void Verify(ICanvasAnimatedControl sender, RenderLyricsLine line, Action<ICanvasAnimatedControl, CanvasDrawContext> draw)
    {
        const int width = 650;
        const int height = 400;
        const int lift = -95;
        using var target = new CanvasRenderTarget(sender, width, height, 96);
        void Draw(CanvasDrawingSession drawing)
        {
            using var scope = CanvasDrawingSessionScope.Borrow(drawing);
            draw(sender, scope.Context);
        }

        var owner = line.PrimaryRenderChars[0];
        owner.FloatTransition.JumpTo(0);
        var settled = GlyphClusterChecks.ReadPixels(target, Draw);
        owner.FloatTransition.JumpTo(lift);
        var floated = GlyphClusterChecks.ReadPixels(target, Draw);
        owner.FloatTransition.JumpTo(0);
        var returned = GlyphClusterChecks.ReadPixels(target, Draw);

        static bool IsShadow(Color pixel) => pixel.A >= 50 && pixel.R < 12;
        static bool IsInk(Color pixel) => pixel.A >= 180 && pixel.R >= 128;
        int shadowCore = 0;
        int inkCore = 0;
        int lostShadow = 0;
        int lostInk = 0;
        int leftBehind = 0;
        for (int i = -lift * width; i < settled.Length; i++)
        {
            if (!IsShadow(settled[i]) && !IsInk(settled[i])) continue;
            int movedIndex = i + lift * width;
            if (IsShadow(settled[i]))
            {
                shadowCore++;
                if (!IsShadow(floated[movedIndex])) lostShadow++;
            }
            else
            {
                inkCore++;
                if (!IsInk(floated[movedIndex])) lostInk++;
            }

            int beforeMove = i - lift * width;
            if ((beforeMove >= settled.Length || settled[beforeMove].A < 16) && floated[i].A >= 50)
                leftBehind++;
        }

        GlyphClusterChecks.Check(shadowCore > 100 && inkCore > 100,
            $"desktop rendering must show a measurable glyph and contrasting shadow (ink {inkCore}, shadow {shadowCore})");
        GlyphClusterChecks.Check(lostShadow <= shadowCore * 0.03 && lostInk <= inkCore * 0.03 && leftBehind <= 6,
            $"desktop lost {lostInk}/{inkCore} lifted ink pixels and {lostShadow}/{shadowCore} lifted shadow pixels; {leftBehind} remained at the old position");
        GlyphClusterChecks.Check(settled.SequenceEqual(returned), "desktop glyph and shadow must both return to the same pixels");
    }
}

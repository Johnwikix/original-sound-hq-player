using System.Numerics;
using System.Reflection;
using System.Text.Json;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Messages;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using Windows.Foundation;
using Windows.Graphics.DirectX;

internal sealed partial class ProbeApplication
{
    private sealed record GlowEdgeSample(float ReferenceEnergy, float PaintedEnergy, float LargestDifference,
        float InsideEdgePeak, float OutsideEdgePeak);

    private void CheckLyricGlowEdges(string resultPath)
    {
        try
        {
            object result;
            try
            {
                _lyrics.Attach();
                _lyrics.OnCreateResources();
                result = MeasureLyricGlowEdges(CanvasDevice.GetSharedDevice());
            }
            finally
            {
                _lyrics.PrepareForShutdown();
            }
            File.WriteAllText(resultPath, JsonSerializer.Serialize(new { Status = "PASS", LyricGlowEdges = result }));
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            File.WriteAllText(resultPath, JsonSerializer.Serialize(new { Status = "FAIL", Error = error.ToString() }));
        }
    }

    private object MeasureLyricGlowEdges(CanvasDevice device)
    {
        var previousRegion = _lyrics.LyricsRegion;
        var previousViewport = _lyrics.LyricsViewport;
        IsPlayingBus.Publish(true);
        TimeProgressBus.SetClock(static () => 1000);
        try
        {
            var sdr = Measure(CanvasHorizontalAlignment.Left, WordByWordEffectMode.Never, default, 36, 96);
            var hdr = Measure(CanvasHorizontalAlignment.Left, WordByWordEffectMode.Never, Hdr, 52, 144);
            var timedSdr = Measure(CanvasHorizontalAlignment.Right, WordByWordEffectMode.Always, default, 44, 96);
            var timedHdr = Measure(CanvasHorizontalAlignment.Right, WordByWordEffectMode.Always, Hdr, 44, 96);
            var interior = Measure(CanvasHorizontalAlignment.Center, WordByWordEffectMode.Never, Hdr, 52, 96);
            return new { Sdr = sdr, Hdr = hdr, TimedSdr = timedSdr, TimedHdr = timedHdr, Interior = interior };
        }
        finally
        {
            TimeProgressBus.SetClock(null);
            _lyrics.LyricsRegion = previousRegion;
            _lyrics.LyricsViewport = previousViewport;
        }

        object Measure(CanvasHorizontalAlignment alignment, WordByWordEffectMode mode, PlaybackHdrColor color,
            int fontSize, float dpi)
        {
            const int width = 900, height = 360, left = 120;
            const string first = "Some pure white sand", second = "gaze at the horizon";
            const double anchor = .5, amount = 10;
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            bool leftAligned = alignment == CanvasHorizontalAlignment.Left;
            bool centered = alignment == CanvasHorizontalAlignment.Center;
            bool timed = mode == WordByWordEffectMode.Always;
            float lineScale = centered ? 1.3f : 1f;
            float scale = dpi / 96;
            int pixelWidth = (int)(width * scale), pixelHeight = (int)(height * scale);
            using var target = new CanvasRenderTarget(device, width, height, dpi,
                color.IsEnabled ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized,
                CanvasAlphaMode.Premultiplied);
            using var format = new CanvasTextFormat
            {
                FontFamily = "Segoe UI", FontSize = fontSize,
                FontWeight = new Windows.UI.Text.FontWeight(700), WordWrapping = CanvasWordWrapping.NoWrap
            };
            using var firstLayout = new CanvasTextLayout(target, first, format, 0, 0);
            using var secondLayout = new CanvasTextLayout(target, second, format, 0, 0);
            // Allow either phrase to fit in one wrap and keep the next word on the second wrap.
            int layoutWidth = centered ? width - 2 * left
                : (int)Math.Ceiling(Math.Max(firstLayout.LayoutBounds.Width, secondLayout.LayoutBounds.Width)) + 44;
            string text = first + (centered ? "\n" : " ") + second;
            var viewport = new Rect(0, 0, width, height);
            _lyrics.LyricsViewport = viewport;
            _lyrics.LyricsRegion = new Rect(left, 0, layoutWidth, height);
            LyricsFontSizeBus.Publish(fontSize);
            PublishSettings(amount);
            var fixture = new LyricLine { StartMs = 0, EndMs = 5000, HasRealWordTiming = timed };
            fixture.Words.Add(new LyricWord { Word = text, StartMs = 0, DurationMs = 900 });
            UILyricsBus.Publish([fixture], animateChange: false);
            for (int i = 0; i < 60; i++) _lyrics.OnUpdate(target, Delta);

            var lines = (List<RenderLyricsLine>)typeof(LyricsRenderCoordinator).GetField("_renderLines", privateInstance)!.GetValue(_lyrics)!;
            var line = lines.Single();
            var layout = line.PrimaryTextLayout!;
            if (layout.LineCount != 2 || line.PrimaryText != text)
                throw new InvalidOperationException($"Expected two wraps for the English fixture at {fontSize} DIP, got {layout.LineCount}.");

            // Freeze at peak to compare the same shaped ink and layout on both drawing paths.
            line.ScaleTransition.JumpTo(lineScale);
            line.PlayedPrimaryOpacityTransition.JumpTo(1);
            if (timed)
            {
                foreach (var character in line.PrimaryRenderChars)
                {
                    character.ProgressPlayed = 1;
                    character.GlowTransition.JumpTo(amount);
                }
            }
            else
            {
                typeof(RenderLyricsLine).GetProperty("EntryGlowTransition", privateInstance)!.SetValue(line,
                    new ValueTransition<double>(1, EasingHelper.GetInterpolatorByEasingType<double>(EasingType.Sine)));
            }

            DrawLyricsProbe(target, color);
            byte[] painted = target.GetPixelBytes();
            double y = height * anchor + (double)typeof(LyricsRenderCoordinator).GetField("_smoothedScrollY", privateInstance)!.GetValue(_lyrics)!;
            if (centered) return CompareWithUncroppedBlur();

            var renderer = new LyricsLineRenderer
            {
                Line = line, IsPlaying = true, CurrentProgressMs = 1000, WordByWordEffectMode = mode, IsScaleEnabled = timed
            };
            typeof(LyricsLineRenderer).GetMethod("SetPlaybackColor", privateInstance)!.Invoke(renderer, [color, amount]);
            using (var drawing = target.CreateDrawingSession())
            {
                drawing.Clear(Colors.Transparent);
                drawing.Transform = Matrix3x2.CreateTranslation(left, (float)(y + line.LayoutOffsetY));
                using var scope = CanvasDrawingSessionScope.Borrow(drawing);
                renderer.Draw(target, scope.Context);
            }
            byte[] reference = target.GetPixelBytes();
            renderer.ClearSharedResources();

            int edge = (int)Math.Round((leftAligned ? left : left + layoutWidth) * scale);
            int mid = (int)Math.Round((y + line.PrimaryPosition.Y + layout.LineMetrics[0].Height) * scale);
            var upper = Compare(0, mid);
            var lower = Compare(mid, pixelHeight);
            if (!Matches(upper) || !Matches(lower))
                throw new InvalidOperationException($"{alignment} {mode}, HDR {color.IsEnabled}, {fontSize} DIP at {dpi} DPI: layout edge {edge} clips the lyric glow. First wrap {upper}, second wrap {lower}.");

            // Move just the viewport edge onto the tested column. The extra halo should now meet that clip.
            _lyrics.LyricsViewport = leftAligned ? new Rect(left, 0, width - left, height) : new Rect(0, 0, left + layoutWidth, height);
            DrawLyricsProbe(target, color);
            float viewportLeak = MaxOutsideAlpha(target.GetPixelBytes());

            _lyrics.LyricsViewport = viewport;
            PublishSettings(0);
            DrawLyricsProbe(target, color);
            float plainLeak = MaxOutsideAlpha(target.GetPixelBytes());
            if (viewportLeak > .001f || plainLeak > .001f)
                throw new InvalidOperationException($"Unexpected pixels beyond {alignment} edge {edge}. Viewport {viewportLeak}, no glow {plainLeak}.");

            return new { Upper = upper, Lower = lower, ViewportLeak = viewportLeak, PlainLeak = plainLeak };

            void PublishSettings(double glow) => LyricsSettingsBus.Publish(new("Segoe UI", alignment, true, 1, 0,
                glow, 0, timed ? 110 : 100, 10000, false, false, .5, 0, 0, EasingType.Sine, EaseMode.Out, anchor, 60,
                false, Colors.White, isLyricsEdgeFeatheringEffectEnabled: false, wordByWordEffectMode: mode));

            GlowEdgeSample Compare(int firstRow, int stopRow)
            {
                float expectedEnergy = 0, paintedEnergy = 0, difference = 0, insidePeak = 0, outsidePeak = 0;
                for (int row = firstRow; row < stopRow; row++)
                {
                    insidePeak = Math.Max(insidePeak, ReadAlpha(painted, leftAligned ? edge : edge - 1, row));
                    for (int step = 0; step < (int)Math.Round(6 * scale); step++)
                    {
                        int x = leftAligned ? edge - 1 - step : edge + step;
                        float expected = ReadAlpha(reference, x, row);
                        float actual = ReadAlpha(painted, x, row);
                        expectedEnergy += expected;
                        paintedEnergy += actual;
                        difference = Math.Max(difference, Math.Abs(actual - expected));
                        if (step == 0) outsidePeak = Math.Max(outsidePeak, actual);
                    }
                }
                return new(expectedEnergy, paintedEnergy, difference, insidePeak, outsidePeak);
            }

            float MaxOutsideAlpha(byte[] pixels)
            {
                float maximum = 0;
                for (int row = 0; row < pixelHeight; row++)
                for (int x = leftAligned ? 0 : edge; x < (leftAligned ? edge : pixelWidth); x++)
                    maximum = Math.Max(maximum, ReadAlpha(pixels, x, row));
                return maximum;
            }

            float ReadAlpha(byte[] pixels, int x, int y)
                => color.IsEnabled ? ReadHalf(pixels, (y * pixelWidth + x) * 8 + 6)
                    : pixels[(y * pixelWidth + x) * 4 + 3] / 255f;

            object CompareWithUncroppedBlur()
            {
                // Evaluate the same HDR ink with an independent blur covering the entire local surface.
                var source = (ICanvasImage)typeof(RenderLyricsLine).GetField("_hdrEntryGlowInk", privateInstance)!.GetValue(line)!;
                using var blur = new GaussianBlurEffect
                {
                    Source = source, BorderMode = EffectBorderMode.Soft,
                    BlurAmount = (float)amount, BufferPrecision = CanvasBufferPrecision.Precision16Float
                };
                Matrix3x2 transform = Matrix3x2.CreateTranslation(0, (float)line.LayoutOffsetY)
                    * Matrix3x2.CreateScale(lineScale, line.CenterPosition) * Matrix3x2.CreateTranslation(left, (float)y);
                var overscan = new Rect(-80, -80, layoutWidth + 160, height + 160);
                using (var drawing = target.CreateDrawingSession())
                {
                    drawing.Clear(Colors.Transparent);
                    drawing.Transform = transform;
                    drawing.DrawImage(blur, overscan, overscan, 1f);
                    drawing.DrawImage(source);
                }
                byte[] uncropped = target.GetPixelBytes();
                using (var drawing = target.CreateDrawingSession())
                {
                    drawing.Clear(Colors.Transparent);
                    drawing.Transform = transform;
                    drawing.DrawImage(source);
                }
                byte[] ink = target.GetPixelBytes();
                int haloPixels = 0;
                float largestDifference = 0;
                Point largestDifferenceAt = default;
                for (int row = 0; row < pixelHeight; row++)
                for (int x = 0; x < pixelWidth; x++)
                {
                    if (ReadAlpha(ink, x, row) > .001f) continue;
                    float expected = ReadAlpha(uncropped, x, row);
                    if (expected > .01f) haloPixels++;
                    float difference = Math.Abs(expected - ReadAlpha(painted, x, row));
                    if (difference <= largestDifference) continue;
                    largestDifference = difference;
                    largestDifferenceAt = new Point(x, row);
                }
                if (haloPixels < 500 || largestDifference > .005f)
                    throw new InvalidOperationException($"Scaled centered wraps differ from an uncropped Gaussian. Halo pixels {haloPixels}, largest alpha difference {largestDifference} at {largestDifferenceAt}.");
                return new { HaloPixels = haloPixels, LargestDifference = largestDifference };
            }

            static bool Matches(GlowEdgeSample sample)
                => sample.ReferenceEnergy > .1f && sample.PaintedEnergy >= sample.ReferenceEnergy * .9f
                    && sample.LargestDifference <= .004f && sample.OutsideEdgePeak > 0;
        }
    }
}

using System.Numerics;
using System.Reflection;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Interop;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using Windows.Graphics.DirectX;
using WinRT;
using Windows.UI;

internal static class GlyphClusterChecks
{
    private const int Width = 720;
    private const int Height = 480;
    private const int Lift = -102;
    private const string Font = "Times New Roman";
    private const string RightToLeftText = "سلام عليكم  ";

    internal static void Run(ICanvasResourceCreator creator)
    {
        var failures = new List<string>();
        foreach (var sample in new[]
        {
            (Text: "It's just a…", Start: 5, Count: 1, MaxWidth: 620, Italic: true, Ligature: false),
            (Text: "у\u0301тро", Start: 0, Count: 2, MaxWidth: 620, Italic: true, Ligature: false),
            (Text: "fi shine", Start: 0, Count: 2, MaxWidth: 620, Italic: false, Ligature: true),
            (Text: "Morning comes around у\u0301тро", Start: 21, Count: 2, MaxWidth: 275, Italic: true, Ligature: false),
            (Text: RightToLeftText, Start: 0, Count: 1, MaxWidth: 620, Italic: false, Ligature: false),
        })
        {
            try { Verify(creator, sample.Text, sample.Start, sample.Count, sample.MaxWidth, sample.Italic, sample.Ligature); }
            catch (Exception error) { failures.Add($"{sample.Text}: {error.Message}"); }
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
        CheckLongLine(creator);
        CheckHdrRetirement(creator);
    }

    private static void Verify(ICanvasResourceCreator creator, string text, int start, int count, int maxWidth, bool italic, bool ligature)
    {
        const int fontSize = 70;
        var line = new RenderLyricsLine();
        line.LoadFromLyricLine(CreateLine(text), 10000);
        line.PrimaryPosition = new Vector2(70, 140);
        using var format = new CanvasTextFormat
        {
            FontFamily = ligature ? "Calibri" : Font,
            FontSize = fontSize,
            FontStyle = italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            WordWrapping = CanvasWordWrapping.WholeWord,
        };
        try
        {
            line.RecreateTextLayout(creator, fontSize, 0, Font, maxWidth, 260, CanvasHorizontalAlignment.Left, format);
            var layout = line.PrimaryTextLayout!;
            if (ligature)
            {
                using var typography = new CanvasTypography();
                typography.AddFeature(CanvasTypographyFeatureName.StandardLigatures, 1);
                layout.SetTypography(0, text.Length, typography);
                Check(layout.ClusterMetrics[0].CharacterCount == count, "Calibri must shape fi as one glyph cluster");
            }

            var cell = layout.GetCharacterRegions(start, count).Single().LayoutBounds;
            if (maxWidth == 275)
                Check(cell.Y > layout.GetCharacterRegions(0, 1)[0].LayoutBounds.Y,
                    "the selected glyph must be on a wrapped row");
            line.RecreateRenderChars(0);
            line.EnsureCaches(creator, 0);
            line.PlayedPrimaryOpacityTransition.JumpTo(1);
            line.UnplayedPrimaryOpacityTransition.JumpTo(1);
            var renderer = new LyricsLineRenderer
            {
                Line = line,
                IsPlaying = true,
                IsFloatEnabled = true,
                CurrentProgressMs = 10000,
                PlayedFillColor = Colors.White,
                UnplayedFillColor = Colors.White,
                WordByWordEffectMode = WordByWordEffectMode.Always,
            };

            using var target = new CanvasRenderTarget(creator, Width, Height, 96);
            var reference = ReadPixels(target, ds => ds.DrawTextLayout(layout, line.PrimaryPosition, Colors.White));
            var fixedInk = ReadPixels(target, ds =>
            {
                layout.SetColor(start, count, Colors.Transparent);
                ds.DrawTextLayout(layout, line.PrimaryPosition, Colors.White);
            });
            var selectedInk = ReadPixels(target, ds =>
            {
                layout.SetColor(0, text.Length, Colors.Transparent);
                layout.SetColor(start, count, Colors.White);
                ds.DrawTextLayout(layout, line.PrimaryPosition, Colors.White);
            });
            layout.SetColor(0, text.Length, Colors.White);

            int selectedCount = 0;
            int overhangCount = 0;
            int missingMoved = 0;
            int stationaryResidual = 0;
            int missingNeighbor = 0;
            var owner = line.PrimaryRenderChars.Single(character => character.StartIndex == start);
            var settled = DrawPixels(creator, target, renderer);
            owner.FloatTransition.JumpTo(Lift);
            var floated = DrawPixels(creator, target, renderer);
            for (int i = 0; i < selectedInk.Length; i++)
            {
                if (selectedInk[i].A < 16 && fixedInk[i].A >= 180 && settled[i].A >= 180 && floated[i].A < 128)
                    missingNeighbor++;
                if (selectedInk[i].A < 180) continue;
                selectedCount++;
                double x = i % Width + 0.5 - line.PrimaryPosition.X;
                if (x < cell.Left - 0.5 || x > cell.Right + 0.5)
                    overhangCount++;
                int movedIndex = i + Lift * Width;
                if (floated[movedIndex].A < 128)
                    missingMoved++;
                int beforeMove = i - Lift * Width;
                if (fixedInk[i].A < 16 && (beforeMove >= selectedInk.Length || selectedInk[beforeMove].A < 16)
                    && floated[i].A >= 128)
                    stationaryResidual++;
            }

            owner.FloatTransition.JumpTo(0);
            var returned = DrawPixels(creator, target, renderer);
            int missingReturned = reference.Where((pixel, i) => pixel.A >= 180 && !HasNearbyCore(returned, i)).Count();
            int unexpectedReturned = returned.Where((pixel, i) => pixel.A >= 180 && !HasNearbyCore(reference, i)).Count();
            Check(selectedCount >= 75, $"native reference has only {selectedCount} core pixels");
            if (italic)
                Check(overhangCount >= 12, $"italic fixture has only {overhangCount} core pixels outside its advance");
            Check(missingMoved <= 4 && stationaryResidual <= 4 && missingNeighbor <= 6
                && missingReturned <= 6 && unexpectedReturned <= 6,
                $"{missingMoved}/{selectedCount} lifted core pixels missing, {stationaryResidual} remained at the old position, "
                + $"{missingNeighbor} neighbor pixels missing while lifted, {missingReturned} missing and {unexpectedReturned} unexpected "
                + $"after returning (overhang {overhangCount})");
            Check(settled.SequenceEqual(returned), "the return frame must match the original settled frame pixel for pixel");
            if (text == RightToLeftText) CheckRightToLeftSweep(creator, target, renderer, owner, selectedInk);
        }
        finally
        {
            line.DisposeCaches();
            line.DisposeTextGeometry();
            line.DisposeTextLayout();
        }
    }

    private static void CheckRightToLeftSweep(ICanvasResourceCreator creator, CanvasRenderTarget target,
        LyricsLineRenderer renderer, RenderLyricsChar character, Color[] selectedInk)
    {
        double start = character.StartMs;
        double end = character.EndMs ?? throw new InvalidOperationException("The RTL fixture must have a character end time.");
        renderer.CurrentProgressMs = (start + end) / 2;
        renderer.PlayedFillColor = Colors.Red;
        renderer.UnplayedFillColor = Colors.Blue;
        var partial = DrawPixels(creator, target, renderer);
        int redCount = 0;
        int redX = 0;
        int blueCount = 0;
        int blueX = 0;
        for (int i = 0; i < partial.Length; i++)
        {
            if (selectedInk[i].A < 180 || partial[i].A < 128) continue;
            if (partial[i].R - partial[i].B >= 64)
            {
                redCount++;
                redX += i % Width;
            }
            if (partial[i].B - partial[i].R >= 64)
            {
                blueCount++;
                blueX += i % Width;
            }
        }
        Check(redCount > 12 && blueCount > 12 && (double)redX / redCount > (double)blueX / blueCount + 4,
            $"the active RTL sweep must paint the right side of the partially played glyph red before the left (red {redCount}/{redX}, blue {blueCount}/{blueX})");
    }

    private static void CheckLongLine(ICanvasResourceCreator creator)
    {
        var line = new RenderLyricsLine();
        line.LoadFromLyricLine(CreateLine(string.Concat(Enumerable.Repeat("long roads ", 55))), 10000);
        using var target = new CanvasRenderTarget(creator, Width, Height, 96);
        try
        {
            LyricsLayoutManager.MeasureAndArrange(creator, [line], 20, 0, "Segoe UI", CanvasHorizontalAlignment.Left, Width, Height, 0);
            line.EnsureCaches(creator, 0);
            line.PlayedPrimaryOpacityTransition.JumpTo(1);
            line.UnplayedPrimaryOpacityTransition.JumpTo(1);
            var renderer = new LyricsLineRenderer
            {
                Line = line,
                IsPlaying = true,
                IsFloatEnabled = true,
                CurrentProgressMs = 10000,
                WordByWordEffectMode = WordByWordEffectMode.Always,
            };
            var pixels = DrawPixels(creator, target, renderer);
            Check(line.PrimaryGlyphClusters.Count > 400 && pixels.Count(pixel => pixel.A >= 128) > 4000,
                "the complete first draw of a long wrapping row must create and paint its glyph masks");
        }
        finally
        {
            line.DisposeCaches();
            line.DisposeTextGeometry();
            line.DisposeTextLayout();
        }

        Check(line.PrimaryGlyphClusters.Count == 0 && line.CachedFill is null && line.PrimaryTextLayout is null,
            "retiring a long row must release its glyph masks and layout resources");
    }

    private static void CheckHdrRetirement(ICanvasResourceCreator creator)
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var haloField = typeof(RenderLyricsChar).GetField("_hdrHalo", privateInstance)!;
        var glowField = typeof(RenderLyricsChar).GetField("_hdrGlow", privateInstance)!;
        var line = new RenderLyricsLine();
        line.LoadFromLyricLine(CreateLine("у\u0301"), 10000);
        using var target = new CanvasRenderTarget(creator, Width, Height, 144,
            DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
        var renderer = new LyricsLineRenderer
        {
            Line = line, IsPlaying = true, IsScaleEnabled = true, CurrentProgressMs = 9500,
            WordByWordEffectMode = WordByWordEffectMode.Always,
        };
        var setColor = typeof(LyricsLineRenderer).GetMethod("SetPlaybackColor", privateInstance)!
            .CreateDelegate<Action<PlaybackHdrColor, double>>(renderer);
        setColor(PlaybackHdrColor.FromNits(200, 600), 7);
        try
        {
            using var format = new CanvasTextFormat
            {
                FontFamily = Font, FontSize = 70, FontStyle = Windows.UI.Text.FontStyle.Italic,
            };
            line.PrimaryPosition = new Vector2(100, 140);
            line.RecreateTextLayout(creator, 70, 0, Font, 620, 260, CanvasHorizontalAlignment.Left, format);
            line.RecreateRenderChars(0);
            line.EnsureCaches(creator, 0);
            var character = line.PrimaryRenderChars[0];
            line.PlayedPrimaryOpacityTransition.JumpTo(1);
            line.UnplayedPrimaryOpacityTransition.JumpTo(1);
            character.ScaleTransition.JumpTo(1.3);
            character.FloatTransition.JumpTo(-25);
            character.GlowTransition.JumpTo(7);
            character.ProgressPlayed = 1;

            var first = Draw();
            Check(first.Any(value => value != 0), "HDR glyph lifetime fixture must paint scaled and floated native pixels.");
            var halo = Reference(haloField, character);
            var glow = Reference(glowField, character);

            line.DisposeGlyphClusterMasks();
            line.DisposeGlyphClusterMasks();
            Check(haloField.GetValue(character) is null && glowField.GetValue(character) is null,
                "Retiring the glyph cache must sever the retained HDR effect references.");
            CheckDisposed(halo);
            CheckDisposed(glow);

            var restored = Draw();
            Check(first.AsSpan().SequenceEqual(restored),
                "The 144-DPI glyph, overhang, and HDR halo must match after mask retirement and recreation.");
            Check(!ReferenceEquals(halo, Reference(haloField, character)) && !ReferenceEquals(glow, Reference(glowField, character)),
                "Drawing a retired HDR glyph must own fresh native effect references.");
        }
        finally
        {
            renderer.ClearSharedResources();
            line.DisposeCaches();
            line.DisposeTextGeometry();
            line.DisposeTextLayout();
        }

        byte[] Draw()
        {
            using (var drawing = target.CreateDrawingSession())
            {
                drawing.Clear(Colors.Transparent);
                drawing.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
                using var scope = CanvasDrawingSessionScope.Borrow(drawing);
                renderer.Draw(target, scope.Context);
            }
            return target.GetPixelBytes();
        }

        static IObjectReference Reference(FieldInfo field, RenderLyricsChar character)
        {
            object owner = field.GetValue(character)
                ?? throw new InvalidOperationException("HDR glyph and halo must lazily retain their native effects.");
            var reference = (IObjectReference)owner.GetType().GetProperty("Reference")!.GetValue(owner)!;
            Check(reference.ThisPtr != 0, "A drawn HDR glyph must own a live native effect reference.");
            return reference;
        }

        static void CheckDisposed(IObjectReference reference)
        {
            try { _ = reference.ThisPtr; }
            catch (ObjectDisposedException) { return; }
            throw new InvalidOperationException("Retiring the HDR glyph must dispose the owned COM reference.");
        }
    }

    // A per-cluster effect can sample an antialiased edge slightly differently than a single DrawTextLayout.
    private static bool HasNearbyCore(Color[] pixels, int index)
    {
        int x = index % Width;
        int y = index / Width;
        for (int row = Math.Max(0, y - 1); row <= Math.Min(Height - 1, y + 1); row++)
        {
            for (int column = Math.Max(0, x - 1); column <= Math.Min(Width - 1, x + 1); column++)
            {
                if (pixels[row * Width + column].A >= 128) return true;
            }
        }

        return false;
    }

    internal static LyricLine CreateLine(string text)
    {
        var line = new LyricLine { StartMs = 0, EndMs = 10000 };
        line.Words.Add(new() { Word = text, StartMs = 0, DurationMs = 10000 });
        return line;
    }

    internal static Color[] ReadPixels(CanvasRenderTarget target, Action<CanvasDrawingSession> draw)
    {
        using (var drawing = target.CreateDrawingSession())
        {
            drawing.Clear(Colors.Transparent);
            draw(drawing);
        }
        return target.GetPixelColors();
    }

    private static Color[] DrawPixels(ICanvasResourceCreator creator, CanvasRenderTarget target, LyricsLineRenderer renderer)
        => ReadPixels(target, drawing =>
        {
            using var scope = CanvasDrawingSessionScope.Borrow(drawing);
            renderer.Draw(creator, scope.Context);
        });

    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

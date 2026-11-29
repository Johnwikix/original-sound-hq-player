#nullable enable
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.Foundation;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;

// DirectWrite supplies the baseline, fallback face and positions for the entire shaped run.
internal sealed partial class LyricsGlyphClusterCapture : ICanvasTextRenderer
{
    private readonly ICanvasResourceCreator _creator;
    private readonly CanvasTextLayout _layout;
    private readonly List<RenderLyricsChar> _characters;
    private readonly CanvasSolidColorBrush _fillBrush;
    private readonly CanvasStrokeStyle? _strokeStyle;
    private readonly float _strokeWidth;
    private readonly Vector2 _origin;
    private readonly int[] _regionIndices;
    private readonly CanvasGlyph[] _singleGlyph = new CanvasGlyph[1];
    private readonly List<RenderLyricsGlyphCluster> _clusters = [];
    private bool _unsupportedRun;

    private LyricsGlyphClusterCapture(ICanvasResourceCreator creator, CanvasTextLayout layout,
        List<RenderLyricsChar> characters, CanvasTextLayoutRegion[] regions, Vector2 origin,
        CanvasSolidColorBrush fillBrush, CanvasStrokeStyle? strokeStyle, float strokeWidth)
    {
        _creator = creator;
        _layout = layout;
        _characters = characters;
        _origin = origin;
        _fillBrush = fillBrush;
        _strokeStyle = strokeStyle;
        _strokeWidth = strokeWidth;
        _regionIndices = new int[characters.Count];
        Array.Fill(_regionIndices, -1);
        for (int i = 0; i < regions.Length; i++)
        {
            var region = regions[i];
            int start = Math.Clamp(region.CharacterIndex, 0, characters.Count);
            int end = Math.Min(characters.Count, region.CharacterIndex + region.CharacterCount);
            _regionIndices.AsSpan(start, Math.Max(0, end - start)).Fill(i);
        }
    }

    public float Dpi => 96;
    public bool PixelSnappingDisabled => true;
    public Matrix3x2 Transform => Matrix3x2.Identity;

    internal static List<RenderLyricsGlyphCluster>? Capture(ICanvasResourceCreator creator,
        CanvasTextLayout layout, List<RenderLyricsChar> characters, CanvasTextLayoutRegion[] regions,
        Vector2 origin, float strokeWidth)
    {
        using var fillBrush = new CanvasSolidColorBrush(creator, Microsoft.UI.Colors.White);
        using var strokeStyle = strokeWidth > 0 ? new CanvasStrokeStyle
        {
            LineJoin = CanvasLineJoin.Round,
            StartCap = CanvasCapStyle.Round,
            EndCap = CanvasCapStyle.Round,
        } : null;

        var capture = new LyricsGlyphClusterCapture(creator, layout, characters, regions,
            origin, fillBrush, strokeStyle, strokeWidth);
        try
        {
            layout.DrawToTextRenderer(capture, Vector2.Zero);
            if (capture._unsupportedRun)
            {
                RenderLyricsGlyphCluster.DisposeAllMasks(capture._clusters);
                return null;
            }

            capture._clusters.Sort(static (left, right) => left.SourceStart.CompareTo(right.SourceStart));
            return capture._clusters;
        }
        catch
        {
            RenderLyricsGlyphCluster.DisposeAllMasks(capture._clusters);
            throw;
        }
    }

    public void DrawGlyphRun(Vector2 point, CanvasFontFace fontFace, float fontSize, CanvasGlyph[] glyphs,
        bool isSideways, uint bidiLevel, object brush, CanvasTextMeasuringMode measuringMode,
        string localeName, string textString, int[] clusterMapIndices, uint characterIndex,
        CanvasGlyphOrientation glyphOrientation)
    {
        if (_unsupportedRun || glyphs is not { Length: > 0 }) return;
        if (clusterMapIndices is not { Length: > 0 } || characterIndex > (uint)_characters.Count
            || clusterMapIndices.Length > _characters.Count - (int)characterIndex)
        {
            _unsupportedRun = true;
            return;
        }

        // The cluster map is indexed by UTF-16 position and may descend in an RTL run.
        // Follow glyph order for the baseline and keep the first logical cell for animation.
        Span<int> sourceStarts = glyphs.Length <= 256 ? stackalloc int[glyphs.Length] : new int[glyphs.Length];
        sourceStarts.Fill(-1);
        for (int i = 0; i < clusterMapIndices.Length; i++)
        {
            int glyphIndex = clusterMapIndices[i];
            if ((uint)glyphIndex >= (uint)sourceStarts.Length)
            {
                _unsupportedRun = true;
                return;
            }
            if (sourceStarts[glyphIndex] < 0)
                sourceStarts[glyphIndex] = i;
        }

        if (sourceStarts[0] < 0)
        {
            _unsupportedRun = true;
            return;
        }

        bool rightToLeft = (bidiLevel & 1) != 0;
        var orientation = CanvasTextLayout.GetGlyphOrientationTransform(glyphOrientation, isSideways, point);
        float advance = 0;
        for (int glyphStart = 0; glyphStart < glyphs.Length;)
        {
            int glyphEnd = glyphStart + 1;
            while (glyphEnd < glyphs.Length && sourceStarts[glyphEnd] < 0)
                glyphEnd++;

            int sourceStartInRun = sourceStarts[glyphStart];
            int sourceEndInRun = sourceStartInRun + 1;
            while (sourceEndInRun < clusterMapIndices.Length && clusterMapIndices[sourceEndInRun] == glyphStart)
                sourceEndInRun++;

            var baseline = point + new Vector2(rightToLeft ? -advance : advance, 0);
            _singleGlyph[0] = glyphs[glyphStart];
            var clusterGlyphs = glyphEnd - glyphStart == 1
                ? _singleGlyph
                : glyphs.AsSpan(glyphStart, glyphEnd - glyphStart).ToArray();
            RecordCluster((int)characterIndex + sourceStartInRun, sourceEndInRun - sourceStartInRun,
                baseline, orientation, fontFace, fontSize, clusterGlyphs,
                isSideways, bidiLevel, measuringMode, glyphOrientation);
            if (_unsupportedRun) return;

            for (int i = glyphStart; i < glyphEnd; i++)
                advance += glyphs[i].Advance;
            glyphStart = glyphEnd;
        }
    }

    private void RecordCluster(int sourceStart, int sourceLength, Vector2 baseline, Matrix3x2 orientation,
        CanvasFontFace fontFace, float fontSize, CanvasGlyph[] glyphs, bool isSideways, uint bidiLevel,
        CanvasTextMeasuringMode measuringMode, CanvasGlyphOrientation glyphOrientation)
    {
        // CreateGlyphRun rotates about the supplied baseline. Rotate the baseline about the
        // original run origin first so it agrees with the full run's orientation.
        using var geometry = _strokeStyle is null
            ? null
            : CanvasGeometry.CreateGlyphRun(_creator, Vector2.Transform(baseline, orientation),
                fontFace, fontSize, glyphs, isSideways, bidiLevel, measuringMode, glyphOrientation);
        var ink = geometry?.ComputeBounds() ?? default;
        if (geometry is not null && !HasInk(ink)) return;

        // The primary layout uses monochrome ink. Replay the original glyphs to keep text
        // rasterization and use the same shaped outlines for the round stroke.
        var fill = new CanvasCommandList(_creator);
        CanvasCommandList? stroke = null;
        bool recorded = false;
        try
        {
            using (var ds = fill.CreateDrawingSession())
            {
                ds.Transform = orientation * Matrix3x2.CreateTranslation(_origin);
                ds.DrawGlyphRun(baseline, fontFace, fontSize, glyphs, isSideways, bidiLevel, _fillBrush, measuringMode);
            }

            if (geometry is null)
            {
                // Read the recorded glyph ink when no outline geometry is required.
                ink = fill.GetBounds(_creator);
                if (!HasInk(ink)) return;
                ink = ink.AddX(-_origin.X).AddY(-_origin.Y);
            }

            int regionIndex = _regionIndices[sourceStart];
            if (regionIndex < 0)
            {
                _unsupportedRun = true;
                return;
            }

            if (geometry is not null)
            {
                stroke = new CanvasCommandList(_creator);
                using var ds = stroke.CreateDrawingSession();
                ds.DrawGeometry(geometry, _origin, Microsoft.UI.Colors.White, _strokeWidth, _strokeStyle);
            }

            var character = _characters[sourceStart];
            var layoutBounds = character.LayoutRect;
            if (sourceLength != 1 || !character.IsSingleCellCluster)
            {
                _layout.GetCaretPosition(sourceStart, false, out CanvasTextLayoutRegion layoutRegion);
                layoutBounds = layoutRegion.LayoutBounds;
            }
            // Round strokes extend at most half their width. Leave room for the antialiased edge.
            double pad = 1 + _strokeWidth / 2;
            var inkBounds = new Rect(ink.X - pad, ink.Y - pad, ink.Width + 2 * pad, ink.Height + 2 * pad);
            _clusters.Add(new RenderLyricsGlyphCluster(character, sourceLength,
                regionIndex, (bidiLevel & 1) != 0, layoutBounds, inkBounds, fill, stroke));
            recorded = true;
        }
        finally
        {
            if (!recorded)
            {
                try { stroke?.Dispose(); }
                finally { fill.Dispose(); }
            }
        }
    }

    private static bool HasInk(Rect bounds) => !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0;

    // Lyrics do not configure inline objects, decorations, or a trimming sign.
    public void DrawInlineObject(Vector2 point, ICanvasTextInlineObject inlineObject, bool isSideways,
        bool isRightToLeft, object brush, CanvasGlyphOrientation glyphOrientation) { }
    public void DrawUnderline(Vector2 point, float width, float thickness, float offset, float runHeight,
        CanvasTextDirection direction, object brush, CanvasTextMeasuringMode mode, string locale, CanvasGlyphOrientation orientation) { }
    public void DrawStrikethrough(Vector2 point, float width, float thickness, float offset,
        CanvasTextDirection direction, object brush, CanvasTextMeasuringMode mode, string locale, CanvasGlyphOrientation orientation) { }
}

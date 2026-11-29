#nullable enable
using Microsoft.Graphics.Canvas;
using Serilog;
using System;
using System.Collections.Generic;
using Windows.Foundation;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;

/// <summary>A DirectWrite glyph cluster and the timing cell that owns its animation.</summary>
public sealed partial class RenderLyricsGlyphCluster
{
    internal RenderLyricsGlyphCluster(RenderLyricsChar character, int sourceLength,
        int regionIndex, bool rightToLeft, Rect layoutBounds, Rect inkBounds,
        CanvasCommandList fillMask, CanvasCommandList? strokeMask)
    {
        Character = character;
        SourceLength = sourceLength;
        RegionIndex = regionIndex;
        IsRightToLeft = rightToLeft;
        LayoutBounds = layoutBounds;
        InkBounds = inkBounds;
        FillMask = fillMask;
        StrokeMask = strokeMask;
    }

    public RenderLyricsChar Character { get; }
    public int SourceStart => Character.StartIndex;
    public int SourceLength { get; }
    public int RegionIndex { get; }
    public bool IsRightToLeft { get; }

    /// <summary>The logical cluster cell relative to the layout origin.</summary>
    public Rect LayoutBounds { get; }

    /// <summary>The complete ink bounds including stroke and antialiasing, relative to the layout origin.</summary>
    public Rect InkBounds { get; }

    /// <summary>The white glyph coverage positioned at the line's cached origin.</summary>
    public CanvasCommandList FillMask { get; }

    /// <summary>The white outline coverage positioned at the line's cached origin.</summary>
    public CanvasCommandList? StrokeMask { get; }

    partial void DisposeDrawingEffects();

    private void DisposeMasks()
    {
        try { DisposeDrawingEffects(); }
        finally
        {
            try { StrokeMask?.Dispose(); }
            finally { FillMask.Dispose(); }
        }
    }

    internal static void DisposeAllMasks(List<RenderLyricsGlyphCluster>? clusters)
    {
        if (clusters is null) return;

        foreach (var cluster in clusters)
        {
            try { cluster.DisposeMasks(); }
            catch (Exception ex) { Log.Warning(ex, "Unable to release a lyric glyph mask"); }
        }
    }

    internal static void DisposeAllShadows(List<RenderLyricsGlyphCluster>? clusters)
    {
        if (clusters is null) return;

        foreach (var cluster in clusters)
        {
            try { cluster.DisposeShadow(); }
            catch (Exception ex) { Log.Warning(ex, "Unable to release a lyric glyph shadow"); }
        }
    }
}

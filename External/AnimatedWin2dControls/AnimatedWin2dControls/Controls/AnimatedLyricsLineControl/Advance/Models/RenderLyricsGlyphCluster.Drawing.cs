#nullable enable
using AnimatedWin2dControls.Interop;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using System;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;

public sealed partial class RenderLyricsGlyphCluster
{
    private AlphaMaskEffect? _coloredInk;
    private TintEffect? _strokeTint;
    private TintEffect? _shadowTint;
    private GaussianBlurEffect? _shadow;
    private GaussianBlurEffect? _defocus;
    private bool _useFloatPrecision;
    private Color _shadowColor;
    private float _shadowRadius;

    internal Rect GetSourceInk(Vector2 origin)
        => InkBounds.AddX(origin.X).AddY(origin.Y);

    internal void DrawAnimated(CanvasDrawContext ds, ICanvasImage image, Rect source, Vector2 origin, float opacity = 1)
    {
        double scale = Character.ScaleTransition.Value;
        double offsetY = Character.FloatTransition.Value;
        if (scale == 1 && opacity == 1)
        {
            // Translation alone needs no source rectangle or image remapping. Preserve
            // the rasterized glyph's sampling phase at fractional layout positions.
            ds.DrawImage(image, new Vector2(0, (float)offsetY));
            return;
        }

        double centerX = origin.X + LayoutBounds.X + LayoutBounds.Width / 2;
        double centerY = origin.Y + LayoutBounds.Y + LayoutBounds.Height / 2;
        var destination = new Rect(
            centerX + (source.X - centerX) * scale,
            centerY + (source.Y - centerY) * scale + offsetY,
            source.Width * scale, source.Height * scale);
        if (opacity == 1)
            ds.DrawImage(image, destination, source);
        else
            ds.DrawImage(image, destination, source, opacity);
    }

    internal AlphaMaskEffect GetColoredInk(RenderLyricsRegion region, bool useFloatPrecision)
    {
        _coloredInk ??= new AlphaMaskEffect { AlphaMask = FillMask, Source = region.FillComposite };

        if (_useFloatPrecision != useFloatPrecision)
        {
            CanvasBufferPrecision? precision = useFloatPrecision ? CanvasBufferPrecision.Precision16Float : null;
            _coloredInk.BufferPrecision = precision;
            if (_defocus is not null) _defocus.BufferPrecision = precision;
            if (_strokeTint is not null) _strokeTint.BufferPrecision = precision;
            _useFloatPrecision = useFloatPrecision;
        }
        return _coloredInk;
    }

    internal TintEffect GetStroke(Color color, PlaybackHdrColor hdr)
    {
        _strokeTint ??= new TintEffect
        {
            Source = StrokeMask,
            BufferPrecision = hdr.IsEnabled ? CanvasBufferPrecision.Precision16Float : null,
        };
        _strokeTint.ColorHdr = hdr.GetColor(color);
        return _strokeTint;
    }

    internal GaussianBlurEffect GetDefocus(ICanvasImage source, float blur)
    {
        _defocus ??= new GaussianBlurEffect
        {
            Source = source,
            BorderMode = EffectBorderMode.Soft,
            BufferPrecision = _useFloatPrecision ? CanvasBufferPrecision.Precision16Float : null,
        };
        _defocus.BlurAmount = blur;
        return _defocus;
    }

    internal GaussianBlurEffect GetShadow(Color color, float blur)
    {
        _shadowTint ??= new TintEffect { Source = FillMask, Color = _shadowColor };
        if (_shadowColor != color)
        {
            _shadowTint.Color = color;
            _shadowColor = color;
        }
        _shadow ??= new GaussianBlurEffect { Source = _shadowTint, BorderMode = EffectBorderMode.Soft, BlurAmount = _shadowRadius };
        if (_shadowRadius != blur)
        {
            _shadow.BlurAmount = blur;
            _shadowRadius = blur;
        }
        return _shadow;
    }

    partial void DisposeDrawingEffects()
    {
        try { Character.DisposeEffects(); }
        finally
        {
            try { _defocus?.Dispose(); }
            finally
            {
                try { _shadow?.Dispose(); }
                finally
                {
                    try { _shadowTint?.Dispose(); }
                    finally
                    {
                        try { _strokeTint?.Dispose(); }
                        finally { _coloredInk?.Dispose(); }
                    }
                }
            }
        }
    }
}

using System;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace WinUIMusicPlayer.Helper;

/// <summary>Runs one compositor animation. Image ownership stays with the presenter.</summary>
internal sealed class CoverFadeTransition(UIElement incoming, Action completed) : IDisposable
{
    private const string Progress = "CoverBlend.CrossFade";
    private Visual? _visual;
    private float _restOpacity;
    private CompositionScopedBatch? _batch;
    private UIElement? _host;
    private SpriteVisual? _sprite;
    private CompositionEffectBrush? _blendBrush;
    private CompositionVisualSurface? _incomingSurface;
    private CompositionVisualSurface? _outgoingSurface;
    private CompositionSurfaceBrush? _incomingBrush;
    private CompositionSurfaceBrush? _outgoingBrush;

    internal bool TryStart(TimeSpan duration, bool fadeOut = false, (UIElement Image, UIElement Host)? blend = null)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(incoming);
            _restOpacity = visual.Opacity;
            _visual = visual;
            var compositor = visual.Compositor;
            using var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.Duration = duration;
            if (blend is { } layers)
            {
                // Capture the XAML image visuals in the overlay's slot, leaving the ancestor
                // clip and higher XAML layers (such as the hover icon) around the blended pixels.
                PrepareBlend(compositor, visual, layers.Image, layers.Host);
                animation.InsertKeyFrame(0, 0);
                animation.InsertKeyFrame(1, 1);
            }
            else
            {
                animation.InsertKeyFrame(0, fadeOut ? _restOpacity : 0);
                animation.InsertKeyFrame(1, fadeOut ? 0 : _restOpacity);
            }

            _batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            try
            {
                _batch.Completed += OnCompleted;
                if (_blendBrush is { } brush)
                    brush.StartAnimation(Progress, animation);
                else
                    visual.StartAnimation(nameof(Visual.Opacity), animation);
            }
            finally
            {
                _batch.End();
            }
            return true;
        }
        catch (Exception ex)
        {
            Stop();
            App.GetLogger<CoverFadeTransition>().LogDebug(ex, "Unable to start the cover fade");
            return false;
        }
    }

    private void PrepareBlend(Compositor compositor, Visual incomingVisual, UIElement outgoing, UIElement host)
    {
        var outgoingVisual = ElementCompositionPreview.GetElementVisual(outgoing);
        var hostVisual = ElementCompositionPreview.GetElementVisual(host);
        _outgoingSurface = compositor.CreateVisualSurface();
        _incomingSurface = compositor.CreateVisualSurface();
        _outgoingBrush = RedirectCover(compositor, _outgoingSurface, hostVisual, outgoingVisual);
        _incomingBrush = RedirectCover(compositor, _incomingSurface, hostVisual, incomingVisual);
        using var effect = new CrossFadeEffect
        {
            Name = "CoverBlend",
            CrossFade = 0,
            // The compositor increases the weight of the first input as CrossFade rises.
            Source1 = new CompositionEffectSourceParameter("incoming"),
            Source2 = new CompositionEffectSourceParameter("outgoing")
        };
        using var factory = compositor.CreateEffectFactory(effect, new[] { Progress });
        _blendBrush = factory.CreateBrush();
        _blendBrush.SetSourceParameter("outgoing", _outgoingBrush);
        _blendBrush.SetSourceParameter("incoming", _incomingBrush);
        _sprite = compositor.CreateSpriteVisual();
        _sprite.Brush = _blendBrush;
        _sprite.Opacity = _restOpacity;
        _sprite.RelativeSizeAdjustment = Vector2.One;

        // Visual surfaces sample each root at full opacity. Hide the unblended copies
        // while the effect interpolates their premultiplied color and alpha together.
        _host = host;
        ElementCompositionPreview.SetElementChildVisual(host, _sprite);
        incomingVisual.Opacity = 0;
        outgoingVisual.Opacity = 0;
    }

    private static CompositionSurfaceBrush RedirectCover(
        Compositor compositor, CompositionVisualSurface surface, Visual overlay, Visual artwork)
    {
        surface.SourceVisual = artwork;
        using var size = compositor.CreateExpressionAnimation("overlay.Size");
        size.SetReferenceParameter("overlay", overlay);
        surface.StartAnimation(nameof(CompositionVisualSurface.SourceSize), size);
        using var offset = compositor.CreateExpressionAnimation(
            "Vector2(overlay.Offset.X - artwork.Offset.X, overlay.Offset.Y - artwork.Offset.Y)");
        offset.SetReferenceParameter("overlay", overlay);
        offset.SetReferenceParameter("artwork", artwork);
        surface.StartAnimation(nameof(CompositionVisualSurface.SourceOffset), offset);
        return compositor.CreateSurfaceBrush(surface);
    }

    private void OnCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (!ReferenceEquals(_batch, sender)) return;
        Stop();
        completed();
    }

    internal void Stop()
    {
        if (_batch is { } batch)
        {
            _batch = null;
            try
            {
                batch.Completed -= OnCompleted;
                batch.Dispose();
            }
            catch (Exception ex)
            {
                App.GetLogger<CoverFadeTransition>().LogDebug(ex, "Unable to release the cover fade batch");
            }
        }
        if (_host is { } host)
        {
            _host = null;
            try { ElementCompositionPreview.SetElementChildVisual(host, null); }
            catch (Exception ex) { App.GetLogger<CoverFadeTransition>().LogDebug(ex, "Unable to detach the cover fade visual"); }
        }
        if (_visual is { } visual)
        {
            _visual = null;
            try
            {
                visual.StopAnimation(nameof(Visual.Opacity));
                visual.Opacity = _restOpacity;
            }
            catch (Exception ex)
            {
                App.GetLogger<CoverFadeTransition>().LogDebug(ex, "Unable to restore the cover visual");
            }
        }
        Release(ref _sprite);
        Release(ref _blendBrush);
        Release(ref _incomingBrush);
        Release(ref _outgoingBrush);
        Release(ref _incomingSurface);
        Release(ref _outgoingSurface);
    }

    public void Dispose() => Stop();

    private static void Release<T>(ref T? resource) where T : class, IDisposable
    {
        var owned = resource;
        resource = null;
        try { owned?.Dispose(); }
        catch (Exception ex) { App.GetLogger<CoverFadeTransition>().LogDebug(ex, "Unable to release a cover fade resource"); }
    }
}

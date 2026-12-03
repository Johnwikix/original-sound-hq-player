using System;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace WinUIMusicPlayer.Helper;

/// <summary>Runs a cover fade in one compositor batch. Image ownership stays with the caller.</summary>
internal sealed class CoverFadeTransition(UIElement incoming, Action completed) : IDisposable
{
    private static readonly UISettings MotionSettings = new();
    private Visual? _visual;
    private Visual? _outgoingVisual;
    private ScalarKeyFrameAnimation? _fade;
    private ScalarKeyFrameAnimation? _outgoingFade;
    private CompositionScopedBatch? _batch;
    private bool _fadeOut;
    private float _restOpacity;
    private float _outgoingRestOpacity;

    internal bool TryStart(TimeSpan duration, bool fadeOut = false, UIElement? outgoing = null)
    {
        Stop();
        if (duration <= TimeSpan.Zero ||
            incoming is not FrameworkElement { IsLoaded: true, ActualWidth: > 0, Visibility: Visibility.Visible })
            return false;

        try
        {
            if (!MotionSettings.AnimationsEnabled) return false;
            var visual = ElementCompositionPreview.GetElementVisual(incoming);
            if (!ReferenceEquals(_visual, visual))
            {
                ReleaseAnimations();
                _visual = visual;
            }
            var compositor = visual.Compositor;
            float rest = visual.Opacity;
            if (_fade is null || _fadeOut != fadeOut || _restOpacity != rest)
            {
                _fade ??= compositor.CreateScalarKeyFrameAnimation();
                _fade.InsertKeyFrame(0, fadeOut ? rest : 0);
                _fade.InsertKeyFrame(1, fadeOut ? 0 : rest);
                _fadeOut = fadeOut;
            }
            _restOpacity = rest;
            _fade.Duration = duration;
            if (outgoing is not null)
            {
                _outgoingVisual = ElementCompositionPreview.GetElementVisual(outgoing);
                float outgoingRest = _outgoingVisual.Opacity;
                if (_outgoingFade is null || _outgoingRestOpacity != outgoingRest)
                {
                    _outgoingFade ??= compositor.CreateScalarKeyFrameAnimation();
                    _outgoingFade.InsertKeyFrame(0, outgoingRest);
                    _outgoingFade.InsertKeyFrame(1, 0);
                }
                _outgoingRestOpacity = outgoingRest;
                _outgoingFade.Duration = duration;
            }
            _batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch.Completed += OnCompleted;
            try
            {
                visual.StartAnimation(nameof(Visual.Opacity), _fade);
                if (_outgoingVisual is { } outgoingVisual)
                    outgoingVisual.StartAnimation(nameof(Visual.Opacity), _outgoingFade!);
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

    private void OnCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (!ReferenceEquals(_batch, sender)) return;
        Stop();
        completed();
    }

    internal void Stop()
    {
        var outgoingVisual = _outgoingVisual;
        _outgoingVisual = null;
        if (_batch is not { } batch) return;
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
        ResetVisual(_visual, _restOpacity);
        ResetVisual(outgoingVisual, _outgoingRestOpacity);
    }

    private static void ResetVisual(Visual? visual, float opacity)
    {
        if (visual is null) return;
        try
        {
            visual.StopAnimation(nameof(Visual.Opacity));
            visual.Opacity = opacity;
        }
        catch (Exception ex)
        {
            App.GetLogger<CoverFadeTransition>().LogDebug(ex, "Unable to reset the cover fade layer");
        }
    }

    public void Dispose()
    {
        Stop();
        _visual = null;
        ReleaseAnimations();
    }

    private void ReleaseAnimations()
    {
        ReleaseAnimation(ref _fade);
        ReleaseAnimation(ref _outgoingFade);
    }

    private static void ReleaseAnimation(ref ScalarKeyFrameAnimation? animation)
    {
        var owned = animation;
        animation = null;
        try { owned?.Dispose(); }
        catch (Exception ex) { App.GetLogger<CoverFadeTransition>().LogDebug(ex, "Unable to release the cover fade animation"); }
    }
}

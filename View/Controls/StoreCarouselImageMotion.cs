using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Numerics;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>主轮播使用 DevWinUI ImageFrame 的滑入与旧图淡出，推荐缩略图只淡出旧图。</summary>
internal sealed class StoreCarouselImageMotion : IDisposable
{
    /// <summary>沿用 ImageFrame.DefaultTransitionDuration，也供 StoreCarousel 文字区使用。</summary>
    internal static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(300);
    private readonly FrameworkElement _current;
    private readonly FrameworkElement _previous;
    private Visual? _currentVisual;
    private Visual? _previousVisual;
    private Vector3KeyFrameAnimation? _offsetAnimation;
    private ScalarKeyFrameAnimation? _fadeOutAnimation;
    private CompositionScopedBatch? _batch;
    internal event Action? Completed;

    /// <summary>保存两层展示区域；原生动画延至显式 Attach 时创建。</summary>
    internal StoreCarouselImageMotion(FrameworkElement current, FrameworkElement previous)
    {
        _current = current;
        _previous = previous;
    }
    /// <summary>创建与原 ImageFrame 相同的默认插值及目标关键帧。</summary>
    internal void Attach()
    {
        if (_currentVisual is not null) return;
        _currentVisual = ElementCompositionPreview.GetElementVisual(_current);
        _previousVisual = ElementCompositionPreview.GetElementVisual(_previous);
        var compositor = _currentVisual.Compositor;
        _fadeOutAnimation = compositor.CreateScalarKeyFrameAnimation();
        _fadeOutAnimation.InsertKeyFrame(0, 1);
        _fadeOutAnimation.InsertKeyFrame(1, 0);
        Stop();
    }
    /// <summary>从指定水平偏移滑入新图；偏移为零时原地渐变。</summary>
    internal void Start(double slideOffset)
    {
        if (_currentVisual is null || _previousVisual is null || _fadeOutAnimation is null) return;
        Stop();
        _fadeOutAnimation.Duration = slideOffset == 0 ? FadeDuration : Duration;
        _previousVisual.Opacity = 1;
        _batch = _currentVisual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _batch.Completed += BatchCompleted;
        if (slideOffset != 0)
        {
            _offsetAnimation ??= _currentVisual.Compositor.CreateVector3KeyFrameAnimation();
            _offsetAnimation.Duration = Duration;
            _offsetAnimation.InsertKeyFrame(0, new Vector3((float)slideOffset, 0, 0));
            _offsetAnimation.InsertKeyFrame(1, Vector3.Zero);
            _currentVisual.StartAnimation("Offset", _offsetAnimation);
        }
        _previousVisual.StartAnimation("Opacity", _fadeOutAnimation);
        _batch.End();
    }
    /// <summary>停止在途动画并呈现当前图，供快速切换、缩放、禁用动画和卸载使用。</summary>
    internal void Stop()
    {
        ReleaseBatch();
        if (_currentVisual is not null)
        {
            try
            {
                _currentVisual.StopAnimation("Offset");
                _currentVisual.Offset = Vector3.Zero;
                _currentVisual.Opacity = 1;
            }
            catch (Exception ex) { App.GetLogger<StoreCarouselImageMotion>().LogDebug(ex, "停止轮播进入动画失败"); }
        }
        if (_previousVisual is not null)
        {
            try
            {
                _previousVisual.StopAnimation("Opacity");
                _previousVisual.Opacity = 0;
            }
            catch (Exception ex) { App.GetLogger<StoreCarouselImageMotion>().LogDebug(ex, "停止轮播旧图淡出失败"); }
        }
    }
    private void BatchCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (!ReferenceEquals(sender, _batch)) return;
        Stop();
        Completed?.Invoke();
    }
    private void ReleaseBatch()
    {
        if (_batch is not { } batch) return;
        _batch = null;
        batch.Completed -= BatchCompleted;
        batch.Dispose();
    }
    /// <summary>释放自有动画；XAML 提供的 Visual 仅解除引用，不由本对象释放。</summary>
    public void Dispose()
    {
        Stop();
        Release(_offsetAnimation);
        Release(_fadeOutAnimation);
        _offsetAnimation = null;
        _fadeOutAnimation = null;
        _currentVisual = null;
        _previousVisual = null;
    }
    private static void Release(IDisposable? resource)
    {
        try { resource?.Dispose(); }
        catch (Exception ex) { App.GetLogger<StoreCarouselImageMotion>().LogDebug(ex, "释放轮播图片动画失败"); }
    }
}

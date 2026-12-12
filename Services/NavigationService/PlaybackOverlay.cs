using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.View;

namespace WinUIMusicPlayer.Services.NavigationService;

/// <summary>Owns one lazy playback control and all motion on its host. UI thread only.</summary>
internal sealed class PlaybackOverlay : IDisposable
{
    private readonly ContentControl _host;
    private readonly UIElement? _underlay;
    private readonly Func<PlayingDetailControl> _create;
    private readonly ILogger<PlaybackOverlay> _logger;
    private readonly UISettings _settings = new();
    private readonly DispatcherQueueTimer _expiry;
    private CancellationTokenSource? _operation;
    private Action? _completed;
    private bool _disposed;
    internal bool IsPreparingShow { get; private set; }
    internal bool IsMoving { get; private set; }

    internal PlaybackOverlay(ContentControl host, Func<PlayingDetailControl> create,
        ILogger<PlaybackOverlay> logger, UIElement? underlay = null)
    {
        _host = host;
        _underlay = underlay;
        _create = create;
        _logger = logger;
        ElementCompositionPreview.SetIsTranslationEnabled(host, true);
        _expiry = host.DispatcherQueue.CreateTimer();
        _expiry.Interval = TimeSpan.FromSeconds(2.5);
        _expiry.IsRepeating = false;
        _expiry.Tick += Expire;
        host.Unloaded += OnUnloaded;
    }

    internal void Show(int duration, Action? onCompleted = null, Action? onRevealing = null,
        Action? onEntranceStarted = null, Action? onPreparingHdr = null)
    {
        if (_disposed || _operation is not null || _host.Visibility == Visibility.Visible)
        {
            Notify(onCompleted);
            return;
        }

        _expiry.Stop();
        _completed = onCompleted;
        IsPreparingShow = true;
        _operation = new CancellationTokenSource();
        _ = ShowAsync(_operation, duration, onRevealing, onEntranceStarted, onPreparingHdr);
    }

    private async Task ShowAsync(CancellationTokenSource operation, int duration, Action? reveal,
        Action? started, Action? preparingHdr)
    {
        var token = operation.Token;
        try
        {
            var control = _host.Content as PlayingDetailControl ?? _create();
            bool hdr = control.ShouldPrepareHdrEntrance;
            if (hdr) Notify(preparingHdr);
            _host.Opacity = 0;
            _host.IsHitTestVisible = false;
            if (_underlay is not null) _underlay.IsHitTestVisible = false;
            _ = control.SetCanvasNavigationTransitionAsync(!hdr);
            if (_host.Content is null) _host.Content = control;
            _host.Visibility = Visibility.Visible;
            control.ResumeCanvasRendering(hdr);
            if (!control.IsLoaded || control.ActualHeight <= 0)
                await WaitForLayoutAsync(control, token);
            token.ThrowIfCancellationRequested();

            // HDR must stay opaque. A display or mode change invalidates the
            // in-flight motion and asks the control for a new presented frame.
            while (hdr && await control.PrepareHdrEntranceAsync(token) && control.ShouldPrepareHdrEntrance)
            {
                token.ThrowIfCancellationRequested();
                if (!control.IsHdrEntrancePresented) continue;
                if (duration > 0 && _settings.AnimationsEnabled &&
                    !await control.RunHdrEntranceMotionAsync(
                        ct => MoveAsync(true, true, duration, StartOnce, ct), () => _host.Opacity = 0, token))
                    continue;
                token.ThrowIfCancellationRequested();
                _host.Opacity = 1;
                StartOnce();
                Notify(reveal);
                Complete(operation);
                return;
            }

            // Only HDR fallback has an old swap chain to hand off. On a direct SDR
            // entrance let Win2D prepare its first frame concurrently with the fade.
            if (hdr) await control.PrepareSdrEntranceAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await MoveAsync(true, false, duration, StartOnce, token);
            token.ThrowIfCancellationRequested();
            Notify(reveal);
            await control.SetCanvasNavigationTransitionAsync(false).WaitAsync(token);
            Complete(operation);
        }
        catch (OperationCanceledException)
        {
            if (_operation == operation) Cancel();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "打开播放详情失败");
            if (_operation == operation) Cancel();
        }
        finally { operation.Dispose(); }

        void StartOnce()
        {
            var callback = started;
            started = null;
            Notify(callback);
        }
    }

    private static async Task WaitForLayoutAsync(FrameworkElement view, CancellationToken token)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.LayoutUpdated += Arranged;
        try { await ready.Task.WaitAsync(token); }
        finally { view.LayoutUpdated -= Arranged; }

        void Arranged(object? sender, object args)
        {
            if (view.IsLoaded && view.ActualHeight > 0) ready.TrySetResult();
        }
    }

    internal void Dismiss(int duration = 200, Action? onCompleted = null)
    {
        if (IsPreparingShow)
        {
            Cancel();
            Notify(onCompleted);
            return;
        }
        if (_disposed || _operation is not null || _host.Visibility == Visibility.Collapsed ||
            _host.Content is not PlayingDetailControl control)
        {
            Notify(onCompleted);
            return;
        }
        _completed = onCompleted;
        _operation = new CancellationTokenSource();
        _ = DismissAsync(_operation, control, duration);
    }

    private async Task DismissAsync(CancellationTokenSource operation, PlayingDetailControl control, int duration)
    {
        var token = operation.Token;
        try
        {
            _host.IsHitTestVisible = false;
            if (_underlay is not null) _underlay.IsHitTestVisible = false;
            bool hdr = control.TryBeginHdrDismissMotion();
            if (!hdr) await control.SetCanvasNavigationTransitionAsync(true).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await MoveAsync(false, hdr, duration, null, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _logger.LogError(error, "播放详情退场失败"); }
        finally
        {
            if (_operation == operation) Hide(operation);
            operation.Dispose();
        }
    }

    private async Task MoveAsync(bool entering, bool hdr, int duration, Action? started, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (duration <= 0 || !_settings.AnimationsEnabled)
        {
            if (entering) _host.Opacity = 1;
            Notify(started);
            return;
        }

        var owner = _operation;
        var visual = ElementCompositionPreview.GetElementVisual(_host);
        var compositor = visual.Compositor;
        // Keep HDR opaque throughout the full-height reveal. SDR lifts a short
        // distance from the footer while fading, without resizing either canvas.
        float height = (float)_host.ActualHeight;
        var offset = new Vector3(0, hdr ? height : Math.Min(height * .16f, entering ? 112 : 84), 0);
        using var easing = entering
            ? compositor.CreateCubicBezierEasingFunction(new(.16f, .84f), new(.24f, 1))
            : compositor.CreateCubicBezierEasingFunction(new(.4f, 0), new(.75f, .25f));
        using var move = compositor.CreateVector3KeyFrameAnimation();
        move.Duration = TimeSpan.FromMilliseconds(duration);
        move.InsertKeyFrame(0, entering ? offset : Vector3.Zero);
        move.InsertKeyFrame(1, entering ? Vector3.Zero : offset, easing);
        using var fade = hdr ? null : compositor.CreateScalarKeyFrameAnimation();
        if (fade is not null)
        {
            fade.Duration = move.Duration;
            fade.InsertKeyFrame(0, entering ? 0 : 1);
            fade.InsertKeyFrame(entering ? .72f : 1, entering ? 1 : 0);
            if (entering) fade.InsertKeyFrame(1, 1);
        }
        // The lyrics-only layout is transparent. Fade the browser as well to keep
        // the list text from shining through the lyrics until the last frame.
        bool transparent = _host.Content is PlayingDetailControl { ViewModel.IsBackgroundActive: false };
        using var browserFade = hdr || !transparent || _underlay is null ? null : compositor.CreateScalarKeyFrameAnimation();
        if (browserFade is not null)
        {
            browserFade.Duration = move.Duration;
            browserFade.InsertKeyFrame(0, entering ? 1 : 0);
            browserFade.InsertKeyFrame(entering ? .54f : 1, entering ? 0 : 1);
            if (entering) browserFade.InsertKeyFrame(1, 0);
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += Finished;
        try
        {
            IsMoving = true;
            try
            {
                if (!hdr) _host.Opacity = 1;
                visual.StartAnimation("Translation", move);
                if (fade is not null) visual.StartAnimation(nameof(visual.Opacity), fade);
                if (browserFade is not null)
                    ElementCompositionPreview.GetElementVisual(_underlay!).StartAnimation(nameof(visual.Opacity), browserFade);
            }
            finally { batch.End(); }
            if (hdr) _host.Opacity = 1;
            Notify(started);
            await done.Task.WaitAsync(token);
        }
        finally
        {
            batch.Completed -= Finished;
            // A cancelled operation may already have been superseded by another show.
            if (_operation == owner)
            {
                IsMoving = false;
                if (token.IsCancellationRequested)
                {
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
            }
        }

        void Finished(object sender, CompositionBatchCompletedEventArgs args) => done.TrySetResult();
    }

    private void ResetMotion()
    {
        IsMoving = false;
        var visual = ElementCompositionPreview.GetElementVisual(_host);
        visual.StopAnimation("Translation");
        visual.StopAnimation(nameof(visual.Opacity));
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        _host.Opacity = 1;
        visual.Opacity = 1;
        _host.IsHitTestVisible = true;
        if (_underlay is not null)
        {
            _underlay.IsHitTestVisible = _host.Visibility == Visibility.Collapsed;
            var browser = ElementCompositionPreview.GetElementVisual(_underlay);
            browser.StopAnimation(nameof(browser.Opacity));
            browser.Opacity = 1;
        }
    }

    private void Complete(CancellationTokenSource operation)
    {
        if (_operation != operation) return;
        _operation = null;
        IsPreparingShow = false;
        var complete = _completed;
        _completed = null;
        try { ResetMotion(); }
        catch (Exception error) { _logger.LogWarning(error, "播放动画复位失败"); }
        Notify(complete);
    }

    private void Cancel()
    {
        if (_operation is not { } operation) return;
        operation.Cancel();
        if (_operation == operation) Hide(operation);
    }

    private void Hide(CancellationTokenSource operation)
    {
        try
        {
            _host.Visibility = Visibility.Collapsed;
            if (_host.Content is PlayingDetailControl view)
            {
                view.PauseCanvasRendering();
                _ = view.SetCanvasNavigationTransitionAsync(false);
            }
        }
        catch (Exception error) { _logger.LogError(error, "暂停播放详情失败"); }
        finally
        {
            if (!_disposed) _expiry.Start();
            Complete(operation);
        }
    }

    private void Notify(Action? callback)
    {
        try { callback?.Invoke(); }
        catch (Exception error) { _logger.LogError(error, "播放详情回调失败"); }
    }

    private void Expire(DispatcherQueueTimer sender, object args)
    {
        if (!sender.IsRunning && _operation is null && _host.Visibility == Visibility.Collapsed) Release();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        Cancel();
        if (_host.Visibility == Visibility.Collapsed) Release();
    }

    private void Release()
    {
        _expiry.Stop();
        if (_host.Content is not PlayingDetailControl control) return;
        _host.Content = null;
        try { control.Dispose(); }
        catch (Exception error) { _logger.LogError(error, "释放播放详情失败"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Unloaded -= OnUnloaded;
        _expiry.Tick -= Expire;
        Cancel();
        Release();
    }
}

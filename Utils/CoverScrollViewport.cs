using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Foundation;

namespace WinUIMusicPlayer.Utils;

// One scrolling notification per scroll container, including the rows in its virtualization cache.
internal sealed class CoverScrollViewport
{
    private const int SettleTimeoutMs = 400;
    private static readonly ConditionalWeakTable<FrameworkElement, CoverScrollViewport> Ports = new();

    private readonly record struct ViewportGeometry(
        double Width, double Height,
        double OffsetX, double OffsetY,
        double ExtentWidth, double ExtentHeight,
        double ViewportWidth, double ViewportHeight,
        double OriginX, double OriginY);

    private readonly ScrollViewer? _scrollViewer;
    private readonly ScrollView? _scrollView;
    private readonly ScrollPresenter? _scrollPresenter;
    private readonly DispatcherQueueHandler _publish;
    private readonly SizeChangedEventHandler _onSizeChanged;
    private readonly EventHandler<object> _onLayoutUpdated;
    private readonly TypedEventHandler<DispatcherQueueTimer, object> _onSettleTick;
    private readonly EventHandler<ScrollViewerViewChangedEventArgs>? _onScrollViewerChanged;
    private readonly TypedEventHandler<ScrollView, object>? _onScrollViewChanged;
    private readonly TypedEventHandler<ScrollPresenter, object>? _onScrollPresenterChanged;
    private Action? _changed;
    private bool _queued;
    private bool _waitingForLayout;
    private long _settleDeadline;
    private int _stableLayouts;
    private bool _hasGeometry;
    private ViewportGeometry _lastGeometry;
    private DispatcherQueueTimer? _settleTimer;
    private bool _settleTimerSubscribed;

    internal FrameworkElement ClipElement { get; }

    private CoverScrollViewport(FrameworkElement clipElement, ScrollViewer? scrollViewer, ScrollView? scrollView,
        ScrollPresenter? scrollPresenter)
    {
        ClipElement = clipElement;
        _scrollViewer = scrollViewer;
        _scrollView = scrollView;
        _scrollPresenter = scrollPresenter;
        _publish = Publish;
        _onSizeChanged = OnClipSizeChanged;
        _onLayoutUpdated = OnLayoutUpdated;
        _onSettleTick = OnSettleTimerTick;
        if (scrollViewer is not null) _onScrollViewerChanged = OnScrollViewerChanged;
        else if (scrollView is not null) _onScrollViewChanged = OnScrollViewChanged;
        else if (scrollPresenter is not null) _onScrollPresenterChanged = OnScrollPresenterChanged;
    }

    internal static CoverScrollViewport Get(ScrollContentPresenter presenter, ScrollViewer scroll)
    {
        if (Ports.TryGetValue(presenter, out var port)) return port;
        port = new CoverScrollViewport(presenter, scroll, null, null);
        Ports.Add(presenter, port);
        return port;
    }

    internal static CoverScrollViewport Get(FrameworkElement clipElement, ScrollView scroll)
    {
        if (Ports.TryGetValue(clipElement, out var port)) return port;
        port = new CoverScrollViewport(clipElement, null, scroll, null);
        Ports.Add(clipElement, port);
        return port;
    }

    internal static CoverScrollViewport Get(ScrollPresenter presenter)
    {
        if (Ports.TryGetValue(presenter, out var port)) return port;
        port = new CoverScrollViewport(presenter, null, null, presenter);
        Ports.Add(presenter, port);
        return port;
    }

    internal void Observe(Action changed)
    {
        if (_changed is null)
        {
            SubscribeScroll();
            ClipElement.SizeChanged += _onSizeChanged;
        }

        _changed += changed;
        ObserveLayout();
    }

    internal void Forget(Action changed)
    {
        _changed -= changed;
        if (_changed is not null) return;
        UnsubscribeScroll();
        ClipElement.SizeChanged -= _onSizeChanged;
        StopObservingLayout();
        StopSettleTimer();
    }

    internal void Invalidate()
    {
        if (!_queued) _queued = ClipElement.DispatcherQueue.TryEnqueue(_publish);
    }

    internal void ObserveLayout()
    {
        if (_changed is null) return;
        _settleDeadline = Environment.TickCount64 + SettleTimeoutMs;
        _stableLayouts = 0;
        _hasGeometry = false;
        if (!_waitingForLayout)
        {
            _waitingForLayout = true;
            ClipElement.LayoutUpdated += _onLayoutUpdated;
        }
        ArmSettleTimer();
    }

    private void SubscribeScroll()
    {
        if (_scrollViewer is not null) _scrollViewer.ViewChanged += _onScrollViewerChanged;
        else if (_scrollView is not null) _scrollView.ViewChanged += _onScrollViewChanged;
        else if (_scrollPresenter is not null) _scrollPresenter.ViewChanged += _onScrollPresenterChanged;
    }

    private void UnsubscribeScroll()
    {
        if (_scrollViewer is not null) _scrollViewer.ViewChanged -= _onScrollViewerChanged;
        else if (_scrollView is not null) _scrollView.ViewChanged -= _onScrollViewChanged;
        else if (_scrollPresenter is not null) _scrollPresenter.ViewChanged -= _onScrollPresenterChanged;
    }

    private void StopObservingLayout()
    {
        if (!_waitingForLayout) return;
        _waitingForLayout = false;
        ClipElement.LayoutUpdated -= _onLayoutUpdated;
    }

    private void ArmSettleTimer()
    {
        if (_settleTimer is null)
        {
            _settleTimer = ClipElement.DispatcherQueue.CreateTimer();
            _settleTimer.IsRepeating = false;
            _settleTimer.Interval = TimeSpan.FromMilliseconds(SettleTimeoutMs);
        }
        if (!_settleTimerSubscribed)
        {
            _settleTimer.Tick += _onSettleTick;
            _settleTimerSubscribed = true;
        }
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private void StopSettleTimer()
    {
        if (_settleTimer is null) return;
        _settleTimer.Stop();
        if (_settleTimerSubscribed)
        {
            _settleTimer.Tick -= _onSettleTick;
            _settleTimerSubscribed = false;
        }
    }

    private bool TryReadGeometry(out ViewportGeometry geometry)
    {
        geometry = default;
        if (!ClipElement.IsLoaded || ClipElement.ActualWidth <= 0 || ClipElement.ActualHeight <= 0 ||
            ClipElement.XamlRoot is not { IsHostVisible: true })
            return false;

        Point origin;
        try
        {
            origin = ClipElement.TransformToVisual(null).TransformPoint(default);
        }
        catch (Exception ex) when (ex is ArgumentException or COMException)
        {
            return false;
        }

        var (ox, oy, ew, eh, vw, vh) = ReadScrollMetrics();
        geometry = new(ClipElement.ActualWidth, ClipElement.ActualHeight, ox, oy, ew, eh, vw, vh, origin.X, origin.Y);
        return true;
    }

    private (double OffsetX, double OffsetY, double ExtentWidth, double ExtentHeight, double ViewportWidth, double ViewportHeight) ReadScrollMetrics()
    {
        if (_scrollViewer is { } viewer)
            return (viewer.HorizontalOffset, viewer.VerticalOffset, viewer.ExtentWidth, viewer.ExtentHeight, viewer.ViewportWidth, viewer.ViewportHeight);
        if (_scrollView is { } view)
            return (view.HorizontalOffset, view.VerticalOffset, view.ExtentWidth, view.ExtentHeight, view.ViewportWidth, view.ViewportHeight);
        if (_scrollPresenter is { } presenter)
            return (presenter.HorizontalOffset, presenter.VerticalOffset, presenter.ExtentWidth, presenter.ExtentHeight, presenter.ViewportWidth, presenter.ViewportHeight);
        return default;
    }

    private void OnLayoutUpdated(object? sender, object args)
    {
        if (_changed is null)
        {
            StopObservingLayout();
            return;
        }
        Invalidate();
        if (TryReadGeometry(out var geometry))
        {
            if (_hasGeometry && geometry == _lastGeometry)
            {
                if (++_stableLayouts >= 2)
                    StopObservingLayout();
            }
            else
            {
                _lastGeometry = geometry;
                _hasGeometry = true;
                _stableLayouts = 0;
            }
        }
        else
        {
            _stableLayouts = 0;
            if (Environment.TickCount64 >= _settleDeadline)
                StopObservingLayout();
        }
    }

    private void OnSettleTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        StopObservingLayout();
        if (_changed is not null) Invalidate();
    }

    private void OnScrollViewerChanged(object? sender, ScrollViewerViewChangedEventArgs args) => Invalidate();
    private void OnScrollViewChanged(ScrollView sender, object args) => Invalidate();
    private void OnScrollPresenterChanged(ScrollPresenter sender, object args) => Invalidate();
    private void OnClipSizeChanged(object sender, SizeChangedEventArgs args) => Invalidate();

    private void Publish()
    {
        _queued = false;
        _changed?.Invoke();
    }
}

internal sealed class CoverVisibilityObserver
{
    private static readonly ConditionalWeakTable<UIElement, CoverVisibilityObserver> Observers = new();

    private readonly UIElement _element;
    private readonly DispatcherQueueHandler _publish;
    private readonly DependencyPropertyChangedCallback _onVisibilityChanged;
    private Action? _changed;
    private long _token;
    private bool _subscribed;
    private bool _queued;

    private CoverVisibilityObserver(UIElement element)
    {
        _element = element;
        _publish = Publish;
        _onVisibilityChanged = OnVisibilityChanged;
    }

    internal static CoverVisibilityObserver Get(UIElement element)
    {
        if (Observers.TryGetValue(element, out var observer)) return observer;
        observer = new CoverVisibilityObserver(element);
        Observers.Add(element, observer);
        return observer;
    }

    internal void Observe(Action changed)
    {
        if (!_subscribed)
        {
            _token = _element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, _onVisibilityChanged);
            _subscribed = true;
        }
        _changed += changed;
    }

    internal void Forget(Action changed)
    {
        _changed -= changed;
        if (_changed is not null || !_subscribed) return;
        _subscribed = false;
        _element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _token);
        _token = 0;
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (!_queued) _queued = _element.DispatcherQueue.TryEnqueue(_publish);
    }

    private void Publish()
    {
        _queued = false;
        _changed?.Invoke();
    }
}

internal sealed class CoverRootObserver
{
    private const int SettleTimeoutMs = 400;
    private static readonly int[] RetryDelaysMs = [50, 100, 150, 250];
    private static readonly ConditionalWeakTable<XamlRoot, CoverRootObserver> Observers = new();

    private readonly XamlRoot _root;
    private readonly TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> _onRootChanged;
    private readonly TypedEventHandler<AppWindow, AppWindowChangedEventArgs> _onAppWindowChanged;
    private readonly EventHandler<object> _onLayoutUpdated;
    private readonly DispatcherQueueHandler _publishSettle;
    private readonly TypedEventHandler<DispatcherQueueTimer, object> _onSettleTick;
    private readonly TypedEventHandler<DispatcherQueueTimer, object> _onRetryTick;
    private AppWindow? _appWindow;
    private Action<bool, bool, bool>? _changed;
    private double _lastScale;
    private bool _subscribed;
    private bool _windowSubscribed;
    private bool _waitingForLayout;
    private FrameworkElement? _layoutTarget;
    private long _settleDeadline;
    private int _stableLayouts;
    private bool _hasLayoutSize;
    private Size _lastLayoutSize;
    private DispatcherQueueTimer? _settleTimer;
    private bool _settleTimerSubscribed;
    private bool _settleNotifyQueued;
    private DispatcherQueueTimer? _retryTimer;
    private bool _retryTimerSubscribed;
    private int _retryIndex = -1;

    private CoverRootObserver(XamlRoot root)
    {
        _root = root;
        _lastScale = root.RasterizationScale;
        _onRootChanged = OnRootChanged;
        _onAppWindowChanged = OnAppWindowChanged;
        _onLayoutUpdated = OnLayoutUpdated;
        _publishSettle = PublishSettle;
        _onSettleTick = OnSettleTimerTick;
        _onRetryTick = OnRetryTimerTick;
    }

    internal static CoverRootObserver? Get(XamlRoot? root)
    {
        if (root is null) return null;
        if (Observers.TryGetValue(root, out var observer)) return observer;
        observer = new CoverRootObserver(root);
        Observers.Add(root, observer);
        return observer;
    }

    internal static CoverRootObserver? TryGet(XamlRoot? root) =>
        root is not null && Observers.TryGetValue(root, out var observer) ? observer : null;

    internal bool IsWindowVisible
    {
        get
        {
            if (_appWindow is not { } window) return true;
            try
            {
                return window.IsVisible;
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
            {
                return _root.IsHostVisible;
            }
        }
    }

    internal void Observe(Action<bool, bool, bool> changed)
    {
        EnsureSubscribed();
        _changed += changed;
    }

    internal void Forget(Action<bool, bool, bool> changed)
    {
        _changed -= changed;
        if (_changed is not null) return;
        if (_subscribed)
        {
            _subscribed = false;
            try { _root.Changed -= _onRootChanged; }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException) { }
        }
        if (_windowSubscribed)
        {
            _windowSubscribed = false;
            if (_appWindow is { } window)
            {
                _appWindow = null;
                try { window.Changed -= _onAppWindowChanged; }
                catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException) { }
            }
        }
        StopObservingLayout();
        StopSettleTimer();
        StopHostVisibilityRetry();
        _settleNotifyQueued = false;
    }

    internal void ObserveSettle()
    {
        if (_changed is null) return;
        _settleDeadline = Environment.TickCount64 + SettleTimeoutMs;
        _stableLayouts = 0;
        _hasLayoutSize = false;
        if (_root.Content is FrameworkElement target)
        {
            if (!ReferenceEquals(_layoutTarget, target))
            {
                StopObservingLayout();
                _layoutTarget = target;
            }
            if (!_waitingForLayout)
            {
                _waitingForLayout = true;
                target.LayoutUpdated += _onLayoutUpdated;
            }
        }
        ArmSettleTimer();
    }

    internal void Refresh()
    {
        if (_changed is null) return;
        EnsureSubscribed();
        bool windowVisible = IsWindowVisible;
        Notify(scaleChanged: false, observeSettle: _root.IsHostVisible || windowVisible, isRootChange: true);
        if (windowVisible && !_root.IsHostVisible)
            StartHostVisibilityRetry();
    }

    private void EnsureSubscribed()
    {
        if (!_subscribed)
        {
            _lastScale = _root.RasterizationScale;
            _root.Changed += _onRootChanged;
            _subscribed = true;
        }
        if (!_windowSubscribed)
        {
            try
            {
                if (_root.ContentIslandEnvironment is { } environment)
                {
                    _windowSubscribed = true;
                    var window = AppWindow.GetFromWindowId(environment.AppWindowId);
                    if (window is not null)
                    {
                        _appWindow = window;
                        window.Changed += _onAppWindowChanged;
                    }
                }
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
            {
                _windowSubscribed = true;
                _appWindow = null;
            }
        }
    }

    private DispatcherQueue? TryGetDispatcher() =>
        (_layoutTarget ?? _root.Content as FrameworkElement)?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();

    private void Notify(bool scaleChanged, bool observeSettle, bool isRootChange) =>
        _changed?.Invoke(scaleChanged, observeSettle, isRootChange);

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        double scale = sender.RasterizationScale;
        bool scaleChanged = scale != _lastScale;
        _lastScale = scale;
        if (sender.IsHostVisible)
            StopHostVisibilityRetry();
        Notify(scaleChanged, observeSettle: sender.IsHostVisible, isRootChange: true);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidVisibilityChange && !args.DidPresenterChange && !args.DidSizeChange) return;
        if (!IsWindowVisible)
        {
            StopHostVisibilityRetry();
            Notify(scaleChanged: false, observeSettle: false, isRootChange: true);
            return;
        }

        Notify(scaleChanged: false, observeSettle: true, isRootChange: true);
        if (!_root.IsHostVisible)
            StartHostVisibilityRetry();
    }

    private void StartHostVisibilityRetry()
    {
        if (_changed is null || !IsWindowVisible || _root.IsHostVisible) return;
        if (TryGetDispatcher() is not { } dispatcher) return;
        if (_retryTimer is null)
        {
            _retryTimer = dispatcher.CreateTimer();
            _retryTimer.IsRepeating = false;
        }
        if (!_retryTimerSubscribed)
        {
            _retryTimer.Tick += _onRetryTick;
            _retryTimerSubscribed = true;
        }
        _retryIndex = 0;
        _retryTimer.Stop();
        _retryTimer.Interval = TimeSpan.FromMilliseconds(RetryDelaysMs[0]);
        _retryTimer.Start();
    }

    private void StopHostVisibilityRetry()
    {
        _retryIndex = -1;
        if (_retryTimer is null) return;
        _retryTimer.Stop();
        if (_retryTimerSubscribed)
        {
            _retryTimer.Tick -= _onRetryTick;
            _retryTimerSubscribed = false;
        }
    }

    private void OnRetryTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_changed is null || !IsWindowVisible)
        {
            StopHostVisibilityRetry();
            return;
        }
        if (_root.IsHostVisible)
        {
            StopHostVisibilityRetry();
            Notify(scaleChanged: false, observeSettle: true, isRootChange: true);
            return;
        }
        int nextIndex = _retryIndex + 1;
        if (nextIndex >= RetryDelaysMs.Length)
        {
            StopHostVisibilityRetry();
            Notify(scaleChanged: false, observeSettle: false, isRootChange: true);
            return;
        }
        _retryIndex = nextIndex;
        sender.Interval = TimeSpan.FromMilliseconds(RetryDelaysMs[nextIndex]);
        sender.Start();
    }

    private void ArmSettleTimer()
    {
        if (TryGetDispatcher() is not { } dispatcher) return;
        if (_settleTimer is null)
        {
            _settleTimer = dispatcher.CreateTimer();
            _settleTimer.IsRepeating = false;
            _settleTimer.Interval = TimeSpan.FromMilliseconds(SettleTimeoutMs);
        }
        if (!_settleTimerSubscribed)
        {
            _settleTimer.Tick += _onSettleTick;
            _settleTimerSubscribed = true;
        }
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private void StopSettleTimer()
    {
        if (_settleTimer is null) return;
        _settleTimer.Stop();
        if (_settleTimerSubscribed)
        {
            _settleTimer.Tick -= _onSettleTick;
            _settleTimerSubscribed = false;
        }
    }

    private void StopObservingLayout()
    {
        if (!_waitingForLayout) return;
        _waitingForLayout = false;
        if (_layoutTarget is not null)
            _layoutTarget.LayoutUpdated -= _onLayoutUpdated;
        _layoutTarget = null;
    }

    private void OnLayoutUpdated(object? sender, object args)
    {
        if (_changed is null)
        {
            StopObservingLayout();
            return;
        }
        QueueSettleNotify();
        if (_root.IsHostVisible && _root.Size is { Width: > 0, Height: > 0 } size)
        {
            if (_hasLayoutSize && size == _lastLayoutSize)
            {
                if (++_stableLayouts >= 2)
                    StopObservingLayout();
            }
            else
            {
                _lastLayoutSize = size;
                _hasLayoutSize = true;
                _stableLayouts = 0;
            }
        }
        else
        {
            _stableLayouts = 0;
            if (Environment.TickCount64 >= _settleDeadline)
                StopObservingLayout();
        }
    }

    private void QueueSettleNotify()
    {
        if (_settleNotifyQueued || _changed is null) return;
        if (TryGetDispatcher() is { } dispatcher)
            _settleNotifyQueued = dispatcher.TryEnqueue(_publishSettle);
    }

    private void OnSettleTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        StopObservingLayout();
        if (_changed is not null) Notify(scaleChanged: false, observeSettle: false, isRootChange: false);
    }

    private void PublishSettle()
    {
        _settleNotifyQueued = false;
        if (_changed is not null) Notify(scaleChanged: false, observeSettle: false, isRootChange: false);
    }
}

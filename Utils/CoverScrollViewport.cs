using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Foundation;

namespace WinUIMusicPlayer.Utils;

// Rebuilds an immutable array snapshot only when listeners change, keeping publish passes allocation-free
// and safe if callbacks detach during iteration.
internal sealed class CoverListenerList<T> where T : class
{
    private readonly List<T> _items = [];
    private T[]? _snapshot;

    internal bool IsEmpty => _items.Count == 0;

    internal void Add(T item)
    {
        _items.Add(item);
        _snapshot = null;
    }

    internal void Remove(T item)
    {
        int index = _items.LastIndexOf(item);
        if (index < 0) return;
        _items.RemoveAt(index);
        _snapshot = null;
    }

    internal ReadOnlySpan<T> Snapshot() => _snapshot ??= _items.Count == 0 ? [] : _items.ToArray();
}

// One scrolling/visibility notification per scroll container, shared across realized rows and virtualization cache.
internal sealed class CoverScrollViewport
{
    private const int SettleTimeoutMs = 400;
    private static readonly ConditionalWeakTable<FrameworkElement, CoverScrollViewport> Ports = new();
    private static long _nextSettleGeneration;
    private static long _nextPublishId;
    [ThreadStatic]
    private static long _currentPublishId;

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
    private readonly RoutedEventHandler _onClipLoaded;
    private readonly SizeChangedEventHandler _onSizeChanged;
    private readonly EventHandler<object> _onLayoutUpdated;
    private readonly TypedEventHandler<DispatcherQueueTimer, object> _onSettleTick;
    private readonly Action _onAncestorVisibilityChanged;
    private readonly EventHandler<ScrollViewerViewChangedEventArgs>? _onScrollViewerChanged;
    private readonly TypedEventHandler<ScrollView, object>? _onScrollViewChanged;
    private readonly TypedEventHandler<ScrollPresenter, object>? _onScrollPresenterChanged;
    private readonly CoverListenerList<Action> _scrollListeners = new();
    private readonly CoverListenerList<Action> _hostListeners = new();
    private readonly List<UIElement> _ancestorElements = new(16);
    private readonly List<CoverVisibilityObserver> _ancestorObservers = new(16);
    private UIElement? _ancestorRoot;
    private bool _hostMonitoring;
    private bool _scrollSubscribed;
    private bool _queued;
    private bool _hostQueued;
    private bool _waitingForLayout;
    private bool _settleMode;
    private bool _pendingOneShotHostNotify;
    private long _lastSettleGeneration;
    private long _settleDeadline;
    private int _stableLayouts;
    private bool _hasGeometry;
    private ViewportGeometry _lastGeometry;
    private DispatcherQueueTimer? _settleTimer;
    private bool _settleTimerSubscribed;
    private long _cachedPublishId;
    private bool _cachedClipValid;
    private bool _cachedDetachedFromRoot;
    private Rect _cachedClipBounds;

    internal FrameworkElement ClipElement { get; }
    internal ScrollViewer? Viewer => _scrollViewer;
    internal bool IsSettling => _waitingForLayout && _settleMode;

    internal bool AreAncestorsVisible
    {
        get
        {
            for (int i = 0; i < _ancestorObservers.Count; i++)
                if (!_ancestorObservers[i].IsVisible) return false;
            return true;
        }
    }

    private bool HasAnyListeners => !_scrollListeners.IsEmpty || !_hostListeners.IsEmpty;

    private CoverScrollViewport(FrameworkElement clipElement, ScrollViewer? scrollViewer, ScrollView? scrollView,
        ScrollPresenter? scrollPresenter)
    {
        ClipElement = clipElement;
        _scrollViewer = scrollViewer;
        _scrollView = scrollView;
        _scrollPresenter = scrollPresenter;
        _publish = Publish;
        _onClipLoaded = OnClipLoaded;
        _onSizeChanged = OnClipSizeChanged;
        _onLayoutUpdated = OnLayoutUpdated;
        _onSettleTick = OnSettleTimerTick;
        _onAncestorVisibilityChanged = OnAncestorVisibilityChanged;
        if (scrollViewer is not null) _onScrollViewerChanged = OnScrollViewerChanged;
        else if (scrollView is not null) _onScrollViewChanged = OnScrollViewChanged;
        else if (scrollPresenter is not null) _onScrollPresenterChanged = OnScrollPresenterChanged;
    }

    internal static long NextSettleGeneration() => ++_nextSettleGeneration;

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

    internal void Observe(Action changed, UIElement? rootContent)
    {
        bool wasEmpty = !HasAnyListeners;
        if (!_scrollSubscribed)
        {
            SubscribeScroll();
            ClipElement.SizeChanged += _onSizeChanged;
            _scrollSubscribed = true;
        }

        _scrollListeners.Add(changed);
        if (wasEmpty) StartHostMonitoring();
        EnsureAncestors(rootContent);
        ObserveNextLayout();
    }

    internal void Forget(Action changed)
    {
        _scrollListeners.Remove(changed);
        if (_scrollListeners.IsEmpty && _scrollSubscribed)
        {
            _scrollSubscribed = false;
            UnsubscribeScroll();
            ClipElement.SizeChanged -= _onSizeChanged;
        }
        if (!HasAnyListeners) StopAllMonitoring();
    }

    internal void ObserveHost(Action changed, UIElement? rootContent)
    {
        bool wasEmpty = !HasAnyListeners;
        _hostListeners.Add(changed);
        if (wasEmpty) StartHostMonitoring();
        EnsureAncestors(rootContent);
        ObserveNextLayout(includeHostListeners: true);
    }

    internal void ForgetHost(Action changed)
    {
        _hostListeners.Remove(changed);
        if (!HasAnyListeners) StopAllMonitoring();
    }

    internal void EnsureAncestors(UIElement? rootContent)
    {
        if (!HasAnyListeners) return;
        int count = 0;
        bool matches = ReferenceEquals(_ancestorRoot, rootContent);
        for (DependencyObject? node = ClipElement; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            if (matches)
            {
                if (count < _ancestorElements.Count && ReferenceEquals(_ancestorElements[count], element))
                    count++;
                else
                    matches = false;
            }
            if (ReferenceEquals(node, rootContent)) break;
        }
        if (matches && count == _ancestorElements.Count) return;

        ClearAncestors();
        _ancestorRoot = rootContent;
        for (DependencyObject? node = ClipElement; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            var observer = CoverVisibilityObserver.Get(element);
            observer.Observe(_onAncestorVisibilityChanged);
            _ancestorElements.Add(element);
            _ancestorObservers.Add(observer);
            if (ReferenceEquals(node, rootContent)) break;
        }
    }

    internal void Invalidate(bool includeHostListeners = false)
    {
        if (includeHostListeners) _hostQueued = true;
        if (_queued) return;
        _queued = ClipElement.DispatcherQueue.TryEnqueue(_publish);
        if (!_queued) _hostQueued = false;
    }

    internal void ObserveNextLayout(bool includeHostListeners = false)
    {
        if (!HasAnyListeners) return;
        if (includeHostListeners) _pendingOneShotHostNotify = true;
        if (_waitingForLayout) return;
        _waitingForLayout = true;
        _settleMode = false;
        ClipElement.LayoutUpdated += _onLayoutUpdated;
    }

    internal void ObserveSettle(long generation)
    {
        if (!HasAnyListeners) return;
        if (generation != 0 && _lastSettleGeneration == generation) return;
        _lastSettleGeneration = generation;
        _settleMode = true;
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

    internal bool TryGetClipBounds(XamlRoot root, out Rect clipBounds, out bool detachedFromRoot)
    {
        if (_currentPublishId != 0 && _cachedPublishId == _currentPublishId)
        {
            clipBounds = _cachedClipBounds;
            detachedFromRoot = _cachedDetachedFromRoot;
            return _cachedClipValid;
        }

        bool valid = ComputeClipBounds(root, out clipBounds, out detachedFromRoot);
        if (_currentPublishId != 0)
        {
            _cachedPublishId = _currentPublishId;
            _cachedClipValid = valid;
            _cachedDetachedFromRoot = detachedFromRoot;
            _cachedClipBounds = clipBounds;
        }
        return valid;
    }

    private bool ComputeClipBounds(XamlRoot root, out Rect clipBounds, out bool detachedFromRoot)
    {
        clipBounds = default;
        detachedFromRoot = false;
        if (!AreAncestorsVisible || !ClipElement.IsLoaded ||
            ClipElement.ActualWidth <= 0 || ClipElement.ActualHeight <= 0 ||
            !ReferenceEquals(ClipElement.XamlRoot, root))
            return false;

        var rootContent = root.Content;
        bool inRoot = false;
        for (DependencyObject? node = ClipElement; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            if (element.Visibility == Visibility.Collapsed) return false;
            if (ReferenceEquals(node, rootContent))
            {
                inRoot = true;
                break;
            }
        }
        if (!inRoot)
        {
            detachedFromRoot = true;
            return false;
        }

        try
        {
            var viewport = new Rect(0, 0, ClipElement.ActualWidth, ClipElement.ActualHeight);
            clipBounds = ClipElement.TransformToVisual(null).TransformBounds(viewport);
            return clipBounds.Width > 0 && clipBounds.Height > 0;
        }
        catch (Exception ex) when (ex is ArgumentException or COMException)
        {
            clipBounds = default;
            return false;
        }
    }

    private void StartHostMonitoring()
    {
        if (_hostMonitoring) return;
        _hostMonitoring = true;
        ClipElement.Loaded += _onClipLoaded;
    }

    private void StopAllMonitoring()
    {
        if (_hostMonitoring)
        {
            _hostMonitoring = false;
            ClipElement.Loaded -= _onClipLoaded;
        }
        ClearAncestors();
        StopObservingLayout();
        StopSettleTimer();
        _lastSettleGeneration = 0;
    }

    private void ClearAncestors()
    {
        for (int i = 0; i < _ancestorObservers.Count; i++)
            _ancestorObservers[i].Forget(_onAncestorVisibilityChanged);
        _ancestorObservers.Clear();
        _ancestorElements.Clear();
        _ancestorRoot = null;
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
        _settleMode = false;
        _pendingOneShotHostNotify = false;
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

    private void OnClipLoaded(object sender, RoutedEventArgs args)
    {
        EnsureAncestors(ClipElement.XamlRoot?.Content);
        if (!HasAnyListeners) return;
        bool includeHost = !_hostListeners.IsEmpty;
        ObserveNextLayout(includeHost);
        Invalidate(includeHost);
    }

    private void OnAncestorVisibilityChanged()
    {
        if (!HasAnyListeners) return;
        if (AreAncestorsVisible)
            ObserveSettle(NextSettleGeneration());
        Invalidate(includeHostListeners: true);
    }

    private void OnLayoutUpdated(object? sender, object args)
    {
        if (!HasAnyListeners)
        {
            StopObservingLayout();
            StopSettleTimer();
            return;
        }

        if (!_settleMode)
        {
            bool includeHost = _pendingOneShotHostNotify;
            StopObservingLayout();
            Invalidate(includeHostListeners: includeHost);
            return;
        }

        bool expired = Environment.TickCount64 >= _settleDeadline;
        Invalidate(includeHostListeners: true);
        if (expired)
        {
            StopObservingLayout();
            StopSettleTimer();
            return;
        }

        if (TryReadGeometry(out var geometry))
        {
            if (_hasGeometry && geometry == _lastGeometry)
            {
                if (++_stableLayouts >= 2)
                {
                    StopObservingLayout();
                    StopSettleTimer();
                }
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
        }
    }

    private void OnSettleTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        StopObservingLayout();
        if (HasAnyListeners) Invalidate(includeHostListeners: true);
    }

    private void OnScrollViewerChanged(object? sender, ScrollViewerViewChangedEventArgs args) => Invalidate();
    private void OnScrollViewChanged(ScrollView sender, object args) => Invalidate();
    private void OnScrollPresenterChanged(ScrollPresenter sender, object args) => Invalidate();
    private void OnClipSizeChanged(object sender, SizeChangedEventArgs args) => Invalidate();

    private void Publish()
    {
        bool includeHost = _hostQueued;
        _queued = false;
        _hostQueued = false;
        long previousId = _currentPublishId;
        _currentPublishId = ++_nextPublishId;
        try
        {
            foreach (var listener in _scrollListeners.Snapshot())
                listener();
            if (includeHost)
            {
                foreach (var listener in _hostListeners.Snapshot())
                    listener();
            }
        }
        finally
        {
            _currentPublishId = previousId;
        }
    }
}

internal sealed class CoverVisibilityObserver
{
    private static readonly ConditionalWeakTable<UIElement, CoverVisibilityObserver> Observers = new();

    private readonly UIElement _element;
    private readonly DispatcherQueueHandler _publish;
    private readonly DependencyPropertyChangedCallback _onVisibilityChanged;
    private readonly CoverListenerList<Action> _listeners = new();
    private long _token;
    private bool _subscribed;
    private bool _queued;

    internal bool IsVisible { get; private set; }

    private CoverVisibilityObserver(UIElement element)
    {
        _element = element;
        _publish = Publish;
        _onVisibilityChanged = OnVisibilityChanged;
        IsVisible = element.Visibility != Visibility.Collapsed;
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
            IsVisible = _element.Visibility != Visibility.Collapsed;
            _token = _element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, _onVisibilityChanged);
            _subscribed = true;
        }
        _listeners.Add(changed);
    }

    internal void Forget(Action changed)
    {
        _listeners.Remove(changed);
        if (!_listeners.IsEmpty || !_subscribed) return;
        _subscribed = false;
        _element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _token);
        _token = 0;
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        IsVisible = _element.Visibility != Visibility.Collapsed;
        if (!_queued) _queued = _element.DispatcherQueue.TryEnqueue(_publish);
    }

    private void Publish()
    {
        _queued = false;
        foreach (var listener in _listeners.Snapshot())
            listener();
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
    private readonly CoverListenerList<Action<bool, long, bool>> _listeners = new();
    private AppWindow? _appWindow;
    private double _lastScale;
    private bool _subscribed;
    private bool _windowSubscribed;
    private bool _windowVisible = true;
    private bool _isMinimized;
    private long _lastSettleGeneration;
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

    internal bool IsVisible => _windowVisible && !_isMinimized;

    internal void Observe(Action<bool, long, bool> changed)
    {
        EnsureSubscribed();
        _listeners.Add(changed);
    }

    internal void Forget(Action<bool, long, bool> changed)
    {
        _listeners.Remove(changed);
        if (!_listeners.IsEmpty) return;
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
        _windowVisible = true;
        _isMinimized = false;
        _lastSettleGeneration = 0;
        StopObservingLayout();
        StopSettleTimer();
        StopHostVisibilityRetry();
        _settleNotifyQueued = false;
    }

    internal void ObserveSettle(long generation)
    {
        if (_listeners.IsEmpty) return;
        if (generation != 0 && _lastSettleGeneration == generation) return;
        _lastSettleGeneration = generation;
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
        if (_listeners.IsEmpty) return;
        EnsureSubscribed();
        bool wasVisible = IsVisible;
        if (_appWindow is { } window)
            SyncWindowState(window);
        bool nowVisible = IsVisible;
        bool needSettle = nowVisible && (!wasVisible || !_root.IsHostVisible);
        Notify(scaleChanged: false,
            settleGeneration: needSettle ? CoverScrollViewport.NextSettleGeneration() : 0,
            isRootChange: true);
        if (nowVisible && !_root.IsHostVisible)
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
                if (_root.ContentIslandEnvironment is { } environment &&
                    AppWindow.GetFromWindowId(environment.AppWindowId) is { } window)
                {
                    window.Changed += _onAppWindowChanged;
                    _appWindow = window;
                    _windowSubscribed = true;
                    SyncWindowState(window);
                }
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
            {
                _windowSubscribed = false;
                _appWindow = null;
                _windowVisible = true;
                _isMinimized = false;
            }
        }
    }

    private void SyncWindowState(AppWindow window)
    {
        try
        {
            _windowVisible = window.IsVisible;
            _isMinimized = window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            try { window.Changed -= _onAppWindowChanged; }
            catch (Exception unsubEx) when (unsubEx is COMException or ObjectDisposedException or InvalidOperationException) { }
            _appWindow = null;
            _windowSubscribed = false;
            _windowVisible = true;
            _isMinimized = false;
        }
    }

    private DispatcherQueue? TryGetDispatcher() =>
        (_layoutTarget ?? _root.Content as FrameworkElement)?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();

    private void Notify(bool scaleChanged, long settleGeneration, bool isRootChange)
    {
        foreach (var listener in _listeners.Snapshot())
            listener(scaleChanged, settleGeneration, isRootChange);
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        double scale = sender.RasterizationScale;
        bool scaleChanged = scale != _lastScale;
        _lastScale = scale;
        if (sender.IsHostVisible)
            StopHostVisibilityRetry();
        long settleGeneration = sender.IsHostVisible && IsVisible
            ? CoverScrollViewport.NextSettleGeneration()
            : 0;
        Notify(scaleChanged, settleGeneration, isRootChange: true);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidVisibilityChange && !args.DidPresenterChange && !args.DidSizeChange) return;
        SyncWindowState(sender);
        if (!IsVisible)
        {
            StopHostVisibilityRetry();
            Notify(scaleChanged: false, settleGeneration: 0, isRootChange: true);
            return;
        }

        Notify(scaleChanged: false, settleGeneration: CoverScrollViewport.NextSettleGeneration(), isRootChange: true);
        if (!_root.IsHostVisible)
            StartHostVisibilityRetry();
    }

    private void StartHostVisibilityRetry()
    {
        if (_listeners.IsEmpty || !IsVisible || _root.IsHostVisible) return;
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
        if (_listeners.IsEmpty || !IsVisible)
        {
            StopHostVisibilityRetry();
            return;
        }
        if (_root.IsHostVisible)
        {
            StopHostVisibilityRetry();
            Notify(scaleChanged: false, settleGeneration: CoverScrollViewport.NextSettleGeneration(), isRootChange: true);
            return;
        }
        int nextIndex = _retryIndex + 1;
        if (nextIndex >= RetryDelaysMs.Length)
        {
            StopHostVisibilityRetry();
            Notify(scaleChanged: false, settleGeneration: 0, isRootChange: true);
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
        if (_listeners.IsEmpty)
        {
            StopObservingLayout();
            StopSettleTimer();
            return;
        }
        bool expired = Environment.TickCount64 >= _settleDeadline;
        QueueSettleNotify();
        if (expired)
        {
            StopObservingLayout();
            StopSettleTimer();
            return;
        }
        if (_root.IsHostVisible && _root.Size is { Width: > 0, Height: > 0 } size)
        {
            if (_hasLayoutSize && size == _lastLayoutSize)
            {
                if (++_stableLayouts >= 2)
                {
                    StopObservingLayout();
                    StopSettleTimer();
                }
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
        }
    }

    private void QueueSettleNotify()
    {
        if (_settleNotifyQueued || _listeners.IsEmpty) return;
        if (TryGetDispatcher() is { } dispatcher)
            _settleNotifyQueued = dispatcher.TryEnqueue(_publishSettle);
    }

    private void OnSettleTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        StopObservingLayout();
        if (!_listeners.IsEmpty) Notify(scaleChanged: false, settleGeneration: 0, isRootChange: false);
    }

    private void PublishSettle()
    {
        _settleNotifyQueued = false;
        if (!_listeners.IsEmpty) Notify(scaleChanged: false, settleGeneration: 0, isRootChange: false);
    }
}

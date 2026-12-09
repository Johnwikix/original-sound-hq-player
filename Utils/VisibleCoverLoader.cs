using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

// Owns the subscriptions and cancellation of one view. Only an intersecting, loaded frame
// observes Music, so a retained or recycled template does not keep doing artwork work.
internal sealed class VisibleCoverLoader
{
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<CoverLoadQueue.CoverArtwork> _show;
    private readonly Action _clear;
    private readonly DispatcherQueueHandler _refresh;
    private readonly Action _scheduleRefresh;
    private readonly Action _refreshIntersection;
    private readonly Action _ancestorVisibilityChanged;
    private readonly Action<bool, bool, bool> _rootChanged;
    private readonly Action _scopeChanged;
    private readonly bool _readColor;
    private readonly bool _usesCoverSize;
    private FrameworkElement? _frame;
    private XamlRoot? _root;
    private CoverRootObserver? _rootObserver;
    private CoverScrollViewport? _scrollViewport;
    private List<CoverScrollViewport>? _outerViewports;
    private UIElement? _collapsedElement;
    private List<CoverVisibilityObserver>? _watchedObservers;
    private bool _watchingVisibleAncestors;
    private LibraryCoverScope? _scope;
    private Music? _music;
    private Music? _observed;
    private Rect _viewport;
    private bool _usesRootBounds;
    private bool _intersects;
    private CoverRequest? _attempted;
    private int _attemptedSize;
    private int _requestedSize;
    private bool _prioritize;
    private CancellationTokenSource? _load;
    private int _refreshQueued;

    internal VisibleCoverLoader(FrameworkElement owner, Action<CoverLoadQueue.CoverArtwork> show, Action clear,
        bool readColor = false, bool usesCoverSize = false)
    {
        _dispatcher = owner.DispatcherQueue;
        _show = show;
        _clear = clear;
        _readColor = readColor;
        _usesCoverSize = usesCoverSize;
        _refresh = RunRefresh;
        _scheduleRefresh = ScheduleRefresh;
        _refreshIntersection = RefreshIntersection;
        _ancestorVisibilityChanged = OnAncestorVisibilityChanged;
        _rootChanged = OnRootChanged;
        _scopeChanged = OnScopeChanged;
    }

    internal static void RefreshRoot(XamlRoot? root) => CoverRootObserver.TryGet(root)?.Refresh();

    internal void Attach(FrameworkElement frame)
    {
        var root = frame.XamlRoot;
        var scrollViewport = FindScrollViewport(frame, root?.Content, out var outerViewports, out bool usesRootBounds, out var scope);
        if (ReferenceEquals(_frame, frame) && ReferenceEquals(_root, root) &&
            ReferenceEquals(_scrollViewport, scrollViewport) && ReferenceEquals(_scope, scope) &&
            _usesRootBounds == usesRootBounds &&
            CollectionsMarshal.AsSpan(_outerViewports).SequenceEqual(CollectionsMarshal.AsSpan(outerViewports)))
        {
            if (_watchingVisibleAncestors)
                WatchVisibleAncestors(frame, root?.Content);
            ObserveLayout();
            ScheduleRefresh();
            return;
        }

        Detach();
        _frame = frame;
        _root = root;
        _rootObserver = CoverRootObserver.Get(root);
        _scrollViewport = scrollViewport;
        _outerViewports = outerViewports;
        _scope = scope;
        _usesRootBounds = usesRootBounds;
        _rootObserver?.Observe(_rootChanged);
        scrollViewport?.Observe(_refreshIntersection);
        if (outerViewports is not null)
            foreach (var viewport in outerViewports) viewport.Observe(_refreshIntersection);
        frame.EffectiveViewportChanged += OnViewportChanged;
        frame.SizeChanged += OnSizeChanged;
        if (scope is not null) scope.Changed += _scopeChanged;
        ObserveLayout();
        ScheduleRefresh();
    }

    internal void Detach()
    {
        if (_frame is not { } frame) return;
        frame.EffectiveViewportChanged -= OnViewportChanged;
        frame.SizeChanged -= OnSizeChanged;
        _rootObserver?.Forget(_rootChanged);
        _scrollViewport?.Forget(_refreshIntersection);
        if (_outerViewports is not null)
            foreach (var viewport in _outerViewports) viewport.Forget(_refreshIntersection);
        ClearWatchedAncestors();
        if (_scope is not null) _scope.Changed -= _scopeChanged;
        _frame = null;
        _root = null;
        _rootObserver = null;
        _scrollViewport = null;
        _outerViewports = null;
        _scope = null;
        _viewport = default;
        _usesRootBounds = false;
        UpdateIntersection();
    }

    internal void SetMusic(Music? music, bool retainSource)
    {
        if (ReferenceEquals(_music, music)) return;
        _music = music;
        Cancel();
        if (!retainSource || music is null) _clear();
        UpdateSubscription();
        ScheduleRefresh();
    }

    internal void SetSizing(int requestedSize, bool prioritize = false)
    {
        if (_requestedSize == requestedSize && _prioritize == prioritize) return;
        _requestedSize = requestedSize;
        _prioritize = prioritize;
        ScheduleRefresh();
    }

    private void OnViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        if (_scrollViewport is not null)
        {
            _scrollViewport.Invalidate();
            return;
        }

        _viewport = args.EffectiveViewport;
        RefreshIntersection();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        ScheduleRefresh();
    }

    private void OnRootChanged(bool scaleChanged, bool observeSettle, bool isRootChange)
    {
        if (observeSettle) ObserveLayout();
        if (scaleChanged)
        {
            ScheduleRefresh();
            return;
        }
        RefreshIntersection();
        if (isRootChange && _intersects && _load is null && _attempted is null)
            ScheduleRefresh();
    }

    private void OnAncestorVisibilityChanged()
    {
        RefreshIntersection();
        if (_collapsedElement is null && _frame is not null)
            ObserveLayout();
    }

    private void OnScopeChanged()
    {
        if (_scope is { IsActive: true })
        {
            ObserveLayout();
            ScheduleRefresh();
        }
        else
        {
            UpdateIntersection();
        }
    }

    private void ObserveLayout()
    {
        _scrollViewport?.ObserveLayout();
        if (_outerViewports is not null)
            foreach (var viewport in _outerViewports) viewport.ObserveLayout();
        if (_scrollViewport is null)
            _rootObserver?.ObserveSettle();
    }

    private void WatchVisibleAncestors(FrameworkElement frame, UIElement? rootContent)
    {
        ClearWatchedAncestors();
        var observers = _watchedObservers ??= new List<CoverVisibilityObserver>(16);
        for (DependencyObject? node = frame; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            var observer = CoverVisibilityObserver.Get(element);
            observer.Observe(_ancestorVisibilityChanged);
            observers.Add(observer);
            if (ReferenceEquals(node, rootContent)) break;
        }
        _watchingVisibleAncestors = true;
    }

    private void WatchSingleAncestor(UIElement element)
    {
        if (!_watchingVisibleAncestors && ReferenceEquals(_collapsedElement, element)) return;
        var target = CoverVisibilityObserver.Get(element);
        bool alreadySubscribed = false;
        if (_watchedObservers is { Count: > 0 } observers)
        {
            for (int i = 0; i < observers.Count; i++)
            {
                var observer = observers[i];
                if (!alreadySubscribed && ReferenceEquals(observer, target))
                {
                    alreadySubscribed = true;
                    continue;
                }
                observer.Forget(_ancestorVisibilityChanged);
            }
            observers.Clear();
        }
        else
        {
            observers = _watchedObservers = new List<CoverVisibilityObserver>(16);
        }
        if (!alreadySubscribed) target.Observe(_ancestorVisibilityChanged);
        observers.Add(target);
        _collapsedElement = element;
        _watchingVisibleAncestors = false;
    }

    private void ClearWatchedAncestors()
    {
        if (_watchedObservers is { Count: > 0 } observers)
        {
            for (int i = 0; i < observers.Count; i++)
                observers[i].Forget(_ancestorVisibilityChanged);
            observers.Clear();
        }
        _collapsedElement = null;
        _watchingVisibleAncestors = false;
    }

    private bool UpdateIntersection()
    {
        bool intersects = IntersectsViewport(out var collapsedAncestor);
        if (intersects)
        {
            if (!_watchingVisibleAncestors && _frame is { } frame)
                WatchVisibleAncestors(frame, _root?.Content);
        }
        else if (collapsedAncestor is not null)
        {
            WatchSingleAncestor(collapsedAncestor);
        }
        else
        {
            ClearWatchedAncestors();
        }
        if (intersects == _intersects) return false;
        _intersects = intersects;
        if (_usesCoverSize)
        {
            if (intersects) CoverLoadQueue.CoverSizeChanged += _scheduleRefresh;
            else CoverLoadQueue.CoverSizeChanged -= _scheduleRefresh;
        }
        UpdateSubscription();
        if (!intersects)
        {
            Cancel();
            _clear();
        }

        return true;
    }

    private void RefreshIntersection()
    {
        if (UpdateIntersection() && _intersects) ScheduleRefresh();
    }

    private static CoverScrollViewport? FindScrollViewport(FrameworkElement frame, UIElement? root,
        out List<CoverScrollViewport>? outerViewports, out bool usesRootBounds, out LibraryCoverScope? scope)
    {
        ScrollContentPresenter? presenter = null;
        ScrollPresenter? scrollPresenter = null;
        CoverScrollViewport? viewport = null;
        bool useEffectiveViewport = false;
        outerViewports = null;
        usesRootBounds = true;
        scope = null;
        // The window itself has a ScrollViewer outside the app's content.
        for (DependencyObject? node = frame; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Page page && scope is null) scope = LibraryCoverScope.Find(page);
            switch (node)
            {
                case ScrollContentPresenter port:
                    presenter = port;
                    break;
                case ScrollViewer viewer:
                    usesRootBounds = false;
                    if (presenter is null) useEffectiveViewport = true;
                    else if (!useEffectiveViewport) AddViewport(CoverScrollViewport.Get(presenter, viewer), ref viewport, ref outerViewports);
                    presenter = null;
                    break;
                case ScrollPresenter port:
                    scrollPresenter = port;
                    break;
                case ScrollView scrollView:
                    usesRootBounds = false;
                    if (!useEffectiveViewport)
                        AddViewport(CoverScrollViewport.Get((FrameworkElement?)scrollPresenter ?? scrollView, scrollView), ref viewport, ref outerViewports);
                    scrollPresenter = null;
                    break;
            }
            if (ReferenceEquals(node, root)) break;
        }

        if (scrollPresenter is not null && !useEffectiveViewport)
        {
            usesRootBounds = false;
            AddViewport(CoverScrollViewport.Get(scrollPresenter), ref viewport, ref outerViewports);
        }

        if (!useEffectiveViewport) return viewport;
        outerViewports = null;
        return null;

        static void AddViewport(CoverScrollViewport candidate, ref CoverScrollViewport? primary, ref List<CoverScrollViewport>? outer)
        {
            if (primary is null) primary = candidate;
            else (outer ??= []).Add(candidate);
        }
    }

    private bool IntersectsViewport(out UIElement? collapsedAncestor)
    {
        collapsedAncestor = null;
        if (_scope is { IsActive: false } ||
            _root is not { } root ||
            _frame is not { IsLoaded: true } frame) return false;

        bool inRoot = false;
        for (DependencyObject? node = frame; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            if (element.Visibility == Visibility.Collapsed)
            {
                collapsedAncestor = element;
                return false;
            }
            if (ReferenceEquals(node, root.Content))
            {
                inRoot = true;
                break;
            }
        }

        if (!inRoot || !root.IsHostVisible || _rootObserver is { IsWindowVisible: false } ||
            frame.ActualWidth <= 0 || frame.ActualHeight <= 0) return false;

        if (!_usesRootBounds && _scrollViewport is null)
            return HasIntersection(_viewport, frame.ActualWidth, frame.ActualHeight);

        // Legacy ScrollViewer and ScrollView can reuse the last effective viewport without raising its event
        // when a cached page, collapsed ancestor, or recycled row is restored. Read every scroll clip in the live layout.
        var frameBounds = new Rect(0, 0, frame.ActualWidth, frame.ActualHeight);
        Rect visibleBounds;
        try
        {
            visibleBounds = frame.TransformToVisual(null).TransformBounds(frameBounds);
        }
        catch (Exception ex) when (ex is ArgumentException or COMException)
        {
            return false;
        }
        Size client = root.Size;
        visibleBounds.Intersect(new Rect(0, 0, client.Width, client.Height));
        if (visibleBounds.Width <= 0 || visibleBounds.Height <= 0) return false;
        if (_scrollViewport is { ClipElement: var clip } && !ClipToViewport(ref visibleBounds, clip)) return false;
        if (_outerViewports is not null)
            foreach (var viewport in _outerViewports)
                if (!ClipToViewport(ref visibleBounds, viewport.ClipElement)) return false;
        return true;
    }

    private static bool ClipToViewport(ref Rect bounds, FrameworkElement clipElement)
    {
        if (!clipElement.IsLoaded || clipElement.ActualWidth <= 0 || clipElement.ActualHeight <= 0) return false;
        try
        {
            var viewport = new Rect(0, 0, clipElement.ActualWidth, clipElement.ActualHeight);
            bounds.Intersect(clipElement.TransformToVisual(null).TransformBounds(viewport));
            return bounds.Width > 0 && bounds.Height > 0;
        }
        catch (Exception ex) when (ex is ArgumentException or COMException)
        {
            return false;
        }
    }

    private static bool HasIntersection(Rect area, double width, double height) =>
        width > 0 && height > 0 && area.Width > 0 && area.Height > 0 &&
        area.X < width && area.Y < height && area.Right > 0 && area.Bottom > 0;

    private void UpdateSubscription()
    {
        var observed = _intersects ? _music : null;
        if (ReferenceEquals(_observed, observed)) return;
        if (_observed is not null) _observed.PropertyChanged -= OnCoverChanged;
        _observed = observed;
        if (_observed is not null) _observed.PropertyChanged += OnCoverChanged;
    }

    private void OnCoverChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (CoverRequest.IsCoverProperty(args.PropertyName)) ScheduleRefresh();
    }

    private void ScheduleRefresh()
    {
        if (Interlocked.CompareExchange(ref _refreshQueued, 1, 0) == 0 &&
            !_dispatcher.TryEnqueue(_prioritize ? DispatcherQueuePriority.High : DispatcherQueuePriority.Normal, _refresh))
            Volatile.Write(ref _refreshQueued, 0);
    }

    private void RunRefresh()
    {
        Volatile.Write(ref _refreshQueued, 0);
        if (_frame is { XamlRoot: { } liveRoot } attached && !ReferenceEquals(_root, liveRoot))
        {
            Attach(attached);
            return;
        }
        UpdateIntersection();
        if (_observed is not { } music || _frame is not { } frame) return;
        int size = CoverLoadQueue.GetPhysicalSize(frame.ActualWidth, frame.ActualHeight,
            _root?.RasterizationScale ?? 1, _usesCoverSize ? CoverLoadQueue.CoverSize : _requestedSize);
        var version = CoverRequest.Capture(music);
        if (_attemptedSize == size && _attempted is { } previous)
        {
            if (version == previous) return;
            // A local read may discover the actual hash and revision. Let that read finish and
            // accept its returned version; another origin will cause a refresh when it completes.
            if (_load is not null && !version.IsRemote &&
                version == (previous with
                {
                    ImageHash = version.ImageHash,
                    CoverSourceStamp = version.CoverSourceStamp,
                    CoverAudioWriteTicks = version.CoverAudioWriteTicks
                })) return;
        }
        Cancel();
        _attempted = version;
        _attemptedSize = size;
        _ = LoadAsync(version, size);
    }

    private async Task LoadAsync(CoverRequest version, int size)
    {
        using var request = new CancellationTokenSource();
        _load = request;
        var token = request.Token;
        ImageSource? ownedSource = null;
        try
        {
            var artwork = await CoverLoadQueue.EnqueueVisibleAsync(version, _dispatcher, token, size, _prioritize, _readColor,
                foreground: _scope is not null);
            ownedSource = artwork.Source;
            if (!ReferenceEquals(_load, request) || !_intersects) return;
            var resultVersion = artwork.Version ?? version;
            if (!resultVersion.IsCurrent()) return;
            _attempted = artwork.IsFallback ? null : artwork.Version;
            ownedSource = null;
            _show(artwork);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_load, request) && !token.IsCancellationRequested)
                _attempted = null;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_load, request))
            {
                _attempted = null;
                if (!version.IsCurrent()) ScheduleRefresh();
            }
            App.GetLogger<VisibleCoverLoader>().LogWarning(ex, "更新可见封面失败 {Path}", version.Path);
        }
        finally
        {
            if (ownedSource is IDisposable disposable)
            {
                try { disposable.Dispose(); }
                catch { }
            }
            if (ReferenceEquals(_load, request))
            {
                _load = null;
                if (!(_attempted ?? version).IsCurrent()) ScheduleRefresh();
            }
        }
    }

    private void Cancel()
    {
        _attempted = null;
        var load = _load;
        _load = null;
        load?.Cancel();
    }
}

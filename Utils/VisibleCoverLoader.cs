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
    private readonly Action _hostChanged;
    private readonly Action _ancestorVisibilityChanged;
    private readonly Action<bool, long, bool> _rootChanged;
    private readonly Action _scopeChanged;
    private readonly bool _readColor;
    private readonly bool _usesCoverSize;
    private FrameworkElement? _frame;
    private XamlRoot? _root;
    private CoverRootObserver? _rootObserver;
    private CoverScrollViewport? _scrollViewport;
    private List<CoverScrollViewport>? _outerViewports;
    private UIElement? _collapsedElement;
    private CoverVisibilityObserver? _collapsedObserver;
    private List<UIElement>? _fixedAncestorElements;
    private List<CoverVisibilityObserver>? _fixedAncestorObservers;
    private UIElement? _fixedAncestorRoot;
    private LibraryCoverScope? _scope;
    private Music? _music;
    private Music? _observed;
    private Rect _viewport;
    private bool _usesRootBounds;
    private bool _usesEffectiveViewport;
    private bool _forceLiveClipCheck;
    private bool _intersects;
    private bool _clearDeferred;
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
        _hostChanged = OnHostChanged;
        _ancestorVisibilityChanged = OnAncestorVisibilityChanged;
        _rootChanged = OnRootChanged;
        _scopeChanged = OnScopeChanged;
    }

    internal static void RefreshRoot(XamlRoot? root) => CoverRootObserver.TryGet(root)?.Refresh();

    internal void Attach(FrameworkElement frame)
    {
        var root = frame.XamlRoot;
        var rootContent = root?.Content;
        var scrollViewport = FindScrollViewport(frame, rootContent, out var outerViewports, out bool usesRootBounds,
            out bool usesEffectiveViewport, out var scope);
        if (ReferenceEquals(_frame, frame) && ReferenceEquals(_root, root) &&
            ReferenceEquals(_scrollViewport, scrollViewport) && ReferenceEquals(_scope, scope) &&
            _usesRootBounds == usesRootBounds &&
            _usesEffectiveViewport == usesEffectiveViewport &&
            CollectionsMarshal.AsSpan(_outerViewports).SequenceEqual(CollectionsMarshal.AsSpan(outerViewports)))
        {
            if (_scrollViewport is not null)
            {
                _scrollViewport.EnsureAncestors(rootContent);
                if (_usesEffectiveViewport)
                {
                    _forceLiveClipCheck = true;
                    _scrollViewport.ObserveNextLayout(includeHostListeners: true);
                }
                else
                {
                    _scrollViewport.ObserveNextLayout();
                }
            }
            else
            {
                SyncFixedAncestors(frame, rootContent);
                if (_usesEffectiveViewport) _forceLiveClipCheck = true;
            }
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
        _usesEffectiveViewport = usesEffectiveViewport;
        _rootObserver?.Observe(_rootChanged);
        if (scrollViewport is not null)
        {
            if (usesEffectiveViewport)
            {
                _forceLiveClipCheck = true;
                scrollViewport.ObserveHost(_hostChanged, rootContent);
            }
            else
            {
                scrollViewport.Observe(_refreshIntersection, rootContent);
                if (outerViewports is not null)
                    foreach (var viewport in outerViewports) viewport.Observe(_refreshIntersection, rootContent);
            }
        }
        else
        {
            _forceLiveClipCheck = usesEffectiveViewport;
            SyncFixedAncestors(frame, rootContent);
        }
        frame.EffectiveViewportChanged += OnViewportChanged;
        frame.SizeChanged += OnSizeChanged;
        if (scope is not null) scope.Changed += _scopeChanged;
        ScheduleRefresh();
    }

    internal void Detach()
    {
        if (_frame is not { } frame) return;
        frame.EffectiveViewportChanged -= OnViewportChanged;
        frame.SizeChanged -= OnSizeChanged;
        _rootObserver?.Forget(_rootChanged);
        if (_usesEffectiveViewport)
        {
            _scrollViewport?.ForgetHost(_hostChanged);
        }
        else
        {
            _scrollViewport?.Forget(_refreshIntersection);
            if (_outerViewports is not null)
                foreach (var viewport in _outerViewports) viewport.Forget(_refreshIntersection);
        }
        ClearCollapsedAncestor();
        ClearFixedAncestors();
        if (_scope is not null) _scope.Changed -= _scopeChanged;
        _frame = null;
        _root = null;
        _rootObserver = null;
        _scrollViewport = null;
        _outerViewports = null;
        _scope = null;
        _viewport = default;
        _usesRootBounds = false;
        _usesEffectiveViewport = false;
        _forceLiveClipCheck = false;
        UpdateIntersection();
    }

    internal void SetMusic(Music? music, bool retainSource)
    {
        if (ReferenceEquals(_music, music)) return;
        _music = music;
        if (!retainSource || music is null) ClearDisplayedSource();
        else Cancel();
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
        if (_scrollViewport is not null && !_usesEffectiveViewport)
        {
            _scrollViewport.Invalidate();
            return;
        }

        _viewport = args.EffectiveViewport;
        if (_scrollViewport is not { IsSettling: true })
            _forceLiveClipCheck = false;
        RefreshIntersection();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        ScheduleRefresh();
    }

    private void OnHostChanged()
    {
        _forceLiveClipCheck = true;
        RefreshIntersection();
    }

    private void OnRootChanged(bool scaleChanged, long settleGeneration, bool isRootChange)
    {
        if (settleGeneration != 0) ObserveSettle(settleGeneration);
        if (scaleChanged)
        {
            ScheduleRefresh();
            return;
        }
        if (isRootChange && _usesEffectiveViewport)
            _forceLiveClipCheck = true;
        RefreshIntersection();
        if (isRootChange && _intersects && _load is null && _attempted is null)
            ScheduleRefresh();
    }

    private void OnAncestorVisibilityChanged()
    {
        if (_usesEffectiveViewport) _forceLiveClipCheck = true;
        RefreshIntersection();
        if (_collapsedElement is null && _frame is not null &&
            (_scrollViewport?.AreAncestorsVisible ?? AreFixedAncestorsVisible()))
            ObserveSettle(CoverScrollViewport.NextSettleGeneration());
    }

    private void OnScopeChanged()
    {
        if (_scope is { IsActive: true })
        {
            if (_usesEffectiveViewport) _forceLiveClipCheck = true;
            ObserveSettle(CoverScrollViewport.NextSettleGeneration());
            ScheduleRefresh();
        }
        else
        {
            UpdateIntersection();
        }
    }

    private void ObserveSettle(long generation)
    {
        if (_scrollViewport is not null)
        {
            _scrollViewport.ObserveSettle(generation);
            if (!_usesEffectiveViewport && _outerViewports is not null)
                foreach (var viewport in _outerViewports) viewport.ObserveSettle(generation);
        }
        else
        {
            _rootObserver?.ObserveSettle(generation);
        }
    }

    private void SetCollapsedAncestor(UIElement? element)
    {
        if (ReferenceEquals(_collapsedElement, element)) return;
        _collapsedObserver?.Forget(_ancestorVisibilityChanged);
        _collapsedElement = element;
        _collapsedObserver = element is null ? null : CoverVisibilityObserver.Get(element);
        _collapsedObserver?.Observe(_ancestorVisibilityChanged);
    }

    private void ClearCollapsedAncestor() => SetCollapsedAncestor(null);

    private void SyncFixedAncestors(FrameworkElement frame, UIElement? rootContent)
    {
        var elements = _fixedAncestorElements;
        if (elements is not null && ReferenceEquals(_fixedAncestorRoot, rootContent))
        {
            int count = 0;
            bool matches = true;
            for (DependencyObject? node = frame; node is UIElement element; node = VisualTreeHelper.GetParent(node))
            {
                if (count < elements.Count && ReferenceEquals(elements[count], element))
                    count++;
                else
                {
                    matches = false;
                    break;
                }
                if (ReferenceEquals(node, rootContent)) break;
            }
            if (matches && count == elements.Count) return;
        }

        ClearFixedAncestors();
        _fixedAncestorRoot = rootContent;
        elements = _fixedAncestorElements ??= new List<UIElement>(16);
        var observers = _fixedAncestorObservers ??= new List<CoverVisibilityObserver>(16);
        for (DependencyObject? node = frame; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            var observer = CoverVisibilityObserver.Get(element);
            observer.Observe(_ancestorVisibilityChanged);
            elements.Add(element);
            observers.Add(observer);
            if (ReferenceEquals(node, rootContent)) break;
        }
    }

    private void ClearFixedAncestors()
    {
        if (_fixedAncestorObservers is { Count: > 0 } observers)
        {
            for (int i = 0; i < observers.Count; i++)
                observers[i].Forget(_ancestorVisibilityChanged);
            observers.Clear();
        }
        _fixedAncestorElements?.Clear();
        _fixedAncestorRoot = null;
    }

    private bool AreFixedAncestorsVisible()
    {
        if (_fixedAncestorObservers is not { } observers) return true;
        for (int i = 0; i < observers.Count; i++)
            if (!observers[i].IsVisible) return false;
        return true;
    }

    private bool UpdateIntersection()
    {
        bool intersects = IntersectsViewport(out var collapsedAncestor, out bool retainSource);
        if (_scrollViewport is not null) SetCollapsedAncestor(!intersects ? collapsedAncestor : null);
        else ClearCollapsedAncestor();
        bool wasIntersecting = _intersects;
        if (!intersects && !wasIntersecting)
        {
            if (!retainSource && _clearDeferred) ClearDisplayedSource();
            return false;
        }
        if (intersects == wasIntersecting) return false;
        _intersects = intersects;
        if (_usesCoverSize)
        {
            if (intersects) CoverLoadQueue.CoverSizeChanged += _scheduleRefresh;
            else CoverLoadQueue.CoverSizeChanged -= _scheduleRefresh;
        }
        UpdateSubscription();
        if (!intersects)
        {
            if (retainSource)
            {
                _clearDeferred = true;
                Cancel(preserveCompletedAttempt: true);
                if (_scope is not { IsActive: false })
                    _scrollViewport?.ObserveNextLayout(includeHostListeners: _usesEffectiveViewport);
            }
            else
            {
                ClearDisplayedSource();
            }
        }
        else
        {
            _clearDeferred = false;
        }

        return true;
    }

    private void RefreshIntersection()
    {
        if (UpdateIntersection() && _intersects) ScheduleRefresh();
    }

    private static CoverScrollViewport? FindScrollViewport(FrameworkElement frame, UIElement? root,
        out List<CoverScrollViewport>? outerViewports, out bool usesRootBounds, out bool usesEffectiveViewport,
        out LibraryCoverScope? scope)
    {
        ScrollContentPresenter? presenter = null;
        ScrollPresenter? scrollPresenter = null;
        CoverScrollViewport? viewport = null;
        outerViewports = null;
        usesRootBounds = true;
        usesEffectiveViewport = false;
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
                    if (presenter is null) usesEffectiveViewport = true;
                    else AddViewport(CoverScrollViewport.Get(presenter, viewer), ref viewport, ref outerViewports);
                    presenter = null;
                    break;
                case ScrollPresenter port:
                    scrollPresenter = port;
                    break;
                case ScrollView scrollView:
                    usesRootBounds = false;
                    usesEffectiveViewport = true;
                    AddViewport(CoverScrollViewport.Get((FrameworkElement?)scrollPresenter ?? scrollView, scrollView),
                        ref viewport, ref outerViewports);
                    scrollPresenter = null;
                    break;
                case ItemsRepeater:
                    usesRootBounds = false;
                    usesEffectiveViewport = true;
                    break;
            }
            if (ReferenceEquals(node, root)) break;
        }

        if (scrollPresenter is not null)
        {
            usesRootBounds = false;
            usesEffectiveViewport = true;
            AddViewport(CoverScrollViewport.Get(scrollPresenter), ref viewport, ref outerViewports);
        }

        return viewport;

        static void AddViewport(CoverScrollViewport candidate, ref CoverScrollViewport? primary, ref List<CoverScrollViewport>? outer)
        {
            if (primary is null) primary = candidate;
            else (outer ??= []).Add(candidate);
        }
    }

    private static bool HasCollapsedLocalAncestor(FrameworkElement frame, UIElement stopAt,
        out UIElement? collapsedAncestor, out bool reachedStop)
    {
        collapsedAncestor = null;
        reachedStop = false;
        for (DependencyObject? node = frame; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, stopAt))
            {
                reachedStop = true;
                return false;
            }
            if (element.Visibility == Visibility.Collapsed)
            {
                collapsedAncestor = element;
                return true;
            }
        }
        return false;
    }

    private bool CanRetainDisplayedSource(FrameworkElement frame, XamlRoot root, out UIElement? collapsedAncestor)
    {
        collapsedAncestor = null;
        if (frame.XamlRoot is { } liveRoot && !ReferenceEquals(liveRoot, root)) return false;
        if (_scrollViewport is { } viewport)
        {
            if (!viewport.AreAncestorsVisible) return false;
            return !HasCollapsedLocalAncestor(frame, viewport.ClipElement, out collapsedAncestor, out _);
        }
        if (!AreFixedAncestorsVisible()) return false;
        if (_collapsedObserver is { IsVisible: false })
        {
            collapsedAncestor = _collapsedElement;
            return false;
        }
        if (root.Content is UIElement rootElement)
        {
            if (rootElement.Visibility == Visibility.Collapsed) return false;
            return !HasCollapsedLocalAncestor(frame, rootElement, out collapsedAncestor, out _);
        }
        return frame.Visibility != Visibility.Collapsed;
    }

    private bool IntersectsViewport(out UIElement? collapsedAncestor, out bool retainSource)
    {
        collapsedAncestor = null;
        retainSource = false;
        if (_frame is not { } frame ||
            _root is not { IsHostVisible: true } root ||
            _rootObserver is { IsVisible: false })
            return false;

        if (_scope is { IsActive: false } || !frame.IsLoaded)
        {
            // Keep the already-displayed bitmap until detach/unload (or collapse/hide) so covers
            // do not blank at click time or across a transient unloaded gap during rapid switching.
            retainSource = CanRetainDisplayedSource(frame, root, out collapsedAncestor);
            return false;
        }

        if (frame.ActualWidth <= 0 || frame.ActualHeight <= 0) return false;

        if (_scrollViewport is { } primary)
        {
            if (!primary.AreAncestorsVisible) return false;

            if (_usesEffectiveViewport && !_forceLiveClipCheck)
            {
                if (_collapsedObserver is { IsVisible: false })
                {
                    collapsedAncestor = _collapsedElement;
                    return false;
                }
                return HasIntersection(_viewport, frame.ActualWidth, frame.ActualHeight);
            }

            if (!primary.TryGetClipBounds(root, out var clipBounds, out bool detachedFromRoot))
            {
                if (detachedFromRoot &&
                    !HasCollapsedLocalAncestor(frame, primary.ClipElement, out collapsedAncestor, out _))
                    retainSource = true;
                return false;
            }

            if (HasCollapsedLocalAncestor(frame, primary.ClipElement, out collapsedAncestor, out bool reachedClip) ||
                !reachedClip)
                return false;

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
            visibleBounds.Intersect(clipBounds);
            if (visibleBounds.Width <= 0 || visibleBounds.Height <= 0) return false;
            if (_outerViewports is not null)
                foreach (var viewport in _outerViewports)
                {
                    if (!viewport.TryGetClipBounds(root, out var outerBounds, out bool outerDetached))
                    {
                        if (outerDetached) retainSource = true;
                        return false;
                    }
                    visibleBounds.Intersect(outerBounds);
                    if (visibleBounds.Width <= 0 || visibleBounds.Height <= 0) return false;
                }
            return true;
        }

        if (!AreFixedAncestorsVisible()) return false;

        if (!_usesRootBounds && !_forceLiveClipCheck)
        {
            if (_collapsedObserver is { IsVisible: false })
            {
                collapsedAncestor = _collapsedElement;
                return false;
            }
            return HasIntersection(_viewport, frame.ActualWidth, frame.ActualHeight);
        }

        var rootContent = root.Content;
        bool inRoot = false;
        for (DependencyObject? node = frame; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            if (element.Visibility == Visibility.Collapsed)
            {
                collapsedAncestor = element;
                return false;
            }
            if (ReferenceEquals(node, rootContent))
            {
                inRoot = true;
                break;
            }
        }
        if (!inRoot)
        {
            if (ReferenceEquals(frame.XamlRoot, root)) retainSource = true;
            return false;
        }

        Rect fixedBounds;
        try
        {
            fixedBounds = frame.TransformToVisual(null).TransformBounds(new Rect(0, 0, frame.ActualWidth, frame.ActualHeight));
        }
        catch (Exception ex) when (ex is ArgumentException or COMException)
        {
            return false;
        }
        Size rootSize = root.Size;
        fixedBounds.Intersect(new Rect(0, 0, rootSize.Width, rootSize.Height));
        return fixedBounds.Width > 0 && fixedBounds.Height > 0;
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
        if (_usesCoverSize && !_prioritize && _scope is { } scope && _scrollViewport?.Viewer is { } viewer &&
            scope.DeferDuringFastScroll(viewer, _scheduleRefresh)) return;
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
            // Ownership of artwork.Source transfers to the consumer callback.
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

    private void ClearDisplayedSource()
    {
        _clearDeferred = false;
        Cancel();
        _clear();
    }

    private void Cancel(bool preserveCompletedAttempt = false)
    {
        var load = _load;
        _load = null;
        if (!preserveCompletedAttempt || load is not null)
            _attempted = null;
        load?.Cancel();
    }
}

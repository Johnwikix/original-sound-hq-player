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
    private readonly Action _refreshIntersection;
    private readonly Action _scopeChanged;
    private readonly bool _readColor;
    private readonly bool _usesCoverSize;
    private FrameworkElement? _frame;
    private XamlRoot? _root;
    private CoverScrollViewport? _scrollViewport;
    private List<CoverScrollViewport>? _outerViewports;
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
        _refreshIntersection = RefreshIntersection;
        _scopeChanged = OnScopeChanged;
    }

    internal void Attach(FrameworkElement frame)
    {
        var root = frame.XamlRoot;
        var scrollViewport = FindScrollViewport(frame, root?.Content, out var outerViewports, out bool usesRootBounds, out var scope);
        if (ReferenceEquals(_frame, frame) && ReferenceEquals(_root, root) &&
            ReferenceEquals(_scrollViewport, scrollViewport) && ReferenceEquals(_scope, scope) &&
            _usesRootBounds == usesRootBounds &&
            CollectionsMarshal.AsSpan(_outerViewports).SequenceEqual(CollectionsMarshal.AsSpan(outerViewports)))
        {
            ObserveNextLayout();
            ScheduleRefresh();
            return;
        }

        Detach();
        _frame = frame;
        _root = root;
        _scrollViewport = scrollViewport;
        _outerViewports = outerViewports;
        _scope = scope;
        _usesRootBounds = usesRootBounds;
        scrollViewport?.Observe(_refreshIntersection);
        if (outerViewports is not null)
            foreach (var viewport in outerViewports) viewport.Observe(_refreshIntersection);
        frame.EffectiveViewportChanged += OnViewportChanged;
        frame.SizeChanged += OnSizeChanged;
        if (root is not null) root.Changed += OnRootChanged;
        if (scope is not null) scope.Changed += _scopeChanged;
        ScheduleRefresh();
    }

    internal void Detach()
    {
        if (_frame is not { } frame) return;
        frame.EffectiveViewportChanged -= OnViewportChanged;
        frame.SizeChanged -= OnSizeChanged;
        if (_root is not null) _root.Changed -= OnRootChanged;
        _scrollViewport?.Forget(_refreshIntersection);
        if (_outerViewports is not null)
            foreach (var viewport in _outerViewports) viewport.Forget(_refreshIntersection);
        if (_scope is not null) _scope.Changed -= _scopeChanged;
        _frame = null;
        _root = null;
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

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        ScheduleRefresh();
    }

    private void OnScopeChanged()
    {
        if (_scope is { IsActive: true })
        {
            ObserveNextLayout();
            ScheduleRefresh();
        }
        else
        {
            UpdateIntersection();
        }
    }

    private void ObserveNextLayout()
    {
        _scrollViewport?.ObserveNextLayout();
        if (_outerViewports is not null)
            foreach (var viewport in _outerViewports) viewport.ObserveNextLayout();
    }

    private bool UpdateIntersection()
    {
        bool intersects = IntersectsViewport();
        if (intersects == _intersects) return false;
        _intersects = intersects;
        if (_usesCoverSize)
        {
            if (intersects) CoverLoadQueue.CoverSizeChanged += ScheduleRefresh;
            else CoverLoadQueue.CoverSizeChanged -= ScheduleRefresh;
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
                    else if (!useEffectiveViewport)
                    {
                        var scrollViewport = CoverScrollViewport.Get(presenter, viewer);
                        if (viewport is null) viewport = scrollViewport;
                        else (outerViewports ??= []).Add(scrollViewport);
                    }
                    presenter = null;
                    break;
                case ScrollView or ScrollPresenter or ItemsRepeater:
                    usesRootBounds = false;
                    useEffectiveViewport = true;
                    break;
            }
            if (ReferenceEquals(node, root)) break;
        }

        if (!useEffectiveViewport) return viewport;
        outerViewports = null;
        return null;
    }

    private bool IntersectsViewport()
    {
        if (_scope is { IsActive: false } ||
            _root is not { IsHostVisible: true } root ||
            _frame is not { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } frame) return false;

        if (!_usesRootBounds && _scrollViewport is null)
            return HasIntersection(_viewport, frame.ActualWidth, frame.ActualHeight);

        // Legacy ScrollViewer can reuse the last effective viewport without raising its event
        // when a cached page or recycled row is reattached. Read every scroll clip in the live layout.
        for (DependencyObject? node = frame; node is UIElement element; node = VisualTreeHelper.GetParent(node))
        {
            if (element.Visibility == Visibility.Collapsed) return false;
            if (!ReferenceEquals(node, root.Content)) continue;
            var frameBounds = new Rect(0, 0, frame.ActualWidth, frame.ActualHeight);
            Rect visibleBounds = frame.TransformToVisual(null).TransformBounds(frameBounds);
            Size client = root.Size;
            visibleBounds.Intersect(new Rect(0, 0, client.Width, client.Height));
            if (visibleBounds.Width <= 0 || visibleBounds.Height <= 0) return false;
            if (_scrollViewport is { Presenter: var port } && !ClipToPresenter(ref visibleBounds, port)) return false;
            if (_outerViewports is not null)
                foreach (var viewport in _outerViewports)
                    if (!ClipToPresenter(ref visibleBounds, viewport.Presenter)) return false;
            return true;
        }

        return false;
    }

    private static bool ClipToPresenter(ref Rect bounds, ScrollContentPresenter presenter)
    {
        var viewport = new Rect(0, 0, presenter.ActualWidth, presenter.ActualHeight);
        bounds.Intersect(presenter.TransformToVisual(null).TransformBounds(viewport));
        return bounds.Width > 0 && bounds.Height > 0;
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
        try
        {
            var artwork = await CoverLoadQueue.EnqueueVisibleAsync(version, _dispatcher, token, size, _prioritize, _readColor,
                foreground: _scope is not null);
            if (!ReferenceEquals(_load, request)) return;
            var resultVersion = artwork.Version ?? version;
            if (!resultVersion.IsCurrent()) return;
            _attempted = artwork.IsFallback ? null : artwork.Version;
            _show(artwork);
        }
        catch (OperationCanceledException) { }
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
            if (ReferenceEquals(_load, request))
            {
                _load = null;
                if (_attempted is { } attempted && !attempted.IsCurrent()) ScheduleRefresh();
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

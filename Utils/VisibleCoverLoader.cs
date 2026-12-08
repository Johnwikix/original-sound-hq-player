using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System;
using System.ComponentModel;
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
    private readonly bool _readColor;
    private readonly bool _usesCoverSize;
    private FrameworkElement? _frame;
    private XamlRoot? _root;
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
    }

    internal void Attach(FrameworkElement frame)
    {
        var root = frame.XamlRoot;
        bool usesRootBounds = !HasScrollAncestor(frame, root?.Content);
        if (ReferenceEquals(_frame, frame) && ReferenceEquals(_root, root))
        {
            if (_usesRootBounds != usesRootBounds) _viewport = default;
            _usesRootBounds = usesRootBounds;
            UpdateIntersection();
            if (usesRootBounds) ScheduleRefresh();
            return;
        }
        Detach();
        _frame = frame;
        _root = root;
        _usesRootBounds = usesRootBounds;
        frame.EffectiveViewportChanged += OnViewportChanged;
        frame.SizeChanged += OnSizeChanged;
        if (_root is not null) _root.Changed += OnRootChanged;
        UpdateIntersection();
        if (usesRootBounds) ScheduleRefresh();
    }

    internal void Detach()
    {
        if (_frame is not { } frame) return;
        frame.EffectiveViewportChanged -= OnViewportChanged;
        frame.SizeChanged -= OnSizeChanged;
        if (_root is not null) _root.Changed -= OnRootChanged;
        _frame = null;
        _root = null;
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
        _viewport = args.EffectiveViewport;
        UpdateIntersection();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateIntersection();
        ScheduleRefresh();
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateIntersection();
        ScheduleRefresh();
    }

    private void UpdateIntersection()
    {
        bool intersects = IntersectsViewport();
        if (intersects == _intersects) return;
        _intersects = intersects;
        if (_usesCoverSize)
        {
            if (intersects) CoverLoadQueue.CoverSizeChanged += ScheduleRefresh;
            else CoverLoadQueue.CoverSizeChanged -= ScheduleRefresh;
        }
        UpdateSubscription();
        if (intersects) ScheduleRefresh();
        else
        {
            Cancel();
            _clear();
        }
    }

    private static bool HasScrollAncestor(FrameworkElement frame, UIElement? rootContent)
    {
        // WinUI hosts window content inside another ScrollViewer that supplies no viewport to fixed content.
        for (DependencyObject? node = frame; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollViewer or ScrollView or ScrollPresenter or ItemsRepeater) return true;
            if (ReferenceEquals(node, rootContent)) break;
        }
        return false;
    }

    private bool IntersectsViewport()
    {
        if (_root is not { IsHostVisible: true } root ||
            _frame is not { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } frame) return false;
        if (!_usesRootBounds)
            return _viewport.Width > 0 && _viewport.Height > 0 &&
                _viewport.X < frame.ActualWidth && _viewport.Y < frame.ActualHeight &&
                _viewport.Right > 0 && _viewport.Bottom > 0;

        // A fixed header has no scroll port to supply an effective viewport.
        for (DependencyObject? node = frame; node is UIElement element; node = VisualTreeHelper.GetParent(node))
            if (element.Visibility == Visibility.Collapsed) return false;
        Rect bounds = frame.TransformToVisual(null).TransformBounds(new Rect(0, 0, frame.ActualWidth, frame.ActualHeight));
        Size client = root.Size;
        return bounds.Width > 0 && bounds.Height > 0 && bounds.X < client.Width && bounds.Y < client.Height &&
            bounds.Right > 0 && bounds.Bottom > 0;
    }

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
        if (_usesRootBounds) UpdateIntersection();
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
            var artwork = await CoverLoadQueue.EnqueueVisibleAsync(version, _dispatcher, token, size, _prioritize, _readColor);
            if (!ReferenceEquals(_load, request)) return;
            var resultVersion = artwork.Version ?? version;
            if (!resultVersion.IsCurrent()) return;
            _attempted = resultVersion;
            _show(artwork);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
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

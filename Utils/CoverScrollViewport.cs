using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Runtime.CompilerServices;

namespace WinUIMusicPlayer.Utils;

// One scrolling notification per legacy ScrollViewer, including the rows in its virtualization cache.
internal sealed class CoverScrollViewport
{
    private static readonly ConditionalWeakTable<ScrollContentPresenter, CoverScrollViewport> Ports = new();

    private readonly ScrollViewer _scroll;
    private readonly DispatcherQueueHandler _publish;
    private Action? _changed;
    private bool _queued;
    private bool _waitingForLayout;

    internal ScrollContentPresenter Presenter { get; }

    private CoverScrollViewport(ScrollContentPresenter presenter, ScrollViewer scroll)
    {
        Presenter = presenter;
        _scroll = scroll;
        _publish = Publish;
    }

    internal static CoverScrollViewport Get(ScrollContentPresenter presenter, ScrollViewer scroll)
    {
        if (Ports.TryGetValue(presenter, out var port)) return port;
        port = new CoverScrollViewport(presenter, scroll);
        Ports.Add(presenter, port);
        return port;
    }

    internal void Observe(Action changed)
    {
        if (_changed is null)
        {
            _scroll.ViewChanged += OnViewChanged;
            Presenter.SizeChanged += OnPresenterSizeChanged;
        }

        _changed += changed;
        ObserveNextLayout();
    }

    internal void Forget(Action changed)
    {
        _changed -= changed;
        if (_changed is not null) return;
        _scroll.ViewChanged -= OnViewChanged;
        Presenter.SizeChanged -= OnPresenterSizeChanged;
        StopObservingLayout();
    }

    internal void Invalidate()
    {
        if (!_queued) _queued = Presenter.DispatcherQueue.TryEnqueue(_publish);
    }

    internal void ObserveNextLayout()
    {
        if (_waitingForLayout) return;
        _waitingForLayout = true;
        Presenter.LayoutUpdated += OnLayoutUpdated;
    }

    private void StopObservingLayout()
    {
        if (!_waitingForLayout) return;
        _waitingForLayout = false;
        Presenter.LayoutUpdated -= OnLayoutUpdated;
    }

    private void OnLayoutUpdated(object? sender, object args)
    {
        StopObservingLayout();
        Invalidate();
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs args) => Invalidate();

    private void OnPresenterSizeChanged(object sender, SizeChangedEventArgs args) => Invalidate();

    private void Publish()
    {
        _queued = false;
        _changed?.Invoke();
    }
}

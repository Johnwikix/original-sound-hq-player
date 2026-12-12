using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Numerics;
using Windows.UI.ViewManagement;

namespace WinUIMusicPlayer.View;

// Leave runs before the next page activates. Release is terminal and must never
// change shared view-model state that may already belong to another visit.
internal interface IBrowsePage
{
    bool CanLeave => true;
    bool ReuseOnReturn => RetainAcrossNavigationFor.HasValue;
    // Only the library opts into reuse across intermediate pages. The host retains at most one.
    TimeSpan? RetainAcrossNavigationFor => null;
    void Enter(BrowseHost host, bool returning) { }
    void Leave() { }
    void Release();
}

/// <summary>单层浏览导航。返回目标只保存类型，曲库与最近离开的普通页面各有一个限时复用位置。</summary>
public sealed partial class BrowseHost : ContentControl
{
    private readonly UISettings _motion = new();
    private static readonly TimeSpan PreviousPageLifetime = TimeSpan.FromSeconds(2.5);
    private readonly InactivePage _previous;
    private readonly InactivePage _retained;
    private Type? _parent;
    private bool _switching;
    private bool _closed;

    internal Action<Exception>? ReportError { get; set; }
    internal Func<Type, Page> CreatePage { get; set; } = null!;
    internal bool CanGoBack => _parent is not null;
    internal bool HasPendingPage => _previous.Page is not null || _retained.Page is not null;
    internal event Action? Navigating;
    internal event Action? Navigated;

    public BrowseHost()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        _previous = new InactivePage(this);
        _retained = new InactivePage(this);
        Unloaded += OnUnloaded;
    }

    internal bool Navigate(Type type) => Switch(type, null, false);

    internal bool OpenChild(Page source, Type type) =>
        ReferenceEquals(Content, source) && Switch(type, source.GetType(), false);

    internal bool GoBack() => _parent is { } type && Switch(type, null, true);

    private bool Switch(Type type, Type? parent, bool returning)
    {
        if (_closed || _switching || Content is IBrowsePage { CanLeave: false }) return false;
        var current = Content as Page;
        if (current?.GetType() == type) return true;
        _switching = true;
        try
        {
            // Construct first so a failed XAML load leaves the current visit intact.
            var next = _retained.Find(type) ?? _previous.Find(type) ?? CreatePage(type);
            Navigating?.Invoke();
            // An unrelated navigation must neither evict the library nor extend its deadline.
            if (ReferenceEquals(next, _retained.Page)) _retained.Detach();
            if (ReferenceEquals(next, _previous.Page)) _previous.Detach();
            else _previous.Clear();

            var oldParent = _parent;
            (current as IBrowsePage)?.Leave();
            try
            {
                _parent = parent;
                Content = next;
                (next as IBrowsePage)?.Enter(this, returning);
            }
            catch
            {
                (next as IBrowsePage)?.Leave();
                _parent = oldParent;
                Content = current;
                (current as IBrowsePage)?.Enter(this, false);
                Release(next);
                throw;
            }

            if (current is IBrowsePage { RetainAcrossNavigationFor: { } lifetime })
                _retained.Store(current, lifetime);
            else if (current is not null)
                _previous.Store(current, PreviousPageLifetime);
            try { AnimateEntry(parent is not null ? 1 : returning ? -1 : 0); }
            catch (Exception error) when (error is not OutOfMemoryException) { ReportError?.Invoke(error); }
            Navigated?.Invoke();
            return true;
        }
        finally { _switching = false; }
    }

    private void AnimateEntry(int direction)
    {
        if (!IsLoaded || !_motion.AnimationsEnabled) return;
        // Animate the stable host. No animation or completion callback roots a page.
        ElementCompositionPreview.SetIsTranslationEnabled(this, true);
        var visual = ElementCompositionPreview.GetElementVisual(this);
        var compositor = visual.Compositor;
        var duration = TimeSpan.FromMilliseconds(450);
        using var easing = compositor.CreateCubicBezierEasingFunction(new(.1f, .85f), new(.25f, 1));
        using var move = compositor.CreateVector3KeyFrameAnimation();
        move.Duration = duration;
        move.InsertKeyFrame(0, direction == 0 ? new Vector3(0, 16, 0) : new Vector3(48 * direction, 0, 0));
        move.InsertKeyFrame(1, Vector3.Zero, easing);
        visual.StartAnimation("Translation", move);
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = duration;
        fade.InsertKeyFrame(0, .35f);
        fade.InsertKeyFrame(1, 1);
        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    private sealed class InactivePage
    {
        private readonly BrowseHost _host;
        private readonly DispatcherQueueTimer _expiry;
        internal Page? Page { get; private set; }

        internal InactivePage(BrowseHost host)
        {
            _host = host;
            _expiry = host.DispatcherQueue.CreateTimer();
            _expiry.IsRepeating = false;
            _expiry.Tick += Expire;
        }

        internal Page? Find(Type type) =>
            Page is IBrowsePage { ReuseOnReturn: true } && Page.GetType() == type ? Page : null;

        internal void Store(Page page, TimeSpan lifetime)
        {
            Clear();
            Page = page;
            _expiry.Interval = lifetime;
            _expiry.Start();
        }

        internal void Detach()
        {
            _expiry.Stop();
            Page = null;
        }

        private void Expire(DispatcherQueueTimer sender, object args)
        {
            if (!sender.IsRunning) Clear();
        }

        internal void Clear()
        {
            if (Page is not { } page) return;
            Detach();
            if (!ReferenceEquals(_host.Content, page)) _host.Release(page);
        }

        internal void Shutdown()
        {
            _expiry.Tick -= Expire;
            Clear();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _previous.Clear();
        _retained.Clear();
    }

    private void Release(Page page)
    {
        try
        {
            try { (page as IBrowsePage)?.Release(); }
            finally
            {
                page.DataContext = null;
                page.Content = null;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ReportError?.Invoke(error); }
    }

    internal void Shutdown()
    {
        if (_closed) return;
        _closed = true;
        Unloaded -= OnUnloaded;
        _previous.Shutdown();
        _retained.Shutdown();
        if (Content is not Page page) return;
        (page as IBrowsePage)?.Leave();
        Content = null;
        Release(page);
    }
}

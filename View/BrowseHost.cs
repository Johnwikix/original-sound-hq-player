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
    bool ReuseOnReturn => false;
    void Enter(BrowseHost host, bool returning) { }
    void Leave() { }
    void Release();
}

/// <summary>单层浏览导航。报告的返回目标只保存类型，短暂复用至多一个离页视图。</summary>
public sealed partial class BrowseHost : ContentControl
{
    private readonly UISettings _motion = new();
    private readonly DispatcherQueueTimer _expiry;
    private Page? _pending;
    private Type? _parent;
    private bool _switching;
    private bool _closed;

    internal Action<Exception>? ReportError { get; set; }
    internal Func<Type, Page> CreatePage { get; set; } = null!;
    internal bool CanGoBack => _parent is not null;
    internal bool HasPendingPage => _pending is not null;
    internal event Action? Navigating;
    internal event Action? Navigated;

    public BrowseHost()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        _expiry = DispatcherQueue.CreateTimer();
        _expiry.IsRepeating = false;
        _expiry.Interval = TimeSpan.FromSeconds(2.5);
        _expiry.Tick += Expire;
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
            var next = _pending is IBrowsePage { ReuseOnReturn: true } && _pending.GetType() == type
                ? _pending : CreatePage(type);
            Navigating?.Invoke();
            _expiry.Stop();
            if (ReferenceEquals(next, _pending)) _pending = null;
            else ReleasePending();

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

            if (current is not null)
            {
                _pending = current;
                _expiry.Start();
            }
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

    private void Expire(DispatcherQueueTimer sender, object args)
    {
        if (!sender.IsRunning) ReleasePending();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => ReleasePending();

    private void ReleasePending()
    {
        _expiry.Stop();
        var page = _pending;
        _pending = null;
        if (page is not null && !ReferenceEquals(Content, page)) Release(page);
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
        _expiry.Tick -= Expire;
        Unloaded -= OnUnloaded;
        ReleasePending();
        if (Content is not Page page) return;
        (page as IBrowsePage)?.Leave();
        Content = null;
        Release(page);
    }
}

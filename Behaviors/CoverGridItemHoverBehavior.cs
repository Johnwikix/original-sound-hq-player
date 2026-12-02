using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Xaml.Interactivity;

namespace WinUIMusicPlayer.Behaviors;

public sealed class CoverGridItemHoverBehavior : Behavior<Border>
{
    private readonly PointerEventHandler _pointerEntered;
    private readonly PointerEventHandler _pointerLeft;
    private readonly PointerEventHandler _pointerCaptureLost;
    private GridViewItem? _container;

    public CoverGridItemHoverBehavior()
    {
        _pointerEntered = OnPointerEntered;
        _pointerLeft = OnPointerLeft;
        _pointerCaptureLost = OnPointerCaptureLost;
    }

    protected override void OnAttached()
    {
        base.OnAttached();
        AssociatedObject.Loaded += OnLoaded;
        AssociatedObject.Unloaded += OnUnloaded;
        if (AssociatedObject.IsLoaded) AttachToContainer();
    }

    protected override void OnDetaching()
    {
        AssociatedObject.Loaded -= OnLoaded;
        AssociatedObject.Unloaded -= OnUnloaded;
        DetachFromContainer();
        base.OnDetaching();
    }

    private void OnLoaded(object sender, RoutedEventArgs args) => AttachToContainer();

    private void OnUnloaded(object sender, RoutedEventArgs args) => DetachFromContainer();

    private void AttachToContainer()
    {
        if (_container is not null) return;

        for (var parent = VisualTreeHelper.GetParent(AssociatedObject); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not GridViewItem container) continue;

            _container = container;
            container.AddHandler(UIElement.PointerEnteredEvent, _pointerEntered, true);
            container.AddHandler(UIElement.PointerExitedEvent, _pointerLeft, true);
            container.AddHandler(UIElement.PointerCanceledEvent, _pointerLeft, true);
            container.AddHandler(UIElement.PointerCaptureLostEvent, _pointerCaptureLost, true);
            return;
        }
    }

    private void DetachFromContainer()
    {
        if (_container is not { } container) return;

        container.RemoveHandler(UIElement.PointerEnteredEvent, _pointerEntered);
        container.RemoveHandler(UIElement.PointerExitedEvent, _pointerLeft);
        container.RemoveHandler(UIElement.PointerCanceledEvent, _pointerLeft);
        container.RemoveHandler(UIElement.PointerCaptureLostEvent, _pointerCaptureLost);
        _container = null;
        AssociatedObject.Opacity = 0;
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch)
            AssociatedObject.Opacity = 1;
    }

    private void OnPointerLeft(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch)
            AssociatedObject.Opacity = 0;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_container is not { } container || args.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;

        var point = args.GetCurrentPoint(container).Position;
        if (point.X < 0 || point.Y < 0 || point.X >= container.ActualWidth || point.Y >= container.ActualHeight)
            AssociatedObject.Opacity = 0;
    }
}

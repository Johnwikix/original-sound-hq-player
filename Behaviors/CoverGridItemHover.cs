using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace WinUIMusicPlayer.Behaviors;

/// <summary>跟踪封面网格中当前的悬停容器。模板回收由 GridView 管理。</summary>
public static class CoverGridItemHover
{
    private static readonly ConditionalWeakTable<GridView, Tracker> Trackers = new();
    private static readonly PointerEventHandler PointerEntered = OnPointerEntered;
    private static readonly PointerEventHandler PointerLeft = OnPointerLeft;
    private static readonly PointerEventHandler PointerCaptureLost = OnPointerCaptureLost;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(CoverGridItemHover), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    internal static Tracker For(GridView grid) => Trackers.GetValue(grid, static _ => new());

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        bool enabled = (bool)args.NewValue;
        if (element is GridView grid)
        {
            if (enabled)
            {
                grid.ContainerContentChanging += OnContainerContentChanging;
                grid.Unloaded += OnGridUnloaded;
            }
            else
            {
                grid.ContainerContentChanging -= OnContainerContentChanging;
                grid.Unloaded -= OnGridUnloaded;
                if (Trackers.TryGetValue(grid, out var tracker)) tracker.Reset();
            }
        }
        else if (element is GridViewItem item)
        {
            if (enabled)
            {
                item.AddHandler(UIElement.PointerEnteredEvent, PointerEntered, true);
                item.AddHandler(UIElement.PointerExitedEvent, PointerLeft, true);
                item.AddHandler(UIElement.PointerCanceledEvent, PointerLeft, true);
                item.AddHandler(UIElement.PointerCaptureLostEvent, PointerCaptureLost, true);
            }
            else
            {
                item.RemoveHandler(UIElement.PointerEnteredEvent, PointerEntered);
                item.RemoveHandler(UIElement.PointerExitedEvent, PointerLeft);
                item.RemoveHandler(UIElement.PointerCanceledEvent, PointerLeft);
                item.RemoveHandler(UIElement.PointerCaptureLostEvent, PointerCaptureLost);
                FindTracker(item)?.Leave(item);
            }
        }
    }

    private static void OnPointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch && sender is GridViewItem { IsLoaded: true } item)
            FindTracker(item)?.Enter(item);
    }

    private static void OnPointerLeft(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch && sender is GridViewItem item)
            FindTracker(item)?.Leave(item);
    }

    private static void OnPointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch || sender is not GridViewItem item) return;

        var point = args.GetCurrentPoint(item).Position;
        if (point.X < 0 || point.Y < 0 || point.X >= item.ActualWidth || point.Y >= item.ActualHeight)
            FindTracker(item)?.Leave(item);
    }

    private static Tracker? FindTracker(GridViewItem item)
        => ItemsControl.ItemsControlFromItemContainer(item) is GridView grid && GetIsEnabled(grid) ? For(grid) : null;

    private static void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (sender is GridView grid && args.InRecycleQueue && args.ItemContainer is GridViewItem item &&
            Trackers.TryGetValue(grid, out var tracker))
            tracker.Recycle(item);
    }

    private static void OnGridUnloaded(object sender, RoutedEventArgs args)
    {
        var grid = (GridView)sender;
        if (!Trackers.TryGetValue(grid, out var tracker)) return;

        // 快速重新挂入时，旧 Unloaded 可能晚于新 Loaded。
        if (!grid.IsLoaded) tracker.Reset();
        else grid.DispatcherQueue.TryEnqueue(() => { if (!grid.IsLoaded) tracker.Reset(); });
    }

    internal sealed class Tracker
    {
        private GridViewItem? _container;
        internal Grid? Card { get; private set; }
        internal event Action<Grid>? HoverChanged;
        internal event Action<Grid>? CardRecycled;

        internal void Enter(GridViewItem container)
        {
            if (container.ContentTemplateRoot is not Grid card || ReferenceEquals(card, Card)) return;

            Reset();
            _container = container;
            Card = card;
            SetHover(card, true);
        }

        internal void Leave(GridViewItem container)
        {
            if (ReferenceEquals(container, _container)) Reset();
        }

        internal void Recycle(GridViewItem container)
        {
            Leave(container);
            if (container.ContentTemplateRoot is Grid card) CardRecycled?.Invoke(card);
        }

        internal void Reset()
        {
            var card = Card;
            _container = null;
            Card = null;
            if (card is not null) SetHover(card, false);
        }

        private void SetHover(Grid card, bool isHovered)
        {
            if (card.FindName("CoverGridHoverBackground") is Border background)
                background.Opacity = isHovered ? 1 : 0;
            HoverChanged?.Invoke(card);
        }
    }
}

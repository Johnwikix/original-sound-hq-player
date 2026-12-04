using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Runtime.CompilerServices;
using WinUIMusicPlayer.Behaviors;

namespace WinUIMusicPlayer.View.Controls;

public sealed class MusicGroupGridCardActions
{
    private static readonly ConditionalWeakTable<GridView, MusicGroupGridCardActions> ActiveGrids = new();

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(MusicGroupGridCardActions), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private readonly GridView _grid;
    private readonly CoverGridItemHover.Tracker _hover;
    private readonly PointerEventHandler _pointerPressed;
    private Grid? _focused;
    private Grid? _touch;
    private MusicGroupGridCardControl? _openMenu;

    private MusicGroupGridCardActions(GridView grid)
    {
        _grid = grid;
        _hover = CoverGridItemHover.For(grid);
        _hover.HoverChanged += OnHoverChanged;
        _hover.CardRecycled += ResetCard;
        _pointerPressed = OnPointerPressed;
        grid.AddHandler(UIElement.PointerPressedEvent, _pointerPressed, true);
        grid.Holding += OnHolding;
        grid.GotFocus += OnFocusChanged;
        grid.LostFocus += OnFocusChanged;
        grid.Unloaded += OnGridUnloaded;
        UpdateFocus();
        if (_hover.Card is { } card) UpdateCard(card);
    }

    internal static MusicGroupGridCardActions? TrackOpenMenu(MusicGroupGridCardControl card)
    {
        for (DependencyObject? element = card; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is not GridView grid || !ActiveGrids.TryGetValue(grid, out var tracker)) continue;

            var previous = tracker._openMenu;
            tracker._openMenu = card;
            if (!ReferenceEquals(previous, card)) previous?.CloseMenu();
            return tracker;
        }
        return null;
    }

    internal void ClearOpenMenu(MusicGroupGridCardControl card)
    {
        if (ReferenceEquals(card, _openMenu)) _openMenu = null;
    }

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not GridView grid) return;

        if ((bool)args.NewValue)
        {
            ActiveGrids.GetValue(grid, static key => new(key));
        }
        else if (ActiveGrids.TryGetValue(grid, out var actions))
        {
            ActiveGrids.Remove(grid);
            actions.Detach();
        }
    }

    private void Detach()
    {
        _hover.HoverChanged -= OnHoverChanged;
        _hover.CardRecycled -= ResetCard;
        _grid.RemoveHandler(UIElement.PointerPressedEvent, _pointerPressed);
        _grid.Holding -= OnHolding;
        _grid.GotFocus -= OnFocusChanged;
        _grid.LostFocus -= OnFocusChanged;
        _grid.Unloaded -= OnGridUnloaded;
        Reset();
    }

    private void OnGridUnloaded(object sender, RoutedEventArgs args)
    {
        // 已经快速重新挂入时，保留新页面上的焦点和悬停。
        if (!_grid.IsLoaded) Reset();
    }

    private void Reset()
    {
        _openMenu?.CloseMenu();
        _openMenu = null;
        if (_focused is { } focused) ResetCard(focused);
        if (_hover.Card is { } hovered) ResetCard(hovered);
        if (_touch is { } touch) ResetCard(touch);
        _hover.Reset();
    }

    private void ResetCard(Grid card)
    {
        if (ReferenceEquals(card, _focused)) _focused = null;
        if (ReferenceEquals(card, _touch)) _touch = null;
        FindCardControl(card)?.ResetActions();
    }

    private void OnHoverChanged(Grid card)
    {
        if (_hover.Card is not null) UpdateTouch(null);
        UpdateCard(card);
    }

    private void OnHolding(object sender, HoldingRoutedEventArgs args)
    {
        if (args.PointerDeviceType != PointerDeviceType.Touch || args.HoldingState != HoldingState.Completed ||
            FindCard(args.OriginalSource as DependencyObject) is not { } card) return;

        UpdateTouch(card);
        args.Handled = true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_touch is not null && !ReferenceEquals(_touch, FindCard(args.OriginalSource as DependencyObject)))
            UpdateTouch(null);
    }

    private void UpdateTouch(Grid? card)
    {
        if (ReferenceEquals(card, _touch)) return;

        var previous = _touch;
        _touch = card;
        if (previous is not null) UpdateCard(previous);
        if (card is not null) UpdateCard(card);
    }

    private void OnFocusChanged(object sender, RoutedEventArgs args) => UpdateFocus();

    private void UpdateFocus()
    {
        var focused = GetFocusedCard();
        if (ReferenceEquals(focused, _focused)) return;

        var previous = _focused;
        _focused = focused;
        if (previous is not null) UpdateCard(previous);
        if (focused is not null) UpdateCard(focused);
    }

    private Grid? GetFocusedCard()
    {
        if (_grid.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Control
            { FocusState: FocusState.Keyboard or FocusState.Programmatic } focus) return null;

        return FindCard(focus);
    }

    private Grid? FindCard(DependencyObject? source)
    {
        for (var element = source; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is GridViewItem item && ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), _grid))
                return item.ContentTemplateRoot as Grid;
        }
        return null;
    }

    private void UpdateCard(Grid card)
    {
        bool show = card.IsLoaded && (ReferenceEquals(card, _hover.Card) || ReferenceEquals(card, _focused) || ReferenceEquals(card, _touch));
        FindCardControl(card)?.SetActionsActive(show);
    }

    private static MusicGroupGridCardControl? FindCardControl(Grid card) => card.FindName("GroupCard") as MusicGroupGridCardControl;
}

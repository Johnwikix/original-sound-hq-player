using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Generic;
using System.Windows.Input;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using ZLinq;

namespace WinUIMusicPlayer.Extensions
{
    public static class MenuFlyoutExtensions
    {
        public static readonly DependencyProperty PrepareCommandProperty =
            DependencyProperty.RegisterAttached("PrepareCommand", typeof(ICommand), typeof(MenuFlyoutExtensions), new PropertyMetadata(null));
        public static void SetPrepareCommand(DependencyObject target, ICommand value) => target.SetValue(PrepareCommandProperty, value);
        public static ICommand GetPrepareCommand(DependencyObject target) => (ICommand)target.GetValue(PrepareCommandProperty);

        public static readonly DependencyProperty ItemsSourceProperty =
            DependencyProperty.RegisterAttached("ItemsSource", typeof(IEnumerable<MenuModel>),
            typeof(MenuFlyoutExtensions), new PropertyMetadata(null, OnItemsSourceChanged));

        public static void SetItemsSource(DependencyObject d, IEnumerable<MenuModel> value) => d.SetValue(ItemsSourceProperty, value);
        public static IEnumerable<MenuModel> GetItemsSource(DependencyObject d) => (IEnumerable<MenuModel>)d.GetValue(ItemsSourceProperty);

        private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MenuFlyout flyout)
            {
                // 核心逻辑：订阅 Opening 事件。
                // 这样无论 Children 怎么变，在点开右键的一瞬间都会重新生成 UI
                flyout.Opening -= Flyout_Opening;
                flyout.Opening += Flyout_Opening;

                // 初次构建
                RebuildItems(flyout);
            }
        }

        private static void Flyout_Opening(object sender, object e)
        {
            if (sender is MenuFlyout flyout)
            {
                var prepare = GetPrepareCommand(flyout);
                if (prepare?.CanExecute(null) == true) prepare.Execute(null);
                RebuildItems(flyout);
            }
        }

        private static void RebuildItems(MenuFlyout flyout)
        {
            var items = GetItemsSource(flyout);
            if (items == null) return;

            RebuildItems(flyout, items);
        }

        internal static void RebuildItems(MenuFlyout flyout, IEnumerable<MenuModel> items)
        {
            flyout.Items.Clear();
            foreach (var item in items)
            {
                var menuItem = CreateMenuItem(item);
                if (menuItem != null)
                    flyout.Items.Add(menuItem);
            }
        }

        private static MenuFlyoutItemBase CreateMenuItem(MenuModel model)
        {
            if (model == null) return null;

            // 处理子菜单 (Children)
            if (model.Children != null && model.Children.AsValueEnumerable().Any())
            {
                var subItem = new MenuFlyoutSubItem { Text = model.Title, IsEnabled = model.IsEnabled };

                // 递归创建子项
                foreach (var child in model.Children)
                {
                    var childItem = CreateMenuItem(child);
                    if (childItem != null)
                        subItem.Items.Add(childItem);
                }
                return subItem;
            }

            // 处理普通菜单项
            var item = new MenuFlyoutItem
            {
                Text = model.Title,
                Command = model.Command,
                CommandParameter = model.Tag,
                IsEnabled = model.IsEnabled
            };
            if (model.PlaylistOrigin is { } origin) ApplyPlaylistOrigin(item, origin);
            return item;
        }

        internal static void ApplyPlaylistOrigin(MenuFlyoutItem item, PlaylistCreationOrigin origin)
        {
            var icon = new FontIcon { Glyph = PlaylistPresentation.OriginGlyph(origin) };
            AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
            item.Icon = icon;
            ToolTipService.SetToolTip(item, PlaylistPresentation.OriginText(origin));
            AutomationProperties.SetName(item, PlaylistPresentation.AccessibleName(item.Text, origin));
        }
    }
}

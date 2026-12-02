using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System;
using Windows.Graphics;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.View;

public sealed partial class MainPage
{
    private readonly RectInt32[] _dragRectangle = new RectInt32[1];
    private AppWindow? _titleBarWindow;
    private bool _initialNavigationAttempted;

    private void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        // 窗口交互先于任何页面构造；单个步骤失败时保留其余入口。
        TryInitialize("标题栏拖动区域", AttachTitleBar);
        TryInitialize("窗口最大化状态", ViewModel.AppViewModel.UpdateMaximizeState);
        if (_initialNavigationAttempted) return;
        _initialNavigationAttempted = true;
        TryInitialize("导航菜单", ShowNavigationMenu);
        string entry = StartupEntry.Normalize(ViewModel.AppViewModel.DefaultEntryComboBoxTag);
        if (!TryInitialize(entry, () => NavigateToStartupEntry(entry)) && entry != "Home")
            TryInitialize("Home", () => NavigateToStartupEntry("Home"));
    }

    private static bool TryInitialize(string step, Action initialize)
    {
        try
        {
            initialize();
            return true;
        }
        catch (Exception ex)
        {
            App.GetLogger<MainPage>().LogError(ex, "主窗口初始化步骤失败：{Step}", step);
            return false;
        }
    }

    private void ShowNavigationMenu()
    {
        NavigationViewControl.Visibility = Visibility.Visible;
        NavigationViewControl.IsPaneOpen = false;
    }

    private void AttachTitleBar()
    {
        if (_titleBarWindow is null && App.MainWindow is { } window)
        {
            _titleBarWindow = window.AppWindow;
            _titleBarWindow.Changed += MainPage_AppWindow_Changed;
            AppTitleBar.SizeChanged += AppTitleBar_SizeChanged;
        }
        UpdateTitleBarDragRectangle();
    }

    private void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_titleBarWindow is { } window)
        {
            window.Changed -= MainPage_AppWindow_Changed;
            AppTitleBar.SizeChanged -= AppTitleBar_SizeChanged;
            _titleBarWindow = null;
        }
        _queueCentering.Cancel();
    }

    private void MainPage_AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange)
            ViewModel.AppViewModel.SyncFullScreenStateFromWindow();
        if (args.DidPositionChange || args.DidSizeChange)
        {
            UpdateTitleBarDragRectangle();
            ViewModel.AppViewModel.UpdateMaximizeState();
        }
    }

    private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarDragRectangle();

    private void UpdateTitleBarDragRectangle()
    {
        if (_titleBarWindow is null || AppTitleBar.XamlRoot is not { } root) return;
        int width = (int)(AppTitleBar.ActualWidth * root.RasterizationScale);
        int height = (int)(AppTitleBar.ActualHeight * root.RasterizationScale);
        if (width <= 0 || height <= 0) return;
        _dragRectangle[0] = new RectInt32(0, 0, width, height);
        _titleBarWindow.TitleBar.SetDragRectangles(_dragRectangle);
    }
}

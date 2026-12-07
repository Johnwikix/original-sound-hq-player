using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.DesktopLyrics
{
    /// <summary>
    /// 桌面歌词窗口生命周期服务：创建 / 关闭 / 重置边界 / 启动恢复 / 退出清理。
    /// 开关、锁定、样式、边界等状态由 <see cref="DesktopLyricsViewModel"/> 持有（INPC 绑定源），
    /// 本类仅保存窗口生命周期状态：初始锁定态取自 VM，后续变化由窗口经 VM.PropertyChanged 感知。
    /// 所有方法须在 UI 线程调用。
    /// </summary>
    public static class DesktopLyricsManager
    {
        private static DesktopLyricsWindow? _window;
        private static IDesktopLyricsHost? _host;
        private static bool _isShuttingDown;

        private static DesktopLyricsViewModel ViewModel =>
            App.Services.GetRequiredService<DesktopLyricsViewModel>();

        /// <summary>自动隐藏复用窗口；首次被抑制时延迟创建，恢复显示不抢主窗口焦点。</summary>
        public static void SetWindowVisible(bool visible)
        {
            if (_isShuttingDown) return;
            if (!visible)
            {
                _host?.SetVisible(false);
                if (_host is FloatingDesktopLyricsHost) _window?.SetOverlayVisible(false);
                return;
            }
            CreateWindow();
            if (_host is FloatingDesktopLyricsHost) _window?.SetOverlayVisible(true);
            _host?.SetVisible(true);
        }

        /// <summary>模式变化时重建宿主窗口；歌词渲染器状态通过总线重新同步。</summary>
        public static void RecreateForMode()
        {
            if (_isShuttingDown || _window is null && _host is null) return;
            CloseWindow();
            if (ViewModel.IsEnabled)
                SetWindowVisible(!(ViewModel.ShouldAutoHideOnPlayingDetail &&
                    ViewModel.IsPlayingDetailVisible && ViewModel.IsMainWindowShown));
        }

        private static void CreateWindow()
        {
            if (_window is not null || _host is not null) return;
            DesktopLyricsMode mode = ViewModel.Mode;
            var window = new DesktopLyricsWindow(mode);
            _window = window;
            try
            {
                var host = CreateHost(mode);
                _host = host;
                if (host is IDesktopLyricsBoundsHost taskbarHost)
                {
                    window.AttachTaskbarHost(taskbarHost);
                }
                else
                {
                    // 悬浮窗先显示再应用分层锁定样式，避免 XAML 窗口在首次呈现时失去输入。
                    window.AppWindow.Show(false);
                }
                window.ApplyLock(ViewModel.IsLocked);
                host.Attach(window.NativeHandle, window.DispatcherQueue);
            }
            catch
            {
                CloseWindow();
                throw;
            }
        }

        private static IDesktopLyricsHost CreateHost(DesktopLyricsMode mode)
        {
            if (mode == DesktopLyricsMode.Taskbar)
            {
                AppViewModel appViewModel = App.Services.GetRequiredService<AppViewModel>();
                return new TaskbarDesktopLyricsHost(
                    ViewModel.BoundsState,
                    () => ViewModel.IsLocked,
                    () => appViewModel.DesktopLyricsTaskbarLyricsWidth,
                    () => _window?.DismissTaskbarOutputFlyout(),
                    App.GetLogger<TaskbarDesktopLyricsHost>(),
                    QueueTaskbarWindowReplacement,
                    onVisibilityChanged: visible => _window?.SetOverlayVisible(visible));
            }

            return new FloatingDesktopLyricsHost();
        }

        private static void QueueTaskbarWindowReplacement()
        {
            if (_isShuttingDown || _host is not TaskbarDesktopLyricsHost host) return;
            var previous = _window;
            DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
            {
                if (_isShuttingDown || _host != host || _window is not null && _window != previous) return;

                try
                {
                    // Keep the same host, timer and retry history. This request only occurs after
                    // the original native window is gone and a usable taskbar has returned.
                    DisposeWindow(previous, host.HasLostNativeWindow);
                    var replacement = new DesktopLyricsWindow(DesktopLyricsMode.Taskbar);
                    _window = replacement;
                    replacement.AttachTaskbarHost(host);
                    replacement.ApplyLock(ViewModel.IsLocked);
                    host.Attach(replacement.NativeHandle, replacement.DispatcherQueue);
                }
                catch (Exception ex)
                {
                    CloseWindow();
                    App.GetLogger<TaskbarDesktopLyricsHost>().LogError(ex, "重新创建任务栏歌词窗口失败");
                }
            });
        }

        internal static void OnTaskbarWindowClosed(DesktopLyricsWindow window)
        {
            if (_window != window || _host is not TaskbarDesktopLyricsHost) return;
            _window = null;
            if (!window.UserCloseRequested) return;

            // A close from a system affordance is an explicit dismissal. An Explorer teardown
            // bypasses AppWindow.Closing and leaves the existing host polling for a replacement.
            CloseWindow();
            if (!_isShuttingDown) ViewModel.IsEnabled = false;
        }

        public static void CloseWindow()
        {
            var window = _window;
            _window = null;
            var host = _host;
            _host = null;
            bool nativeWindowLost = host is TaskbarDesktopLyricsHost { HasLostNativeWindow: true };
            try
            {
                host?.Dispose();
            }
            catch
            {
                // 宿主清理失败不能阻止窗口本身释放。
            }
            DisposeWindow(window, nativeWindowLost);
        }

        private static void DisposeWindow(DesktopLyricsWindow? window, bool nativeWindowLost)
        {
            if (window is null) return;
            try
            {
                if (nativeWindowLost) window.ReleaseResources();
                else window.Dispose();
            }
            catch
            {
                // 退出过程中窗口可能已释放
            }
        }

        /// <summary>恢复默认尺寸并置于主屏工作区底部居中（窗口/托盘重置按钮调用）。</summary>
        public static void ResetWindowBounds() => _window?.ApplyDefaultBounds();

        /// <summary>应用启动时按设置恢复（AppInitializerService 调用）。</summary>
        public static void RestoreFromSettings() => ViewModel.RestoreFromSettings();

        /// <summary>应用退出清理（App.Current_Exit 调用）。边界为同步写，保证在 Environment.Exit 前完成。</summary>
        public static void Shutdown()
        {
            _isShuttingDown = true;
            CloseWindow();
            ViewModel.PersistBounds();
        }
    }
}

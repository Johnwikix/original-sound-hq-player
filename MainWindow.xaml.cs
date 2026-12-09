using CommunityToolkit.WinUI;
using H.NotifyIcon;
using H.NotifyIcon.EfficiencyMode;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Timers;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.WindowManagement;
using WinUIEx;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.Taskbar;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinUIMusicPlayer
{
    public sealed partial class MainWindow : WindowEx, IDisposable
    {
        public AppViewModel ViewModel => App.Services.GetRequiredService<AppViewModel>();
        internal event Action? EndingSession;
        public event EventHandler themeChanged;
        public event EventHandler styleChanged;
        public event EventHandler customStyleChanged;
        public event EventHandler<bool> backdropInputState;

        private ThemeStyleHelper themeStyleHelper = null!;
        private UISettings uiSettings;
        private IntPtr defaultWndProc;
        private WindowHelper.WndProcDelegate newWndProcDelegate;
        private TaskbarHelper? _taskbarHelper;
        private readonly PlaybackState _playbackState;
        private readonly DispatcherQueueHandler _updateTaskbarProgress;
        private bool _taskbarButtonCreated;
        private bool _taskbarProgressQueued;
        private bool _disposed;
        private Controls.NotifyIconControl? _notifyIconControl;
        private ILogger<MainWindow> _logger;
        private readonly object _trimLock = new();
        private readonly PlaybackHdrDisplay _hdrDisplay;

        public MainWindow()
        {
            InitializeComponent();
            Title = ToolUtils.GetString("AppMainTitle");
            _logger = App.GetLogger<MainWindow>();
            _playbackState = ViewModel.State.Playback;
            _updateTaskbarProgress = UpdateTaskbarProgress;
            WindowBackground.LoadFailed += OnWindowBackgroundLoadFailed;
            _hdrDisplay = new PlaybackHdrDisplay(AppWindow, DispatcherQueue, ViewModel.SetPlaybackHdrDisplay,
                ex => _logger.LogDebug(ex, "Playback HDR display information unavailable"));
        }

        // 隐藏窗口可以先创建，只有恢复设置和窗口位置后才公开句柄及订阅显示相关的事件。
        internal void RestoreStartupState()
        {
            AppData.HWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            // 还原最大化状态可能显示窗口，需先接收任务栏按钮创建通知。
            newWndProcDelegate = new WindowHelper.WndProcDelegate(NewWindowProc);
            defaultWndProc = WindowHelper.GetWindowLongPtr(AppData.HWnd, WindowHelper.GWLP_WNDPROC);
            WindowHelper.SetWindowLongPtr(AppData.HWnd, WindowHelper.GWLP_WNDPROC, System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(newWndProcDelegate));
            SetWindow();
            AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            this.SetTitleBarBackgroundColors(Colors.Transparent);
            if (AppWindow.Presenter is OverlappedPresenter overlapped)
            {
                overlapped.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
            }
            ViewModel.PropertyChanged += OnPlaybackHdrPreferenceChanged;
            _hdrDisplay.SetEnabled(ViewModel.PlaybackHdrEnabled);
            themeStyleHelper = new ThemeStyleHelper(this, AppWindow);
            themeStyleHelper.ThemeChanged += (s, e) => themeChanged?.Invoke(this, EventArgs.Empty);
            themeStyleHelper.StyleChanged += (s, e) => styleChanged?.Invoke(this, EventArgs.Empty);
            themeStyleHelper.CustomStyleChanged += (s, e) => customStyleChanged?.Invoke(this, EventArgs.Empty);
            InitializeApp();
            this.AppWindow.Closing += AppWindow_Closing;
            this.AppWindow.Changed += AppWindow_Changed;
            this.Activated += MainWindow_Activated;
            uiSettings = new UISettings();
            uiSettings.ColorValuesChanged += UiSettings_ColorValuesChanged;
        }

        // 仅在 OverlappedPresenterState.Restored(普通窗口)时刷新此基准；
        // Maximized / Minimized / FullScreen 等瞬时状态不会覆盖本字段——
        // 退出保存时一律回退到此处，作为下次启动的还原依据。
        // 启动路径 SetWindow() 在还原(MoveAndResizeExact)/CenterOnScreen 之后会立即抓一次，
        // 保证首次退出也能拿到有效基准。
        // 写入前还要通过尺寸合理性校验，防止状态切换瞬间捕获到全屏/最大化尺寸。
        private (int X, int Y, int Width, int Height) _lastRestoredBounds;
        private bool _hasRestoredBounds;
        public (int X, int Y, int Width, int Height) TrackedBounds => _lastRestoredBounds;
        public bool HasTrackedBounds => _hasRestoredBounds;
        public bool IsCurrentlyMaximized => WindowSizeHelper.IsAppWindowMaximized(AppWindow);

        // 窗口尺寸合理范围: 200..10000。多屏 + 高 DPI 也不可能超过此范围。
        // 任何超出该范围的捕获值都被视为污染(如全屏/最大化尺寸), 拒绝写入。
        private const int MinReasonableSize = 200;
        private const int MaxReasonableSize = 10000;

        private void CaptureRestoredBounds()
        {
            if (AppWindow == null) return;
            if (AppWindow.Presenter is not OverlappedPresenter op) return;
            // 仅信任普通窗口的位置/尺寸；其他状态由 _lastRestoredBounds 兜底。
            if (op.State != OverlappedPresenterState.Restored) return;

            var pos = AppWindow.Position;
            var size = AppWindow.Size;

            // 纵深防御: 即使 DidPresenterChange 守卫因未来 API 变更失效,
            // 也不写入超大/超小尺寸。校验失败保留旧值, 不覆盖 _lastRestoredBounds。
            if (size.Width < MinReasonableSize || size.Width > MaxReasonableSize) return;
            if (size.Height < MinReasonableSize || size.Height > MaxReasonableSize) return;

            _lastRestoredBounds = (pos.X, pos.Y, size.Width, size.Height);
            _hasRestoredBounds = true;
        }

        private void AppWindow_Changed(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
        {
            if (AppWindow == null) return;
            // 仅窗口可见性（收进/弹出托盘）参与桌面歌词的详情页隐藏判断：
            // 失焦、最小化到任务栏时窗口仍存在，AppWindow.IsVisible 保持 true，不恢复歌词。
            // 最小化只改 Presenter 状态不触发 DidVisibilityChange，无需单独处理。
            if (App.Services.GetRequiredService<AppViewModel>().IsInitialized && args.DidVisibilityChange)
            {
                App.Services.GetRequiredService<DesktopLyrics.DesktopLyricsViewModel>().IsMainWindowShown =
                    sender.IsVisible;
                if (sender.IsVisible)
                {
                    QueueTaskbarProgressUpdate();
                    VisibleCoverLoader.RefreshRoot(Content?.XamlRoot);
                }
                else
                {
                    CoverLoadQueue.ClearMemoryCache();
                }
            }

            // 状态切换瞬间 DidPositionChange/DidSizeChange 会先于 DidPresenterChange 到达,
            // 此时 op.State 仍是旧值(Restored), 但 AppWindow.Position/Size 已经是新状态
            // (Maximized/FullScreen/Minimized)的尺寸. 一旦捕获就会污染 _lastRestoredBounds.
            // 故状态切换期间绝对不捕获 — 根因防御.
            if (args.DidPresenterChange) return;

            if (args.DidPositionChange || args.DidSizeChange)
            {
                // 注意: 窗口进入 FullScreen 时 Presenter 类型会从 OverlappedPresenter 切换到
                // FullScreenPresenter (二者是 AppWindowPresenter 的兄弟类, 不是父子),
                // 此时 `is OverlappedPresenter` 永远为 false 是预期行为 — FullScreen 下
                // _lastRestoredBounds 不应被刷新 (配合尺寸合理性校验 200..10000 双重防御)。
                if (AppWindow.Presenter is OverlappedPresenter op
                    && op.State == OverlappedPresenterState.Restored)
                {
                    CaptureRestoredBounds();
                }
            }
        }

        private void SetWindow()
        {
            this.SetIcon("Assets/icon.ico");

            var ps = App.Services.GetRequiredService<MusicDatabaseService>().CurrentPlayState;
            if (ps != null && ps.HasWindowBounds
                && WindowSizeHelper.IsBoundsOnScreen(ps.WindowX, ps.WindowY, ps.WindowWidth, ps.WindowHeight))
            {
                // 跨 DPI 显示器还原需先 Move 后 Resize,见 WindowSizeHelper.MoveAndResizeExact
                WindowSizeHelper.MoveAndResizeExact(AppWindow, ps.WindowX, ps.WindowY, ps.WindowWidth, ps.WindowHeight);
            }
            else
            {
                this.CenterOnScreen();
            }

            CaptureRestoredBounds();

            if (ps != null && ps.IsMaximized
                && AppWindow.Presenter is OverlappedPresenter overlapped)
            {
                overlapped.Maximize();
            }
        }

        private void UiSettings_ColorValuesChanged(UISettings sender, object args)
        {
            _ = DispatcherQueue.EnqueueAsync(() =>
            {
                WindowBackground.RefreshForAccessibility();
                SetAppStyle();
                if (AppSettings.AppTheme == "Default")
                {
                    App.Services.GetRequiredService<MusicBrowseViewModel>().ThemeChangedUpdateCover();
                }
            });
        }
        private IntPtr NewWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (msg == 0x0312) // WM_HOTKEY
                {
                    int id = (int)wParam;
                    Helper.GlobalHotKeyHook.TryInvokeAction(id);
                    return IntPtr.Zero;
                }
                if (msg == 0x0011 || (msg == 0x0016 && wParam != IntPtr.Zero)) // WM_QUERYENDSESSION / WM_ENDSESSION
                {
                    // Only queue a best-effort checkpoint. Always let the original procedure handle shutdown.
                    try { EndingSession?.Invoke(); }
                    catch (Exception ex) { _logger.LogDebug(ex, "Could not queue a session-ending playback checkpoint"); }
                }
                if (msg != 0 && msg == TaskbarHelper.TaskbarButtonCreatedMessage)
                    DispatcherQueue.TryEnqueue(OnTaskbarButtonCreated);
                // 调用默认窗口过程处理其他消息
                return WindowHelper.CallWindowProc(defaultWndProc, hWnd, msg, wParam, lParam);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "处理窗口消息时发生错误");
                return IntPtr.Zero;
            }
        }


        private async void AppWindow_Closing(Microsoft.UI.Windowing.AppWindow sender, AppWindowClosingEventArgs args)
        {
            // 退出包含异步持久化；始终取消系统立即销毁窗口，由统一退出流程收尾。
            args.Cancel = true;
            if (!App.Services.GetRequiredService<AppViewModel>().IsInitialized)
            {
                App.ExitDuringStartup();
                return;
            }
            if (AppSettings.IsRunningBackend)
            {
                this.Hide();
            }
            else
            {
                await App.Current_Exit();
            }
        }

        public void InitializeApp()
        {
            try
            {
                themeStyleHelper.SetAppStyle();
                themeStyleHelper.SetAppTheme();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "应用主题初始化失败，可能是因为系统主题设置不受支持。");
            }
        }

        public void InitializeTray()
        {
            if (_notifyIconControl is null)
            {
                _notifyIconControl = new Controls.NotifyIconControl();
                TrayHost.Children.Add(_notifyIconControl);
            }
            _notifyIconControl.EnsureCreated();
            _logger.LogInformation("托盘图标已注册");
        }

        public void ShowMainPage()
        {
            ShellFrame.Content = App.Services.GetRequiredService<MainPage>();
        }

        public void UpdateTaskbarIcon()
        {
            _taskbarHelper?.UpdateTaskbarButtonIcon();
        }

        public void SetAppStyle()
        {
            themeStyleHelper.SetAppStyle();
        }

        public void SetCustomAppStyle()
        {
            themeStyleHelper.ChangeCustomAcrylicStyle();
        }

        public void SetAppTheme()
        {
            themeStyleHelper.SetAppTheme();
        }

        public void UpdateBackdropActiveState(bool isActive)
        {
            themeStyleHelper.UpdateBackdropActiveState(isActive);
            backdropInputState?.Invoke(this, isActive);
        }



        public void InitializeTaskbarHelper()
        {
            if (_disposed || !_taskbarButtonCreated || !ViewModel.IsInitialized || _taskbarHelper is not null) return;
            try
            {
                _taskbarHelper = new TaskbarHelper(AppData.HWnd, App.Services.GetRequiredService<PlaybackCommands>());
                _taskbarHelper.ErrorOccurred += (_, e) =>
                {
                    _logger.LogError(e.Exception, "任务栏助手发生错误");
                };
                _taskbarHelper.InitializeThumbButtons();
                _playbackState.PropertyChanged += OnTaskbarPlaybackChanged;
                QueueTaskbarProgressUpdate();
            }
            catch (Exception ex)
            {
                _taskbarHelper?.Dispose();
                _taskbarHelper = null;
                _logger.LogError(ex, "初始化任务栏助手失败");
            }
        }

        private void OnTaskbarButtonCreated()
        {
            if (_disposed) return;
            _taskbarButtonCreated = true;
            if (_taskbarHelper is null)
                InitializeTaskbarHelper();
            else
            {
                _taskbarHelper.RecoverTaskbarHelper();
                QueueTaskbarProgressUpdate();
            }
        }

        private void OnTaskbarPlaybackChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(PlaybackState.ProgressSlider) or nameof(PlaybackState.ProgressSliderMax)
                or nameof(PlaybackState.IsPlaying) or nameof(PlaybackState.CurrentPlayingMusic))
                QueueTaskbarProgressUpdate();
        }

        private void QueueTaskbarProgressUpdate()
        {
            if (_disposed || _taskbarHelper is null || _taskbarProgressQueued) return;
            // 播放时钟在同一轮 UI 回调内分别发布滑块位置和时长。
            _taskbarProgressQueued = DispatcherQueue.TryEnqueue(_updateTaskbarProgress);
        }

        private void UpdateTaskbarProgress()
        {
            _taskbarProgressQueued = false;
            if (_disposed || !AppWindow.IsVisible) return;
            var playback = _playbackState;
            double duration = playback.CurrentPlayingMusic is null ? 0 : playback.ProgressSliderMax;
            _taskbarHelper?.UpdatePlaybackProgress(playback.ProgressSlider, duration, playback.IsPlaying);
        }

        public void ToggleShowHide()
        {
            if (this.Visible)
            {
                this.Hide();
            }
            else
            {
                App.Services.GetRequiredService<ShellService>().ShowMainWindow();
            }
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (!_disposed && args.WindowActivationState != WindowActivationState.Deactivated)
                VisibleCoverLoader.RefreshRoot(Content?.XamlRoot);
        }

        private void OnPlaybackHdrPreferenceChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(AppViewModel.PlaybackHdrEnabled))
                _hdrDisplay.SetEnabled(ViewModel.PlaybackHdrEnabled);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool dispose)
        {
            if (dispose && !_disposed)
            {
                _disposed = true;
                this.Activated -= MainWindow_Activated;
                _playbackState.PropertyChanged -= OnTaskbarPlaybackChanged;
                _taskbarHelper?.Dispose();
                ViewModel.PropertyChanged -= OnPlaybackHdrPreferenceChanged;
                _hdrDisplay.Dispose();
                WindowBackground.LoadFailed -= OnWindowBackgroundLoadFailed;
                WindowBackground.Dispose();
                _notifyIconControl?.Dispose();
            }
        }

        private void OnWindowBackgroundLoadFailed(object? sender, EventArgs args) => ViewModel.ReportWindowBackgroundError();
    }
}

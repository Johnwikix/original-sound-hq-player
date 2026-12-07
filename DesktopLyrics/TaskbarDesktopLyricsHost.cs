using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.DesktopLyrics;

/// <summary>
/// 任务栏宿主。参考 AF-Media-Bar 的公开窗口托管方式，把歌词窗口作为任务栏子窗口挂载，
/// 不注入 Explorer，也不携带频谱或系统指标；媒体信息和播放控件仍由歌词窗口本身渲染。
/// 默认边界按固定媒体列和设置中的歌词列宽计算，手动解锁后的边界单独保存。
/// </summary>
internal sealed class TaskbarDesktopLyricsHost : IDesktopLyricsHost, IDesktopLyricsBoundsHost
{
    // The XAML media column and the native host share these DIP dimensions.
    internal const int MediaPanelWidth = 296;
    internal const int MediaPanelGap = 8;
    private const int MinimumMediaHeight = 32;
    private const int MinimumLyricsWidth = 240;
    private const int MaximumLyricsWidth = 2400;

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    private const long WS_CHILD = 0x40000000L;
    private const long WS_POPUP = unchecked((int)0x80000000);
    private const long WS_CAPTION = 0x00C00000L;
    private const long WS_THICKFRAME = 0x00040000L;
    private const long WS_BORDER = 0x00800000L;
    private const long WS_VISIBLE = 0x10000000L;

    private const long WS_EX_APPWINDOW = 0x00040000L;
    private const long WS_EX_TOPMOST = 0x00000008L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const long WS_EX_TRANSPARENT = 0x00000020L;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint GA_PARENT = 1;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNA = 8;
    private const string WindowOwnershipProperty = "WinUIMusicPlayer.TaskbarDesktopLyricsHost";

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static long s_nextWindowToken;

    private IntPtr _lyricsHwnd;
    private IntPtr _windowToken;
    private IntPtr _taskbarHwnd;
    private DispatcherQueueTimer? _refreshTimer;
    private bool _disposed;
    private bool _visible = true;
    private bool _presented;
    private bool _refreshing;
    private bool _replacementRequested;
    private readonly SaveDesktopLyricsState _savedBounds;
    private readonly Func<bool> _isLocked;
    private readonly Func<int> _getLyricsWidth;
    private readonly Action _dismissOutputFlyout;
    private readonly ILogger<TaskbarDesktopLyricsHost> _logger;
    private readonly Action? _onWindowLost;
    private readonly Func<IntPtr> _findTaskbar;
    private readonly Action<bool>? _onVisibilityChanged;
    private TaskbarWindowBounds _currentBounds;
    private bool _hasCurrentBounds;
    private int? _pendingLyricsWidth;
    private int _failedAttempts;
    private string? _lastFailureStage;
    private int _lastFailureError;

    public TaskbarDesktopLyricsHost(SaveDesktopLyricsState savedBounds, Func<bool> isLocked,
        Func<int> getLyricsWidth, Action dismissOutputFlyout, ILogger<TaskbarDesktopLyricsHost> logger,
        Action? onWindowLost = null, Func<IntPtr>? findTaskbar = null, Action<bool>? onVisibilityChanged = null)
    {
        _savedBounds = savedBounds;
        _isLocked = isLocked;
        _getLyricsWidth = getLyricsWidth;
        _dismissOutputFlyout = dismissOutputFlyout;
        _logger = logger;
        _onWindowLost = onWindowLost;
        _findTaskbar = findTaskbar ?? FindPrimaryTaskbar;
        _onVisibilityChanged = onVisibilityChanged;
    }

    public DesktopLyricsMode Mode => DesktopLyricsMode.Taskbar;
    public bool HasLostNativeWindow => _windowToken != IntPtr.Zero && !OwnsLyricsWindow();

    public void Attach(IntPtr hwnd, DispatcherQueue dispatcherQueue)
    {
        if (_disposed) return;
        if (OwnsLyricsWindow())
            throw new InvalidOperationException("A taskbar lyrics window is already registered.");

        bool registrationWasRetried = _lyricsHwnd != IntPtr.Zero && _windowToken == IntPtr.Zero;
        _lyricsHwnd = hwnd;
        _taskbarHwnd = IntPtr.Zero;
        _hasCurrentBounds = false;
        _replacementRequested = false;
        _windowToken = new IntPtr(Interlocked.Increment(ref s_nextWindowToken));
        if (!SetProp(_lyricsHwnd, WindowOwnershipProperty, _windowToken))
        {
            int error = Marshal.GetLastPInvokeError();
            _windowToken = IntPtr.Zero;
            _replacementRequested = registrationWasRetried;
            ReportFailure("SetProp", error);
        }
        if (_refreshTimer is null)
        {
            _refreshTimer = dispatcherQueue.CreateTimer();
            _refreshTimer.Interval = TimeSpan.FromSeconds(1);
            _refreshTimer.Tick += OnRefreshTimerTick;
            _refreshTimer.Start();
        }
        Refresh();
    }

    public void Refresh()
    {
        if (_disposed || !_visible || _refreshing) return;

        _refreshing = true;
        try
        {
            RefreshCore();
        }
        catch (Exception ex)
        {
            ReportFailure("Refresh", exception: ex);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void RefreshCore()
    {
        IntPtr taskbar = _findTaskbar();
        if (taskbar == IntPtr.Zero || !WindowHelper.IsWindow(taskbar))
        {
            ReportFailure("FindWindow(Shell_TrayWnd)");
            return;
        }
        if (!TryGetClientSize(taskbar, out int clientWidth, out int clientHeight, out int clientError))
        {
            ReportFailure("GetClientRect", clientError);
            return;
        }
        if (!OwnsLyricsWindow())
        {
            if (_windowToken != IntPtr.Zero) ReportFailure("Lyrics HWND no longer exists");
            if (!_replacementRequested && _onWindowLost is not null)
            {
                _replacementRequested = true;
                _onWindowLost();
            }
            return;
        }

        long style = ReadWindowStyle();
        if (_taskbarHwnd != taskbar || !IsTaskbarChild(taskbar, style))
        {
            _hasCurrentBounds = false;
            if (!TryHideWindow(out int hideError))
            {
                RecordFailure("Hide taskbar lyrics", hideError);
                return;
            }
            if (!TryAttachToTaskbar(taskbar)) return;
            // Reparenting may reset the window's DPI context when Explorer has a different one.
            if (!TryGetClientSize(taskbar, out clientWidth, out clientHeight, out clientError))
            {
                ReportFailure("GetClientRect after attaching", clientError);
                return;
            }
            _taskbarHwnd = taskbar;
            style = ReadWindowStyle();
        }

        bool horizontal = clientWidth >= clientHeight;
        TaskbarWindowBounds desired = GetDesiredBounds(clientWidth, clientHeight, horizontal);
        bool needsShow = (style & WS_VISIBLE) == 0;
        if (!_hasCurrentBounds || desired != _currentBounds || needsShow)
        {
            if (!ApplyBounds(desired)) return;
        }

        if (_disposed || !_visible) return;
        if (needsShow)
        {
            // Window messages from reparenting and layout may have changed the shell again.
            if (!OwnsLyricsWindow() || _findTaskbar() != taskbar || !IsTaskbarChild(taskbar))
            {
                ReportFailure("Verify parent before showing");
                return;
            }
            ShowWindow(_lyricsHwnd, SW_SHOWNA);
            if (!OwnsLyricsWindow() || !HasVisibleStyle() || !IsTaskbarChild(taskbar))
            {
                ReportFailure("ShowWindow");
                return;
            }
        }

        if (_pendingLyricsWidth.HasValue)
        {
            if (_savedBounds.TaskbarHasBounds && horizontal) SaveBounds(desired);
            _pendingLyricsWidth = null;
        }
        bool presented = WindowHelper.IsWindowVisible(_lyricsHwnd);
        PublishVisibility(presented);
        if (_failedAttempts != 0 && presented)
        {
            _logger.LogInformation("任务栏歌词挂载已恢复，失败次数 {Attempts}，最后失败阶段 {Stage}，Win32 错误 {Error}",
                _failedAttempts, _lastFailureStage, _lastFailureError);
            _failedAttempts = 0;
        }
    }

    public void SetVisible(bool visible)
    {
        if (_disposed || _visible == visible) return;
        _visible = visible;
        if (!visible)
        {
            if (!TryHideWindow(out int error)) RecordFailure("Hide taskbar lyrics", error);
            return;
        }
        Refresh();
    }

    public bool TryGetBounds(out TaskbarWindowBounds bounds)
    {
        bounds = _currentBounds;
        return _hasCurrentBounds;
    }

    public void SetUserBounds(TaskbarWindowBounds bounds, TaskbarResizeEdge resizeEdge)
    {
        if (_disposed || !_visible || !_hasCurrentBounds || _isLocked()) return;
        if (!TryGetClientSize(_taskbarHwnd, out int clientWidth, out int clientHeight, out _)) return;
        TaskbarWindowBounds clamped = ClampBounds(bounds, clientWidth, clientHeight,
            clientWidth >= clientHeight, resizeEdge);
        if ((_hasCurrentBounds && clamped == _currentBounds) || !ApplyBounds(clamped)) return;
        SaveBounds(clamped);
    }

    public void ResetUserBounds()
    {
        if (_disposed) return;
        _savedBounds.TaskbarHasBounds = false;
        _hasCurrentBounds = false;
        Refresh();
    }

    public void SetLyricsWidth(int width)
    {
        if (_disposed) return;

        if (_savedBounds.TaskbarHasBounds) _pendingLyricsWidth = width;
        Refresh();
    }

    private TaskbarWindowBounds GetDesiredBounds(int clientWidth, int clientHeight, bool horizontal)
    {
        if (_savedBounds.TaskbarHasBounds)
        {
            int savedWidth = horizontal && _pendingLyricsWidth is { } lyricsWidth
                ? GetWidthForLyrics(lyricsWidth)
                : _savedBounds.TaskbarWidth;
            return ClampBounds(
                new TaskbarWindowBounds(_savedBounds.TaskbarX, _savedBounds.TaskbarY,
                    savedWidth, _savedBounds.TaskbarHeight),
                clientWidth, clientHeight, horizontal);
        }

        // 默认只占任务栏中段；用户解锁后可通过拖动和边缘缩放改变此布局。
        int width = horizontal
            ? Math.Min(clientWidth, GetWidthForLyrics(_getLyricsWidth()))
            : clientWidth;
        int height = horizontal ? clientHeight : Math.Min(clientHeight, 260);
        int x = horizontal ? Math.Max(0, (clientWidth - width) / 2) : 0;
        int y = horizontal ? 0 : Math.Max(0, (clientHeight - height) / 2);
        return new TaskbarWindowBounds(x, y, width, height);
    }

    private TaskbarWindowBounds ClampBounds(TaskbarWindowBounds bounds, int clientWidth, int clientHeight,
        bool horizontal, TaskbarResizeEdge resizeEdge = TaskbarResizeEdge.None)
    {
        int requestedMinimumWidth = horizontal
            ? GetWidthForLyrics(MinimumLyricsWidth)
            : ScaleLayoutLength(MediaPanelWidth + MediaPanelGap);
        int minWidth = Math.Min(clientWidth, requestedMinimumWidth);
        int minHeight = Math.Min(clientHeight, ScaleLayoutLength(MinimumMediaHeight));
        var (x, width) = ClampDimension(bounds.X, bounds.Width, minWidth, clientWidth,
            (resizeEdge & TaskbarResizeEdge.Left) != 0, (resizeEdge & TaskbarResizeEdge.Right) != 0);
        var (y, height) = ClampDimension(bounds.Y, bounds.Height, minHeight, clientHeight,
            (resizeEdge & TaskbarResizeEdge.Top) != 0, (resizeEdge & TaskbarResizeEdge.Bottom) != 0);
        return new TaskbarWindowBounds(x, y, width, height);
    }

    private static (int Origin, int Length) ClampDimension(int origin, int length, int minimum, int available,
        bool resizeNearEdge, bool resizeFarEdge)
    {
        // Keep the opposite edge fixed when the pointer reaches a size limit or the taskbar boundary.
        if (resizeNearEdge)
        {
            int farEdge = Math.Clamp(origin + length, minimum, available);
            origin = Math.Clamp(origin, 0, farEdge - minimum);
            return (origin, farEdge - origin);
        }
        if (resizeFarEdge)
        {
            origin = Math.Clamp(origin, 0, available - minimum);
            return (origin, Math.Clamp(length, minimum, available - origin));
        }
        length = Math.Clamp(length, minimum, available);
        return (Math.Clamp(origin, 0, available - length), length);
    }

    private int GetWidthForLyrics(int lyricsWidth) =>
        ScaleLayoutLength(MediaPanelWidth + MediaPanelGap + Math.Clamp(lyricsWidth, MinimumLyricsWidth, MaximumLyricsWidth));

    private int ScaleLayoutLength(int dipLength)
    {
        uint dpi = _taskbarHwnd == IntPtr.Zero ? 96u : GetDpiForWindow(_taskbarHwnd);
        if (dpi == 0) dpi = 96;
        return Math.Max(1, (int)Math.Round(dipLength * dpi / 96d));
    }

    private void SaveBounds(TaskbarWindowBounds bounds)
    {
        _savedBounds.TaskbarHasBounds = true;
        _savedBounds.TaskbarX = bounds.X;
        _savedBounds.TaskbarY = bounds.Y;
        _savedBounds.TaskbarWidth = bounds.Width;
        _savedBounds.TaskbarHeight = bounds.Height;
    }

    private bool ApplyBounds(TaskbarWindowBounds bounds)
    {
        if (!OwnsLyricsWindow() || _findTaskbar() != _taskbarHwnd || !IsTaskbarChild(_taskbarHwnd))
            return ReportFailure("Verify parent before positioning");
        if (!SetWindowPos(_lyricsHwnd, HWND_TOP, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            SWP_NOACTIVATE | SWP_FRAMECHANGED))
            return ReportFailure("SetWindowPos", Marshal.GetLastPInvokeError());
        if (!GetWindowRect(_lyricsHwnd, out RECT actual))
            return ReportFailure("GetWindowRect", Marshal.GetLastPInvokeError());
        if (MapWindowPoints(IntPtr.Zero, _taskbarHwnd, ref actual, 2) == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != 0) return ReportFailure("MapWindowPoints", error);
        }
        if (actual.Left != bounds.X || actual.Top != bounds.Y ||
            actual.Right - actual.Left != bounds.Width || actual.Bottom - actual.Top != bounds.Height)
            return ReportFailure("Verify taskbar bounds");
        if (!OwnsLyricsWindow() || !IsTaskbarChild(_taskbarHwnd))
            return ReportFailure("Verify parent after positioning");
        _currentBounds = bounds;
        _hasCurrentBounds = true;
        return true;
    }

    private bool TryAttachToTaskbar(IntPtr taskbar)
    {
        if (!OwnsLyricsWindow()) return ReportFailure("Verify lyrics HWND before attaching");
        if (!TryUpdateStyle(GWL_STYLE, WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_VISIBLE,
            WS_CHILD, out int error))
            return ReportFailure("SetWindowLongPtr(GWL_STYLE)", error);

        // Keep the child interactive and out of the application switchers.
        if (!TryUpdateStyle(GWL_EXSTYLE, WS_EX_APPWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT,
            WS_EX_TOOLWINDOW, out error))
            return ReportFailure("SetWindowLongPtr(GWL_EXSTYLE)", error);

        if (GetAncestor(_lyricsHwnd, GA_PARENT) != taskbar)
        {
            IntPtr previousParent = SetParent(_lyricsHwnd, taskbar);
            error = previousParent == IntPtr.Zero ? Marshal.GetLastPInvokeError() : 0;
            if (!IsTaskbarChild(taskbar)) return ReportFailure("SetParent", error);
        }
        return IsTaskbarChild(taskbar) || ReportFailure("Verify taskbar child style");
    }

    private bool TryUpdateStyle(int index, long remove, long add, out int error)
    {
        long style = GetWindowLongPtr(_lyricsHwnd, index).ToInt64();
        error = style == 0 ? Marshal.GetLastPInvokeError() : 0;
        if (error != 0) return false;
        long updated = (style & ~remove) | add;
        if (updated == style) return true;
        IntPtr previous = SetWindowLongPtr(_lyricsHwnd, index, new IntPtr(updated));
        error = previous == IntPtr.Zero ? Marshal.GetLastPInvokeError() : 0;
        if (error != 0) return false;
        long actual = GetWindowLongPtr(_lyricsHwnd, index).ToInt64();
        error = actual == 0 ? Marshal.GetLastPInvokeError() : 0;
        return error == 0 && (actual & (remove | add)) == add;
    }

    private bool OwnsLyricsWindow() => _windowToken != IntPtr.Zero &&
        GetProp(_lyricsHwnd, WindowOwnershipProperty) == _windowToken;

    private bool IsTaskbarChild(IntPtr taskbar) => taskbar != IntPtr.Zero &&
        IsTaskbarChild(taskbar, ReadWindowStyle());

    private bool IsTaskbarChild(IntPtr taskbar, long style) => taskbar != IntPtr.Zero &&
        (style & (WS_CHILD | WS_POPUP)) == WS_CHILD &&
        GetAncestor(_lyricsHwnd, GA_PARENT) == taskbar;

    private long ReadWindowStyle() => GetWindowLongPtr(_lyricsHwnd, GWL_STYLE).ToInt64();

    private bool HasVisibleStyle() => (ReadWindowStyle() & WS_VISIBLE) != 0;

    private static IntPtr FindPrimaryTaskbar() => FindWindow("Shell_TrayWnd", null);

    private static bool TryGetClientSize(IntPtr taskbar, out int width, out int height, out int error)
    {
        bool read = GetClientRect(taskbar, out RECT rect);
        error = read ? 0 : Marshal.GetLastPInvokeError();
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return read && width > 0 && height > 0;
    }

    private bool TryHideWindow(out int error)
    {
        error = 0;
        try
        {
            if (!OwnsLyricsWindow() || !HasVisibleStyle()) return true;
            bool hidden = SetWindowPos(_lyricsHwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_HIDEWINDOW | SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOMOVE | SWP_NOSIZE);
            if (!hidden) error = Marshal.GetLastPInvokeError();
            if (OwnsLyricsWindow() && HasVisibleStyle())
            {
                ShowWindow(_lyricsHwnd, SW_HIDE);
                if (OwnsLyricsWindow() && HasVisibleStyle()) return false;
            }
            DismissOutputFlyout();
            return true;
        }
        finally
        {
            PublishVisibility(false);
        }
    }

    private void PublishVisibility(bool presented)
    {
        if (_presented == presented) return;
        _presented = presented;
        try { _onVisibilityChanged?.Invoke(presented); }
        catch (Exception ex) { _logger.LogDebug(ex, "更新任务栏歌词可见状态失败"); }
    }

    private void DismissOutputFlyout()
    {
        try { _dismissOutputFlyout(); }
        catch (Exception ex) { _logger.LogDebug(ex, "关闭任务栏歌词输出菜单失败"); }
    }

    private bool ReportFailure(string stage, int error = 0, Exception? exception = null)
    {
        _hasCurrentBounds = false;
        TryHideWindow(out _);
        RecordFailure(stage, error, exception);
        return false;
    }

    private void RecordFailure(string stage, int error, Exception? exception = null)
    {
        _lastFailureStage = stage;
        _lastFailureError = error;
        if (_failedAttempts++ == 0)
            _logger.LogWarning(exception, "任务栏歌词暂时无法挂载，等待重试，阶段 {Stage}，Win32 错误 {Error}", stage, error);
    }

    private void OnRefreshTimerTick(DispatcherQueueTimer sender, object args) => Refresh();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_refreshTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnRefreshTimerTick;
            _refreshTimer = null;
        }
        if (!TryHideWindow(out int error)) _logger.LogWarning("关闭任务栏歌词时隐藏窗口失败，Win32 错误 {Error}", error);
        if (OwnsLyricsWindow()) RemoveProp(_lyricsHwnd, WindowOwnershipProperty);
        _windowToken = IntPtr.Zero;
        _taskbarHwnd = IntPtr.Zero;
        _lyricsHwnd = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetProp(IntPtr hWnd, string name, IntPtr value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr hWnd, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr RemoveProp(IntPtr hWnd, string name);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref RECT rect, uint points);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}

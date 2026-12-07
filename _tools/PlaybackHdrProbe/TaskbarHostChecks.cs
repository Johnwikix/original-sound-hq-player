using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using Windows.Graphics;

namespace PlaybackHdrProbe;

public sealed partial class ProbeApp
{
    private const uint ParentWindow = 1;
    private const uint CloseMessage = 0x0010;
    private const int WindowStyle = -16;
    private const long ChildStyle = 0x40000000;
    private const uint PopupStyle = 0x80000000;
    private const uint NoActivateToolWindow = 0x08000080;

    [DllImport("user32.dll")]
    private static extern nint GetActiveWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetParent(nint hwnd, nint newParent);

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string windowClass, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    private static async Task CheckTaskbarHostAsync()
    {
        var taskbar = CreateTaskbarProbeWindow("Isolated taskbar");
        var otherParent = CreateTaskbarProbeWindow("Isolated replacement taskbar");
        var lyrics = CreateTaskbarProbeWindow("Isolated taskbar lyrics");
        try
        {
            var lyricText = new TextBlock { Text = "Isolated lyrics" };
            lyrics.Content = lyricText;
            taskbar.AppWindow.Show(false);
            otherParent.AppWindow.Show(false);
            nint taskbarHwnd = WinRT.Interop.WindowNative.GetWindowHandle(taskbar);
            nint otherParentHwnd = WinRT.Interop.WindowNative.GetWindowHandle(otherParent);
            nint lyricsHwnd = WinRT.Interop.WindowNative.GetWindowHandle(lyrics);
            nint target = 0;
            int attempts = 0;
            var logger = new AttachWarningCounter();
            var presentationChanges = new List<bool>();
            using var host = new TaskbarDesktopLyricsHost(new SaveDesktopLyricsState(), () => false, () => 480,
                () => { }, logger, findTaskbar: () =>
                {
                    attempts++;
                    return target;
                }, onVisibilityChanged: presentationChanges.Add);

            bool IsVisible() => WindowHelper.IsWindowVisible(lyricsHwnd);
            void RequireAttached(nint parent)
            {
                RequireTaskbar(IsVisible(), "The hosted lyrics window is visible.");
                RequireTaskbar(GetAncestor(lyricsHwnd, ParentWindow) == parent, "The HWND has the expected native parent.");
                RequireTaskbar((WindowHelper.GetWindowLongPtr(lyricsHwnd, WindowStyle).ToInt64() & ChildStyle) != 0,
                    "The hosted window has WS_CHILD.");
                RequireTaskbar(host.TryGetBounds(out var bounds) && bounds.Width > 0 && bounds.Height > 0,
                    "The visible child has valid taskbar bounds.");
                RequireTaskbar(GetActiveWindow() != lyricsHwnd, "Showing the child does not activate its HWND.");
            }

            host.Attach(lyricsHwnd, lyrics.DispatcherQueue);
            RequireTaskbar(!IsVisible(), "The first attempt with no target leaves the lyrics hidden.");
            int missingWarnings = logger.WarningCount;
            RequireTaskbar(missingWarnings == 1, "Application logging reports the first failed attempt.");
            await WaitUntilAsync(() => attempts >= 3, "two timer retries with no target");
            RequireTaskbar(!IsVisible(), "Repeated missing targets leave the window hidden.");
            RequireTaskbar(logger.WarningCount == missingWarnings, "An unchanged missing target does not flood the log.");

            target = lyricsHwnd; // SetParent cannot make a window its own parent.
            host.Refresh();
            RequireTaskbar(!IsVisible(), "A real SetParent failure leaves the lyrics hidden.");
            RequireTaskbar(!host.TryGetBounds(out _), "A parent failure does not publish taskbar bounds.");
            int minimumAttempts = attempts + 2;
            await WaitUntilAsync(() => attempts >= minimumAttempts, "two timer retries with a rejected parent");
            RequireTaskbar(!IsVisible(), "Repeated native failures leave the window hidden.");
            RequireTaskbar(logger.WarningCount == missingWarnings, "Consecutive native failures do not flood the log.");
            RequireTaskbar(presentationChanges.Count == 0, "An unhosted window never starts presentation.");
            Console.WriteLine("PASS taskbar failures keep the HWND hidden through timer retries and do not flood the log");

            target = taskbarHwnd;
            await WaitUntilAsync(IsVisible, "timer attachment when the target becomes available");
            RequireAttached(taskbarHwnd);
            RequireTaskbar(logger.RecoveredStage == "SetParent" && logger.RecoveredError != 0,
                "The recovery diagnostic identifies the rejected SetParent call and its native error.");
            RequireTaskbar(presentationChanges.SequenceEqual(new[] { true }), "Successful attachment starts presentation once.");
            await WaitUntilAsync(() => lyricText.IsLoaded && lyricText.ActualWidth > 0,
                "XAML layout after showing the child without activation");

            SetParent(lyricsHwnd, otherParentHwnd);
            RequireTaskbar(GetAncestor(lyricsHwnd, ParentWindow) == otherParentHwnd && IsVisible(),
                "The fixture moves a visible child away from the expected parent.");
            target = 0;
            host.Refresh();
            RequireTaskbar(!IsVisible(), "Losing the expected parent hides the lyric window.");
            RequireTaskbar(!host.TryGetBounds(out _), "Losing the expected parent clears the old bounds.");
            RequireTaskbar(presentationChanges.SequenceEqual(new[] { true, false }), "Losing the parent stops presentation.");
            target = otherParentHwnd;
            await WaitUntilAsync(IsVisible, "timer attachment to a replacement target");
            RequireAttached(otherParentHwnd);
            Console.WriteLine("PASS timer attaches and reattaches the original HWND without activating it");

            host.SetVisible(false);
            RequireTaskbar(!IsVisible(), "Auto-hide hides the child.");
            host.Refresh();
            RequireTaskbar(!IsVisible(), "Refresh respects auto-hide.");
            target = 0;
            host.SetVisible(true);
            RequireTaskbar(!IsVisible(), "Removing auto-hide still requires a valid target.");
            target = otherParentHwnd;
            await WaitUntilAsync(IsVisible, "auto-hide recovery by timer");
            RequireAttached(otherParentHwnd);

            host.Dispose();
            RequireTaskbar(!IsVisible(), "Disposal hides the child before the caller closes it.");
            RequireTaskbar(GetAncestor(lyricsHwnd, ParentWindow) == otherParentHwnd,
                "Disposal leaves the child parented until the caller closes it.");
            int attemptsBeforeDispose = attempts;
            host.Refresh();
            RequireTaskbar(attempts == attemptsBeforeDispose && !IsVisible(), "A disposed host cannot show the child again.");
            RequireTaskbar(presentationChanges.SequenceEqual(new[] { true, false, true, false, true, false }),
                "Only real visible states start presentation, and recovery, auto-hide and disposal each stop it once.");
            Console.WriteLine("PASS auto-hide and disposal preserve the native visibility gate");

            await CheckReplacedLyricsWindowAsync(otherParentHwnd);
        }
        finally
        {
            lyrics.Close();
            otherParent.Close();
            taskbar.Close();
        }
    }

    private static async Task CheckReplacedLyricsWindowAsync(nint parent)
    {
        var original = CreateTaskbarProbeWindow("Isolated original lyrics");
        var replacement = CreateTaskbarProbeWindow("Isolated replacement lyrics");
        nint removedParentHwnd = CreateWindowEx(NoActivateToolWindow, "STATIC", "Isolated taskbar to destroy",
            PopupStyle, -24000, -24000, 900, 88, 0, 0, 0, 0);
        nint originalHwnd = WinRT.Interop.WindowNative.GetWindowHandle(original);
        nint replacementHwnd = WinRT.Interop.WindowNative.GetWindowHandle(replacement);
        try
        {
            int originalClosing = 0;
            int originalClosed = 0;
            int replacementClosing = 0;
            int replacementClosed = 0;
            void OnOriginalClosing(AppWindow _, AppWindowClosingEventArgs args) => originalClosing++;
            void OnOriginalClosed(object _, WindowEventArgs args) => originalClosed++;
            static void OnOriginalChanged(AppWindow _, AppWindowChangedEventArgs args) { }
            AppWindow observedWindow = original.AppWindow;
            observedWindow.Closing += OnOriginalClosing;
            observedWindow.Changed += OnOriginalChanged;
            original.Closed += OnOriginalClosed;
            replacement.AppWindow.Closing += (_, _) => replacementClosing++;
            replacement.Closed += (_, _) => replacementClosed++;
            RequireTaskbar(removedParentHwnd != 0, "A native test parent can be created.");
            WindowHelper.ShowWindow(removedParentHwnd, WindowHelper.SW_SHOWNOACTIVATE);

            int losses = 0;
            nint target = removedParentHwnd;
            using var host = new TaskbarDesktopLyricsHost(new SaveDesktopLyricsState(), () => false, () => 480,
                () => { }, new AttachWarningCounter(), onWindowLost: () => losses++, findTaskbar: () => target);
            host.Attach(originalHwnd, original.DispatcherQueue);
            RequireTaskbar(WindowHelper.IsWindowVisible(originalHwnd), "The original window attaches before its HWND is destroyed.");
            RequireTaskbar(DestroyWindow(removedParentHwnd) && !WindowHelper.IsWindow(originalHwnd),
                "Destroying the test taskbar also destroys its child HWND.");
            target = parent;

            await WaitUntilAsync(() => losses == 1, "timer detects the destroyed lyrics HWND");
            host.Refresh();
            RequireTaskbar(losses == 1, "Losing one HWND requests one replacement.");
            RequireTaskbar(originalClosing == 0 && originalClosed == 0,
                "Child destruction by the parent does not issue the WinUI close events.");
            observedWindow.Closing -= OnOriginalClosing;
            observedWindow.Changed -= OnOriginalChanged;
            original.Closed -= OnOriginalClosed;
            host.Attach(replacementHwnd, replacement.DispatcherQueue);
            RequireTaskbar(WindowHelper.IsWindowVisible(replacementHwnd) &&
                GetAncestor(replacementHwnd, ParentWindow) == parent && GetActiveWindow() != replacementHwnd,
                "The same host can attach a replacement HWND without activating it.");
            Console.WriteLine("PASS the timer detects a destroyed lyrics HWND and the same host attaches its replacement");

            SendMessage(replacementHwnd, CloseMessage, 0, 0);
            await WaitUntilAsync(() => !WindowHelper.IsWindow(replacementHwnd), "the native close request closes the test child");
            RequireTaskbar(replacementClosing == 1, "A native close request issues AppWindow.Closing once.");
            RequireTaskbar(replacementClosed == 1, "A native close request issues Window.Closed once.");
            Console.WriteLine("PASS parent destruction and WM_CLOSE differ in both WinUI close events");
        }
        finally
        {
            if (WindowHelper.IsWindow(originalHwnd)) original.Close();
            if (WindowHelper.IsWindow(replacementHwnd)) replacement.Close();
            if (WindowHelper.IsWindow(removedParentHwnd)) DestroyWindow(removedParentHwnd);
        }
    }

    private static Window CreateTaskbarProbeWindow(string title)
    {
        var window = new Window { Title = title };
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new RectInt32(-24000, -24000, 900, 88));
        return window;
    }

    private static void RequireTaskbar(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class AttachWarningCounter : ILogger<TaskbarDesktopLyricsHost>
    {
        public int WarningCount { get; private set; }
        public string? RecoveredStage { get; private set; }
        public int RecoveredError { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) WarningCount++;
            if (logLevel != LogLevel.Information || state is not IReadOnlyList<KeyValuePair<string, object?>> fields)
                return;
            foreach (var field in fields)
            {
                if (field.Key == "Stage") RecoveredStage = field.Value as string;
                if (field.Key == "Error" && field.Value is int error) RecoveredError = error;
            }
        }
    }
}

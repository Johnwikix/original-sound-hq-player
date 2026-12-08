using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Windows.Foundation;

namespace WinUIMusicPlayer.Services;

/// <summary>有界布局飞行记录；正常布局只写值快照，异常时才格式化控件路径和可视树。</summary>
internal static class UiLayoutDiagnostics
{
    private const int Capacity = 256;
    private const int TabCapacity = 32;
    private const int MaxNodes = 512;
    private const int MaxCharacters = 256 * 1024;
    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<FrameworkElement, ElementInfo> Elements = new();
    private static readonly Entry[] History = new Entry[Capacity];
    private static readonly TabEvent[] Tabs = new TabEvent[TabCapacity];
    private static int _nextTab;
    private static int _tabCount;
    private static WeakReference<NavigationView>? _shell;
    private static LayoutWatchdog? _watchdog;
    private static uint _uiThreadId;
    private static int _next;
    private static int _count;
    private static int _reports;
    private static volatile bool _stopping;
    private static Task _write = Task.CompletedTask;
    private static long _lastReport;
    private static string _directory = "";
    private static Func<DependencyObject?>? _root;
    private static Action<string>? _log;
    private static string _context = "Starting";

    private sealed class ElementInfo(FrameworkElement element)
    {
        internal readonly WeakReference<FrameworkElement> Target = new(element);
        internal readonly string Type = element.GetType().FullName ?? element.GetType().Name;
        internal string Name = element.Name;
    }
    private readonly record struct Entry(long Time, ElementInfo? Element, string Kind, double X, double Y, double OldX, double OldY);
    private readonly record struct TabEvent(long Time, string Page, string Phase, string? Previous, string? Current,
        Size WindowSize, double Scale, bool PaneOpen, NavigationViewDisplayMode? PaneMode);

    /// <summary>在 UI 线程初始化；WinUI 原生详细追踪仅在布局循环即将失败时输出到调试器和转储。</summary>
    internal static void Initialize(string directory, Func<DependencyObject?> root, Action<string> log)
    {
        _directory = directory;
        _root = root;
        _log = log;
        _uiThreadId = GetCurrentThreadId();
        if ((Environment.GetEnvironmentVariable("SINCERUS_LAYOUT_WATCHDOG") == "1" ||
             File.Exists(Path.Combine(directory, "LayoutWatchdog.enabled"))) &&
            DispatcherQueue.GetForCurrentThread() is { } dispatcher)
            _watchdog = new LayoutWatchdog(dispatcher);
        try { Application.Current.DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.High; }
        catch (Exception error) { SafeLog("Native layout tracing unavailable: " + error.GetType().Name); }
    }

    /// <summary>记录页面导航，不记录歌曲名称、URL、凭据或控件文本。</summary>
    internal static void SetContext(string context) => _context = context;

    internal static void TrackShell(NavigationView shell)
    {
        if (_root is not null && !_stopping) _shell = new(shell);
    }

    internal static void RecordTab(FrameworkElement page, string phase, string? previous, string? current)
    {
        if (_root is null || _stopping) return;
        var root = page.XamlRoot;
        NavigationView? shell = null;
        _shell?.TryGetTarget(out shell);
        long now = Stopwatch.GetTimestamp();
        var entry = new TabEvent(now, page.GetType().Name, phase, previous, current,
            root?.Size ?? default, root?.RasterizationScale ?? 0, shell?.IsPaneOpen == true, shell?.DisplayMode);
        lock (Gate)
        {
            Tabs[_nextTab] = entry;
            _nextTab = (_nextTab + 1) % TabCapacity;
            _tabCount = Math.Min(TabCapacity, _tabCount + 1);
        }
        if (root?.IsHostVisible == true) _watchdog?.WatchTransition(now);
    }

    /// <summary>跟踪视图根；弱表和事件均不把页面保留在全局强引用中。</summary>
    internal static void Track(FrameworkElement element)
    {
        if (_root is null || _stopping || Elements.TryGetValue(element, out _)) return;
        Elements.Add(element, new ElementInfo(element));
        element.SizeChanged += SizeChanged;
        element.Loaded += Loaded;
        element.Unloaded += Unloaded;
    }
    private static void Loaded(object sender, RoutedEventArgs args)
    {
        var element = (FrameworkElement)sender;
        if (Elements.TryGetValue(element, out var info)) info.Name = element.Name;
        Record(element, "Loaded", element.ActualWidth, element.ActualHeight);
    }
    private static void Unloaded(object sender, RoutedEventArgs args) => Record((FrameworkElement)sender, "Unloaded", 0, 0);
    private static void SizeChanged(object sender, SizeChangedEventArgs args) => Record((FrameworkElement)sender,
        "SizeChanged", args.NewSize.Width, args.NewSize.Height, args.PreviousSize.Width, args.PreviousSize.Height);
    /// <summary>保存自定义控件的测量约束，覆盖循环期间未产生 SizeChanged 的情况。</summary>
    internal static void Measure(FrameworkElement element, Size size) => Record(element, "Measure", size.Width, size.Height);
    internal static void Arrange(FrameworkElement element, Size size) => Record(element, "Arrange", size.Width, size.Height);
    private static void Record(FrameworkElement element, string kind, double x, double y, double oldX = 0, double oldY = 0)
    {
        if (_root is null || _stopping || !Elements.TryGetValue(element, out var info)) return;
        lock (Gate)
        {
            History[_next] = new(Stopwatch.GetTimestamp(), info, kind, x, y, oldX, oldY);
            _next = (_next + 1) % Capacity;
            _count = Math.Min(Capacity, _count + 1);
        }
    }
    /// <summary>在 UI 异常边界同步捕获值，后台写盘；最多每 30 秒一次、每进程六次。</summary>
    internal static void Capture(Exception exception)
    {
        try
        {
            long now = Stopwatch.GetTimestamp();
            if (_root is null || _stopping || _reports >= 6 || (_reports > 0 && Stopwatch.GetElapsedTime(_lastReport, now).TotalSeconds < 30)) return;
            _lastReport = now;
            _reports++;
            var (entries, tabs) = Snapshot();
            var text = Header(now);
            text.AppendLine(exception.ToString());
            AppendTabs(text, tabs, now);
            var paths = new Dictionary<ElementInfo, string>();
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 25;
            foreach (var entry in entries)
            {
                AppendEntry(text, entry, now);
                if (entry.Element is { } info)
                {
                    if (!paths.TryGetValue(info, out var path) && Stopwatch.GetTimestamp() < deadline)
                    {
                        try { path = info.Target.TryGetTarget(out var element) ? GetPath(element) : ""; }
                        catch (Exception) { path = ""; }
                        paths.Add(info, path);
                    }
                    if (path?.Length > 0) text.Append(" Path=").Append(path);
                }
                text.AppendLine();
            }
            text.AppendLine("Visible tree: Type#x:Name actual / desired / Width,Height / Min,Max / Margin");
            try
            {
                if (_root() is { } root)
                {
                    int visited = 0;
                    DumpTree(root, text, 0, ref visited, deadline);
                    if (visited >= MaxNodes || Stopwatch.GetTimestamp() >= deadline) text.AppendLine("[tree truncated: capture limit]");
                }
            }
            catch (Exception error) { text.AppendLine("[tree unavailable: " + error.GetType().Name + "]"); }
            QueueReport(text, "exception");
        }
        catch (Exception error) { SafeLog("UI layout diagnostic capture failed: " + error.GetType().Name); }
    }

    private static (Entry[] Entries, TabEvent[] Tabs) Snapshot()
    {
        lock (Gate)
        {
            var entries = new Entry[_count];
            for (int i = 0; i < entries.Length; i++) entries[i] = History[(_next - _count + i + Capacity) % Capacity];
            var tabs = new TabEvent[_tabCount];
            for (int i = 0; i < tabs.Length; i++) tabs[i] = Tabs[(_nextTab - _tabCount + i + TabCapacity) % TabCapacity];
            return (entries, tabs);
        }
    }

    private static StringBuilder Header(long now) => new StringBuilder(32768).AppendLine(
        $"Time={DateTimeOffset.Now:O} Process={Environment.ProcessId} UIThread={_uiThreadId} Context={_context} Timestamp={now}");

    private static void AppendTabs(StringBuilder text, TabEvent[] tabs, long now)
    {
        text.AppendLine("Recent tab transitions (window/client size in DIP):");
        foreach (var tab in tabs)
            text.AppendLine($"{-Stopwatch.GetElapsedTime(tab.Time, now).TotalMilliseconds:F2}ms {tab.Page} {tab.Phase} {tab.Previous} -> {tab.Current}; " +
                $"window={tab.WindowSize.Width:F3}x{tab.WindowSize.Height:F3} scale={tab.Scale:F3} pane={(tab.PaneMode is null ? "unknown" : tab.PaneOpen ? "open" : "closed")} {tab.PaneMode}");
        text.AppendLine("Recent layout events (old -> new / measure and arrange constraints):");
    }

    private static void AppendEntry(StringBuilder text, Entry entry, long now)
    {
        var info = entry.Element;
        text.Append($"{-Stopwatch.GetElapsedTime(entry.Time, now).TotalMilliseconds:F2}ms {entry.Kind} {info?.Type}#{info?.Name} " +
            $"{entry.OldX:F3}x{entry.OldY:F3} -> {entry.X:F3}x{entry.Y:F3}");
    }

    private static void QueueReport(StringBuilder text, string kind)
    {
        string detail = text.ToString(0, Math.Min(text.Length, MaxCharacters));
        string path = Path.Combine(_directory, $"Layout-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}-{kind}.log");
        lock (Gate)
        {
            if (!_stopping) _write = WriteAfterAsync(_write, path, detail);
        }
    }

    private static void CaptureStall(string reason, long now, long queued, long lastDispatch, long lastFrame)
    {
        var (entries, tabs) = Snapshot();
        var text = Header(now);
        text.AppendLine($"Watchdog={reason} QueuedDispatcher={queued} LastDispatched={lastDispatch} LastXamlFrame={lastFrame}");
        AppendTabs(text, tabs, now);
        foreach (var entry in entries)
        {
            AppendEntry(text, entry, now);
            text.AppendLine();
        }
        QueueReport(text, "hang");
    }

    private sealed class LayoutWatchdog
    {
        private readonly DispatcherQueue _dispatcher;
        private readonly DispatcherQueueHandler _heartbeat;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private long _lastTransition;
        private long _queuedDispatcher;
        private long _dispatched;
        private long _frameRequested;
        private long _rendered;
        private int _reported;

        internal LayoutWatchdog(DispatcherQueue dispatcher)
        {
            _dispatcher = dispatcher;
            _heartbeat = OnDispatched;
            _loop = Task.Run(WatchAsync);
        }

        internal void WatchTransition(long now)
        {
            if (_stop.IsCancellationRequested || Volatile.Read(ref _reported) != 0) return;
            Volatile.Write(ref _lastTransition, now);
            if (Volatile.Read(ref _frameRequested) != 0) return;
            Volatile.Write(ref _frameRequested, now);
            CompositionTarget.Rendered += OnRendered;
        }

        private void OnRendered(object? sender, object args)
        {
            Volatile.Write(ref _rendered, Stopwatch.GetTimestamp());
            EndFrameProbe();
        }

        private void EndFrameProbe()
        {
            if (Interlocked.Exchange(ref _frameRequested, 0) != 0)
                CompositionTarget.Rendered -= OnRendered;
        }

        private void OnDispatched()
        {
            Volatile.Write(ref _dispatched, Stopwatch.GetTimestamp());
            Volatile.Write(ref _queuedDispatcher, 0);
            if (_stop.IsCancellationRequested ||
                _root?.Invoke() is FrameworkElement { XamlRoot.IsHostVisible: false })
                EndFrameProbe();
        }

        private async Task WatchAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                {
                    long now = Stopwatch.GetTimestamp();
                    long lastTransition = Volatile.Read(ref _lastTransition);
                    if (lastTransition == 0 || Stopwatch.GetElapsedTime(lastTransition, now).TotalSeconds > 15) continue;

                    long queued = Volatile.Read(ref _queuedDispatcher);
                    long frame = Volatile.Read(ref _frameRequested);
                    long dispatched = Volatile.Read(ref _dispatched);
                    string? reason = queued != 0 && Stopwatch.GetElapsedTime(queued, now).TotalSeconds >= 5
                        ? "DispatcherUnresponsive"
                        : frame != 0 && dispatched > frame && Stopwatch.GetElapsedTime(dispatched, now).TotalSeconds < 2 &&
                            Stopwatch.GetElapsedTime(frame, now).TotalSeconds >= 5 ? "NoXamlFrameAfterDispatcher" : null;
                    if (reason is not null)
                    {
                        Volatile.Write(ref _reported, 1);
                        CaptureStall(reason, now, queued, dispatched, Volatile.Read(ref _rendered));
                        return;
                    }
                    if (queued == 0)
                    {
                        Volatile.Write(ref _queuedDispatcher, now);
                        if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, _heartbeat)) return;
                    }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception error) { SafeLog("UI layout watchdog failed: " + error.GetType().Name); }
        }

        internal async Task StopAsync()
        {
            _stop.Cancel();
            if (_dispatcher.HasThreadAccess) EndFrameProbe();
            else _dispatcher.TryEnqueue(EndFrameProbe);
            await _loop.ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    private static string GetPath(DependencyObject node)
    {
        var path = new StringBuilder(256);
        for (int depth = 0; node is not null && depth < 24; depth++, node = VisualTreeHelper.GetParent(node))
        {
            string name = node is FrameworkElement element ? element.Name : "";
            if (depth > 0) path.Insert(0, '/');
            path.Insert(0, node.GetType().Name + (name.Length > 0 ? "#" + name : ""));
        }
        return path.ToString();
    }
    private static void DumpTree(DependencyObject node, StringBuilder text, int depth, ref int visited, long deadline)
    {
        if (depth > 24 || visited++ >= MaxNodes || text.Length >= MaxCharacters || Stopwatch.GetTimestamp() >= deadline) return;
        if (node is FrameworkElement element)
        {
            if (element.Visibility == Visibility.Collapsed) return;
            text.Append(' ', depth * 2).AppendLine($"{element.GetType().Name}#{element.Name} actual={element.ActualWidth:F3}x{element.ActualHeight:F3} desired={element.DesiredSize} size={element.Width},{element.Height} min={element.MinWidth},{element.MinHeight} max={element.MaxWidth},{element.MaxHeight} margin={element.Margin}");
        }
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count && visited < MaxNodes; i++) DumpTree(VisualTreeHelper.GetChild(node, i), text, depth + 1, ref visited, deadline);
    }
    /// <summary>退出时拒绝迟到记录，并等待已经捕获的日志完成落盘。</summary>
    internal static async Task StopAsync()
    {
        Task write;
        LayoutWatchdog? watchdog;
        lock (Gate)
        {
            _stopping = true;
            watchdog = _watchdog;
            _watchdog = null;
            write = _write;
        }
        if (watchdog is not null) await watchdog.StopAsync().ConfigureAwait(false);
        await write.ConfigureAwait(false);
    }
    private static async Task WriteAfterAsync(Task previous, string path, string detail)
    {
        await previous.ConfigureAwait(false);
        await WriteAsync(path, detail).ConfigureAwait(false);
    }
    private static async Task WriteAsync(string path, string detail)
    {
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, detail.ReplaceLineEndings("\r\n"), new UTF8Encoding(false));
                string[] files = Directory.GetFiles(Path.GetDirectoryName(path)!, "Layout-*.log");
                Array.Sort(files, StringComparer.Ordinal);
                for (int i = 0; i < files.Length - 20; i++)
                {
                    try { File.Delete(files[i]); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }).ConfigureAwait(false);
            SafeLog("UI layout diagnostic saved: " + path);
        }
        catch (Exception error) { SafeLog("UI layout diagnostic write failed: " + error.GetType().Name); }
    }
    private static void SafeLog(string message)
    {
        try { _log?.Invoke(message); } catch { }
    }
}

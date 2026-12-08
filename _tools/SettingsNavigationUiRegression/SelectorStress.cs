using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

internal static class SelectorStress
{
    // An XAML frame and a low-priority UI callback must both advance after each batch.
    internal static async Task ObserveFrameAsync(FrameworkElement root, Action layoutWork)
    {
        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRendered(object? sender, object args) => frame.TrySetResult();
        CompositionTarget.Rendered += OnRendered;
        try
        {
            layoutWork();
            if (!root.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => heartbeat.TrySetResult()))
                throw new InvalidOperationException("UI dispatcher was closed during layout validation.");
            await Task.WhenAll(frame.Task, heartbeat.Task).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { CompositionTarget.Rendered -= OnRendered; }
    }

    internal static async Task<double> PreferFractionalDisplayAsync(Window window, FrameworkElement root)
    {
        double scale = root.XamlRoot.RasterizationScale;
        var position = window.AppWindow.Position;
        window.AppWindow.ResizeClient(new(420, 300));
        var displays = DisplayArea.FindAll();
        var workAreas = new Windows.Graphics.RectInt32[displays.Count];
        for (int index = 0; index < workAreas.Length; index++) workAreas[index] = displays[index].WorkArea;
        Array.Sort(workAreas, static (first, second) => second.Height.CompareTo(first.Height));
        foreach (var area in workAreas)
        {
            window.AppWindow.Move(new(area.X + 16, area.Y + 16));
            await Task.Delay(200);
            scale = root.XamlRoot.RasterizationScale;
            if (scale != Math.Round(scale)) return scale;
        }
        window.AppWindow.Move(position);
        return scale;
    }

    internal static void Resize(Window window, FrameworkElement root, double width, double height)
    {
        double scale = root.XamlRoot.RasterizationScale;
        window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
    }
}

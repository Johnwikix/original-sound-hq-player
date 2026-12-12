using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System.Diagnostics.CodeAnalysis;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class RegressionApp
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicFields, typeof(FolderTreeAnimations))]
    private async Task CheckStartupMotionAsync(BrowseHost frame)
    {
        App.MainWindow = _window;
        var window = _window.AppWindow;
        window.TitleBar.ExtendsContentIntoTitleBar = true;
        ((OverlappedPresenter)window.Presenter).SetBorderAndTitleBar(true, false);
        var input = InputNonClientPointerSource.GetForWindowId(window.Id);
        var shell = new MainPage();
        frame.Content = shell;
        await Wait(() => shell.IsLoaded && shell.HomeLoaded && shell.HasCaption(input));
        Check(shell.Attempts is ["Folders", "Home"] && shell.IsMenuVisible,
            "Failed default page falls back to Home with visible navigation and a native caption rectangle");

        int width = shell.CaptionWidth;
        window.Resize(new(window.Size.Width - 120, window.Size.Height));
        await Wait(() => shell.CaptionWidth < width && shell.HasCaption(input));
        Check(shell.HasCaption(input), "Native caption rectangle follows the resized title bar after navigation failure");
        frame.Content = new Grid();
        await Wait(() => !shell.IsLoaded);
        frame.Content = shell;
        await Wait(() => shell.IsLoaded && shell.HasCaption(input));
        Check(shell.Attempts.Count == 2, "Reload reconnects the title bar without repeating startup navigation");

        var failingShell = new MainPage { FailHome = true };
        frame.Content = failingShell;
        await Wait(() => failingShell.Attempts.Count == 2 && failingShell.HasCaption(input));
        Check(failingShell.IsMenuVisible, "Navigation and caption remain available even when Home also fails");

        var compositor = ElementCompositionPreview.GetElementVisual(failingShell).Compositor;
        using var animations = new FolderTreeAnimations(compositor);
        var entrance = ReadField<CompositionAnimationGroup>(animations, "_show");
        Check(HasRowTiming(entrance, 167, 30) && HasRowTiming(animations.Exit, 50, 0),
            "Native opacity and scale keyframes use fixed entrance and exit timing");
        Check(animations.Enter(failingShell) == TimeSpan.FromMilliseconds(197)
            && FolderTreeAnimations.ExitDuration == TimeSpan.FromMilliseconds(50),
            "Row cleanup uses the same timing as the running animation group");
    }
}

namespace WinUIMusicPlayer.View
{
    // 这里替换导航目的地和播放器；窗口、拖动区域、布局事件及启动回退使用生产实现。
    public sealed partial class MainPage : Page
    {
        private readonly Grid AppTitleBar = new() { Height = 40, VerticalAlignment = VerticalAlignment.Top };
        private readonly NavigationView NavigationViewControl = new() { Visibility = Visibility.Collapsed };
        private readonly ListViewCentering _queueCentering = new(new ListView());
        private readonly BrowseHost _frame = new() { CreatePage = type => type == typeof(FolderBrowsePage) ? new FolderBrowsePage() : new Page() };
        private ShellState ViewModel { get; } = new();

        internal List<string> Attempts { get; } = [];
        internal bool FailHome { get; init; }
        internal bool HomeLoaded => _frame.Content is Page { IsLoaded: true };
        internal bool IsMenuVisible => NavigationViewControl.Visibility == Visibility.Visible;
        internal int CaptionWidth => (int)(AppTitleBar.ActualWidth * XamlRoot.RasterizationScale);

        public MainPage()
        {
            Content = new Grid { Children = { NavigationViewControl, _frame, AppTitleBar } };
            Loaded += MainPage_Loaded;
            Unloaded += MainPage_Unloaded;
        }

        internal bool HasCaption(InputNonClientPointerSource input) =>
            XamlRoot is not null && CaptionWidth > 0 && input.GetRegionRects(NonClientRegionKind.Caption)
                .Any(rect => rect.X == 0 && rect.Y == 0 && rect.Width == CaptionWidth
                    && rect.Height == (int)(AppTitleBar.ActualHeight * XamlRoot.RasterizationScale));

        private void NavigateToStartupEntry(string entry)
        {
            Attempts.Add(entry);
            if (entry == "Home" && !FailHome)
            {
                _frame.Navigate(typeof(Page));
                return;
            }

            // 缺少 FolderViewModel 时，真实目录页构造失败，同步抛出异常。
            var services = App.Services;
            using var empty = new ServiceCollection().BuildServiceProvider();
            try
            {
                App.Services = empty;
                if (!_frame.Navigate(typeof(FolderBrowsePage)))
                    throw new InvalidOperationException("Folder navigation failed");
            }
            finally { App.Services = services; }
        }

        private sealed class ShellState
        {
            public ShellState AppViewModel => this;
            public string DefaultEntryComboBoxTag => "Folders";
            public void UpdateMaximizeState() { }
            public void SyncFullScreenStateFromWindow() { }
        }
    }
}

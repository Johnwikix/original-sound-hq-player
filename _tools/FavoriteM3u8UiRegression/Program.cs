using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Controls;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(parameters =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
    }
}

public sealed partial class App : Application
{
    public static Window MainWindow { get; private set; } = null!;
    public static IServiceProvider Services { get; private set; } = null!;
    private static readonly string ResultPath = Path.Combine(AppContext.BaseDirectory, "favorite-ui.txt");

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            File.AppendAllText(ResultPath, "UNHANDLED " + args.Exception);
            Environment.Exit(1);
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        File.WriteAllText(ResultPath, "");
        try
        {
            var lifecycle = new AppLifecycle();
            lifecycle.TransitionTo(AppPhase.Initializing);
            lifecycle.TransitionTo(AppPhase.Ready);
            using var services = new ServiceCollection()
                .AddSingleton(lifecycle)
                .AddSingleton<ApplicationTasks>()
                .AddSingleton<MusicDatabaseService>()
                .AddSingleton<DspSettingsViewModel>()
                .AddSingleton<EditorSessions>()
                .AddSingleton<NotificationService>()
                .AddSingleton<AppViewModel>()
                .AddSingleton<FavoriteM3u8TransferViewModel>()
                .AddSingleton<ILogger<FavoriteM3u8TransferViewModel>>(NullLogger<FavoriteM3u8TransferViewModel>.Instance)
                .BuildServiceProvider();
            Services = services;
            var page = new PlaybackShell();
            MainWindow = new Window { Content = page, Title = "Favorite M3U8 UI regression" };
            MainWindow.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1050, 550));
            MainWindow.Activate();
            await WaitUntil(() => page.ActualWidth > 900);
            await RunAsync(page, services.GetRequiredService<MusicDatabaseService>(), lifecycle);
        }
        catch (Exception ex)
        {
            File.AppendAllText(ResultPath, "FAIL " + ex);
            Environment.ExitCode = 1;
        }
        finally
        {
            MainWindow?.Close();
            Exit();
        }
    }

    private static async Task RunAsync(PlaybackShell page, MusicDatabaseService db, AppLifecycle lifecycle)
    {
        var toolbar = page.MainToolbar;
        var button = (Button)toolbar.FindName("MoreButton");
        var menu = (MenuFlyout)button.Flyout;
        var import = (MenuFlyoutItem)menu.Items[0];
        var export = (MenuFlyoutItem)menu.Items[1];
        var output = (MenuFlyoutSubItem)menu.Items[^1];
        var app = toolbar.ViewModel.AppViewModel;
        var refreshDevices = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.RefreshOutputDevices = () => refreshDevices.Task;
        Check(MenuPartsAreInOrder(menu), "favorites precede playback actions and the output submenu follows the bottom separator");
        string moreActions = ToolUtils.GetString("PlaybackMoreActions");
        Check(!string.IsNullOrWhiteSpace(moreActions) && moreActions != "PlaybackMoreActions" && AutomationProperties.GetName(button) == moreActions &&
            Equals(ToolTipService.GetToolTip(button), moreActions), "more menu tooltip and accessible name use the same localized text");

        await OpenMenuAsync(menu, button);
        await WaitUntil(() => db.FavoriteCountReads == 1);
        Check(import.IsEnabled && !export.IsEnabled, "the home-page menu enables import and disables export for empty favorites");
        Check(output.Text == ToolUtils.GetString("OutputDeviceLabel") && !output.IsEnabled && output.Items.Count == 0,
            "the localized output submenu is disabled while its first enumeration is pending");
        var system = new BassOutputDevice { Tag = "Default device [WASAPI Shared]" };
        var endpoint = new BassOutputDevice { Tag = "USB speakers [WASAPI Shared]" };
        var missing = new BassOutputDevice { Tag = "Disconnected speakers", IsAvailable = false };
        app.BassOutputDevices.Add(system);
        app.BassOutputDevices.Add(endpoint);
        app.BassOutputDevices.Add(missing);
        app.SelectedDevice = endpoint;
        refreshDevices.SetResult();
        await WaitUntil(() => output.IsEnabled);
        var rows = output.Items.Cast<RadioMenuFlyoutItem>().ToArray();
        Check(rows.Length == 3 && rows[1].IsChecked && rows[1].Text == endpoint.Tag &&
            rows.Count(item => item.IsChecked) == 1 && !rows[2].IsEnabled,
            "asynchronous enumeration fills the open menu, checks the selection and disables disconnected outputs");
        await CloseMenuAsync(menu);

        db.FavoriteCount = 5;
        page.ShowSettings();
        await OpenMenuAsync(menu, button);
        await WaitUntil(() => export.IsEnabled);
        Check(ReferenceEquals(output.Items[1], rows[1]), "reopening with the same devices preserves the radio items");
        Check(export.Text == ToolUtils.GetString("FavoriteM3u8ExportMenu") &&
            import.Text == ToolUtils.GetString("FavoriteM3u8ImportMenu"), "page switches keep the same menu with favorite-specific labels and a fresh full-library count");
        await CloseMenuAsync(menu);

        MainWindow.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(440, 690));
        await WaitUntil(() => page.ActualWidth < 500);
        page.ShowPlayingDetail();
        var detail = page.DetailToolbar;
        var detailButton = (Button)detail.FindName("MoreButton");
        var detailMenu = (MenuFlyout)detailButton.Flyout;
        app.SelectedDevice = system;
        await OpenMenuAsync(detailMenu, detailButton);
        await WaitUntil(() => db.FavoriteCountReads == 3);
        Check(ReferenceEquals(toolbar.FavoriteTransfer, detail.FavoriteTransfer) && detailButton.ActualWidth > 0 &&
            MenuPartsAreInOrder(detailMenu) && detailMenu.Items[1].IsEnabled,
            "the narrow playing-detail toolbar shares the same actions and state");
        var detailRows = ((MenuFlyoutSubItem)detailMenu.Items[^1]).Items.Cast<RadioMenuFlyoutItem>().ToArray();
        Check(detailRows[0].IsChecked && detailRows.Count(item => item.IsChecked) == 1 &&
            detailRows[0].GroupName != rows[0].GroupName && rows[1].IsChecked,
            "playing detail reads the shared selection and uses an independent radio group");
        await CloseMenuAsync(detailMenu);

        var native = new FavoriteM3u8Dialogs(page.XamlRoot);
        var emptyPreview = new FavoriteM3u8ImportPreview(@"C:\fixture\empty-target.m3u8",
            [new("Unavailable", @"C:\fixture\absent.flac", FavoriteM3u8ItemStatus.Unmatched)], []);
        var emptyReview = FavoriteM3u8ReviewViewModel.ForImport(emptyPreview,
            (_, _) => Task.FromResult(emptyPreview), NullLogger.Instance);
        var unavailable = native.ReviewAsync(emptyReview, CancellationToken.None);
        await WaitUntil(() => Find<Button>(page, "PrimaryButton") is { IsLoaded: true });
        Check(!Find<Button>(page, "PrimaryButton")!.IsEnabled && Find<Button>(page, "CloseButton")!.IsEnabled,
            "preview with no library matches disables merge and keeps cancel available");
        Invoke(Find<Button>(page, "CloseButton")!);
        Check(!await unavailable, "empty preview closes without a confirmation");

        var dialogs = new FixtureDialogs(native);
        var vm = toolbar.FavoriteTransfer;
        var inflight = vm.ImportAsync(dialogs);
        await WaitUntil(() => Find<Button>(page, "CloseButton") is { IsLoaded: true });
        var blocked = vm.ImportAsync(dialogs);
        Check(blocked.IsCompleted && !vm.CanImport && !import.IsEnabled && !detailMenu.Items[0].IsEnabled &&
            db.ApplyCalls == 0, "a real preview disables both toolbar instances and prevents reentry");
        Invoke(Find<Button>(page, "CloseButton")!);
        await inflight;
        Check(db.ApplyCalls == 0 && !vm.IsNoticeOpen && vm.CanImport, "canceling real preview leaves favorites and notices unchanged");

        var saving = vm.ImportAsync(dialogs);
        await WaitUntil(() => Find<Button>(page, "PrimaryButton") is { IsLoaded: true });
        var primary = Find<Button>(page, "PrimaryButton")!;
        Check(primary.IsEnabled && Equals(primary.Content, string.Format(ToolUtils.GetString("FavoriteM3u8MergeCount"), 1)),
            "real preview primary button reflects the validated count");
        var issues = Find<Expander>(page, "IssuesExpander")!;
        issues.IsExpanded = true;
        await WaitUntil(() => Find<Button>(page, "MapDirectoryButton") is { IsEnabled: true });
        Invoke(Find<Button>(page, "MapDirectoryButton")!);
        await WaitUntil(() => Equals(primary.Content, string.Format(ToolUtils.GetString("FavoriteM3u8MergeCount"), 2)));
        var mapping = Find<ComboBox>(page, "MappingSourceComboBox")!;
        mapping.SelectedItem = @"F:\archive";
        Invoke(Find<Button>(page, "MapDirectoryButton")!);
        await WaitUntil(() => Equals(primary.Content, string.Format(ToolUtils.GetString("FavoriteM3u8MergeCount"), 3)));
        Check(db.LastMappingCount == 2, "the second directory mapping keeps the first and updates the real merge count");
        Invoke(primary);
        await saving;
        page.ShowSettings();
        var notice = (InfoBar)page.Notice.FindName("Notice");
        Check(db.ApplyCalls == 1 && notice.IsOpen && notice.Title == ToolUtils.GetString("FavoriteM3u8ImportDone"),
            "the mapped import applies once and the shell notice survives leaving the playing-detail layout");

        string expectedCounts = string.Format(ToolUtils.GetString("FavoriteM3u8ImportResultCounts"), 2, 1, 2, 0);
        Check(vm.HasNoticeDetails && notice.Severity == InfoBarSeverity.Warning && notice.Message.StartsWith(expectedCounts),
            "the shell notice counts both preview issues and a rejected confirmation");

        var details = vm.ShowResultDetailsAsync(dialogs);
        await WaitUntil(() => Find<Button>(page, "CloseButton") is { IsLoaded: true });
        string versionChanged = ToolUtils.GetString("FavoriteM3u8ReviewVersionChanged");
        Check(versionChanged != "FavoriteM3u8ReviewVersionChanged" && dialogs.LastDetails is { Issues.Count: 2 } review &&
            review.Issues[0].Path == "https://fixture.invalid/unverified" &&
            review.Issues[1] is { Path: @"C:\music\new.flac" } rejected && rejected.Reason == versionChanged,
            "result details contain both paths and the localized confirmation rejection reason");
        notice.IsOpen = false;
        await WaitUntil(() => !vm.IsNoticeOpen && !vm.HasNoticeDetails);
        Check(dialogs.LastDetails?.Issues.Count == 2, "an already open details dialog owns its snapshot");
        Invoke(Find<Button>(page, "CloseButton")!);
        await details;
        vm.IsNoticeOpen = true;
        await WaitUntil(() => notice.IsOpen);
        Check(!vm.HasNoticeDetails && !vm.CanShowDetails, "reopening the same result cannot restore released details");
        notice.IsOpen = false;
        await vm.RefreshMenuAsync();
        var exporting = vm.ExportAsync(dialogs);
        await WaitUntil(() => Find<Button>(page, "PrimaryButton") is { IsLoaded: true });
        Check(Find<Expander>(page, "IssuesExpander")?.IsExpanded == true && db.SaveCalls == 0,
            "export review exposes skipped tracks before the save picker opens");
        Invoke(Find<Button>(page, "PrimaryButton")!);
        await exporting;
        Check(db.SaveCalls == 1 && App.Services.GetRequiredService<NotificationService>().CompletedExports == 1 && !notice.IsOpen,
            "successful export calls the notification gateway once and opens no shell notice");

        db.FailSave = true;
        var failedExport = vm.ExportAsync(dialogs);
        await WaitUntil(() => Find<Button>(page, "PrimaryButton") is { IsLoaded: true });
        Invoke(Find<Button>(page, "PrimaryButton")!);
        await failedExport;
        Check(notice.IsOpen && notice.Severity == InfoBarSeverity.Error &&
            App.Services.GetRequiredService<NotificationService>().CompletedExports == 1,
            "save failure stays visible in the shell without a success notification");
        notice.IsOpen = false;

        await OpenMenuAsync(menu, button);
        await WaitUntil(() => import.IsLoaded && import.IsEnabled);
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(import).GetPattern(PatternInterface.Invoke)).Invoke();
        await WaitUntil(() => !vm.CanImport);
        Check(!detail.FavoriteTransfer.CanImport && db.ApplyCalls == 1,
            "the actual shell menu click enters the shared transfer flow from Settings");
        await Task.Delay(250);
        Check(!vm.CanImport && !notice.IsOpen, "the file picker is pending without a window-owner error");
        lifecycle.TryBeginExit(out _);
        try { await App.Services.GetRequiredService<ApplicationTasks>().DrainAsync(); }
        catch (OperationCanceledException) { }
        Check(db.ApplyCalls == 1 && !notice.IsOpen,
            "stopping cancels the pending native picker without a late message or write");
    }

    private static bool MenuPartsAreInOrder(MenuFlyout menu) =>
        menu.Items[0].Name == "ImportFavoritesItem" && menu.Items[1].Name == "ExportFavoritesItem" &&
        menu.Items[2] is MenuFlyoutSeparator && menu.Items[3].Name == "EqualizerItem" &&
        menu.Items[^2] is MenuFlyoutSeparator && menu.Items[^1].Name == "OutputDeviceOptions";

    private static T? Find<T>(Page page, string name) where T : FrameworkElement =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
            .Select(popup => Find<T>(popup.Child, name)).FirstOrDefault(element => element is not null);

    private static T? Find<T>(DependencyObject? tree, string name) where T : FrameworkElement
    {
        if (tree is null) return null;
        if (tree is T element && element.Name == name) return element;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(tree); i++)
            if (Find<T>(VisualTreeHelper.GetChild(tree, i), name) is { } found) return found;
        return null;
    }

    private static async Task OpenMenuAsync(MenuFlyout menu, Button button)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOpened(object? sender, object args) => opened.TrySetResult();
        menu.Opened += OnOpened;
        try
        {
            menu.ShowAt(button);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { menu.Opened -= OnOpened; }
    }

    private static async Task CloseMenuAsync(MenuFlyout menu)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed(object? sender, object args) => closed.TrySetResult();
        menu.Closed += OnClosed;
        try
        {
            menu.Hide();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { menu.Closed -= OnClosed; }
        await Task.Delay(300);
    }

    private static void Invoke(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static async Task WaitUntil(Func<bool> condition)
    {
        long end = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < end) await Task.Delay(20);
        if (!condition()) throw new InvalidOperationException("Timed out waiting for a WinUI control.");
    }

    private static void Check(bool value, string description)
    {
        if (!value) throw new InvalidOperationException(description);
        File.AppendAllText(ResultPath, "PASS " + description + Environment.NewLine);
    }

    private sealed partial class PlaybackShell : Page
    {
        private readonly Frame _content = new();
        private readonly Border _playbackBar = new() { HorizontalAlignment = HorizontalAlignment.Right };

        internal readonly PlaybackMoreButton MainToolbar = new();
        internal readonly PlaybackMoreButton DetailToolbar = new();
        internal readonly FavoriteM3u8Notice Notice = new() { VerticalAlignment = VerticalAlignment.Top };

        internal PlaybackShell()
        {
            var shell = new Grid();
            shell.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            shell.RowDefinitions.Add(new() { Height = GridLength.Auto });
            shell.Children.Add(_content);
            shell.Children.Add(Notice);
            Grid.SetRow(_playbackBar, 1);
            shell.Children.Add(_playbackBar);
            _content.Content = new Page { Content = new TextBlock { Text = "Home" } };
            _playbackBar.Child = MainToolbar;
            Content = shell;
        }

        internal void ShowSettings()
        {
            _content.Content = new Page { Content = new TextBlock { Text = "Settings" } };
            _playbackBar.Child = MainToolbar;
        }

        internal void ShowPlayingDetail()
        {
            _content.Content = new Page { Content = new TextBlock { Text = "Playing detail" } };
            _playbackBar.Child = DetailToolbar;
        }
    }

    private sealed class FixtureDialogs(FavoriteM3u8Dialogs native) : IFavoriteM3u8Dialogs
    {
        public Task<string?> PickImportFileAsync(CancellationToken token) => Task.FromResult<string?>(@"C:\fixture\favorites.m3u8");
        public Task<string?> PickExportFileAsync(CancellationToken token) => Task.FromResult<string?>(@"C:\fixture\output.m3u8");
        public Task<bool> ReviewAsync(FavoriteM3u8ReviewViewModel review, CancellationToken token) =>
            native.ReviewAsync(review, _ => Task.FromResult<string?>(@"E:\new"), token);
        public FavoriteM3u8ReviewViewModel? LastDetails { get; private set; }
        public Task ShowDetailsAsync(FavoriteM3u8ReviewViewModel review, CancellationToken token)
        {
            LastDetails = review;
            return native.ShowDetailsAsync(review, token);
        }
    }
}

using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.SubView.Settings;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class RegressionApp
{
    private async Task<bool> TryRunCombinedAsync()
    {
        bool show = Environment.GetEnvironmentVariable("FEINIU_UI_SHOW_COMBINED") == "1";
        if (!show && Environment.GetEnvironmentVariable("FEINIU_UI_COMBINED") != "1")
            return false;

        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Style/SettingsStyle.xaml") });
        var strings = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "CombinedResources.resw"));
        ToolUtils.CombinedStrings = strings.Root!.Elements("data")
            .Select(entry => (Key: (string)entry.Attribute("name")!, Value: (string)entry.Element("value")!))
            .Where(entry => entry.Key.StartsWith("FeiNiu", StringComparison.Ordinal)
                || entry.Key.StartsWith("LastFm", StringComparison.Ordinal)
                || entry.Key == "MusicSourcesFeiNiu")
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var sync = new FeiNiuSyncService();
        var viewModel = new FeiNiuSyncViewModel(sync, new MusicDatabaseService(), new WebDavLibraryService(),
            new(), new(), NullLogger<FeiNiuSyncViewModel>.Instance);
        using var services = new ServiceCollection()
            .AddSingleton(viewModel)
            .AddSingleton<LastFmSettingsViewModel>()
            .BuildServiceProvider();
        WinUIMusicPlayer.App.Services = services;

        var panel = new SyncSettingsControl();
        var host = new ContentControl
        {
            Content = panel,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var window = new Window { Content = host, Title = "Music Player Sync Settings Fixture" };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            window.AppWindow.Resize(new(780, 620));
            if (show)
                window.Activate();
            else
            {
                window.AppWindow.Move(new(-30000, -30000));
                window.AppWindow.Show(false);
            }
            await WaitForAsync(() => viewModel.CanManagePlaylists);

            var scroll = Find<ScrollViewer>(panel, "SettingsSyncScrollViewer");
            var feiNiuHeading = Find<TextBlock>(panel, "SettingsSyncFeiNiuHeading");
            var lastFmHeading = Find<TextBlock>(panel, "SettingsSyncLastFmHeading");
            var source = Find<ComboBox>(panel, "FeiNiuSyncSource");
            var lastFm = Find<ToggleSwitch>(panel, "LastFmEnabled");
            var feiNiuPosition = feiNiuHeading.TransformToVisual(scroll).TransformPoint(new(0, 0));
            var lastFmPosition = lastFmHeading.TransformToVisual(scroll).TransformPoint(new(0, 0));
            Check(feiNiuHeading.Text == ToolUtils.GetString("MusicSourcesFeiNiu") && lastFmHeading.Text == "Last.fm"
                && AutomationProperties.GetHeadingLevel(feiNiuHeading) == AutomationHeadingLevel.Level2
                && AutomationProperties.GetHeadingLevel(lastFmHeading) == AutomationHeadingLevel.Level2
                && feiNiuPosition.X == lastFmPosition.X && feiNiuPosition.Y < lastFmPosition.Y,
                "production service headings are correctly ordered, aligned, localized and accessible");
            Check(FindNearestScroll(source) == scroll && FindNearestScroll(lastFm) == scroll
                && scroll.ScrollableWidth < 1 && scroll.ScrollableHeight > 0,
                "both production services share one vertical scrolling surface in the narrow window");
            Check(source.Visibility == Visibility.Visible && source.SelectedIndex == 0 && viewModel.SelectedSource?.Name == "Fnos",
                "combined page shows the one FeiNiu connection and its selected name");
            if (show)
            {
                File.WriteAllLines(ResultPath, _results);
                await closed.Task;
                return true;
            }

            scroll.ChangeView(null, Math.Min(lastFmPosition.Y, scroll.ScrollableHeight), null, disableAnimation: true);
            await WaitForAsync(() => scroll.VerticalOffset > 0);
            double lastFmTop = lastFm.TransformToVisual(scroll).TransformPoint(new(0, 0)).Y;
            Check(lastFmTop >= 0 && lastFmTop + lastFm.ActualHeight <= scroll.ViewportHeight,
                "the vertical scroller brings the Last.fm controls fully into view");
            lastFm.IsOn = true;
            await WaitForAsync(() => services.GetRequiredService<LastFmSettingsViewModel>().Enabled);
            Check(lastFm.IsOn, "Last.fm settings still use their compiled view-model binding");
            var feiNiu = Descendants(panel).OfType<FeiNiuSyncSettingsControl>().Single();
            var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler onUnloaded = (_, _) => detached.TrySetResult();
            feiNiu.Unloaded += onUnloaded;
            try
            {
                host.Content = null;
                await detached.Task.WaitAsync(TimeSpan.FromSeconds(8));
            }
            finally
            {
                feiNiu.Unloaded -= onUnloaded;
            }
            host.Content = panel;
            await WaitForAsync(() => panel.IsLoaded && feiNiu.IsLoaded && viewModel.CanManagePlaylists);
            Check(Find<ToggleSwitch>(panel, "LastFmEnabled").IsOn && sync.SettingsWrites == 0,
                "reopening the combined page keeps Last.fm state and does not write FeiNiu settings");
            File.WriteAllLines(ResultPath, _results);
            return true;
        }
        finally
        {
            if (!closed.Task.IsCompleted)
                window.Close();
        }
    }

    private static ScrollViewer? FindNearestScroll(DependencyObject element)
    {
        for (DependencyObject? parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollViewer scroll)
                return scroll;
        }
        return null;
    }
}

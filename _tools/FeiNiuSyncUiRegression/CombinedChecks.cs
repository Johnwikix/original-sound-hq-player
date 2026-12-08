using System.Globalization;
using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.LastFm;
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
        LoadResources("CombinedResources.resw");
        var sync = new RemoteSyncService();
        var database = new MusicDatabaseService { Sources = [] };
        var sources = new WebDavLibraryService();
        var viewModel = new RemoteSyncViewModel(sync, database, sources,
            new LastFmService(), new(), new(), NullLogger<RemoteSyncViewModel>.Instance);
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
            await WaitForAsync(() => viewModel.CanEdit);
            await SettleAsync();
            var toggle = Find<ToggleSwitch>(panel, "RemoteSyncEnabled");
            var mode = Find<ComboBox>(panel, "RemoteSyncMode");
            var syncNow = Find<Button>(panel, "RemoteSyncNow");
            var pushNow = Find<Button>(panel, "RemoteSyncPushNow");
            var issues = Find<CommunityToolkit.WinUI.Controls.SettingsCard>(panel, "RemoteSyncIssues");
            Check(!toggle.IsEnabled && !toggle.IsOn && toggle.ActualHeight > 0 && !mode.IsEnabled && mode.SelectedIndex == 0 &&
                !syncNow.IsEnabled && !pushNow.IsEnabled && !issues.IsEnabled && issues.ActualHeight > 0
                && Find<ToggleSwitch>(panel, "LastFmEnabled").IsEnabled, "cold start without sources keeps media sync visible and Last.fm available");
            database.Sources = [new(1, "Fnos")];
            sources.NotifySourcesChanged();
            await WaitForAsync(() => viewModel.CanManagePlaylists && toggle.IsOn && issues.IsEnabled);
            await SettleAsync();
            Check(mode.IsEnabled && mode.SelectedIndex == 0 && Equals(syncNow.Content, ToolUtils.GetString("RemoteSyncPullNow")) &&
                pushNow.IsEnabled && sync.SettingsWrites == 0,
                "new source defaults to pull-only mode with push button enabled and writes no settings");

            var scroll = Find<ScrollViewer>(panel, "SettingsSyncScrollViewer");
            var remoteHeading = Find<TextBlock>(panel, "SettingsSyncRemoteHeading");
            var lastFmHeading = Find<TextBlock>(panel, "SettingsSyncLastFmHeading");
            var source = Find<ComboBox>(panel, "RemoteSyncSource");
            var lastFm = Find<ToggleSwitch>(panel, "LastFmEnabled");
            var remotePosition = remoteHeading.TransformToVisual(scroll).TransformPoint(new(0, 0));
            var lastFmPosition = lastFmHeading.TransformToVisual(scroll).TransformPoint(new(0, 0));
            Check(remoteHeading.Text == ToolUtils.GetString("RemoteSyncHeading") && lastFmHeading.Text == "Last.fm"
                && AutomationProperties.GetHeadingLevel(remoteHeading) == AutomationHeadingLevel.Level2
                && AutomationProperties.GetHeadingLevel(lastFmHeading) == AutomationHeadingLevel.Level2
                && remotePosition.X == lastFmPosition.X && remotePosition.Y < lastFmPosition.Y,
                "production service headings are correctly ordered, aligned, localized and accessible");
            Check(FindNearestScroll(source) == scroll && FindNearestScroll(lastFm) == scroll
                && scroll.ScrollableWidth < 1 && scroll.ScrollableHeight > 0,
                "both production services share one vertical scrolling surface in the narrow window");
            Check(source.Visibility == Visibility.Visible && source.SelectedIndex == 0 && SelectedLabel(source) == "Fnos · 飞牛音乐",
                "combined page shows the one FeiNiu connection and its selected name");
            if (show)
            {
                File.WriteAllLines(ResultPath, _results);
                await closed.Task;
                return true;
            }

            var lastSuccessUtc = DateTime.UtcNow;
            var cards = Descendants(panel).OfType<SettingsCard>().ToArray();
            var enableCard = cards.Single(card => ReferenceEquals(card.Content, toggle));
            var statusCard = cards.Single(card => card.Content is Button button &&
                AutomationProperties.GetAutomationId(button) == "RemoteSyncNow");
            database.Sources.Add(new(2, "Navidrome", Kind: RemoteSourceKind.Navidrome));
            sync.Statuses[2] = new(LastSuccessUtc: lastSuccessUtc, SourceId: 2);
            sources.NotifySourcesChanged();
            await WaitForAsync(() => viewModel.CanEdit && source.Items.Count == 2);
            source.SelectedIndex = 1;
            await SettleAsync();
            string lastSuccess = string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("RemoteSyncLastSuccess"),
                lastSuccessUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
            Check(viewModel.SelectedSource?.Kind == RemoteSourceKind.Navidrome &&
                Equals(enableCard.Description, ToolUtils.GetString("RemoteSyncEnabledHelp")) && Equals(statusCard.Description, lastSuccess) &&
                mode.SelectedIndex == 0 && Equals(syncNow.Content, ToolUtils.GetString("RemoteSyncPullNow")) &&
                enableCard.ActualHeight > 0 && statusCard.ActualHeight > 0,
                $"Chinese Navidrome settings show the enable description and last success ({enableCard.ActualHeight:F0}/{statusCard.ActualHeight:F0} DIP)");
            source.SelectedIndex = 0;
            await WaitForAsync(() => viewModel.SelectedSource?.Id == 1);

            sync.Issues = new[] { new RemoteSyncIssue(27, "Favorite", "Test track", CanRetry: true, SongId: 1) };
            sync.NotifyStatus(1);
            await WaitForAsync(() => viewModel.HasIssues && Equals(issues.Description, viewModel.IssuesSummary));
            scroll.ChangeView(null, issues.TransformToVisual(scroll).TransformPoint(new(0, 0)).Y, null, disableAnimation: true);
            await WaitForAsync(() => Descendants(panel).OfType<Button>().Any(b => b.Tag is RemoteSyncIssueRow));
            var issueButton = Find<Button>(panel, "RemoteSyncIssueAction");
            Check(issueButton.IsEnabled && issueButton.Visibility == Visibility.Visible && issueButton.Tag is RemoteSyncIssueRow { SourceId: 1 },
                "the pending items card shows its count and an actionable row for the current connection");
            sync.Issues = Array.Empty<RemoteSyncIssue>();
            sync.NotifyStatus(1);
            await WaitForAsync(() => !viewModel.HasIssues && Equals(issues.Description, ToolUtils.GetString("RemoteSyncIssuesEmpty")));
            scroll.ChangeView(null, Math.Min(lastFmPosition.Y, scroll.ScrollableHeight), null, disableAnimation: true);
            await WaitForAsync(() => scroll.VerticalOffset > 0);
            double lastFmTop = lastFm.TransformToVisual(scroll).TransformPoint(new(0, 0)).Y;
            Check(lastFmTop >= 0 && lastFmTop + lastFm.ActualHeight <= scroll.ViewportHeight,
                "the vertical scroller brings the Last.fm controls fully into view");
            lastFm.IsOn = true;
            await WaitForAsync(() => services.GetRequiredService<LastFmSettingsViewModel>().Enabled);
            Check(lastFm.IsOn, "Last.fm settings still use their compiled view-model binding");
            var remote = Descendants(panel).OfType<RemoteSyncSettingsControl>().Single();
            var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler onUnloaded = (_, _) => detached.TrySetResult();
            remote.Unloaded += onUnloaded;
            try
            {
                host.Content = null;
                await detached.Task.WaitAsync(TimeSpan.FromSeconds(8));
            }
            finally
            {
                remote.Unloaded -= onUnloaded;
            }
            host.Content = panel;
            await WaitForAsync(() => panel.IsLoaded && remote.IsLoaded && viewModel.CanManagePlaylists);
            Check(Find<ToggleSwitch>(panel, "LastFmEnabled").IsOn && sync.SettingsWrites == 0,
                "reopening the combined page keeps Last.fm state and does not write media server settings");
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

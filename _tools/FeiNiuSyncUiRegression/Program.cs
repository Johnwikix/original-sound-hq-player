using System.Globalization;
using System.Reflection;
using System.Xml.Linq;
using WinUIMusicPlayer.Extensions;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.SubView.Settings;
using WinUIMusicPlayer.ViewModel.Pages;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(initialization =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new RegressionApp();
        });
    }
}

internal sealed partial class RegressionApp : Application, IXamlMetadataProvider
{
    private readonly IXamlMetadataProvider _native = new Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider();
    private readonly IXamlMetadataProvider _local = (IXamlMetadataProvider)Activator.CreateInstance(Type.GetType(
        "FeiNiuSyncUiRegression.FeiNiuSyncUiRegression_XamlTypeInfo.XamlMetaDataProvider", throwOnError: true)!)!;
    public IXamlType GetXamlType(Type type) => _local.GetXamlType(type) ?? _native.GetXamlType(type);
    public IXamlType GetXamlType(string name) => _local.GetXamlType(name) ?? _native.GetXamlType(name);
    public XmlnsDefinition[] GetXmlnsDefinitions() => [];

    private readonly List<string> _results = [];
    private static readonly string ResultPath = Path.Combine(AppContext.BaseDirectory, "result.txt");
    private static readonly string LongName = string.Join(' ', Enumerable.Repeat("A very long FeiNiu playlist with words and 中文名称", 9));

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Window? window = null;
        try
        {
            Resources.MergedDictionaries.Add(new XamlControlsResources());
            if (await TryRunCombinedAsync()) return;
            LoadResources("EnglishResources.resw");
            Resources["SettingsCardSpacing"] = 4d;
            Resources["SettingsGridStyle"] = new Style(typeof(Grid));
            Resources["SettingsScrollViewerStyle"] = new Style(typeof(ScrollViewer));
            Resources["SettingsSectionHeaderTextBlockStyle"] = new Style(typeof(TextBlock));
            var sync = new RemoteSyncService();
            var db = new MusicDatabaseService();
            var sources = new WebDavLibraryService();
            var lastFm = new LastFmService();
            var viewModel = new RemoteSyncViewModel(sync, db, sources, lastFm, new(), new(), NullLogger<RemoteSyncViewModel>.Instance);
            using var services = new ServiceCollection().AddSingleton(viewModel).BuildServiceProvider();
            WinUIMusicPlayer.App.Services = services;
            var panel = new RemoteSyncSettingsControl();
            window = new Window { Content = panel };
            window.AppWindow.Resize(new(940, 740));
            window.AppWindow.Move(new(-30000, -30000));
            window.AppWindow.Show(false);
            await WaitForAsync(() => viewModel.CanManagePlaylists);
            await SettleAsync();
            var sourceBox = Find<ComboBox>(panel, "RemoteSyncSource");
            Observe(sourceBox.Visibility == Visibility.Visible && sourceBox.SelectedIndex == 0 && SelectedLabel(sourceBox) == "Fnos · FeiNiu Music",
                $"single connection selector is visible and selected ({sourceBox.Visibility}, {sourceBox.SelectedIndex})");

            sync.Playlists = new(new RemoteLocalPlaylist[] { new(1, "Short local", false), new(2, LongName, false) },
                new RemotePlaylistSummary[] { new("remote-1", "Short remote", false, true, true), new("remote-2", LongName, false, true, true) });
            sync.PlaylistWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Activate(panel, "OnManagePlaylists", null);
            await WaitForAsync(() => sync.ListReads == 1);
            Check(DialogHelper.Latest is null && sync.Writes == 0, "waiting for list data performs no write");
            sync.PlaylistWait.SetResult();
            sync.PlaylistWait = null;
            var dialog = await OpenedAsync();
            var local = Find<ComboBox>((DependencyObject)dialog.Content, "RemoteSyncLocalPlaylist");
            var remote = Find<ComboBox>((DependencyObject)dialog.Content, "RemoteSyncRemotePlaylist");
            Observe(local.SelectedIndex == 0 && remote.SelectedIndex == 0,
                $"manager defaults both selectors on initial layout ({local.SelectedIndex}, {remote.SelectedIndex})");
            double shortWidth = DialogWidth(dialog);
            local.SelectedIndex = 1;
            remote.SelectedIndex = 1;
            await SettleAsync();
            double longWidth = DialogWidth(dialog);
            Observe(Math.Abs(shortWidth - longWidth) < 1.1, $"dialog frame width stays fixed ({shortWidth:F0}, {longWidth:F0})");
            Check(sync.Writes == 0, "opening and selecting performs no write");
            await CloseAsync(panel, dialog);
            await WaitForAsync(() => !viewModel.CanEditPlaylist);

            var legacyDelete = new RemoteSyncIssueRow(1, new(19, "Delete", "Legacy playlist", CanKeepLocal: true),
                ToolUtils.GetString("RemoteSyncIssueDeleteApproval"), ToolUtils.GetString("RemoteSyncReviewIssue"));
            Activate(panel, "OnIssueAction", new Button { Tag = legacyDelete });
            var recovery = await OpenedAsync();
            var recoveryContent = (DependencyObject)recovery.Content;
            var recoveryActions = Descendants(recoveryContent).OfType<Button>().ToArray();
            var managePlaylists = recoveryActions.Single(button => Equals(button.Content, ToolUtils.GetString("RemoteSyncOtherPlaylists")));
            Check(Descendants(recoveryContent).OfType<TextBlock>().Any(text => text.Text == legacyDelete.Description) &&
                recoveryActions.Any(button => Equals(button.Content, ToolUtils.GetString("RemoteSyncKeepLocal"))) &&
                recoveryActions.All(button => !Equals(button.Content, ToolUtils.GetString("RemoteSyncRetryIssue"))),
                "a delete without current approval explains recovery and offers actionable choices");
            ((IInvokeProvider)new ButtonAutomationPeer(managePlaylists)).Invoke();
            await WaitForAsync(() => !ReferenceEquals(DialogHelper.Latest, recovery));
            var reauthorize = await OpenedAsync();
            Check(sync.Writes == 0 && Descendants((DependencyObject)reauthorize.Content).OfType<RemotePlaylistSettingsDialogContent>().Any(),
                "the recovery path opens the playlist manager for a fresh confirmation without writing");
            await CloseAsync(panel, reauthorize);
            await WaitForAsync(() => !viewModel.CanEditPlaylist);

            await ExerciseFixedCasesAsync(window, panel, viewModel, sync, db, sources);
            await ExerciseProtocolsAsync(window, panel, viewModel, sync, db, sources, lastFm);
            await ExerciseSyncModeAndPushAsync(window, panel, viewModel, sync, db, sources);
            await ExercisePullAndHeightAsync(window, panel, viewModel, sync);
            File.WriteAllText(ResultPath, string.Join(Environment.NewLine, _results) + Environment.NewLine);
            Environment.ExitCode = _results.Any(result => result.StartsWith("FAIL", StringComparison.Ordinal)) ? 1 : 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(ResultPath, string.Join(Environment.NewLine, _results) + Environment.NewLine + ex);
            Environment.ExitCode = 1;
        }
        finally
        {
            window?.Close();
            Exit();
        }
    }

    private async Task ExerciseFixedCasesAsync(Window window, RemoteSyncSettingsControl panel, RemoteSyncViewModel viewModel,
        RemoteSyncService sync, MusicDatabaseService db, WebDavLibraryService sources)
    {
        var firstLocal = new RemoteLocalPlaylist(1, "Short local", false);
        var secondLocal = new RemoteLocalPlaylist(2, LongName, false);
        var firstRemote = new RemotePlaylistSummary("remote-1", "Short remote", false, true, true);
        var secondRemote = new RemotePlaylistSummary("remote-2", LongName, false, true, true);
        sync.Playlists = new(new[] { firstLocal, secondLocal }, new[] { firstRemote, secondRemote });
        Activate(panel, "OnManagePlaylists", null);
        var dialog = await OpenedAsync();
        var content = (DependencyObject)dialog.Content;
        var local = Find<ComboBox>(content, "RemoteSyncLocalPlaylist");
        var remote = Find<ComboBox>(content, "RemoteSyncRemotePlaylist");
        var publish = Find<Button>(content, "RemoteSyncPublishLocal");
        var import = Find<Button>(content, "RemoteSyncImportRemote");
        var preview = Find<Button>(content, "RemoteSyncPreviewPairing");
        var modes = Find<RadioButtons>(content, "RemoteSyncPlaylistManagerModes");
        Check(modes.SelectedIndex == 1 && local.SelectedIndex == 0 && remote.SelectedIndex == 0 &&
            publish.IsEnabled && import.IsEnabled && preview.Visibility == Visibility.Collapsed && sync.Writes == 0,
            "with no pairs, the manager opens the two independent add actions");

        double frameWidth = DialogWidth(dialog);
        double frameHeight = DialogHeight(dialog);
        double localWidth = local.ActualWidth;
        double remoteWidth = remote.ActualWidth;
        local.SelectedIndex = 1;
        remote.SelectedIndex = 1;
        modes.SelectedIndex = 2;
        await SettleAsync();
        Check(publish.Visibility == Visibility.Collapsed && import.Visibility == Visibility.Collapsed && preview.IsEnabled,
            "manual pairing shows preview instead of the independent add actions");
        var delayedPreview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.PreviewWait = delayedPreview;
        var previewTask = viewModel.PreviewBindingCommand.ExecuteAsync(null);
        await WaitForAsync(() => !modes.IsEnabled);
        viewModel.PlaylistManagerMode = 1;
        delayedPreview.SetResult();
        sync.PreviewWait = null;
        await previewTask;
        await SettleAsync();
        Check(modes.IsEnabled && modes.SelectedIndex == 1 && !viewModel.HasBindingPreview && preview.Visibility == Visibility.Collapsed,
            "navigation is disabled while preview loads and a late result cannot appear after leaving pairing");
        modes.SelectedIndex = 2;
        await SettleAsync();
        await viewModel.PreviewBindingCommand.ExecuteAsync(null);
        await SettleAsync();
        Check(viewModel.HasBindingPreview && Math.Abs(DialogWidth(dialog) - frameWidth) < 1.1 &&
            Math.Abs(DialogHeight(dialog) - frameHeight) < 1.1 &&
            Math.Abs(local.ActualWidth - localWidth) < 1.1 && Math.Abs(remote.ActualWidth - remoteWidth) < 1.1,
            $"long name and preview keep dialog and combo sizes ({frameWidth:F0}, {localWidth:F0}, {remoteWidth:F0} DIP)");
        Check(Descendants(content).OfType<TextBlock>().Any(text =>
            Equals(ToolTipService.GetToolTip(text), LongName) && text.TextTrimming == TextTrimming.CharacterEllipsis),
            "long labels remain available in native tooltips");
        Check(sync.Writes == 0, "selection and preview do not write");

        modes.SelectedIndex = 1;
        await SettleAsync();
        sync.Playlists = new(new[] { firstLocal, secondLocal with { IsBound = true, IsPendingCreate = true } }, new[] { firstRemote, secondRemote });
        await viewModel.PublishPlaylistCommand.ExecuteAsync(null);
        await SettleAsync();
        Check(viewModel.LocalPlaylist is { Id: 2, IsBound: true, IsPendingCreate: true } && viewModel.RemotePlaylist?.Guid == "remote-2" &&
            local.SelectedIndex == 1 && remote.SelectedIndex == 1 &&
            viewModel.HasManagerNotice && viewModel.ManagerNotice == ToolUtils.GetString("RemoteSyncPublishPendingPush"),
            "async refresh retains both selected identities and notes pending manual push");
        Check(!publish.IsEnabled && import.IsEnabled && viewModel.HasPendingPlaylistCreation &&
            Math.Abs(DialogWidth(dialog) - frameWidth) < 1.1 && sync.Writes == 1,
            "a pending publish disables duplicate upload, preserves import, and keeps frame size");

        sync.Playlists = new(new[] { firstLocal }, new[] { firstRemote });
        await viewModel.ImportPlaylistCommand.ExecuteAsync(null);
        await SettleAsync();
        Check(viewModel.LocalPlaylist?.Id == 1 && viewModel.RemotePlaylist?.Guid == "remote-1" &&
            local.SelectedIndex == 0 && remote.SelectedIndex == 0, "vanished choices fall back to the first available entries");
        Check(sync.Writes == 2, "only explicit single-sided publish and import have written");
        await CloseAsync(panel, dialog);
        await WaitForAsync(() => !viewModel.CanEditPlaylist);
        await SettleAsync();

        sync.Playlists = new(Array.Empty<RemoteLocalPlaylist>(), new[] { firstRemote });
        Activate(panel, "OnManagePlaylists", null);
        var empty = await OpenedAsync();
        var emptyContent = (DependencyObject)empty.Content;
        var emptyLocal = Find<ComboBox>(emptyContent, "RemoteSyncLocalPlaylist");
        var onlyRemote = Find<ComboBox>(emptyContent, "RemoteSyncRemotePlaylist");
        Check(emptyLocal.SelectedIndex == -1 && !emptyLocal.IsEnabled && emptyLocal.PlaceholderText == ToolUtils.GetString("RemoteSyncNoLocalPlaylists") &&
            onlyRemote.SelectedIndex == 0 && Find<Button>(emptyContent, "RemoteSyncImportRemote").Visibility == Visibility.Visible,
            "empty local side has clear text and one cloud option remains importable");
        await CloseAsync(panel, empty);
        await WaitForAsync(() => !viewModel.CanEditPlaylist);
        await SettleAsync();

        sync.Playlists = new(Array.Empty<RemoteLocalPlaylist>(), Array.Empty<RemotePlaylistSummary>());
        Activate(panel, "OnManagePlaylists", null);
        var noCandidates = await OpenedAsync();
        var emptyRemote = Find<ComboBox>((DependencyObject)noCandidates.Content, "RemoteSyncRemotePlaylist");
        Check(emptyRemote.SelectedIndex == -1 && !emptyRemote.IsEnabled && emptyRemote.PlaceholderText == ToolUtils.GetString("RemoteSyncNoRemotePlaylists") &&
            sync.Writes == 2, "both empty selectors remain inert and cloud shows a clear empty state");
        await CloseAsync(panel, noCandidates);
        await WaitForAsync(() => !viewModel.CanEditPlaylist);
        await SettleAsync();

        sync.Playlists = new(new[] { firstLocal, secondLocal }, new[] { firstRemote, secondRemote });
        window.AppWindow.Resize(new(410, 650));
        await WaitForAsync(() => panel.XamlRoot.Size.Width < 490);
        Activate(panel, "OnManagePlaylists", null);
        var narrow = await OpenedAsync();
        var narrowContent = (DependencyObject)narrow.Content;
        var narrowPicker = Find<ComboBox>(narrowContent, "RemoteSyncLocalPlaylist");
        double narrowWidth = DialogWidth(narrow);
        double pickerWidth = narrowPicker.ActualWidth;
        narrowPicker.SelectedIndex = 1;
        await SettleAsync();
        Check(narrowWidth <= panel.XamlRoot.Size.Width - 8 && Math.Abs(DialogWidth(narrow) - narrowWidth) < 1.1 &&
            Math.Abs(narrowPicker.ActualWidth - pickerWidth) < 1.1,
            $"narrow window retains room and stable dialog/selector widths ({narrowWidth:F0}/{panel.XamlRoot.Size.Width:F0}, {pickerWidth:F0} DIP)");
        window.AppWindow.Resize(new(940, 740));
        await WaitForAsync(() => panel.XamlRoot.Size.Width > 600 && DialogWidth(narrow) >= 478);
        Check(narrowPicker.SelectedIndex == 1, "resizing an open dialog preserves the actual selection");
        await CloseAsync(panel, narrow);
        await WaitForAsync(() => !viewModel.CanEditPlaylist);
        await SettleAsync();

        var trackIssue = new RemoteSyncIssueRow(1, new(17, "TrackChoice", LongName, SongId: 7), "", "");
        sync.Tracks = new RemoteTrackChoice[] { new("track-1", "Short"), new("track-2", LongName) };
        Activate(panel, "OnIssueAction", new Button { Tag = trackIssue });
        var trackDialog = await OpenedAsync();
        var trackPicker = Find<ListView>((DependencyObject)trackDialog.Content, "RemoteSyncTrackChoice");
        Check(trackPicker.SelectedIndex == 0 && trackDialog.IsPrimaryButtonEnabled &&
            trackDialog.DefaultButton == ContentDialogButton.Close && sync.ChosenTracks == 0,
            "track choice starts at the first candidate without confirming it");
        double trackWidth = DialogWidth(trackDialog);
        trackPicker.SelectedIndex = 1;
        await SettleAsync();
        Check(Math.Abs(DialogWidth(trackDialog) - trackWidth) < 1.1 && sync.ChosenTracks == 0,
            "long track name preserves frame size and changing choice does not confirm it");
        await CloseAsync(panel, trackDialog);
        await SettleAsync();

        sync.Tracks = Array.Empty<RemoteTrackChoice>();
        Activate(panel, "OnIssueAction", new Button { Tag = trackIssue });
        var emptyTracks = await OpenedAsync();
        Check(string.IsNullOrEmpty(emptyTracks.PrimaryButtonText) && sync.ChosenTracks == 0, "empty track candidates can only be dismissed");
        await CloseAsync(panel, emptyTracks);
        await SettleAsync();

        sync.Playlists = new(new[] { firstLocal with { Name = "Duplicate" }, secondLocal with { Name = "Duplicate" } },
            new[] { firstRemote with { Name = "Duplicate", IsOwned = false, IsEditable = false },
                secondRemote with { Name = "Duplicate", IsOwned = false, IsEditable = false, CanPair = false },
                new RemotePlaylistSummary("remote-unrelated", "Unrelated", false, true, true) });
        var nameIssue = new RemoteSyncIssueRow(1, new(18, "SameName", "Duplicate"), "", "");
        Activate(panel, "OnIssueAction", new Button { Tag = nameIssue });
        var ambiguous = await OpenedAsync();
        var ambiguousContent = (DependencyObject)ambiguous.Content;
        Check(Find<ComboBox>(ambiguousContent, "RemoteSyncLocalPlaylist").SelectedIndex == 0 &&
            Find<ComboBox>(ambiguousContent, "RemoteSyncRemotePlaylist").SelectedIndex == 0 &&
            viewModel.LocalPlaylists.Length == 2 && viewModel.RemotePlaylists.Length == 1 && sync.Writes == 2 &&
            Find<RadioButtons>(ambiguousContent, "RemoteSyncPlaylistManagerModes").Visibility == Visibility.Collapsed,
            "the same-name issue goes straight to eligible same-name candidates without pairing");
        Check(viewModel.LocalPlaylists.Select(item => item.Disambiguator).SequenceEqual(new[] { "#1", "#2" }) &&
            viewModel.RemotePlaylists.Select(item => item.Disambiguator).SequenceEqual(new[] { "#1" }) &&
            Descendants(ambiguousContent).OfType<TextBlock>().Any(text =>
                text.Text == "Duplicate" && Equals(ToolTipService.GetToolTip(text), "Duplicate #1")),
            "identical candidate names get visible identifiers and distinct full-name tooltips");
        await viewModel.PreviewBindingCommand.ExecuteAsync(null);
        var permissionHint = Find<TextBlock>(ambiguousContent, "RemoteSyncPreviewPermissionPending");
        Check(viewModel.CanBindPlaylist && permissionHint.Visibility == Visibility.Visible &&
            Descendants(ambiguousContent).OfType<TextBlock>().Any(text =>
                text.Text == "Duplicate (edit permission unconfirmed)"),
            "a tentative pairing discloses unverified permission before any eligible write");
        Check(viewModel.RemotePlaylists.All(item => item.CanPair) && sync.Writes == 2,
            "an explicitly read-only duplicate is excluded from pairing");
        await CloseAsync(panel, ambiguous);
        await WaitForAsync(() => !viewModel.CanEditPlaylist);
        await SettleAsync();

        db.Sources = [new(1, "Fnos"), new(2, "Second FeiNiu")];
        sources.NotifySourcesChanged();
        await WaitForAsync(() => viewModel.Connections.Length == 2 && viewModel.CanManagePlaylists);
        var sourceBox = Find<ComboBox>(panel, "RemoteSyncSource");
        Check(sourceBox.SelectedIndex == 0 && viewModel.SelectedSource?.Id == 1, "adding a source preserves the current selection");
        sync.PlaylistWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int expectedRead = sync.ListReads + 1;
        Activate(panel, "OnManagePlaylists", null);
        await WaitForAsync(() => sync.ListReads == expectedRead);
        sourceBox.SelectedIndex = 1;
        sync.PlaylistWait.SetResult();
        sync.PlaylistWait = null;
        await WaitForAsync(() => viewModel.CanManagePlaylists && viewModel.SelectedSource?.Id == 2);
        Check(DialogHelper.Latest is null && viewModel.LocalPlaylists.Length == 0 && viewModel.RemotePlaylists.Length == 0,
            "switching connections discards delayed playlist data");
        Check(sync.SettingsWrites == 0 && sync.Writes == 2 && sync.ChosenTracks == 0, "first selections, switching and closing never send a write");

        await ExerciseDialogLifetimeAsync(window, panel, viewModel, sync);

        db.Sources = [];
        sources.NotifySourcesChanged();
        await WaitForAsync(() => viewModel.Connections.Length == 0 && viewModel.SelectedSource is null);
        await SettleAsync();
        var controls = new Control[]
        {
            sourceBox, Find<ToggleSwitch>(panel, "RemoteSyncEnabled"), Find<ComboBox>(panel, "RemoteSyncMode"),
            Find<Button>(panel, "RemoteSyncNow"), Find<Button>(panel, "RemoteSyncPushNow"),
            Find<Button>(panel, "RemoteSyncSameName"), Find<Control>(panel, "RemoteSyncOtherPlaylists"),
            Find<Control>(panel, "RemoteSyncIssues")
        };
        Check(controls.All(control => control.Visibility == Visibility.Visible && control.ActualHeight > 0 && !control.IsEnabled)
            && !viewModel.SyncEnabled && !viewModel.CanManagePlaylists && viewModel.Issues.Length == 0
            && viewModel.ConnectionDescription == ToolUtils.GetString("RemoteSyncNoSources"),
            "removing the last source keeps all eight settings visible and disabled with a connection hint");
        Check(Descendants(panel).OfType<ToggleSwitch>().Count() == 1 && sync.SettingsWrites == 0,
            "empty media server settings show one sync switch and save nothing");
    }

    private async Task ExerciseDialogLifetimeAsync(Window window, RemoteSyncSettingsControl panel,
        RemoteSyncViewModel viewModel, RemoteSyncService sync)
    {
        var trackIssue = new RemoteSyncIssueRow(2, new(21, "TrackChoice", "Version", SongId: 9), "", "");
        sync.Tracks = new RemoteTrackChoice[] { new("track-1", "Version") };
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.TrackWait = read;
        int expectedReads = sync.TrackReads + 1;
        Activate(panel, "OnIssueAction", new Button { Tag = trackIssue });
        await WaitForAsync(() => sync.TrackReads == expectedReads);
        await RemovePanelAsync();
        window.Content = panel;
        read.SetResult();
        sync.TrackWait = null;
        await WaitForAsync(() => panel.IsLoaded && viewModel.CanManagePlaylists);
        Check(DialogHelper.Latest is null && sync.ChosenTracks == 0,
            "leaving and returning to the same connection discards a track read that completes late");

        Activate(panel, "OnIssueAction", new Button { Tag = trackIssue });
        var dialog = await OpenedAsync();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) => closed.TrySetResult();
        await RemovePanelAsync();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        window.Content = panel;
        await WaitForAsync(() => panel.IsLoaded && viewModel.CanManagePlaylists);
        Check(sync.ChosenTracks == 0, "leaving Sync dismisses an open track dialog without confirming");

        sync.AccountKey = "account-2";
        sync.Playlists = new(new[]
        {
            new RemoteLocalPlaylist(8, "Local A", true, RemoteGuid: "cloud-y"),
            new RemoteLocalPlaylist(9, "Local B", true, RemoteGuid: "cloud-x"),
            new RemoteLocalPlaylist(10, LongName, true, RemoteGuid: "cloud-missing"),
            new RemoteLocalPlaylist(11, "Unpaired local", false),
            new RemoteLocalPlaylist(12, "Local A", true, RemoteGuid: "cloud-z")
        }, new[]
        {
            new RemotePlaylistSummary("cloud-x", "Server X", true, true, true, CanDelete: true),
            new RemotePlaylistSummary("cloud-y", "Server Y", true, true, true, CanDelete: true),
            new RemotePlaylistSummary("read-only", "Read-only server", false, false, false, CanPair: false),
            new RemotePlaylistSummary("cloud-z", "Server Y", true, true, true, CanDelete: true)
        }, sync.AccountKey);
        Activate(panel, "OnManagePlaylists", null);
        var manager = await OpenedAsync();
        var content = (DependencyObject)manager.Content;
        var managerView = Descendants(content).OfType<RemotePlaylistSettingsDialogContent>().Single();
        var pairs = Find<ListView>(content, "RemoteSyncPairedPlaylists");
        var modes = Find<RadioButtons>(content, "RemoteSyncPlaylistManagerModes");
        var deleteButton = Find<Button>(content, "RemoteSyncDeleteBoth");
        var detachButton = Find<Button>(content, "RemoteSyncDetachPaired");
        Check(modes.SelectedIndex == 0 && pairs.Items.Count == 4 && !viewModel.CanDetachPlaylist &&
            viewModel.PlaylistPairs.Select(row => (row.LocalName, row.RemoteName)).SequenceEqual(new[]
            {
                ("Local A #8", "Server Y #2"), ("Local B", "Server X"),
                (LongName, ToolUtils.GetString("RemoteSyncPairedUnavailable")), ("Local A #12", "Server Y #4")
            }), "paired rows join exact remote IDs, keep unavailable partners, and start without a selection");

        double pairedHeight = DialogHeight(manager);
        var checkTracks = Find<Button>(content, "RemoteSyncCheckPlaylistCoverage");
        var coverage = Find<InfoBar>(content, "RemoteSyncPlaylistCoverage");
        pairs.SelectedIndex = 0;
        await SettleAsync();
        Check(checkTracks.IsEnabled && !coverage.IsOpen && sync.LastCoverage is null,
            "selecting a paired playlist performs no remote coverage read");
        ((IInvokeProvider)new ButtonAutomationPeer(checkTracks)).Invoke();
        await WaitForAsync(() => coverage.IsOpen);
        Check(sync.LastCoverage == (2, 8, "cloud-y", "account-2") &&
            coverage.Message == string.Format(ToolUtils.GetString("RemoteSyncPlaylistCoverage"), 4, 3, 1, 1, 2) &&
            Math.Abs(DialogHeight(manager) - pairedHeight) < 1.1,
            "the compiled check command reports actual server presence separately from matches without resizing");
        pairs.SelectedIndex = 1;
        await SettleAsync();
        Check(!coverage.IsOpen, "changing pairs discards the previous playlist's coverage result");

        for (int index = 0; index < 2; index++)
        {
            pairs.SelectedIndex = index;
            await SettleAsync();
            string localName = index == 0 ? "Local A #8" : "Local B";
            string remoteName = index == 0 ? "Server Y #2" : "Server X";
            string remoteId = index == 0 ? "cloud-y" : "cloud-x";
            var row = (DependencyObject)pairs.ContainerFromIndex(index);
            Check(Descendants(row).OfType<TextBlock>().Any(text => text.Text == "Local: " + localName) &&
                Descendants(row).OfType<TextBlock>().Any(text => text.Text == "Server: " + remoteName) &&
                viewModel.GetDeleteTarget() is { } selected && selected.RemoteGuid == remoteId &&
                selected.LocalName == localName && selected.RemoteName == remoteName,
                "visible paired names and deletion target refer to the same linked playlists");
            typeof(RemotePlaylistSettingsDialogContent).GetMethod("OnDeleteBoth", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(managerView, [deleteButton, new RoutedEventArgs()]);
            await WaitForAsync(() => DialogHelper.Latest != manager);
            var confirmation = await OpenedAsync();
            Check(confirmation.DefaultButton == ContentDialogButton.Close && Descendants((DependencyObject)confirmation.Content)
                .OfType<TextBlock>().Any(text => text.Text ==
                    string.Format(ToolUtils.GetString("RemoteSyncDeleteBothConfirm"), localName, remoteName)),
                "delete confirmation includes the pair's names and duplicate identifiers and defaults to close");
            confirmation.Hide();
            await WaitForAsync(() => DialogHelper.Latest == manager);
            await OpenedAsync();
        }

        window.AppWindow.Resize(new(410, 650));
        await WaitForAsync(() => panel.XamlRoot.Size.Width < 490);
        pairs.SelectedIndex = 2;
        pairs.ScrollIntoView(pairs.SelectedItem);
        await SettleAsync();
        var longLabel = Descendants(pairs).OfType<TextBlock>().Single(text => text.Text == "Local: " + LongName);
        var viewport = FindNearestScroll(deleteButton)!;
        var listScroll = Descendants(pairs).OfType<ScrollViewer>().First();
        double navTop = modes.TransformToVisual(manager).TransformPoint(default).Y;
        listScroll.ChangeView(null, listScroll.ScrollableHeight, null, disableAnimation: true);
        deleteButton.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await SettleAsync();
        double deleteBottom = deleteButton.TransformToVisual(viewport).TransformPoint(new(0, deleteButton.ActualHeight)).Y;
        Check(detachButton.IsEnabled && !deleteButton.IsEnabled && !checkTracks.IsEnabled && viewModel.GetDeleteTarget() is null &&
            longLabel.TextWrapping == TextWrapping.Wrap && longLabel.ActualWidth <= pairs.ActualWidth &&
            modes.MaxColumns == 1 && listScroll.VerticalOffset > 0 && FindNearestScroll(pairs) != viewport &&
            Math.Abs(modes.TransformToVisual(manager).TransformPoint(default).Y - navTop) < 1 &&
            deleteBottom > 0 && deleteBottom <= viewport.ViewportHeight + 1,
            $"the list scrolls independently of mode selection and the actions for an unavailable pair ({deleteBottom:F0} in {viewport.ViewportHeight:F0})");
        await viewModel.DetachPlaylistCommand.ExecuteAsync(null);
        Check(sync.LastDetach == (2, 10, "cloud-missing", "account-2"),
            "unpair sends the exact local, remote and account IDs without deletion");
        window.AppWindow.Resize(new(940, 740));

        modes.SelectedIndex = 1;
        await SettleAsync();
        Check(viewModel.LocalPlaylists.Select(item => item.Id).SequenceEqual(new[] { 11 }) &&
            viewModel.RemotePlaylists is [{ Guid: "read-only" }] && viewModel.CanImportPlaylist,
            "adding shows only unpaired candidates and permits importing a read-only server playlist");
        modes.SelectedIndex = 2;
        await SettleAsync();
        Check(viewModel.RemotePlaylists.Length == 0 && !viewModel.CanPreviewBinding,
            "manual pairing filters read-only and paired server playlists out");
        modes.SelectedIndex = 0;
        pairs.SelectedIndex = 0;
        await SettleAsync();
        var target = viewModel.GetDeleteTarget()!;
        Check(target is { SourceId: 2, LocalId: 8, RemoteGuid: "cloud-y", RemoteName: "Server Y #2", AccountKey: "account-2" },
            "confirmation captures the displayed local and remote pair and its source account");
        sync.AccountKey = "replacement-account";
        Check(!await viewModel.DeleteBothAsync(target) && sync.LastDeletion is null,
            "a changed account invalidates an already displayed delete confirmation");
        sync.AccountKey = "account-2";
        Check(await viewModel.DeleteBothAsync(target) && sync.LastDeletion == (2, 8, "cloud-y", "account-2") &&
            viewModel.PushDescription == ToolUtils.GetString("RemoteSyncDeletePendingPush"),
            "explicit deletion passes the exact confirmed pair and prompts manual push in pull-only mode");
        await CloseAsync(panel, manager);

        async Task RemovePanelAsync()
        {
            var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler handler = (_, _) => unloaded.TrySetResult();
            panel.Unloaded += handler;
            try
            {
                window.Content = new Grid();
                await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(8));
            }
            finally { panel.Unloaded -= handler; }
        }
    }

    private async Task ExerciseProtocolsAsync(Window window, RemoteSyncSettingsControl panel,
        RemoteSyncViewModel viewModel, RemoteSyncService sync, MusicDatabaseService db, WebDavLibraryService sources,
        LastFmService lastFm)
    {
        db.Sources = [new(1, "Fnos"), new(2, "Living room", Kind: RemoteSourceKind.Jellyfin),
            new(3, LongName, Kind: RemoteSourceKind.Navidrome), new(4, "Offline", false, RemoteSourceKind.Navidrome),
            new(5, "WebDAV", Kind: RemoteSourceKind.WebDav)];
        sync.Settings[2] = new(2, FavoritesEnabled: false, PlaybackEnabled: false);
        sync.Settings[3] = new(3, FavoritesEnabled: false, PlaylistsEnabled: false, PlaybackEnabled: false);
        var lastSuccessUtc = DateTime.UtcNow;
        sync.Statuses[2] = new(LastSuccessUtc: lastSuccessUtc, Pending: 2, Conflicts: 3,
            PlaybackPending: 4, PlaybackUncertain: 5, PlaybackUnsent: 6, SourceId: 2);
        sync.Statuses[3] = new(LastSuccessUtc: lastSuccessUtc, SourceId: 3);
        sync.Statuses[4] = new(LastSuccessUtc: DateTime.UtcNow, SourceId: 4);
        sources.NotifySourcesChanged();
        await WaitForAsync(() => viewModel.Connections.Length == 4 && viewModel.CanEdit);
        var picker = Find<ComboBox>(panel, "RemoteSyncSource");
        var notice = Find<InfoBar>(panel, "RemoteSyncLastFmNotice");
        var toggle = Find<ToggleSwitch>(panel, "RemoteSyncEnabled");
        var modePicker = Find<ComboBox>(panel, "RemoteSyncMode");
        var syncNow = Find<Button>(panel, "RemoteSyncNow");
        var pushNow = Find<Button>(panel, "RemoteSyncPushNow");
        var syncSameName = Find<Button>(panel, "RemoteSyncSameName");
        var cards = Descendants(panel).OfType<CommunityToolkit.WinUI.Controls.SettingsCard>().ToArray();
        var enableCard = cards.Single(card => ReferenceEquals(card.Content, toggle));
        var modeCard = cards.Single(card => ReferenceEquals(card.Content, modePicker));
        var statusCard = cards.Single(card => ReferenceEquals(card.Content, syncNow));
        var pushCard = cards.Single(card => ReferenceEquals(card.Content, pushNow));
        var sameNameCard = cards.Single(card => ReferenceEquals(card.Content, syncSameName));
        string enabledHelp = ToolUtils.GetString("RemoteSyncEnabledHelp");
        string lastSuccess = string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("RemoteSyncLastSuccess"),
            lastSuccessUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        string jellyfinStatus = string.Join(" · ", lastSuccess,
            string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("RemoteSyncPendingCount"), 2),
            string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("RemoteSyncConflictCount"), 3),
            string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("RemoteSyncPlaybackCounts"), 4, 5, 6));
        string sameNameHelp = ToolUtils.GetString("RemoteSyncSameNamePullHelp");
        picker.SelectedIndex = 0;
        await SettleAsync();
        Check(SelectedLabel(picker) == "Fnos · FeiNiu Music" && toggle.IsOn && viewModel.CanManagePlaylists &&
            modePicker.SelectedIndex == 0 && modePicker.IsEnabled && pushNow.IsEnabled &&
            Equals(modeCard.Description, ToolUtils.GetString("RemoteSyncModePullOnlyHelp")) &&
            Equals(pushCard.Description, ToolUtils.GetString("RemoteSyncPushHelp")),
            "multi-connection selector lists supported protocols and retains FeiNiu pull-only settings");
        Check(syncNow.Command == viewModel.SyncNowCommand && syncSameName.Command == viewModel.SyncSameNameCommand &&
            Equals(syncNow.Content, ToolUtils.GetString("RemoteSyncPullNow")) &&
            Equals(statusCard.Description, ToolUtils.GetString("RemoteSyncReady")) && Equals(sameNameCard.Description, sameNameHelp),
            "FeiNiu settings bind both operations and show pull-only status and same-name guidance");
        picker.SelectedIndex = 1;
        await SettleAsync();
        Check(SelectedLabel(picker) == "Living room · Jellyfin" && toggle.IsOn && viewModel.CanManagePlaylists
            && viewModel.SyncDescription.Contains(ToolUtils.GetString("RemoteSyncPlaylists"))
            && sync.GetSettings(2) is { FavoritesEnabled: false, PlaylistsEnabled: true, PlaybackEnabled: false }
            && Equals(statusCard.Description, jellyfinStatus)
            && Equals(sameNameCard.Description, sameNameHelp),
            "Jellyfin switch restores its own settings and pending, conflict, playback and success summary");

        sync.Playlists = new(new[] { new RemoteLocalPlaylist(8, "Shared", true, RemoteGuid: "shared") },
            new[] { new RemotePlaylistSummary("shared", "Shared", true, false, true, CanDelete: false) }, sync.AccountKey);
        Activate(panel, "OnManagePlaylists", null);
        var manager = await OpenedAsync();
        var managerContent = (DependencyObject)manager.Content;
        Find<ListView>(managerContent, "RemoteSyncPairedPlaylists").SelectedIndex = 0;
        await SettleAsync();
        var delete = Find<Button>(managerContent, "RemoteSyncDeleteBoth");
        Check(delete.Visibility == Visibility.Visible && !delete.IsEnabled && viewModel.GetDeleteTarget() is null
            && !viewModel.HasUnverifiedRemotePlaylist
            && Descendants(managerContent).OfType<TextBlock>().Any(text => text.Text == "Server: Shared"),
            "Jellyfin editable shared playlist can unlink and shows a disabled two-sided delete button");
        await CloseAsync(panel, manager);

        window.AppWindow.Resize(new(410, 650));
        await WaitForAsync(() => panel.XamlRoot.Size.Width < 490);
        double pickerWidth = picker.ActualWidth;
        picker.SelectedIndex = 2;
        await SettleAsync();
        var selected = SelectedConnection(picker);
        Check(SelectedLabel(picker) == LongName + " · Navidrome"
            && selected.Children.OfType<TextBlock>().Any(text => text.Text == LongName && text.TextTrimming == TextTrimming.CharacterEllipsis)
            && selected.Children.OfType<TextBlock>().Any(text => text.Text == " · Navidrome")
            && Math.Abs(picker.ActualWidth - pickerWidth) < 1.1
            && !toggle.IsOn && !viewModel.CanManagePlaylists && !modePicker.IsEnabled && !syncNow.IsEnabled && !pushNow.IsEnabled && !syncSameName.IsEnabled
            && Equals(statusCard.Description, ToolUtils.GetString("RemoteSyncOff"))
            && Equals(enableCard.Description, enabledHelp) && AutomationProperties.GetHelpText(toggle) == enabledHelp,
            $"long Navidrome connection retains full tooltip and stable width at {picker.ActualWidth:F0} DIP");
        int before = sync.SettingsWrites;
        lastFm.SetStatus(false, true);
        toggle.IsOn = true;
        await WaitForAsync(() => sync.SettingsWrites == before + 1);
        await SettleAsync();
        Check(!notice.IsOpen && sync.GetSettings(3) is { FavoritesEnabled: true, PlaylistsEnabled: true, PlaybackEnabled: true }
            && viewModel.CanManagePlaylists && Equals(enableCard.Description, enabledHelp) &&
            Equals(statusCard.Description, lastSuccess) && Equals(sameNameCard.Description, sameNameHelp),
            "one click enables all three features for Navidrome and shows concise card descriptions");
        await Task.Run(() => lastFm.SetStatus(true, true));
        await WaitForAsync(() => notice.IsOpen);
        Check(notice.Severity == InfoBarSeverity.Informational && notice.Visibility == Visibility.Visible
            && notice.Message == ToolUtils.GetString("RemoteSyncLastFmNotice"),
            "Last.fm on a worker thread opens the informational notice through the UI dispatcher");
        lastFm.SetStatus(true, false);
        await WaitForAsync(() => !notice.IsOpen);
        lastFm.SetStatus(true, true);
        await WaitForAsync(() => notice.IsOpen);
        toggle.IsOn = false;
        await WaitForAsync(() => !notice.IsOpen && sync.SettingsWrites == before + 2);
        Check(sync.GetSettings(3) is { FavoritesEnabled: false, PlaylistsEnabled: false, PlaybackEnabled: false }
            && !viewModel.CanManagePlaylists && !viewModel.CanSync, "turning sync off disables all three features in one save");
        toggle.IsOn = true;
        await WaitForAsync(() => notice.IsOpen && sync.SettingsWrites == before + 3);

        picker.SelectedIndex = 3;
        await SettleAsync();
        Check(SelectedLabel(picker) == "Offline · Navidrome (disabled)" && !notice.IsOpen && !toggle.IsEnabled
            && Equals(statusCard.Description, ToolUtils.GetString("RemoteSyncConnectionDisabled")),
            "disabled connection is selectable and labeled, and its edits and Last.fm notice are inactive");
        picker.SelectedIndex = 1;
        await SettleAsync();
        Check(!notice.IsOpen && toggle.IsOn && sync.SettingsWrites == before + 3
            && sync.GetSettings(2) is { FavoritesEnabled: false, PlaylistsEnabled: true, PlaybackEnabled: false },
            "switching away hides the notice without changing any other connection");
        await ExerciseOriginsAsync(panel, sync);

        picker.SelectedIndex = 2;
        await WaitForAsync(() => notice.IsOpen);
        window.Content = new Grid();
        await WaitForAsync(() => !panel.IsLoaded && lastFm.SubscriberCount == 0);
        lastFm.SetStatus(false, false);
        Check(!viewModel.ShowLastFmNotice && sync.SettingsWrites == before + 3,
            "unloading removes the Last.fm subscription without changing saved settings");
        window.Content = panel;
        await WaitForAsync(() => panel.IsLoaded && viewModel.CanEdit && lastFm.SubscriberCount == 1);
        Check(!notice.IsOpen && viewModel.SelectedSource?.Id == 3 && toggle.IsOn,
            "reattaching restores the selected account and checks the latest Last.fm state");

        picker.SelectedIndex = 1;
        await SettleAsync();
        toggle.IsOn = false;
        picker.SelectedIndex = 2;
        await WaitForAsync(() => sync.SettingsWrites == before + 4 && viewModel.SelectedSource?.Id == 3);
        Check(toggle.IsOn && sync.GetSettings(2) is { FavoritesEnabled: false, PlaylistsEnabled: false, PlaybackEnabled: false }
            && sync.GetSettings(3) is { FavoritesEnabled: true, PlaylistsEnabled: true, PlaybackEnabled: true },
            "switching accounts during a save applies the edit only to the original mixed configuration");
        picker.SelectedIndex = 1;
        await SettleAsync();
        toggle.IsOn = true;
        await WaitForAsync(() => sync.SettingsWrites == before + 5);
        Check(sync.GetSettings(2) is { FavoritesEnabled: true, PlaylistsEnabled: true, PlaybackEnabled: true }
            && viewModel.SyncDescription == ToolUtils.GetString("RemoteSyncEnabledHelp"),
            "re-enabling a formerly partial connection activates every feature and clears its legacy description");
    }

    private async Task ExerciseSyncModeAndPushAsync(Window window, RemoteSyncSettingsControl panel,
        RemoteSyncViewModel viewModel, RemoteSyncService sync, MusicDatabaseService db, WebDavLibraryService sources)
    {
        window.AppWindow.Resize(new(410, 650));
        await WaitForAsync(() => panel.XamlRoot.Size.Width < 490);
        var picker = Find<ComboBox>(panel, "RemoteSyncSource");
        var toggle = Find<ToggleSwitch>(panel, "RemoteSyncEnabled");
        var modePicker = Find<ComboBox>(panel, "RemoteSyncMode");
        var syncNow = Find<Button>(panel, "RemoteSyncNow");
        var pushNow = Find<Button>(panel, "RemoteSyncPushNow");
        var cards = Descendants(panel).OfType<CommunityToolkit.WinUI.Controls.SettingsCard>().ToArray();
        var modeCard = cards.Single(card => ReferenceEquals(card.Content, modePicker));
        var pushCard = cards.Single(card => ReferenceEquals(card.Content, pushNow));
        var sameNameCard = cards.Single(card => ReferenceEquals(card.Content, Find<Button>(panel, "RemoteSyncSameName")));

        picker.SelectedIndex = 0;
        await SettleAsync();
        double modeWidth = modePicker.ActualWidth;
        int writesBefore = sync.SettingsWrites;
        modePicker.SelectedIndex = 1;
        await WaitForAsync(() => sync.SettingsWrites == writesBefore + 1);
        await SettleAsync();
        Check(sync.GetSettings(1).SyncMode == RemoteSyncMode.Bidirectional &&
            Math.Abs(modePicker.ActualWidth - modeWidth) < 1.1 &&
            Equals(syncNow.Content, ToolUtils.GetString("RemoteSyncNow")) &&
            Equals(modeCard.Description, ToolUtils.GetString("RemoteSyncModeBidirectionalHelp")) &&
            Equals(pushCard.Description, ToolUtils.GetString("RemoteSyncPushBidirectionalHelp")) &&
            Equals(sameNameCard.Description, ToolUtils.GetString("RemoteSyncSameNameHelp")) &&
            Descendants(panel).OfType<ToggleSwitch>().Count() == 1,
            "switching to bidirectional mode updates labels, descriptions, persists SyncMode, and keeps one ToggleSwitch");

        toggle.IsOn = false;
        await WaitForAsync(() => sync.SettingsWrites == writesBefore + 2);
        toggle.IsOn = true;
        await WaitForAsync(() => sync.SettingsWrites == writesBefore + 3);
        Check(sync.GetSettings(1).SyncMode == RemoteSyncMode.Bidirectional && modePicker.SelectedIndex == 1,
            "toggling sync off and back on preserves bidirectional SyncMode");

        picker.SelectedIndex = 2;
        await SettleAsync();
        Check(modePicker.SelectedIndex == 0 && sync.SettingsWrites == writesBefore + 3 &&
            Equals(syncNow.Content, ToolUtils.GetString("RemoteSyncPullNow")),
            "switching back to a pull-only source restores mode selection without writing settings");

        Activate(panel, "OnPushNow", pushNow);
        var confirmCancel = await OpenedAsync();
        Check(confirmCancel.DefaultButton == ContentDialogButton.Close &&
            Descendants((DependencyObject)confirmCancel.Content).OfType<TextBlock>().Any(text =>
                text.Text == string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("RemoteSyncPushConfirm"), LongName)) &&
            sync.PushCalls == 0,
            "manual push shows a confirmation dialog defaulting to close without pushing");
        await CloseAsync(panel, confirmCancel);
        Check(sync.PushCalls == 0, "cancelling manual push confirmation performs no push");

        Activate(panel, "OnPushNow", pushNow);
        var confirmPush = await OpenedAsync();
        var primaryButton = Descendants(confirmPush).OfType<Button>().Single(button => button.Name == "PrimaryButton");
        ((IInvokeProvider)new ButtonAutomationPeer(primaryButton)).Invoke();
        await WaitForAsync(() => sync.PushCalls == 1);
        var openField = typeof(RemoteSyncSettingsControl).GetField("_dialogOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await WaitForAsync(() => openField.GetValue(panel) is false);
        await SettleAsync();
        Check(sync.LastPushSourceId == 3 &&
            Equals(pushCard.Description, ToolUtils.GetString("RemoteSyncPushCompleted")),
            "confirming manual push sends PushNowAsync for the active source and shows completion");

        var target = viewModel.GetPushTarget()!;
        foreach (var (result, key, warning) in new (RemoteSyncOperationResult, string, string?)[]
        {
            (new(RemoteSyncOutcome.NoChanges), "RemoteSyncManualNoChanges", null),
            (new(RemoteSyncOutcome.Partial, "UnknownWriteOutcome"), "RemoteSyncManualPartial", "RemoteSyncUnknown"),
            (new(RemoteSyncOutcome.Failed, "AccountChanged"), "RemoteSyncPushHelp", "RemoteSyncAccountChanged"),
            (new(RemoteSyncOutcome.Cancelled), "RemoteSyncManualCancelled", null)
        })
        {
            sync.ManualSyncResult = result;
            await viewModel.PushNowAsync(target);
            await SettleAsync();
            Check(Equals(pushCard.Description, ToolUtils.GetString(key)) &&
                viewModel.Warning == (warning is null ? "" : ToolUtils.GetString(warning)),
                $"manual push reports {result.Outcome} in the settings card and warning");
        }
        sync.ManualSyncResult = new(RemoteSyncOutcome.Failed, "Connection");
        await viewModel.SyncNowCommand.ExecuteAsync(null);
        Check(viewModel.Warning == ToolUtils.GetString("RemoteSyncConnection"),
            "manual pull uses the service failure result for its warning");
        sync.ManualSyncResult = new(RemoteSyncOutcome.Succeeded);

        int pushesBeforeLeave = sync.PushCalls;
        Activate(panel, "OnPushNow", pushNow);
        var dismissOnLeave = await OpenedAsync();
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dismissOnLeave.Closed += (_, _) => dismissed.TrySetResult();
        var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler onUnloaded = (_, _) => unloaded.TrySetResult();
        panel.Unloaded += onUnloaded;
        try
        {
            window.Content = new Grid();
            await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally { panel.Unloaded -= onUnloaded; }
        await dismissed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        window.Content = panel;
        await WaitForAsync(() => panel.IsLoaded && viewModel.CanEdit);
        Check(sync.PushCalls == pushesBeforeLeave, "leaving the settings panel dismisses push confirmation without pushing");

        db.Sources = [.. db.Sources, new(6, "Playback only", Kind: RemoteSourceKind.Navidrome)];
        sync.Settings[6] = new(6, FavoritesEnabled: false, PlaylistsEnabled: false, PlaybackEnabled: true);
        sources.NotifySourcesChanged();
        await WaitForAsync(() => viewModel.Connections.Length == 5);
        picker.SelectedIndex = 4;
        await SettleAsync();
        Check(toggle.IsOn && syncNow.IsEnabled && !modePicker.IsEnabled && !pushNow.IsEnabled &&
            Equals(syncNow.Content, ToolUtils.GetString("RemoteSyncNow")),
            "a playback-only connection disables library sync mode and manual push while keeping status sync active");
        picker.SelectedIndex = 0;
        await SettleAsync();
        window.AppWindow.Resize(new(940, 740));
    }

    private async Task ExerciseOriginsAsync(RemoteSyncSettingsControl panel, RemoteSyncService sync)
    {
        PlaylistCreationOrigin[] origins = [PlaylistCreationOrigin.Local, PlaylistCreationOrigin.FeiNiu,
            PlaylistCreationOrigin.Jellyfin, PlaylistCreationOrigin.Navidrome];
        string[] labels = ["Created locally", "Created in FeiNiu Music", "Jellyfin playlist", "Navidrome playlist"];
        sync.Playlists = new(origins.Select((origin, index) => new RemoteLocalPlaylist(index + 1, "Mix", false, origin)).ToArray(),
            [], sync.AccountKey);
        Activate(panel, "OnManagePlaylists", null);
        var dialog = await OpenedAsync();
        var content = (FrameworkElement)dialog.Content;
        var picker = Find<ComboBox>(content, "RemoteSyncLocalPlaylist");
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            content.RequestedTheme = theme;
            for (int i = 0; i < origins.Length; i++)
            {
                picker.SelectedIndex = i;
                await SettleAsync();
                string name = PlaylistPresentation.AccessibleName($"Mix #{i + 1}", origins[i]);
                string glyph = i == 0 ? "\uE770" : "\uE753";
                var selected = Descendants(picker).OfType<Grid>().First(grid => AutomationProperties.GetName(grid) == name);
                var icon = Descendants(selected).OfType<FontIcon>().Single();
                var menu = new MenuFlyoutItem { Text = "Mix" };
                MenuFlyoutExtensions.ApplyPlaylistOrigin(menu, origins[i]);
                Check(icon.Glyph == glyph && Equals(ToolTipService.GetToolTip(icon), labels[i])
                    && icon.ActualWidth > 0 && icon.Foreground is SolidColorBrush { Color.A: > 0 }
                    && name.Contains(labels[i]) && menu.Icon is FontIcon menuIcon && menuIcon.Glyph == glyph
                    && Equals(ToolTipService.GetToolTip(menu), labels[i]) && AutomationProperties.GetName(menu).Contains(labels[i]),
                    $"{theme}: {labels[i]} icon, tooltip and accessible name in the picker and menu");
            }
        }
        await CloseAsync(panel, dialog);
    }

    private async Task ExercisePullAndHeightAsync(Window window, RemoteSyncSettingsControl panel,
        RemoteSyncViewModel viewModel, RemoteSyncService sync)
    {
        window.AppWindow.Resize(new(940, 740));
        await WaitForAsync(() => panel.XamlRoot.Size.Height > 570 && viewModel.CanManagePlaylists);
        sync.AccountKey = "pull-account";
        sync.MarkPulled = true;
        var owned = new RemotePlaylistSummary("remote-owned", LongName, false, true, true);
        var shared = new RemotePlaylistSummary("remote-shared", LongName, false, false, false, CanPair: false);
        var empty = new RemotePlaylistSummary("remote-empty", "Empty", false, true, true);
        var detached = new RemotePlaylistSummary("remote-detached", "Unlinked", false, true, true, CanImport: false);
        var paired = new RemotePlaylistSummary("remote-paired", "Paired", true, true, true);
        sync.Playlists = new([], new[] { owned, shared, empty, detached, paired }, sync.AccountKey);

        Activate(panel, "OnManagePlaylists", null);
        var dialog = await OpenedAsync();
        var content = (DependencyObject)dialog.Content;
        var modes = Find<RadioButtons>(content, "RemoteSyncPlaylistManagerModes");
        double desktopHeight = DialogHeight(dialog);
        Check(Math.Abs(desktopHeight - 560) < 1.1, $"the actual dialog surface is fixed at 560 DIPs ({desktopHeight:F0})");

        var pullMode = Find<RadioButton>(content, "RemoteSyncPullMode");
        Check(pullMode.Content is TextBlock label && label.Text == ToolUtils.GetString("RemoteSyncPullPlaylists"),
            "the manager has a localized, visible entry to pull server playlists");
        modes.SelectedIndex = 3;
        await SettleAsync();
        var remote = Find<ComboBox>(content, "RemoteSyncRemotePlaylist");
        var pullSelected = Find<Button>(content, "RemoteSyncPullSelected");
        var pullAll = Find<Button>(content, "RemoteSyncPullAll");
        Check(pullSelected.IsEnabled && pullAll.IsEnabled && remote.Items.Count == 3 &&
            viewModel.LocalPlaylists.Length == 0 && Math.Abs(DialogHeight(dialog) - desktopHeight) < 1.1,
            "the pull mode offers both actions without local playlists and leaves the surface height fixed");
        var candidates = remote.Items.Cast<RemotePlaylistSummary>().ToArray();
        Check(candidates.Select(item => item.Guid).SequenceEqual(new[] { owned.Guid, shared.Guid, empty.Guid }) &&
            candidates[0].Disambiguator.Length != 0 && candidates[0].Disambiguator != candidates[1].Disambiguator,
            "pull includes shared, empty and same-named remote playlists while skipping paired and unlinked lists");

        remote.SelectedIndex = 1;
        sync.PullWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ((IInvokeProvider)new ButtonAutomationPeer(pullSelected)).Invoke();
        await WaitForAsync(() => sync.LastPull is { } selected && selected.Guids.SequenceEqual(new[] { shared.Guid }) && !pullAll.IsEnabled);
        Check(!pullSelected.IsEnabled && Math.Abs(DialogHeight(dialog) - desktopHeight) < 1.1,
            "the actual single-pull button uses the compiled command and blocks concurrent actions while it runs");
        sync.PullWait.SetResult();
        sync.PullWait = null;
        await WaitForAsync(() => pullAll.IsEnabled && remote.Items.Count == 2);

        window.AppWindow.Resize(new(410, 650));
        await WaitForAsync(() => panel.XamlRoot.Size.Width < 490 && modes.MaxColumns == 1);
        var viewport = FindNearestScroll(pullAll)!;
        ((TextBlock)pullMode.Content).FontSize = 28;
        await WaitForAsync(() => modes.MaxColumns == 2 && viewport.ViewportHeight >= pullAll.ActualHeight);
        Check(pullAll.IsEnabled, "larger mode labels leave room for the form at the same window size");

        window.AppWindow.Resize(new(410, 425));
        await WaitForAsync(() => panel.XamlRoot.Size.Height < 500);
        await SettleAsync();
        double narrowHeight = DialogHeight(dialog);
        double navTop = modes.TransformToVisual(dialog).TransformPoint(default).Y;
        pullAll.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await SettleAsync();
        var commandSpace = Descendants(dialog).OfType<Grid>().Single(item => item.Name == "CommandSpace");
        var closeButton = Descendants(commandSpace).OfType<Button>().Single(item => item.Name == "CloseButton");
        double navDrift = modes.TransformToVisual(dialog).TransformPoint(default).Y - navTop;
        double pullBottom = pullAll.TransformToVisual(viewport).TransformPoint(new(0, pullAll.ActualHeight)).Y;
        Check(narrowHeight > 0 && narrowHeight < desktopHeight &&
            narrowHeight <= panel.XamlRoot.Size.Height && modes.MaxColumns == 2 &&
            viewport.ViewportHeight > 0 && FindNearestScroll(modes) != viewport &&
            Math.Abs(navDrift) < 1 && pullBottom > 0 && pullBottom <= viewport.ViewportHeight + 1 &&
            closeButton.ActualHeight > 0 && Math.Abs(DialogHeight(dialog) - narrowHeight) < 1.1,
            $"large text keeps the mode selector fixed and the pull action reachable (surface {DialogHeight(dialog):F0}, navigation drift {navDrift:F0}, button bottom {pullBottom:F0} in {viewport.ViewportHeight:F0} DIP)");

        ((IInvokeProvider)new ButtonAutomationPeer(pullAll)).Invoke();
        await WaitForAsync(() => sync.LastPull is { } all && all.Guids.SequenceEqual(new[] { owned.Guid, empty.Guid }) &&
            remote.Items.Count == 0 && viewModel.HasManagerNotice);
        Check(sync.LastPull is { Account: "pull-account" } && !pullSelected.IsEnabled && !pullAll.IsEnabled &&
            viewModel.ShowNoPullPlaylists && Math.Abs(DialogHeight(dialog) - narrowHeight) < 1.1,
            "the batch command submits only eligible IDs for the current account and keeps the surface fixed after the list empties");
        modes.SelectedIndex = 0;
        await SettleAsync();
        Check(Math.Abs(DialogHeight(dialog) - narrowHeight) < 1.1 && !viewModel.HasPlaylistPairs,
            "empty paired mode keeps the same short window surface height");
        await CloseAsync(panel, dialog);
        sync.MarkPulled = false;
    }

    private static void LoadResources(string file)
    {
        ToolUtils.Strings = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", file))
            .Root!.Elements("data").ToDictionary(item => item.Attribute("name")!.Value, item => item.Element("value")!.Value);
    }

    private static Grid SelectedConnection(ComboBox picker) => Descendants(picker).OfType<Grid>()
        .FirstOrDefault(grid => ToolTipService.GetToolTip(grid) is string label && AutomationProperties.GetName(grid) == label)
        ?? throw new InvalidOperationException($"No connection label for selected index {picker.SelectedIndex}. " +
            string.Join(" / ", Descendants(picker).OfType<FrameworkElement>().Select(item =>
                $"{item.GetType().Name}:{item.Name}:{AutomationProperties.GetName(item)}:{ToolTipService.GetToolTip(item)}:{(item as TextBlock)?.Text}")));

    private static string SelectedLabel(ComboBox picker) => AutomationProperties.GetName(SelectedConnection(picker));

    private static void Activate(RemoteSyncSettingsControl panel, string method, object? sender)
    {
        DialogHelper.Latest = null;
        typeof(RemoteSyncSettingsControl).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(panel, [sender, new RoutedEventArgs()]);
    }

    private static async Task CloseAsync(RemoteSyncSettingsControl panel, ContentDialog dialog)
    {
        dialog.Hide();
        var open = typeof(RemoteSyncSettingsControl).GetField("_dialogOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await WaitForAsync(() => open.GetValue(panel) is false);
        await SettleAsync();
    }

    private static async Task<ContentDialog> OpenedAsync()
    {
        await WaitForAsync(() => DialogHelper.Latest is { ActualWidth: > 0, XamlRoot: not null });
        await SettleAsync();
        return DialogHelper.Latest!;
    }

    private static double DialogWidth(ContentDialog dialog)
    {
        var background = Descendants(dialog).OfType<FrameworkElement>().FirstOrDefault(item => item.Name == "BackgroundElement");
        return background?.ActualWidth > 0 ? background.ActualWidth : dialog.ActualWidth;
    }

    private static double DialogHeight(ContentDialog dialog) =>
        Descendants(dialog).OfType<FrameworkElement>().Single(item => item.Name == "BackgroundElement").ActualHeight;

    private static T Find<T>(DependencyObject root, string id) where T : DependencyObject =>
        Descendants(root).OfType<T>().First(item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        for (int i = 0, count = VisualTreeHelper.GetChildrenCount(node); i < count; i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private static Task SettleAsync() => Task.Delay(100);

    private void Observe(bool condition, string text) => _results.Add((condition ? "PASS: " : "FAIL: ") + text);

    private void Check(bool condition, string text)
    {
        Observe(condition, text);
        if (!condition) throw new InvalidOperationException(text);
    }
}

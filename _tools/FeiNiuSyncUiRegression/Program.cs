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

            await ExerciseFixedCasesAsync(window, panel, viewModel, sync, db, sources);
            await ExerciseProtocolsAsync(window, panel, viewModel, sync, db, sources, lastFm);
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
        Check(local.SelectedIndex == 0 && remote.SelectedIndex == 0 && publish.Visibility == Visibility.Visible &&
            import.Visibility == Visibility.Visible && preview.Visibility == Visibility.Visible && sync.Writes == 0,
            "default selection leaves publishing, importing and explicit preview available");

        double frameWidth = DialogWidth(dialog);
        double localWidth = local.ActualWidth;
        double remoteWidth = remote.ActualWidth;
        local.SelectedIndex = 1;
        remote.SelectedIndex = 1;
        await viewModel.PreviewBindingCommand.ExecuteAsync(null);
        await SettleAsync();
        Check(viewModel.HasBindingPreview && Math.Abs(DialogWidth(dialog) - frameWidth) < 1.1 &&
            Math.Abs(local.ActualWidth - localWidth) < 1.1 && Math.Abs(remote.ActualWidth - remoteWidth) < 1.1,
            $"long name and preview keep dialog and combo sizes ({frameWidth:F0}, {localWidth:F0}, {remoteWidth:F0} DIP)");
        Check(Descendants(content).OfType<TextBlock>().Any(text =>
            Equals(ToolTipService.GetToolTip(text), LongName) && text.TextTrimming == TextTrimming.CharacterEllipsis),
            "long labels remain available in native tooltips");
        Check(sync.Writes == 0, "selection and preview do not write");

        sync.Playlists = new(new[] { firstLocal, secondLocal with { IsBound = true } }, new[] { firstRemote, secondRemote });
        await viewModel.PublishPlaylistCommand.ExecuteAsync(null);
        await SettleAsync();
        Check(viewModel.LocalPlaylist is { Id: 2, IsBound: true } && viewModel.RemotePlaylist?.Guid == "remote-2" &&
            local.SelectedIndex == 1 && remote.SelectedIndex == 1, "async refresh retains both selected identities");
        Check(publish.Visibility == Visibility.Collapsed && import.Visibility == Visibility.Visible &&
            Math.Abs(DialogWidth(dialog) - frameWidth) < 1.1 && sync.Writes == 1,
            "publish changes action visibility, preserves import and keeps frame size");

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
            viewModel.LocalPlaylists.Length == 2 && viewModel.RemotePlaylists.Length == 2 && sync.Writes == 2,
            "ambiguity dialog selects the first filtered candidates without pairing");
        Check(viewModel.LocalPlaylists.Select(item => item.Disambiguator).SequenceEqual(new[] { "#1", "#2" }) &&
            viewModel.RemotePlaylists.Select(item => item.Disambiguator).SequenceEqual(new[] { "#1", "#2" }) &&
            Descendants(ambiguousContent).OfType<TextBlock>().Any(text =>
                text.Text == "Duplicate" && Equals(ToolTipService.GetToolTip(text), "Duplicate #1")),
            "identical candidate names get visible identifiers and distinct full-name tooltips");
        await viewModel.PreviewBindingCommand.ExecuteAsync(null);
        var permissionHint = Find<TextBlock>(ambiguousContent, "RemoteSyncPreviewPermissionPending");
        Check(viewModel.CanBindPlaylist && permissionHint.Visibility == Visibility.Visible &&
            Descendants(ambiguousContent).OfType<TextBlock>().Any(text =>
                text.Text == "Duplicate (edit permission unconfirmed)"),
            "a tentative pairing discloses unverified permission before any eligible write");
        Find<ComboBox>(ambiguousContent, "RemoteSyncRemotePlaylist").SelectedIndex = 1;
        await SettleAsync();
        Check(!viewModel.CanPreviewBinding && !viewModel.HasBindingPreview &&
            Descendants(ambiguousContent).OfType<TextBlock>().Any(text => text.Text == "Duplicate (read-only)") &&
            sync.Writes == 2, "an explicitly read-only duplicate cannot pair");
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
        Check(sourceBox.Visibility == Visibility.Collapsed && viewModel.ConnectionDescription == ToolUtils.GetString("RemoteSyncNoSources"),
            "no source hides the selector and leaves a visible empty-state description");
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
        sync.Playlists = new(new[] { new RemoteLocalPlaylist(8, "Pair", true, RemoteGuid: "cloud-8") },
            new[] { new RemotePlaylistSummary("cloud-8", "Pair", true, true, true, CanDelete: true) }, sync.AccountKey);
        Activate(panel, "OnManagePlaylists", null);
        var manager = await OpenedAsync();
        var target = viewModel.GetDeleteTarget()!;
        Check(target is { SourceId: 2, LocalId: 8, RemoteGuid: "cloud-8", AccountKey: "account-2" },
            "confirmation captures the displayed local and remote pair and its source account");
        sync.AccountKey = "replacement-account";
        Check(!await viewModel.DeleteBothAsync(target) && sync.LastDeletion is null,
            "a changed account invalidates an already displayed delete confirmation");
        sync.AccountKey = "account-2";
        Check(await viewModel.DeleteBothAsync(target) && sync.LastDeletion == (2, 8, "cloud-8", "account-2"),
            "explicit deletion passes the exact confirmed pair to the guarded service");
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
        sync.Statuses[2] = new(LastSuccessUtc: DateTime.UtcNow, Pending: 2, Conflicts: 3,
            PlaybackPending: 4, PlaybackUncertain: 5, PlaybackUnsent: 6, SourceId: 2);
        sources.NotifySourcesChanged();
        await WaitForAsync(() => viewModel.Connections.Length == 4 && viewModel.CanEdit);
        var picker = Find<ComboBox>(panel, "RemoteSyncSource");
        var notice = Find<InfoBar>(panel, "RemoteSyncLastFmNotice");
        var favorite = Find<ToggleSwitch>(panel, "RemoteSyncFavorites");
        var playlists = Find<ToggleSwitch>(panel, "RemoteSyncPlaylists");
        var playback = Find<ToggleSwitch>(panel, "RemoteSyncPlayback");
        picker.SelectedIndex = 0;
        await SettleAsync();
        Check(SelectedLabel(picker) == "Fnos · FeiNiu Music" && favorite.IsOn && playlists.IsOn && playback.IsOn,
            "multi-connection selector lists supported protocols and retains FeiNiu settings");
        picker.SelectedIndex = 1;
        await SettleAsync();
        Check(SelectedLabel(picker) == "Living room · Jellyfin" && !favorite.IsOn && playlists.IsOn && !playback.IsOn
            && viewModel.StatusDescription.Contains("Last successful sync")
            && viewModel.StatusDescription.Contains("Pending delivery (2)")
            && viewModel.StatusDescription.Contains("Conflicts (3)")
            && viewModel.StatusDescription.Contains("4 pending · 5 unconfirmed · 6 not sent"),
            "Jellyfin switch restores its own settings and pending, conflict, playback and success summary");

        sync.Playlists = new(new[] { new RemoteLocalPlaylist(8, "Shared", true, RemoteGuid: "shared") },
            new[] { new RemotePlaylistSummary("shared", "Shared", true, false, true, CanDelete: false) }, sync.AccountKey);
        Activate(panel, "OnManagePlaylists", null);
        var manager = await OpenedAsync();
        var managerContent = (DependencyObject)manager.Content;
        var delete = Find<Button>(managerContent, "RemoteSyncDeleteBoth");
        Check(delete.Visibility == Visibility.Visible && !delete.IsEnabled && viewModel.GetDeleteTarget() is null
            && !viewModel.HasUnverifiedRemotePlaylist
            && Descendants(managerContent).OfType<TextBlock>().Any(text => text.Text == "Shared (paired) (shared, editable)"),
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
            && !favorite.IsOn && !playlists.IsOn && !playback.IsOn,
            $"long Navidrome connection retains full tooltip and stable width at {picker.ActualWidth:F0} DIP");
        int before = sync.SettingsWrites;
        lastFm.SetStatus(false, true);
        playback.IsOn = true;
        await WaitForAsync(() => sync.SettingsWrites == before + 1);
        Check(!notice.IsOpen && sync.GetSettings(3).PlaybackEnabled, "Navidrome playback saves immediately and unauthenticated Last.fm stays hidden");
        await Task.Run(() => lastFm.SetStatus(true, true));
        await WaitForAsync(() => notice.IsOpen);
        Check(notice.Severity == InfoBarSeverity.Informational && notice.Visibility == Visibility.Visible
            && notice.Message == ToolUtils.GetString("RemoteSyncLastFmNotice"),
            "Last.fm on a worker thread opens the informational notice through the UI dispatcher");
        lastFm.SetStatus(true, false);
        await WaitForAsync(() => !notice.IsOpen);
        lastFm.SetStatus(true, true);
        await WaitForAsync(() => notice.IsOpen);
        playback.IsOn = false;
        await WaitForAsync(() => !notice.IsOpen && sync.SettingsWrites == before + 2);
        playback.IsOn = true;
        await WaitForAsync(() => notice.IsOpen && sync.SettingsWrites == before + 3);

        picker.SelectedIndex = 3;
        await SettleAsync();
        Check(SelectedLabel(picker) == "Offline · Navidrome (disabled)" && !notice.IsOpen && !playback.IsEnabled,
            "disabled connection is selectable and labeled, and its edits and Last.fm notice are inactive");
        picker.SelectedIndex = 1;
        await SettleAsync();
        Check(!notice.IsOpen && !playback.IsOn && sync.SettingsWrites == before + 3,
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
        Check(!notice.IsOpen && viewModel.SelectedSource?.Id == 3 && playback.IsOn,
            "reattaching restores the selected account and checks the latest Last.fm state");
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

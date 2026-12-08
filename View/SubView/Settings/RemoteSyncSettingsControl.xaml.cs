using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.SubView.Settings;

public sealed partial class RemoteSyncSettingsControl : UserControl
{
    private const double DialogWidth = 480;
    private const double PlaylistDialogHeight = 560;
    private const double DialogSides = 32;
    private const double DialogContentPadding = 48;
    private bool _dialogOpen;
    private long _viewSession;
    private ContentDialog? _activeDialog;
    public RemoteSyncViewModel ViewModel { get; }

    public RemoteSyncSettingsControl()
    {
        ViewModel = App.Services.GetRequiredService<RemoteSyncViewModel>();
        InitializeComponent();
    }

    private void OnLoaded(object sender, RoutedEventArgs args) => ViewModel.Attach(DispatcherQueue);
    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _viewSession++;
        ViewModel.Detach();
        _activeDialog?.Hide();
    }

    private async void OnManagePlaylists(object sender, RoutedEventArgs args) =>
        await OpenDialogAsync(session => ShowPlaylistsAsync(session));

    private async void OnPushNow(object sender, RoutedEventArgs args) =>
        await OpenDialogAsync(ShowPushConfirmAsync);

    private async void OnIssueAction(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: RemoteSyncIssueRow row }) return;
        switch (row.Issue.Kind)
        {
            case "SameName": await OpenDialogAsync(session => ShowPlaylistsAsync(session, row)); break;
            case "TrackChoice": await OpenDialogAsync(session => ShowTrackChoicesAsync(session, row)); break;
            case "Unavailable":
            case "Verification": await ViewModel.ResolveIssueAsync(row, RemoteIssueResolution.KeepLocal); break;
            default: await OpenDialogAsync(session => ReviewIssueAsync(session, row)); break;
        }
    }

    private async Task OpenDialogAsync(Func<long, Task> show)
    {
        if (_dialogOpen || !IsLoaded || !ViewModel.CanEdit || XamlRoot is null) return;
        _dialogOpen = true;
        try { await show(_viewSession); }
        finally { _dialogOpen = false; }
    }

    private bool IsCurrent(long session) => IsLoaded && _viewSession == session;

    private async Task<ContentDialogResult> ShowOwnedDialogAsync(long session, ContentDialog dialog, XamlRoot root)
    {
        if (!IsCurrent(session) || XamlRoot != root) return ContentDialogResult.None;
        _activeDialog = dialog;
        try { return await dialog.ShowThemedAsync(root); }
        finally { _activeDialog = null; }
    }

    private async Task ShowPlaylistsAsync(long session, RemoteSyncIssueRow? row = null)
    {
        if (!await ViewModel.PreparePlaylistManagerAsync(row)) return;
        try
        {
            if (!IsCurrent(session) || XamlRoot is not { } root) return;
            var content = new RemotePlaylistSettingsDialogContent(ViewModel);
            var dialog = NewDialog(root, Text(row is null ? "RemoteSyncOtherPlaylists" : "RemoteSyncChoosePlaylists"), content);
            // Stretch the dialog surface up to this height. WinUI limits it to the space in XamlRoot.
            dialog.FullSizeDesired = true;
            dialog.Resources["ContentDialogMaxHeight"] = PlaylistDialogHeight;
            dialog.Resources["ContentDialogMinHeight"] = 0d;
            RemotePlaylistDeleteTarget? deleteTarget = null;
            content.DeleteRequested += (_, _) =>
            {
                deleteTarget = ViewModel.GetDeleteTarget();
                if (deleteTarget is not null) dialog.Hide();
            };
            do
            {
                deleteTarget = null;
                await ShowOwnedDialogAsync(session, dialog, root);
                if (!IsCurrent(session) || deleteTarget is not { } target || target != ViewModel.GetDeleteTarget()) return;

                string label = Text("RemoteSyncDeleteBoth");
                var confirmationMessage = new ScrollViewer
                {
                    MaxHeight = 280,
                    Content = new TextBlock
                    {
                        Text = string.Format(Text("RemoteSyncDeleteBothConfirm"), target.LocalName, target.RemoteName),
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                var confirmation = NewDialog(root, label, confirmationMessage);
                confirmation.PrimaryButtonText = label;
                if (await ShowOwnedDialogAsync(session, confirmation, root) == ContentDialogResult.Primary
                    && IsCurrent(session) && await ViewModel.DeleteBothAsync(target))
                    return;
            } while (IsCurrent(session) && XamlRoot == root && ViewModel.CanEditPlaylist);
        }
        finally { ViewModel.ClosePlaylistManager(); }
    }

    private async Task ShowPushConfirmAsync(long session)
    {
        if (ViewModel.GetPushTarget() is not { } target || XamlRoot is not { } root) return;
        string label = Text("RemoteSyncPushNow");
        var message = new ScrollViewer
        {
            MaxHeight = 280,
            Content = new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture, Text("RemoteSyncPushConfirm"), target.SourceName),
                TextWrapping = TextWrapping.Wrap
            }
        };
        var confirmation = NewDialog(root, label, message);
        confirmation.PrimaryButtonText = label;
        if (await ShowOwnedDialogAsync(session, confirmation, root) == ContentDialogResult.Primary
            && IsCurrent(session))
            await ViewModel.PushNowAsync(target);
    }

    private async Task ShowTrackChoicesAsync(long session, RemoteSyncIssueRow row)
    {
        var tracks = await ViewModel.GetTrackChoicesAsync(row);
        if (tracks is null || !IsCurrent(session) || XamlRoot is not { } root) return;
        var repeatedNames = tracks.GroupBy(track => track.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var picker = new ListView
        {
            MaxHeight = 300,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            SelectionMode = ListViewSelectionMode.Single
        };
        foreach (var track in tracks)
        {
            string label = repeatedNames.Contains(track.Name)
                ? $"{track.Name} ({track.Guid[Math.Max(0, track.Guid.Length - 8)..]})" : track.Name;
            var text = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(text, label);
            picker.Items.Add(text);
        }
        var dialog = NewDialog(root, row.Title, tracks.Count == 0 ? Text("RemoteSyncNoTrackChoices") : picker);
        if (tracks.Count > 0)
        {
            AutomationProperties.SetName(picker, Text("RemoteSyncTrackChoice"));
            AutomationProperties.SetAutomationId(picker, "RemoteSyncTrackChoice");
            dialog.PrimaryButtonText = Text("RemoteSyncChooseTrack");
            picker.SelectedIndex = 0;
            dialog.IsPrimaryButtonEnabled = true;
            picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedIndex >= 0;
        }
        if (await ShowOwnedDialogAsync(session, dialog, root) == ContentDialogResult.Primary
            && IsCurrent(session) && picker.SelectedIndex >= 0)
            await ViewModel.ChooseTrackAsync(row, tracks[picker.SelectedIndex]);
    }

    private async Task ReviewIssueAsync(long session, RemoteSyncIssueRow row)
    {
        if (XamlRoot is not { } root) return;
        var layout = new StackPanel { Spacing = 8 };
        layout.Children.Add(new TextBlock { Text = row.Description, TextWrapping = TextWrapping.Wrap });
        var dialog = NewDialog(root, row.Title, layout);
        RemoteIssueResolution? resolution = null;
        bool findPlaylist = false;

        void AddAction(string label, Action choose)
        {
            var button = new Button { Content = Text(label), HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) =>
            {
                choose();
                dialog.Hide();
            };
            layout.Children.Add(button);
        }

        var issue = row.Issue;
        if (issue.Kind == "Create") AddAction("RemoteSyncChoosePlaylists", () => findPlaylist = true);
        if (issue.Kind == "Delete" && !issue.CanRetry && ViewModel.CanManagePlaylists)
            AddAction("RemoteSyncOtherPlaylists", () => findPlaylist = true);
        if (issue.CanKeepLocal) AddAction("RemoteSyncKeepLocal", () => resolution = RemoteIssueResolution.KeepLocal);
        if (issue.CanUseRemote) AddAction("RemoteSyncUseRemote", () => resolution = RemoteIssueResolution.UseRemote);
        if (issue.CanRetry) AddAction("RemoteSyncRetryIssue", () => resolution = RemoteIssueResolution.Retry);

        await ShowOwnedDialogAsync(session, dialog, root);
        if (!IsCurrent(session)) return;
        if (findPlaylist) await ShowPlaylistsAsync(session, issue.Kind == "Delete" ? null : row);
        else if (resolution is { } choice) await ViewModel.ResolveIssueAsync(row, choice);
    }

    private static ContentDialog NewDialog(XamlRoot root, string title, object content)
    {
        var heading = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(heading, title);
        var body = new Grid();
        body.Children.Add(content is string message ? new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap } : (UIElement)content);
        var dialog = new ContentDialog
        {
            Title = heading,
            Content = body,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CloseButtonText = Text("CloseButton"),
            DefaultButton = ContentDialogButton.Close
        };
        dialog.Resources["ContentDialogMinWidth"] = 0d;
        dialog.Resources["ContentDialogMaxWidth"] = DialogWidth;
        void Resize()
        {
            double width = Math.Clamp(root.Size.Width - DialogSides, 1, DialogWidth);
            dialog.Width = width;
            body.Width = Math.Max(0, width - DialogContentPadding);
        }
        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();
        Resize();
        dialog.Opened += (_, _) => root.Changed += OnRootChanged;
        dialog.Closed += (_, _) => root.Changed -= OnRootChanged;
        return dialog;
    }

    private static string Text(string key) => ToolUtils.GetString(key);
}

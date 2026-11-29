using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.SubView.Settings;

public sealed partial class FeiNiuSyncSettingsControl : UserControl
{
    private const double DialogWidth = 480;
    private const double DialogSides = 32;
    private const double DialogContentPadding = 48;
    private bool _dialogOpen;
    public FeiNiuSyncViewModel ViewModel { get; }

    public FeiNiuSyncSettingsControl()
    {
        ViewModel = App.Services.GetRequiredService<FeiNiuSyncViewModel>();
        InitializeComponent();
    }

    private void OnLoaded(object sender, RoutedEventArgs args) => ViewModel.Attach(DispatcherQueue);
    private void OnUnloaded(object sender, RoutedEventArgs args) => ViewModel.Detach();

    private async void OnManagePlaylists(object sender, RoutedEventArgs args) => await OpenDialogAsync(() => ShowPlaylistsAsync());

    private async void OnIssueAction(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: FeiNiuSyncIssueRow row }) return;
        switch (row.Issue.Kind)
        {
            case "SameName": await OpenDialogAsync(() => ShowPlaylistsAsync(row)); break;
            case "TrackChoice": await OpenDialogAsync(() => ShowTrackChoicesAsync(row)); break;
            case "Unavailable":
            case "Verification": await ViewModel.ResolveIssueAsync(row, FeiNiuIssueResolution.KeepLocal); break;
            default: await OpenDialogAsync(() => ReviewIssueAsync(row)); break;
        }
    }

    private async Task OpenDialogAsync(Func<Task> show)
    {
        if (_dialogOpen || !ViewModel.CanEdit || XamlRoot is null) return;
        _dialogOpen = true;
        try { await show(); }
        finally { _dialogOpen = false; }
    }

    private async Task ShowPlaylistsAsync(FeiNiuSyncIssueRow? row = null)
    {
        if (!await ViewModel.PreparePlaylistManagerAsync(row)) return;
        try
        {
            if (XamlRoot is not { } root) return;
            var content = new FeiNiuPlaylistSettingsDialogContent(ViewModel);
            var dialog = NewDialog(root, Text(row is null ? "FeiNiuSyncOtherPlaylists" : "FeiNiuSyncChoosePlaylists"), content);
            bool deleteRequested = false;
            content.DeleteRequested += (_, _) =>
            {
                deleteRequested = true;
                dialog.Hide();
            };
            do
            {
                deleteRequested = false;
                await dialog.ShowThemedAsync(root);
                if (!deleteRequested || !ViewModel.CanDeleteBoth || ViewModel.LocalPlaylist is not { } local) return;

                string label = Text("FeiNiuSyncDeleteBoth");
                var confirmation = NewDialog(root, label, string.Format(Text("FeiNiuSyncDeleteBothConfirm"), local.Name));
                confirmation.PrimaryButtonText = label;
                if (await confirmation.ShowThemedAsync(root) == ContentDialogResult.Primary)
                {
                    await ViewModel.DeleteBothAsync(local.Id);
                    return;
                }
            } while (XamlRoot == root && ViewModel.CanEditPlaylist);
        }
        finally { ViewModel.ClosePlaylistManager(); }
    }

    private async Task ShowTrackChoicesAsync(FeiNiuSyncIssueRow row)
    {
        var tracks = await ViewModel.GetTrackChoicesAsync(row);
        if (tracks is null || XamlRoot is not { } root) return;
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
        var dialog = NewDialog(root, row.Title, tracks.Count == 0 ? Text("FeiNiuSyncNoTrackChoices") : picker);
        if (tracks.Count > 0)
        {
            AutomationProperties.SetName(picker, Text("FeiNiuSyncTrackChoice"));
            AutomationProperties.SetAutomationId(picker, "FeiNiuSyncTrackChoice");
            dialog.PrimaryButtonText = Text("FeiNiuSyncChooseTrack");
            picker.SelectedIndex = 0;
            dialog.IsPrimaryButtonEnabled = true;
            picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedIndex >= 0;
        }
        if (await dialog.ShowThemedAsync(root) == ContentDialogResult.Primary && picker.SelectedIndex >= 0)
            await ViewModel.ChooseTrackAsync(row, tracks[picker.SelectedIndex]);
    }

    private async Task ReviewIssueAsync(FeiNiuSyncIssueRow row)
    {
        if (XamlRoot is not { } root) return;
        var layout = new StackPanel { Spacing = 8 };
        layout.Children.Add(new TextBlock { Text = row.Description, TextWrapping = TextWrapping.Wrap });
        var dialog = NewDialog(root, row.Title, layout);
        FeiNiuIssueResolution? resolution = null;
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
        if (issue.Kind == "Create") AddAction("FeiNiuSyncChoosePlaylists", () => findPlaylist = true);
        if (issue.CanKeepLocal) AddAction("FeiNiuSyncKeepLocal", () => resolution = FeiNiuIssueResolution.KeepLocal);
        if (issue.CanUseRemote) AddAction("FeiNiuSyncUseRemote", () => resolution = FeiNiuIssueResolution.UseRemote);
        if (issue.CanRetry) AddAction("FeiNiuSyncRetryIssue", () => resolution = FeiNiuIssueResolution.Retry);

        await dialog.ShowThemedAsync(root);
        if (findPlaylist) await ShowPlaylistsAsync(row);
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

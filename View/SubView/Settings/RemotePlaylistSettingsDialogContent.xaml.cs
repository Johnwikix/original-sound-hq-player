using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.SubView.Settings;

public sealed partial class RemotePlaylistSettingsDialogContent : UserControl
{
    public RemoteSyncViewModel ViewModel { get; }
    internal event EventHandler? DeleteRequested;

    public RemotePlaylistSettingsDialogContent(RemoteSyncViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Keep both pickers the same width as the selected label changes, including in a resized dialog.
        double width = Math.Clamp(args.NewSize.Width - 32, 0, 232);
        LocalPicker.Width = width;
        RemotePicker.Width = width;
    }

    private void OnDeleteBoth(object sender, RoutedEventArgs args) => DeleteRequested?.Invoke(this, EventArgs.Empty);
}

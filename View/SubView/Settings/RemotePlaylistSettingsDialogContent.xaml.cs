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
        bool wide = args.NewSize.Width >= 400;
        Navigation.MaxColumns = wide ? 3 : 1;
        PairList.MaxHeight = wide ? 280 : 176;
    }

    private void OnDeleteBoth(object sender, RoutedEventArgs args) => DeleteRequested?.Invoke(this, EventArgs.Empty);
}

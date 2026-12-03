using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.SubView.Settings;

public sealed partial class RemotePlaylistSettingsDialogContent : UserControl
{
    private const double MinimumFormHeight = 96;
    public RemoteSyncViewModel ViewModel { get; }
    internal event EventHandler? DeleteRequested;

    public RemotePlaylistSettingsDialogContent(RemoteSyncViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    private int GetFormRow(bool showPairs) => showPairs ? 1 : 0;

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double remaining = args.NewSize.Height - Navigation.ActualHeight - Navigation.Margin.Bottom;
        SetNavigationLayout(args.NewSize.Width, remaining < MinimumFormHeight);
    }

    private void OnBodySizeChanged(object sender, SizeChangedEventArgs args)
    {
        // 已配对模式给列表至少留一半空间，较长的操作说明在列表下方滚动。
        PairActionsRow.MaxHeight = args.NewSize.Height / 2;
        // 字号或标签换行也会挤压正文，此时对话框自身可能没有发生 SizeChanged。
        if (args.NewSize.Height < MinimumFormHeight && Navigation.Visibility == Visibility.Visible)
            SetNavigationLayout(args.NewSize.Width, compact: true);
    }

    private void SetNavigationLayout(double width, bool compact)
    {
        Navigation.MaxColumns = compact || width >= 400 ? 2 : 1;
        double maxWidth = compact ? Math.Max(0, (width - 8) / 2) : double.PositiveInfinity;
        foreach (RadioButton option in Navigation.Items)
        {
            option.MaxWidth = maxWidth;
            var label = (TextBlock)option.Content;
            label.MaxLines = compact ? 1 : 0;
            ToolTipService.SetToolTip(option, compact ? label.Text : null);
        }
    }

    private void OnDeleteBoth(object sender, RoutedEventArgs args) => DeleteRequested?.Invoke(this, EventArgs.Empty);
}

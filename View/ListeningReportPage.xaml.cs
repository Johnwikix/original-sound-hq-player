using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.ComponentModel;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View;

public sealed partial class ListeningReportPage : Page
{
    private readonly AppViewModel _shell = App.Services.GetRequiredService<AppViewModel>();
    private readonly UISettings _motionSettings = new();
    private bool _previousBackEnabled;
    internal ListeningReportPreviewDialog? PreviewDialog { get; private set; }

    public ListeningReportViewModel ViewModel { get; } = App.Services.GetRequiredService<ListeningReportViewModel>();

    private string[] BreadcrumbItems { get; } = [ToolUtils.GetString("StatsTitle"), ToolUtils.GetString("ListeningReportTitle")];

    public ListeningReportPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _previousBackEnabled = _shell.IsBackBtnEnable;
        Frame.Navigated += FrameNavigated;
        ViewModel.PropertyChanged += ReportPropertyChanged;
        ViewModel.Activate();
        UpdateShellBack();
    }

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        if (PreviewDialog is not null) e.Cancel = true;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Frame.Navigated -= FrameNavigated;
        ViewModel.PropertyChanged -= ReportPropertyChanged;
        ViewModel.Deactivate();
        _shell.IsBackBtnEnable = _previousBackEnabled;
        base.OnNavigatedFrom(e);
    }

    internal bool CanNavigateBack => Frame?.CanGoBack == true;

    internal void NavigateBack()
    {
        if (PreviewDialog is { } dialog)
        {
            if (!ViewModel.IsSaving) dialog.Hide();
            return;
        }
        // Frame reverses the slide transition recorded when the report was opened.
        if (CanNavigateBack) Frame.GoBack();
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0) NavigateBack();
    }

    private void FrameNavigated(object sender, NavigationEventArgs e) => UpdateShellBack();

    private void UpdateShellBack() => _shell.IsBackBtnEnable = CanNavigateBack;

    private void ReportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ViewModel.IsLoading) || ViewModel.IsLoading || !IsLoaded || !_motionSettings.AnimationsEnabled)
            return;

        var result = ViewModel.Presentation is null ? ReportStatus : ReportCards;
        if (result.Visibility != Visibility.Visible) return;

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(result);
            using var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0, 0.82f);
            fade.InsertKeyFrame(1, 1);
            fade.Duration = TimeSpan.FromMilliseconds(160);
            visual.StartAnimation(nameof(visual.Opacity), fade);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            App.GetLogger<ListeningReportPage>().LogDebug(ex, "听歌报告内容淡入不可用");
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanPreview || PreviewDialog is not null) return;
        var dialog = new ListeningReportPreviewDialog(ViewModel) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
        PreviewDialog = dialog;
        try
        {
            ViewModel.BeginPreview(dialog.CaptureAsync);
            await dialog.ShowWithLayoutAsync();
        }
        finally
        {
            ViewModel.EndPreview();
            dialog.ReleasePreview();
            PreviewDialog = null;
        }
    }
}

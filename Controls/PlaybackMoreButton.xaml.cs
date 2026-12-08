using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.Controls;

public sealed partial class PlaybackMoreButton : UserControl
{
    private readonly string _outputDeviceGroup = Guid.NewGuid().ToString("N");
    private IDisposable? _session;
    private bool _menuOpen;
    private bool _editingCurve;

    public DspSettingsViewModel ViewModel { get; } = App.Services.GetRequiredService<DspSettingsViewModel>();
    public FavoriteM3u8TransferViewModel FavoriteTransfer { get; } = App.Services.GetRequiredService<FavoriteM3u8TransferViewModel>();

    public PlaybackMoreButton()
    {
        InitializeComponent();

        // WinUI tracks radio groups per UI thread, including menus from other playback bars.
        AssignRadioGroup(QuickPresets);
        AssignRadioGroup(UpsamplingOptions);
        AssignRadioGroup(PlaybackRateOptions);
    }

    private static void AssignRadioGroup(MenuFlyoutSubItem submenu)
    {
        string group = Guid.NewGuid().ToString("N");
        foreach (RadioMenuFlyoutItem item in submenu.Items)
            item.GroupName = group;
    }

    public static bool IsOptionSelected(int currentIndex, int itemIndex) => currentIndex == itemIndex;

    private async void OnMenuOpening(object sender, object args)
    {
        _menuOpen = true;
        _session ??= App.Services.GetRequiredService<EditorSessions>().Attach(ViewModel.StopAsync);
        _ = ViewModel.OnViewLoadedAsync(trackCorrectionDevices: false);
        await Task.WhenAll(RefreshOutputDeviceMenuAsync(), FavoriteTransfer.RefreshMenuAsync());
    }

    private async Task RefreshOutputDeviceMenuAsync()
    {
        var refresh = ViewModel.AppViewModel.RefreshOutputDevicesAsync();
        UpdateOutputDeviceMenu();
        if (refresh.IsCompletedSuccessfully) return;

        await refresh;
        if (_menuOpen) UpdateOutputDeviceMenu();
    }

    private void UpdateOutputDeviceMenu()
    {
        var app = ViewModel.AppViewModel;
        var devices = app.BassOutputDevices;
        var items = OutputDeviceOptions.Items;

        // Preserve the submenu's items and focus when enumeration returns the same options.
        bool devicesChanged = items.Count != devices.Count;
        for (int index = 0; !devicesChanged && index < devices.Count; index++)
            devicesChanged = !ReferenceEquals(items[index].Tag, devices[index]);

        if (devicesChanged)
        {
            items.Clear();
            foreach (var device in devices)
            {
                var item = new RadioMenuFlyoutItem
                {
                    GroupName = _outputDeviceGroup,
                    Text = device.Tag,
                    Tag = device,
                    IsEnabled = device.IsAvailable
                };
                item.Click += SelectOutputDevice_Click;
                items.Add(item);
            }
        }

        foreach (RadioMenuFlyoutItem item in items)
        {
            bool isSelected = ReferenceEquals(item.Tag, app.SelectedDevice);
            if (item.IsChecked != isSelected) item.IsChecked = isSelected;
        }
        OutputDeviceOptions.IsEnabled = items.Count > 0;
    }

    private void SelectOutputDevice_Click(object sender, RoutedEventArgs args)
    {
        if (sender is RadioMenuFlyoutItem { Tag: BassOutputDevice device })
            ViewModel.AppViewModel.SelectedDevice = device;
    }

    private void OnMenuClosed(object sender, object args)
    {
        _menuOpen = false;
        // Keep the editor active until the menu item finishes dispatching its selection.
        DispatcherQueue.TryEnqueue(async () => await EndSessionIfIdleAsync());
    }

    private async void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _menuOpen = false;
        MoreButton.Flyout.Hide();
        await EndSessionIfIdleAsync();
    }

    private async Task EndSessionIfIdleAsync()
    {
        if (_menuOpen || _editingCurve || _session is not { } session) return;

        _session = null;
        try { await ViewModel.OnViewUnloadedAsync(); }
        finally { session.Dispose(); }
    }

    private async void ImportFavorites_Click(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is { } root) await FavoriteTransfer.ImportAsync(new FavoriteM3u8Dialogs(root));
    }

    private async void ExportFavorites_Click(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is { } root) await FavoriteTransfer.ExportAsync(new FavoriteM3u8Dialogs(root));
    }

    private async void OpenEqualizer_Click(object sender, RoutedEventArgs args) =>
        await App.Services.GetRequiredService<LibraryNavigationService>().ShowEqualizerAsync();

    private void ApplyPreset_Click(object sender, RoutedEventArgs args) =>
        ViewModel.QuickPresetIndex = QuickPresets.Items.IndexOf((MenuFlyoutItemBase)sender);

    private void SelectUpsampling_Click(object sender, RoutedEventArgs args) =>
        ViewModel.SelectUpsampling(UpsamplingOptions.Items.IndexOf((MenuFlyoutItemBase)sender));

    private void SelectPlaybackRate_Click(object sender, RoutedEventArgs args) =>
        ViewModel.SelectPlaybackRate(PlaybackRateOptions.Items.IndexOf((MenuFlyoutItemBase)sender));

    private async void EditCurve_Click(object sender, RoutedEventArgs args)
    {
        if (_editingCurve || !ViewModel.CanEditCorrection || XamlRoot is null) return;

        _editingCurve = true;
        try
        {
            _ = ViewModel.StartTrackingCorrectionDevicesAsync();
            await ConvolutionCurveDialog.ShowEditorAsync(ViewModel, this);
        }
        finally
        {
            _editingCurve = false;
            await EndSessionIfIdleAsync();
        }
    }
}

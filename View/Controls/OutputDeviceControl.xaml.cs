using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class OutputDeviceControl : UserControl
{
    public static readonly DependencyProperty ActualOutputVisibilityProperty = DependencyProperty.Register(
        nameof(ActualOutputVisibility), typeof(Visibility), typeof(OutputDeviceControl), new PropertyMetadata(Visibility.Visible));

    public Visibility ActualOutputVisibility
    {
        get => (Visibility)GetValue(ActualOutputVisibilityProperty);
        set => SetValue(ActualOutputVisibilityProperty, value);
    }

    public AppViewModel ViewModel { get; } = App.Services.GetRequiredService<AppViewModel>();

    public OutputDeviceControl()
    {
        InitializeComponent();
    }

    internal OutputDeviceControl(bool compact) : this()
    {
        if (!compact) return;

        Grid.SetColumnSpan(OutputDeviceLabel, 1);
        OutputDeviceLabel.Style = (Style)Resources["TaskbarDeviceLabelStyle"];

        Grid.SetRow(OutputDeviceComboBox, 0);
        Grid.SetColumnSpan(OutputDeviceComboBox, 1);
        Grid.SetColumn(OutputDeviceComboBox, 1);
        OutputDeviceComboBox.Style = (Style)Resources["TaskbarDevicePickerStyle"];
        OutputDeviceComboBox.ItemTemplate = (DataTemplate)Resources["TaskbarDeviceTemplate"];
    }

    internal Task RefreshDevicesAsync() => ViewModel.RefreshOutputDevicesAsync();

    private void OnLoaded(object sender, RoutedEventArgs e) => Bindings.Update();

    private void OnUnloaded(object sender, RoutedEventArgs e) => Bindings.StopTracking();
}

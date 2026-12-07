using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class FavoriteM3u8Notice : UserControl
{
    public FavoriteM3u8TransferViewModel ViewModel { get; } = App.Services.GetRequiredService<FavoriteM3u8TransferViewModel>();

    public FavoriteM3u8Notice() => InitializeComponent();

    private async void Details_Click(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is { } root) await ViewModel.ShowResultDetailsAsync(new FavoriteM3u8Dialogs(root));
    }
}

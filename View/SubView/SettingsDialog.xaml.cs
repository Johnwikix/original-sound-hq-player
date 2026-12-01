using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Foundation.Collections;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Controls;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinUIMusicPlayer.View.SubView
{
    public sealed partial class SettingsDialog : ContentDialog
    {
        public AppViewModel VM { get; }
        public PlaybackTransitionsViewModel PlaybackTransitions { get; }
        public SettingsDialog(AppViewModel appViewModel)
        {
            InitializeComponent();
            VM = appViewModel;
            PlaybackTransitions = App.Services.GetRequiredService<PlaybackTransitionsViewModel>();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            this.Hide();
        }

        private async void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args) =>
            await OutputDevicePicker.RefreshDevicesAsync();
    }
}

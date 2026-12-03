using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinUIMusicPlayer.ViewModel;
using ZLinq;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class EmptyLibraryControl : UserControl
{
    public MusicBrowseViewModel ViewModel { get; } = App.Services.GetRequiredService<MusicBrowseViewModel>();

    public EmptyLibraryControl() => InitializeComponent();

    private void DropTarget_DragOver(object sender, DragEventArgs args)
    {
        bool accept = ViewModel.DropFoldersFromEmptyCommand.CanExecute(null)
            && args.DataView.Contains(StandardDataFormats.StorageItems);
        args.AcceptedOperation = accept ? DataPackageOperation.Link : DataPackageOperation.None;
        DropOverlay.Visibility = accept ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DropTarget_DragLeave(object sender, DragEventArgs args) => DropOverlay.Visibility = Visibility.Collapsed;

    private void DropTarget_Unloaded(object sender, RoutedEventArgs args) => DropOverlay.Visibility = Visibility.Collapsed;

    private async void DropTarget_Drop(object sender, DragEventArgs args)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        var command = ViewModel.DropFoldersFromEmptyCommand;
        if (!command.CanExecute(null) || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            var folders = items.AsValueEnumerable().Where(item => item.IsOfType(StorageItemTypes.Folder)).ToList();
            if (folders.Count > 0 && command.CanExecute(folders))
                await command.ExecuteAsync(folders);
        }
        catch (Exception ex)
        {
            App.GetLogger<EmptyLibraryControl>().LogError(ex, "空曲库占位区拖放文件夹失败");
        }
    }
}

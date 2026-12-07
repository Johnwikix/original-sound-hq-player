using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.View.SubView;

internal sealed class FavoriteM3u8Dialogs(XamlRoot root) : IFavoriteM3u8Dialogs
{
    public async Task<string?> PickImportFileAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var picker = new FileOpenPicker(root.ContentIslandEnvironment.AppWindowId);
        picker.FileTypeFilter.Add(".m3u8");
        return (await picker.PickSingleFileAsync().AsTask(token))?.Path;
    }

    public async Task<string?> PickExportFileAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var picker = new FileSavePicker(root.ContentIslandEnvironment.AppWindowId)
        {
            SuggestedFileName = ToolUtils.GetString("FavoriteM3u8FileName"),
            DefaultFileExtension = ".m3u8"
        };
        picker.FileTypeChoices.Add(ToolUtils.GetString("M3u8FileType"), [".m3u8"]);
        return (await picker.PickSaveFileAsync().AsTask(token))?.Path;
    }

    private async Task<string?> PickMappingDirectoryAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var picker = new FolderPicker(root.ContentIslandEnvironment.AppWindowId)
        {
            Title = ToolUtils.GetString("FavoriteM3u8MappingDestination")
        };
        return (await picker.PickSingleFolderAsync().AsTask(token))?.Path;
    }

    public Task<bool> ReviewAsync(FavoriteM3u8ReviewViewModel review, CancellationToken token) =>
        ReviewAsync(review, PickMappingDirectoryAsync, token);

    internal async Task<bool> ReviewAsync(FavoriteM3u8ReviewViewModel review,
        Func<CancellationToken, Task<string?>> pickDirectory, CancellationToken token)
    {
        using var mappingCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var content = new FavoriteM3u8ReviewContent(review, pickDirectory, mappingCancellation.Token);
        var dialog = new ContentDialog
        {
            Title = ToolUtils.GetString(review.IsImport ? "FavoriteM3u8ImportTitle" : "FavoriteM3u8ExportTitle"),
            Content = content,
            PrimaryButtonText = review.PrimaryText,
            CloseButtonText = ToolUtils.GetString("FavoriteM3u8Cancel"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = review.CanConfirm
        };
        void UpdatePrimary(object? _, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(review.CanConfirm) or nameof(review.PrimaryText))
            {
                dialog.IsPrimaryButtonEnabled = review.CanConfirm;
                dialog.PrimaryButtonText = review.PrimaryText;
            }
        }
        review.PropertyChanged += UpdatePrimary;
        try
        {
            return await ShowAsync(dialog, token) == ContentDialogResult.Primary && review.CanConfirm;
        }
        finally
        {
            review.PropertyChanged -= UpdatePrimary;
            mappingCancellation.Cancel();
            await content.MappingCompletion;
        }
    }

    public async Task ShowDetailsAsync(FavoriteM3u8ReviewViewModel review, CancellationToken token)
    {
        var dialog = new ContentDialog
        {
            Title = ToolUtils.GetString("FavoriteM3u8Details"),
            Content = new FavoriteM3u8ReviewContent(review, pickFolder: null, token),
            CloseButtonText = ToolUtils.GetString("CloseButton"),
            DefaultButton = ContentDialogButton.Close
        };
        await ShowAsync(dialog, token);
    }

    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dispatcher = dialog.DispatcherQueue;
        var pending = dialog.ShowThemedAsync(root);
        using var registration = token.Register(() =>
        {
            if (dispatcher.HasThreadAccess) dialog.Hide();
            else dispatcher.TryEnqueue(dialog.Hide);
        });
        var result = await pending;
        token.ThrowIfCancellationRequested();
        return result;
    }
}

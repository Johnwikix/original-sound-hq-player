using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.View.SubView;

public sealed partial class FavoriteM3u8ReviewContent : UserControl
{
    private readonly Func<CancellationToken, Task<string?>>? _pickFolder;
    private readonly CancellationToken _token;
    private Task _mapping = Task.CompletedTask;
    public FavoriteM3u8ReviewViewModel ViewModel { get; }

    internal FavoriteM3u8ReviewContent(FavoriteM3u8ReviewViewModel viewModel,
        Func<CancellationToken, Task<string?>>? pickFolder, CancellationToken token)
    {
        ViewModel = viewModel;
        _pickFolder = pickFolder;
        _token = token;
        InitializeComponent();
    }

    internal Task MappingCompletion => _mapping;

    private void MapDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (_pickFolder is not null && _mapping.IsCompleted)
            _mapping = ViewModel.MapDirectoryAsync(_pickFolder, _token);
    }

    public static Visibility TextVisibility(string? text) =>
        string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility SyncVisibility(int added) => added > 0 ? Visibility.Visible : Visibility.Collapsed;
}

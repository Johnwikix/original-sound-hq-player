using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.SubView
{
    public sealed partial class AddPlayListDialog : ContentDialog
    {
        private bool _showing;
        private bool _confirmed;
        private bool _importRequested;

        public AddPlayListDialog()
        {
            InitializeComponent();
            Title = ToolUtils.GetString("FlyoutAddToPlaylist");
            NameTextBox.PlaceholderText = ToolUtils.GetString("EnterPlaylistName");
            ImportButtonText.Text = ToolUtils.GetString("ImportM3u8");
            ConfirmButton.Content = ToolUtils.GetString("PrimaryButton");
            CancelButton.Content = ToolUtils.GetString("CloseButton");
        }

        public async Task<(string? Name, bool ImportRequested)> ShowForActionAsync(XamlRoot xamlRoot)
        {
            if (_showing) return default;

            _showing = true;
            try
            {
                NameTextBox.Text = string.Empty;
                _confirmed = false;
                _importRequested = false;
                await this.ShowThemedAsync(xamlRoot);
                string? name = _confirmed && !string.IsNullOrEmpty(NameTextBox.Text) ? NameTextBox.Text : null;
                return (name, _importRequested);
            }
            finally
            {
                _showing = false;
            }
        }

        private void ConfirmButton_Click(object sender, RoutedEventArgs e)
        {
            _confirmed = true;
            Hide();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => Hide();

        private void ImportM3u8Button_Click(object sender, RoutedEventArgs e)
        {
            _importRequested = true;
            Hide();
        }

        internal static Task<bool> ConfirmM3u8UpdateAsync(XamlRoot root, M3u8ImportConflict conflict, CancellationToken token)
        {
            var dispatcher = App.MainWindow.DispatcherQueue;
            return dispatcher.EnqueueAsync(async () =>
            {
                token.ThrowIfCancellationRequested();
                var content = new StackPanel { Spacing = 12 };
                content.Children.Add(new TextBlock
                {
                    Text = string.Format(ToolUtils.GetString("M3u8UpdateDescription"), conflict.PlaylistName),
                    TextWrapping = TextWrapping.Wrap
                });
                var path = new TextBlock
                {
                    Text = conflict.SourcePath,
                    IsTextSelectionEnabled = true,
                    MaxLines = 4,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.Wrap
                };
                ToolTipService.SetToolTip(path, conflict.SourcePath);
                content.Children.Add(path);
                if (conflict.HasLocalChanges)
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = ToolUtils.GetString("M3u8UpdateLocalChanges"),
                        TextWrapping = TextWrapping.Wrap
                    });
                }
                var dialog = new ContentDialog
                {
                    Title = ToolUtils.GetString("M3u8UpdateTitle"),
                    Content = content,
                    PrimaryButtonText = ToolUtils.GetString("M3u8UpdateButton"),
                    CloseButtonText = ToolUtils.GetString("M3u8KeepPlaylist"),
                    DefaultButton = ContentDialogButton.Close
                };
                var result = dialog.ShowThemedAsync(root);
                using var cancellation = token.Register(() => dispatcher.TryEnqueue(dialog.Hide));
                return await result == ContentDialogResult.Primary;
            });
        }
    }
}

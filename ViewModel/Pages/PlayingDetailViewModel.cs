using AnimatedWin2dControls.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using System;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.ViewModel.Pages
{
    public partial class PlayingDetailViewModel : ObservableObject
    {
        public MusicBrowseViewModel MusicBrowseVM { get; }
        public AppViewModel AppViewModel { get; }
        public WinUIMusicPlayer.State.AppState State => AppViewModel.State;
        public double TitleFontSize { get; set => SetProperty(ref field, value); } = 24;
        public double ArtistAlbumFontSize { get => field; set => SetProperty(ref field, value); } = 22;
        public double InfoFontSize { get; set => SetProperty(ref field, value); } = 12;
        private readonly ILogger<PlayingDetailViewModel> _logger;
        private readonly PlaybackSpectrumSource _spectrumSource;

        public PlayingDetailViewModel(AppViewModel appViewModel, ILogger<PlayingDetailViewModel> logger,
            MusicBrowseViewModel musicBrowseVM, BassPlayerCommandService player)
        {
            _spectrumSource = new(player);
            MusicBrowseVM = musicBrowseVM;
            AppViewModel = appViewModel;
            _logger = logger;
            AppViewModel.UpdateCover();
        }

        public IPlaybackSpectrumSource? GetSpectrumSource(Music? track)
            => track is { IsRemote: false } ? _spectrumSource : null;

        public void UpdateLyricsToUI(int index)
        {
            if (AppViewModel.LastLyricIndex == index)
                return;
            var uiLyrics = AppViewModel.UILyrics;
            if (index >= 0 && index < uiLyrics.Count - 1)
            {
                var currentTime = TimeSpan.FromMilliseconds(uiLyrics[index].StartMs);
                var nextTime = TimeSpan.FromMilliseconds(uiLyrics[index + 1].StartMs);
                AppViewModel.LyricsDurationTime = nextTime - currentTime;
            }
            App.MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                if (!ReferenceEquals(uiLyrics, AppViewModel.UILyrics)) return;
                try
                {
                    for (int i = 0; i < uiLyrics.Count; i++)
                    {
                        uiLyrics[i].IsCurrent = (i == index);
                    }
                    AppViewModel.LastLyricIndex = index;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"更新歌词失败: {ex.Message}");
                }
            });
        }
    }
}

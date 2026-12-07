using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.SubView;
using ZLinq;

namespace WinUIMusicPlayer.ViewModel
{
    public partial class FavouritePlayListViewModel : ObservableObject
    {
        public Music SelectedMusic { get; set => SetProperty(ref field, value); }
        public List<Music> SelectedMusics { get; set; } = [];
        public ObservableCollection<MenuModel> MenuOptions { get; set => SetProperty(ref field, value); } = [];
        public MusicBrowseViewModel BrowseViewModel { get; set; }
        public AppViewModel AppViewModel { get; }
        public WinUIMusicPlayer.State.AppState State => AppViewModel.State;
        private MusicDatabaseService _musicDatabaseService { get; }
        private Task? _favoriteOrderWrite;
        public FavouritePlayListViewModel(MusicBrowseViewModel browseViewModel, AppViewModel appViewModel, MusicDatabaseService musicDatabaseService)
        {
            BrowseViewModel = browseViewModel;
            AppViewModel = appViewModel;
            _musicDatabaseService = musicDatabaseService;
            OpenInExplorerCommand = new RelayCommand(() => MusicCommands.OpenSourceCommand.Execute(SelectedMusic));
            InitalizeOption();
        }

        private void InitalizeOption()
        {
            MenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutPlayItem"), Tag = "Play", Command = PlayCommand });
            MenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutFavoriteItem"), Tag = "AddToFavour", Command = AddToFavourCommand });
            MenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutAddToPlaylistItem"), Tag = "AddToPlayList", Children = [] });
            MenuOptions.Add(new()
            {
                Title = ToolUtils.GetString("FlyoutConvertItem"),
                Tag = "ConvertAudio",
                Children = ToolUtils.BuildConvertMenuChildren(ConvertAudioCommand)
            });
            MenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutAddToCurrentPlayList"), Tag = "AddMusicToCurrentPlayList", Command = AddToCurrentPlayListCommand });
            MenuOptions.Add(new() { Title = ToolUtils.GetString("ReGetLyrics"), Tag = "ReGetLyrics", Command = ReGetLyricsCommand });
            MenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutOpenLocationItem"), Tag = "OpenInExplorer", Command = OpenInExplorerCommand });
            MenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutPropertiesItem"), Tag = "MusicDetail", Command = MusicDetailCommand });
            MenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutDeleteItem"), Tag = "DeleteMenuItem", Command = DeleteMenuItemCommand });
        }

        [RelayCommand]
        private void PrepareMenu()
        {
            UpdateAlbumMenuOptionsPlayList();
            UpDateUsbDeviceMenuflyout();
            ToolUtils.UpdateMusicMenuAvailability(MenuOptions, SelectedMusics, SelectedMusic);
        }

        public void UpDateUsbDeviceMenuflyout()
            => ToolUtils.UpdateUsbSendMenu(MenuOptions, TransmitFileToUsbCommand);

        public void UpdateAlbumMenuOptionsPlayList()
        {
            var option = MenuOptions.AsValueEnumerable().FirstOrDefault(a => (string)a.Tag == "AddToPlayList");
            option?.Children.Clear();
            foreach (var item in AppViewModel.AllPlayList)
            {
                option?.Children.Add(new() { Title = item.Name, PlaylistOrigin = item.CreationOrigin, Tag = item.Id, Command = AddToPlayListCommand });
            }
        }

        public bool CanLocateCurrentTrack(Music? current, int itemCount)
            => itemCount > 0 && CurrentTrackLookup.Find(AppViewModel.FavoriteSongs, current) is not null;

        public Music? LocateCurrentTrack()
        {
            var target = CurrentTrackLookup.Find(AppViewModel.FavoriteSongs, AppViewModel.SelectedPlaybackMusic);
            if (target is not null) SelectedMusic = target;
            return target;
        }

        public void ReceiveNavigation()
        {
            AppViewModel.IsBackBtnEnable = false;
        }

        public Task DragItems()
        {
            if (AppViewModel.SelectedSortOption.Tag != "DefaultOrder") return Task.CompletedTask;
            var favorites = AppViewModel.FavoriteSongs;
            if (favorites.Count == 0) return Task.CompletedTask;

            // Reuse the visible rows' existing order slots so filters do not move hidden favorites.
            var slots = new int[favorites.Count];
            for (int i = 0; i < slots.Length; i++) slots[i] = favorites[i].Order;
            Array.Sort(slots);
            bool unique = true;
            for (int i = 1; unique && i < slots.Length; i++) unique = slots[i] != slots[i - 1];

            // If a prior optimistic edit is still in flight or failed, include the whole displayed order.
            bool includeUnchanged = _favoriteOrderWrite is { IsCompletedSuccessfully: false };
            var orders = new List<LastFmFavoriteOrder>();
            for (int i = 0; i < favorites.Count; i++)
            {
                var music = favorites[i];
                int order = unique ? slots[slots.Length - i - 1] : slots.Length - i;
                if (music.Order != order) AppViewModel.ApplyManualFavoriteOrder(music, order);
                else if (!includeUnchanged) continue;
                orders.Add(new(music.Id, order));
            }
            if (orders.Count == 0) return Task.CompletedTask;
            return _favoriteOrderWrite = _musicDatabaseService.SaveFavoriteOrderAsync(orders);
        }

        public async Task<bool> IsDeleteFromDisk()
        {
            if (BrowseViewModel is null)
            {
                return false;
            }
            return await BrowseViewModel.AreUSureDeleteFromDisk();
        }

        public async Task MusicListView_DoubleTappedAsync(Music selectedMusic)
        {
            if (!AppViewModel.CanStartPlayback) return;
            if (selectedMusic is not null && BrowseViewModel is not null)
            {
                AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(AppViewModel.FavoriteSongs));
                await BrowseViewModel.PlayMusic(music: selectedMusic, IsChangeList: true);
            }
        }

        public void MusicListView_DoubleTapped(Music selectedMusic) => _ = MusicListView_DoubleTappedAsync(selectedMusic);

        public void PlayMenuItem_Click(IEnumerable<Music> uniqueSelectedMusics)
        {
            if (!AppViewModel.CanStartPlayback) return;
            if (uniqueSelectedMusics is ICollection<Music> col && col.Count > 1)
            {
                AppViewModel.SetBrowseQueue(new(col));
                var first = col.AsValueEnumerable().First();
                _ = BrowseViewModel.PlayMusic(music: first, IsChangeList: true);
            }
            else if (uniqueSelectedMusics is not null && uniqueSelectedMusics.AsValueEnumerable().Any())
            {
                AppViewModel.SetBrowseQueue(new(uniqueSelectedMusics));
                _ = BrowseViewModel.PlayMusic(music: uniqueSelectedMusics.AsValueEnumerable().First(), IsChangeList: true);
            }
            else
            {
                var target = SelectedMusic;
                if (target is null) return;
                AppViewModel.SetBrowseQueue(new(AppViewModel.FavoriteSongs));
                _ = BrowseViewModel.PlayMusic(music: target, IsChangeList: true);
            }
        }

        [RelayCommand]
        public async Task ConvertAudio(string tag)
        {
            BrowseViewModel?.ConvertAudio_Click(SelectedMusics, tag);
        }

        [RelayCommand]
        public async Task DeleteMenuItem()
        {
            if (SelectedMusics is { Count: > 1 } ? SelectedMusics.Any(static music => !music.CanEditFile) : SelectedMusic?.CanEditFile != true) return;
            if (!await IsDeleteFromDisk()) return;
            if (SelectedMusics is not null && SelectedMusics.Count > 1)
            {
                foreach (var item in SelectedMusics.ToArray())
                {
                    if (await ToolUtils.DeleteFileFromDiskAsync(item))
                    {
                        AppViewModel.RemoveFromSongsSource(item);
                    }
                }
            }
            else
            {
                if (await ToolUtils.DeleteFileFromDiskAsync(SelectedMusic))
                {
                    AppViewModel.RemoveFromSongsSource(SelectedMusic);
                }
            }
        }

        // 统一入口：本地曲目在资源管理器定位，远程曲目打开来源浏览器（与列表行按钮同源）。
        public IRelayCommand OpenInExplorerCommand { get; }

        [RelayCommand]
        public void MusicDetail()
        {
            if (SelectedMusics.Count > 0)
            {
                var musicDetailsWindow = new MusicDetailsWindow(SelectedMusics[0]);
                musicDetailsWindow.Activate();
            }
        }
        [RelayCommand]
        public async Task ReGetLyrics()
        {
            await AppViewModel.ReGetLyrics(SelectedMusics, SelectedMusic);
        }

        [RelayCommand]
        private async Task Play()
        {
            if (!AppViewModel.CanStartPlayback) return;
            if (SelectedMusics.Count == 1)
            {
                if (BrowseViewModel is not null)
                {
                    AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(AppViewModel.FavoriteSongs));
                    await BrowseViewModel.PlayMusic(music: SelectedMusics[0], IsChangeList: true);
                }
            }
            if (SelectedMusics.Count > 1)
            {
                if (BrowseViewModel is not null)
                {
                    AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(SelectedMusics));
                    await BrowseViewModel.PlayMusic(music: SelectedMusics[0], IsChangeList: true);
                }
            }
        }
        [RelayCommand]
        private void AddToFavour()
        {
            if (SelectedMusics.Count > 0)
            {
                foreach (var music in SelectedMusics)
                {
                    MusicCommands.UpdateFavouriteCommand.Execute(music);
                }
            }
        }

        [RelayCommand]
        private void AddToPlayList(int playListId)
        {
            if (SelectedMusics.Count > 0)
            {
                _ = _musicDatabaseService.AddMusicListToPlayList(SelectedMusics, playListId);
            }
        }

        [RelayCommand]
        public void AddToCurrentPlayList()
        {
            if (SelectedMusics.Count > 0)
            {
                AppViewModel.AddMusicRangeToCurrentPlayList(SelectedMusics);
            }
        }

        public void AlbumTextBlock_Tapped(TextBlock textBlock)
        {
            string albumName = textBlock.Text;
            BrowseViewModel?.SelectBarAlbum(albumName);
        }

        public void AuthorTextBlock_Tapped(TextBlock textBlock)
        {
            string artist = textBlock.Text;
            BrowseViewModel?.SelectBarArtist(artist);
        }

        [RelayCommand]
        public async Task TransmitFileToUsb(UsbSendTarget? target)
        {
            if (target?.Device is null) return;
            await AppViewModel.TransmitFileToUsb(SelectedMusics, target.Device, target.Format, target.BitrateKbps);
        }
    }
}

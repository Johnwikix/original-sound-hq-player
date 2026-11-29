using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.SubView;
using ZLinq;

namespace WinUIMusicPlayer.ViewModel
{
    public partial class SongListViewModel : ObservableObject
    {
        public Music SelectedMusic { get; set => SetProperty(ref field, value); }
        public List<Music> SelectedMusics { get; set; } = [];
        public ObservableCollection<MenuModel> MenuOptions { get; set => SetProperty(ref field, value); } = [];
        public AppViewModel AppViewModel { get; }
        public WinUIMusicPlayer.State.AppState State => AppViewModel.State;
        public bool IsWaitingForFirstSongRow { get; private set => SetProperty(ref field, value); }
        private MusicDatabaseService _musicDatabaseService { get; }
        private MusicBrowseViewModel MusicBrowseViewModel { get; set; }
        internal bool IsSongListActive => State.LibraryViews.IsSongListActive;

        public SongListViewModel(MusicBrowseViewModel musicBrowseViewModel, AppViewModel appViewModel, MusicDatabaseService musicDatabaseService)
        {
            MusicBrowseViewModel = musicBrowseViewModel;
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
            => itemCount > 0 && CurrentTrackLookup.Find(AppViewModel.ListSongs, current) is not null;

        public Music? LocateCurrentTrack()
        {
            var target = CurrentTrackLookup.Find(AppViewModel.ListSongs, AppViewModel.SelectedPlaybackMusic);
            if (target is not null) SelectedMusic = target;
            return target;
        }

        public void ReceiveNavigation()
        {
            AppViewModel.IsBackBtnEnable = false;
        }

        internal void BeginSongPresentation()
        {
            State.LibraryViews.IsSongListActive = true;
            IsWaitingForFirstSongRow = AppViewModel.ListSongs.Count == 0;
        }

        internal void LeaveSongPresentation()
        {
            State.LibraryViews.IsSongListActive = false;
            AppViewModel.CancelSongCollectionRefresh(AppViewModel.ListSongs);
            EndSongPresentation();
        }

        internal void EndSongPresentation() => IsWaitingForFirstSongRow = false;

        public static bool ShowSongPreparation(bool waitingForFirstRow, bool preparing, int songCount) =>
            waitingForFirstRow && (preparing || songCount > 0);

        public async Task<bool> IsDeleteFromDisk()
        {
            if (MusicBrowseViewModel is null)
            {
                return false;
            }
            return await MusicBrowseViewModel.AreUSureDeleteFromDisk();
        }


        public Task MusicListView_DoubleTappedAsync(Music? music = null)
        {
            // 先捕获点击意图；替换队列会同步更新列表选择和SelectedMusic。
            var target = music ?? SelectedMusic;
            return target is null ? Task.CompletedTask : PlayMusic(target);
        }

        public void MusicListView_DoubleTapped(Music? music = null) => _ = MusicListView_DoubleTappedAsync(music);

        public void PlayMenuItem_Click(IEnumerable<Music> uniqueSelectedMusics)
        {
            if (!AppViewModel.CanStartPlayback) return;
            if (uniqueSelectedMusics is ICollection<Music> col && col.Count > 1)
            {
                AppViewModel.SetBrowseQueue(new(col));
                var first = col.AsValueEnumerable().First();
                _ = MusicBrowseViewModel.PlayMusic(music: first, IsChangeList: true);
            }
            else if (uniqueSelectedMusics is not null && uniqueSelectedMusics.AsValueEnumerable().Any())
            {
                AppViewModel.SetBrowseQueue(new(uniqueSelectedMusics));
                _ = MusicBrowseViewModel.PlayMusic(music: uniqueSelectedMusics.AsValueEnumerable().First(), IsChangeList: true);
            }
            else
            {
                var target = SelectedMusic;
                if (target is null) return;
                AppViewModel.SetBrowseQueue(new(AppViewModel.ListSongs));
                _ = MusicBrowseViewModel.PlayMusic(music: target, IsChangeList: true);
            }
        }
        [RelayCommand]
        public async Task ConvertAudio(string tag)
        {
            _ = MusicBrowseViewModel.ConvertAudio_Click(SelectedMusics, tag);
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

        public void AuthorTextBlock_Tapped(string artist)
        {
            MusicBrowseViewModel.SelectBarArtist(artist);
        }

        public void AlbumTextBlock_Tapped(string albumName)
        {
            MusicBrowseViewModel.SelectBarAlbum(albumName);
        }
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
                if (MusicBrowseViewModel is not null)
                {
                    AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(AppViewModel.ListSongs));
                    await MusicBrowseViewModel.PlayMusic(music: SelectedMusics[0], IsChangeList: true);
                }
            }
            if (SelectedMusics.Count > 1)
            {
                if (MusicBrowseViewModel is not null)
                {
                    AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(SelectedMusics));
                    await MusicBrowseViewModel.PlayMusic(music: SelectedMusics[0], IsChangeList: true);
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

        [RelayCommand]
        private async Task PlayMusic(Music music)
        {
            if (!AppViewModel.CanStartPlayback) return;
            if (music is not null && MusicBrowseViewModel is not null)
            {
                AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(AppViewModel.ListSongs));
                await MusicBrowseViewModel.PlayMusic(music: music, IsChangeList: true);
            }
        }

        [RelayCommand]
        public async Task TransmitFileToUsb(UsbSendTarget? target)
        {
            if (target?.Device is null) return;
            await AppViewModel.TransmitFileToUsb(SelectedMusics, target.Device, target.Format, target.BitrateKbps);
        }
    }
}

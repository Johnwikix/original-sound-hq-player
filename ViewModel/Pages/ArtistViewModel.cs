using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using WinRT;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using ZLinq;

namespace WinUIMusicPlayer.ViewModel
{
    public partial class ArtistViewModel : ObservableObject
    {
        public Music SelectedItem { get; set => SetProperty(ref field, value); }
        public ObservableCollection<MenuModel> ArtistMenuOptions { get; set => SetProperty(ref field, value); } = [];
        public bool IsInDetailMode { get; set => SetProperty(ref field, value); }
        private MusicBrowseViewModel? _musicBrowseViewModel { get; }
        public AppViewModel AppViewModel { get; }
        public WinUIMusicPlayer.State.AppState State => AppViewModel.State;
        private MusicDatabaseService _musicDatabaseService { get; }
        //private ArtistPage? currentPage { get; set; }
        //private ContextMenuService _contextMenuService { get; }

        public ArtistViewModel(MusicBrowseViewModel? musicBrowseViewModel, AppViewModel appViewModel, MusicDatabaseService musicDatabaseService)
        {
            _musicBrowseViewModel = musicBrowseViewModel;
            AppViewModel = appViewModel;
            _musicDatabaseService = musicDatabaseService;
            InitalizeOption();
        }

        public void ReceiveNavigation()
        {
            State.LibraryViews.IsArtistPageActive = true;
            if (AppViewModel.CurrentArtistObj is not null && !string.IsNullOrEmpty(AppViewModel.CurrentArtistObj.Author))
            {
                IsInDetailMode = true;
                AppViewModel.PageType = "artist";
                AppViewModel.IsBackBtnEnable = true;
            }
            else
            {
                AppViewModel.CurrentArtistObj = null;
                IsInDetailMode = false;
                AppViewModel.PageType = "artistBrowse";
                AppViewModel.IsBackBtnEnable = false;
            }
        }

        internal void LeaveNavigation()
        {
            State.LibraryViews.IsArtistPageActive = false;
            AppViewModel.CancelSongCollectionRefresh(AppViewModel.ArtistSongs);
        }

        private void InitalizeOption()
        {
            ArtistMenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutPlayItem"), Tag = "Play", Command = PlayCommand });
            ArtistMenuOptions.Add(new() { Title = ToolUtils.GetString("AddToFavourite"), Tag = "AddToFavour", Command = AddToFavourCommand });
            ArtistMenuOptions.Add(new() { Title = ToolUtils.GetString("FlyoutAddToPlaylistItem"), Tag = "AddToPlayList", Children = [] });
        }

        public void UpdateAlbumMenuOptionsPlayList()
        {
            var option = ArtistMenuOptions.AsValueEnumerable().FirstOrDefault(a => (string)a.Tag == "AddToPlayList");
            option?.Children.Clear();
            foreach (var item in AppViewModel.AllPlayList)
            {
                option?.Children.Add(new() { Title = item.Name, PlaylistOrigin = item.CreationOrigin, Tag = item.Id, Command = AddToPlayListCommand });
            }
        }

        [RelayCommand]
        private void PrepareMenu()
        {
            UpdateAlbumMenuOptionsPlayList();
            UpDateUsbDeviceMenuflyout();
            var songs = AppViewModel.SongsSource.Where(m =>
                SelectedItem is not null && ArtistHelper.IsMusicByArtist(m, SelectedItem.Author));
            ToolUtils.UpdateMusicMenuAvailability(ArtistMenuOptions, songs, SelectedItem);
        }

        public void UpDateUsbDeviceMenuflyout()
            => ToolUtils.UpdateUsbSendMenu(ArtistMenuOptions, TransmitFileToUsbCommand);

        public void ArtistGridView_ItemClick(object sender, ItemClickEventArgs e)
        {
            var gridView = sender as GridView;
            GridViewItem? item = gridView?.ContainerFromItem(e.ClickedItem)?.As<GridViewItem>();
            if (item is not null)
            {
                Music? artist = item.Content as Music;
                if (_musicBrowseViewModel is not null && artist is not null)
                {
                    AppViewModel.PageType = "artist";
                    AppViewModel.CurrentArtistObj = artist;
                    IsInDetailMode = true;
                    AppViewModel.IsBackBtnEnable = true;
                }
            }
        }

        public void EnterDetailFromCrossLink()
        {
            if (AppViewModel.CurrentArtistObj is null) return;
            IsInDetailMode = true;
            AppViewModel.IsBackBtnEnable = true;
        }

        public void CollapseDetail()
        {
            if (!IsInDetailMode) return;
            IsInDetailMode = false;
            AppViewModel.CurrentArtistObj = null;
            AppViewModel.PageType = "artistBrowse";
            AppViewModel.IsBackBtnEnable = false;
        }

        public void RefreshDetailView() { }

        [RelayCommand]
        private async Task Play()
        {
            if (!AppViewModel.CanStartPlayback) return;
            var srcSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(AppViewModel.SongsSource);
            var pool = System.Buffers.ArrayPool<Music>.Shared;
            var buf = pool.Rent(Math.Max(srcSpan.Length, 1));
            int count = 0;
            try
            {
                for (int i = 0; i < srcSpan.Length; i++)
                {
                    var m = srcSpan[i];
                    if (LibraryQueries.IsBrowsable(m) && ArtistHelper.IsMusicByArtist(m, SelectedItem.Author))
                    {
                        buf[count++] = m;
                    }
                }
                if (count == 0 || _musicBrowseViewModel is null) return;

                var slice = buf.AsSpan(0, count);
                slice.Sort((a, b) => CjkStringComparer.Compare(a.Album, b.Album));

                AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(slice.ToArray()));
                await _musicBrowseViewModel.PlayMusic(music: slice[0], IsChangeList: true);
            }
            finally
            {
                pool.Return(buf, clearArray: true);
            }
        }
        [RelayCommand]
        private void AddToFavour()
        {
            var artists = AppViewModel.SongsSource.AsValueEnumerable()
                .Where(m => LibraryQueries.IsBrowsable(m) && ArtistHelper.IsMusicByArtist(m, SelectedItem.Author))
                .OrderBy(m => m.Album, CjkStringComparer.Instance);
            foreach (var artist in artists)
            {
                MusicCommands.AddToFavouriteCommand.Execute(artist);
            }
        }

        [RelayCommand]
        private void AddToPlayList(int playListId)
        {
            var albums = AppViewModel.SongsSource
                .Where(m => LibraryQueries.IsBrowsable(m) && ArtistHelper.IsMusicByArtist(m, SelectedItem.Author))
                .OrderBy(m => m.Album, CjkStringComparer.Instance);
            _ = _musicDatabaseService.AddMusicListToPlayList(albums, playListId);
        }

        [RelayCommand]
        public async Task TransmitFileToUsb(UsbSendTarget? target)
        {
            var artists = AppViewModel.SongsSource
                .Where(m => LibraryQueries.IsBrowsable(m) && ArtistHelper.IsMusicByArtist(m, SelectedItem.Author))
                .OrderBy(m => m.Album, CjkStringComparer.Instance);
            if (target?.Device is null) return;
            await AppViewModel.TransmitFileToUsb(artists, target.Device, target.Format, target.BitrateKbps);
        }
    }
}

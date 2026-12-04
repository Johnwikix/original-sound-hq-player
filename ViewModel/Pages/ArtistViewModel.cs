using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using WinRT;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel
{
    public class ArtistViewModel : ObservableObject
    {
        public bool IsInDetailMode { get; set => SetProperty(ref field, value); }
        private MusicBrowseViewModel? _musicBrowseViewModel { get; }
        public AppViewModel AppViewModel { get; }
        public WinUIMusicPlayer.State.AppState State => AppViewModel.State;
        private MusicDatabaseService _musicDatabaseService { get; }

        public ArtistViewModel(MusicBrowseViewModel? musicBrowseViewModel, AppViewModel appViewModel, MusicDatabaseService musicDatabaseService)
        {
            _musicBrowseViewModel = musicBrowseViewModel;
            AppViewModel = appViewModel;
            _musicDatabaseService = musicDatabaseService;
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

        internal ObservableCollection<MenuModel> CreateMenu(Music group)
        {
            string artist = group.Author;
            return MusicGroupCommands.BuildMenu(AppViewModel, group,
                AppViewModel.SongsSource.Where(m => ArtistHelper.IsMusicByArtist(m, artist)),
                () => AddToFavour(artist),
                playlistId => AddToPlayList(artist, playlistId),
                target => TransmitFileToUsb(artist, target));
        }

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

        internal async Task PlayAsync(Music? group)
        {
            if (group is null || !AppViewModel.CanStartPlayback) return;
            string artist = group.Author;
            var srcSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(AppViewModel.SongsSource);
            var pool = System.Buffers.ArrayPool<Music>.Shared;
            var buf = pool.Rent(Math.Max(srcSpan.Length, 1));
            int count = 0;
            Music first;
            try
            {
                for (int i = 0; i < srcSpan.Length; i++)
                {
                    var m = srcSpan[i];
                    if (IsArtistSong(m, artist))
                    {
                        buf[count++] = m;
                    }
                }
                if (count == 0 || _musicBrowseViewModel is null) return;

                var slice = buf.AsSpan(0, count);
                slice.Sort(static (a, b) => CjkStringComparer.Compare(a.Album, b.Album));

                AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(slice.ToArray()));
                first = slice[0];
            }
            finally
            {
                pool.Return(buf, clearArray: true);
            }
            await _musicBrowseViewModel.PlayMusic(music: first, IsChangeList: true);
        }

        private void AddToFavour(string artist)
        {
            foreach (var song in FindOrderedSongs(artist))
                MusicCommands.AddToFavouriteCommand.Execute(song);
        }

        private void AddToPlayList(string artist, int playListId)
            => _ = _musicDatabaseService.AddMusicListToPlayList(FindOrderedSongs(artist), playListId);

        private Task TransmitFileToUsb(string artist, UsbSendTarget? target) => target?.Device is null
            ? Task.CompletedTask
            : AppViewModel.TransmitFileToUsb(FindOrderedSongs(artist), target.Device, target.Format, target.BitrateKbps);

        private IEnumerable<Music> FindOrderedSongs(string artist)
            => AppViewModel.SongsSource.Where(m => IsArtistSong(m, artist)).OrderBy(m => m.Album, CjkStringComparer.Instance);

        private static bool IsArtistSong(Music song, string artist)
            => LibraryQueries.IsBrowsable(song) && ArtistHelper.IsMusicByArtist(song, artist);
    }
}

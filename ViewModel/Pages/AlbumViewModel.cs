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
using WinUIMusicPlayer.View.SubView;

namespace WinUIMusicPlayer.ViewModel
{
    public class AlbumViewModel : ObservableObject
    {
        public bool IsInDetailMode { get; set => SetProperty(ref field, value); }
        private readonly MusicDatabaseService _musicDatabaseService;
        private MusicBrowseViewModel MusicBrowseViewModel { get; }
        public AppViewModel AppViewModel { get; }
        public WinUIMusicPlayer.State.AppState State => AppViewModel.State;

        public AlbumViewModel(MusicBrowseViewModel musicBrowseViewModel, AppViewModel appViewModel, MusicDatabaseService musicDatabaseService)
        {
            MusicBrowseViewModel = musicBrowseViewModel;
            AppViewModel = appViewModel;
            _musicDatabaseService = musicDatabaseService;
        }

        internal ObservableCollection<MenuModel> CreateMenu(Music group)
        {
            string album = group.Album;
            return MusicGroupCommands.BuildMenu(AppViewModel, group, FindSongs(album),
                () => AddToFavour(album),
                playlistId => AddToPlayList(album, playlistId),
                target => TransmitFileToUsb(album, target),
                () => new AlbumDetailWindow(group).Activate());
        }

        public void ReceiveNavigation()
        {
            State.LibraryViews.IsAlbumPageActive = true;
            if (AppViewModel.CurrentAlbumObj is not null && !string.IsNullOrEmpty(AppViewModel.CurrentAlbumObj.Album))
            {
                IsInDetailMode = true;
                AppViewModel.PageType = "album";
                AppViewModel.IsBackBtnEnable = true;
            }
            else
            {
                AppViewModel.CurrentAlbumObj = null;
                IsInDetailMode = false;
                AppViewModel.PageType = "albumBrowse";
                AppViewModel.IsBackBtnEnable = false;
            }
        }

        internal void LeaveNavigation()
        {
            State.LibraryViews.IsAlbumPageActive = false;
            AppViewModel.CancelSongCollectionRefresh(AppViewModel.AlbumSongs);
        }


        public void AlbumGridView_ItemClick(object sender, ItemClickEventArgs e)
        {
            var gridView = sender as GridView;
            var item = gridView?.ContainerFromItem(e.ClickedItem)?.As<GridViewItem>();
            if (item is not null)
            {
                Music? album = item.Content as Music;
                if (MusicBrowseViewModel is not null && album is not null)
                {
                    AppViewModel.PageType = "album";
                    AppViewModel.CurrentAlbumObj = album;
                    IsInDetailMode = true;
                    AppViewModel.IsBackBtnEnable = true;
                }
            }
        }

        public void EnterDetailFromCrossLink()
        {
            if (AppViewModel.CurrentAlbumObj is null) return;
            IsInDetailMode = true;
            AppViewModel.IsBackBtnEnable = true;
        }

        public void CollapseDetail()
        {
            if (!IsInDetailMode) return;
            IsInDetailMode = false;
            AppViewModel.CurrentAlbumObj = null;
            AppViewModel.PageType = "albumBrowse";
            AppViewModel.IsBackBtnEnable = false;
        }

        public void RefreshDetailView()
        {
            // no-op now: MusicGroupDetailViewModel listens to AppViewModel directly.
            // This method is kept for future use (e.g. forced refresh).
        }

        internal async Task PlayAsync(Music? group)
        {
            if (group is null || !AppViewModel.CanStartPlayback) return;
            string album = group.Album;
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
                    if (IsAlbumSong(m, album))
                    {
                        buf[count++] = m;
                    }
                }
                if (count == 0 || MusicBrowseViewModel is null) return;

                var slice = buf.AsSpan(0, count);
                slice.Sort(static (a, b) => (a.DiskNumber, a.TrackNumber, a.Id).CompareTo((b.DiskNumber, b.TrackNumber, b.Id)));

                AppViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(slice.ToArray()));
                first = slice[0];
            }
            finally
            {
                pool.Return(buf, clearArray: true);
            }
            await MusicBrowseViewModel.PlayMusic(music: first, IsChangeList: true);
        }

        private void AddToFavour(string album)
        {
            var songs = FindSongs(album).OrderByDescending(m => m.DiskNumber).ThenByDescending(m => m.TrackNumber);
            foreach (var song in songs)
                MusicCommands.AddToFavouriteCommand.Execute(song);
        }

        private void AddToPlayList(string album, int playListId)
            => _ = _musicDatabaseService.AddMusicListToPlayList(FindOrderedSongs(album), playListId);

        private Task TransmitFileToUsb(string album, UsbSendTarget? target) => target?.Device is null
            ? Task.CompletedTask
            : AppViewModel.TransmitFileToUsb(FindOrderedSongs(album), target.Device, target.Format, target.BitrateKbps);

        private IEnumerable<Music> FindOrderedSongs(string album)
            => FindSongs(album).OrderBy(m => m.DiskNumber).ThenBy(m => m.TrackNumber).ThenBy(m => m.Id);

        private IEnumerable<Music> FindSongs(string album) => AppViewModel.SongsSource.Where(m => IsAlbumSong(m, album));

        private static bool IsAlbumSong(Music song, string album)
            => LibraryQueries.IsBrowsable(song) && song.Album?.Equals(album, StringComparison.OrdinalIgnoreCase) == true;
    }
}

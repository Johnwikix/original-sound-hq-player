using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

internal static class MusicGroupCommands
{
    internal static IAsyncRelayCommand<Music> PlayAlbumCommand { get; } = new AsyncRelayCommand<Music>(
        group => App.Services.GetRequiredService<AlbumViewModel>().PlayAsync(group),
        CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);

    internal static IAsyncRelayCommand<Music> PlayArtistCommand { get; } = new AsyncRelayCommand<Music>(
        group => App.Services.GetRequiredService<ArtistViewModel>().PlayAsync(group),
        CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);

    private static bool CanPlay(Music? group)
        => group is not null && App.Services.GetRequiredService<AppViewModel>().CanStartPlayback;

    internal static void NotifyPlaybackAvailabilityChanged()
    {
        PlayAlbumCommand.NotifyCanExecuteChanged();
        PlayArtistCommand.NotifyCanExecuteChanged();
    }

    internal static ObservableCollection<MenuModel> CreateMenu(Music group, bool isArtist) => isArtist
        ? App.Services.GetRequiredService<ArtistViewModel>().CreateMenu(group)
        : App.Services.GetRequiredService<AlbumViewModel>().CreateMenu(group);

    internal static ObservableCollection<MenuModel> BuildMenu(
        AppViewModel app, Music group, IEnumerable<Music> songs, Action addToFavourite,
        Action<int> addToPlaylist, Func<UsbSendTarget?, Task> sendToUsb, Action? showProperties = null)
    {
        var addToPlaylistCommand = new RelayCommand<int>(addToPlaylist);
        ObservableCollection<MenuModel> playlists = [];
        foreach (var playlist in app.AllPlayList)
        {
            playlists.Add(new()
            {
                Title = playlist.Name,
                PlaylistOrigin = playlist.CreationOrigin,
                Tag = playlist.Id,
                Command = addToPlaylistCommand
            });
        }

        ObservableCollection<MenuModel> options =
        [
            new() { Title = ToolUtils.GetString("AddToFavourite"), Tag = "AddToFavour", Command = new RelayCommand(addToFavourite) },
            new() { Title = ToolUtils.GetString("FlyoutAddToPlaylistItem"), Tag = "AddToPlayList", Children = playlists }
        ];
        if (showProperties is not null)
            options.Add(new() { Title = ToolUtils.GetString("FlyoutPropertiesItem"), Tag = "Property", Command = new RelayCommand(showProperties) });

        ToolUtils.UpdateUsbSendMenu(options, new AsyncRelayCommand<UsbSendTarget>(sendToUsb));
        ToolUtils.UpdateMusicMenuAvailability(options, songs, group);
        return options;
    }
}

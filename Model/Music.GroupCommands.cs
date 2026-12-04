using SQLite;
using System.Text.Json.Serialization;
using System.Windows.Input;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.Model;

public partial class Music
{
    [Ignore, JsonIgnore] public ICommand PlayAlbumCommand => MusicGroupCommands.PlayAlbumCommand;
    [Ignore, JsonIgnore] public ICommand PlayArtistCommand => MusicGroupCommands.PlayArtistCommand;
}

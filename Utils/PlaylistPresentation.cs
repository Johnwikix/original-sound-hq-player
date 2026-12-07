using Microsoft.UI.Xaml;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

public static class PlaylistPresentation
{
    public static string OriginGlyph(PlaylistCreationOrigin origin) =>
        origin switch
        {
            PlaylistCreationOrigin.Local => "\uE770",
            PlaylistCreationOrigin.M3u8 => "\uE8B5",
            _ => "\uE753"
        };

    public static string OriginLabel(PlaylistCreationOrigin origin) =>
        origin == PlaylistCreationOrigin.M3u8 ? "M3U8" :
        ToolUtils.GetString(origin == PlaylistCreationOrigin.Local ? "PlaylistOriginLabelLocal" : "PlaylistOriginLabelRemote");

    public static string OriginText(PlaylistCreationOrigin origin) => ToolUtils.GetString(
        origin switch
        {
            PlaylistCreationOrigin.FeiNiu => "PlaylistOriginFeiNiu",
            PlaylistCreationOrigin.Jellyfin => "PlaylistOriginJellyfin",
            PlaylistCreationOrigin.Navidrome => "PlaylistOriginNavidrome",
            PlaylistCreationOrigin.M3u8 => "PlaylistOriginM3u8",
            _ => "PlaylistOriginLocal"
        });

    public static bool HasPlayableTrack(Music? coverMusic) => coverMusic is not null;

    public static string UnavailableTrackText(string? path, string? title)
    {
        if (string.IsNullOrEmpty(path)) return ToolUtils.GetString("RemoteSyncUnavailableTrack");
        string status = ToolUtils.GetString("M3u8UnavailableTrack");
        return string.IsNullOrEmpty(title) ? status : $"{title} · {status}";
    }

    public static Visibility ImportedPathVisibility(string? path) =>
        string.IsNullOrEmpty(path) ? Visibility.Collapsed : Visibility.Visible;

    public static string AccessibleName(string name, PlaylistCreationOrigin origin) =>
        string.Format(ToolUtils.GetString("PlaylistAccessibleName"), name, OriginText(origin));
}

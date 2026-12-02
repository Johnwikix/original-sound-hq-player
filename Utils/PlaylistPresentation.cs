using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

public static class PlaylistPresentation
{
    public static string OriginGlyph(PlaylistCreationOrigin origin) =>
        origin == PlaylistCreationOrigin.Local ? "\uE770" : "\uE753";

    public static string OriginLabel(PlaylistCreationOrigin origin) =>
        ToolUtils.GetString(origin == PlaylistCreationOrigin.Local ? "PlaylistOriginLabelLocal" : "PlaylistOriginLabelRemote");

    public static string OriginText(PlaylistCreationOrigin origin) => ToolUtils.GetString(
        origin switch
        {
            PlaylistCreationOrigin.FeiNiu => "PlaylistOriginFeiNiu",
            PlaylistCreationOrigin.Jellyfin => "PlaylistOriginJellyfin",
            PlaylistCreationOrigin.Navidrome => "PlaylistOriginNavidrome",
            _ => "PlaylistOriginLocal"
        });

    public static string AccessibleName(string name, PlaylistCreationOrigin origin) =>
        string.Format(ToolUtils.GetString("PlaylistAccessibleName"), name, OriginText(origin));
}

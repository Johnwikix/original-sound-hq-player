using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

public static class PlaylistPresentation
{
    public static string OriginGlyph(PlaylistCreationOrigin origin) =>
        origin == PlaylistCreationOrigin.FeiNiu ? "\uE753" : "\uE770";

    public static string OriginText(PlaylistCreationOrigin origin) => ToolUtils.GetString(
        origin == PlaylistCreationOrigin.FeiNiu ? "PlaylistOriginFeiNiu" : "PlaylistOriginLocal");

    public static string AccessibleName(string name, PlaylistCreationOrigin origin) =>
        string.Format(ToolUtils.GetString("PlaylistAccessibleName"), name, OriginText(origin));
}

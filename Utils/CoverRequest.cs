using System.Threading;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

// Captures the source and lookup fields before work is admitted. Music is only used to verify
// that this version, or a version explicitly accepted by the reader, still belongs to the view.
internal readonly record struct CoverRequest(
    Music Music, int Id, int SourceId, string Path, string ImageHash,
    string CoverSourceStamp, string CoverOverridePath, long CoverAudioWriteTicks,
    string Extension, string Title, string Author, string Album)
{
    internal bool IsRemote => SourceId != 0;

    internal static CoverRequest Capture(Music music) => new(
        music, music.Id, music.SourceId, music.Path ?? "", music.ImageHash ?? "",
        music.CoverSourceStamp ?? "", music.CoverOverridePath ?? "", music.CoverAudioWriteTicks,
        music.Extension ?? "", music.Title ?? "", music.Author ?? "", music.Album ?? "");

    internal bool IsCurrent() => this == Capture(Music);

    internal bool IsLocalCacheCurrent(string cache, CancellationToken token) =>
        LocalCoverSource.IsCacheCurrent(Path, IsRemote, ImageHash, CoverSourceStamp, CoverOverridePath,
            CoverAudioWriteTicks, cache, token);

    internal static bool IsCoverProperty(string? name) => name is null or "" or
        nameof(Music.Id) or nameof(Music.SourceId) or nameof(Music.Path) or nameof(Music.ImageHash) or
        nameof(Music.CoverSourceStamp) or nameof(Music.CoverOverridePath) or nameof(Music.CoverAudioWriteTicks) or
        nameof(Music.Extension) or nameof(Music.Title) or nameof(Music.Author) or nameof(Music.Album);
}

internal readonly record struct CoverData(byte[] Bytes, CoverRequest Version);

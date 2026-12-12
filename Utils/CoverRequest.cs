using System.IO;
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

    internal bool IsKnownLocalCacheCurrent() => CoverOverridePath.Length == 0 &&
        (IsRemote || LocalCoverSource.IsKnownCacheCurrent(Path, CoverSourceStamp, CoverAudioWriteTicks));

    internal bool IsLocalCacheCurrent(string cache, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (CoverOverridePath.Length != 0)
            return File.Exists(CoverOverridePath) && ImageHash == System.IO.Path.GetFileNameWithoutExtension(CoverOverridePath);
        if (IsRemote) return true;
        if (Path.Length == 0) return false;
        if (LocalCoverSource.IsWatchedCacheCurrent(Path, CoverSourceStamp, CoverAudioWriteTicks, cache)) return true;
        var audio = LocalCoverSource.GetAudioState(Path);
        var folder = LocalCoverSource.GetDirectoryState(System.IO.Path.GetDirectoryName(Path) ?? "", false, token);
        return LocalCoverSource.IsCacheCurrent(audio, folder, CoverSourceStamp, CoverAudioWriteTicks, cache);
    }

    internal static bool IsCoverProperty(string? name) => name is null or "" or
        nameof(Music.Id) or nameof(Music.SourceId) or nameof(Music.Path) or nameof(Music.ImageHash) or
        nameof(Music.CoverSourceStamp) or nameof(Music.CoverOverridePath) or nameof(Music.CoverAudioWriteTicks) or
        nameof(Music.Extension) or nameof(Music.Title) or nameof(Music.Author) or nameof(Music.Album);
}

internal readonly record struct CoverData(byte[] Bytes, CoverRequest Version);

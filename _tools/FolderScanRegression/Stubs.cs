namespace ATL
{
    public class Track(string path)
    {
        public Track(Stream stream, string extension) : this("") => throw new NotSupportedException("WAV tags are tested by UsbTransferRegression.");
        public string Title { get; set; } = path;
        public string? Artist { get; set; } = "Test";
        public string? Album { get; set; } = "Test";
        public int TrackNumber { get; set; }
        public int DiscNumber { get; set; }
        public int Year { get; set; }
        public List<PictureInfo> EmbeddedPictures { get; } = [];
        public bool Save(AudioData.MetaDataIOFactory.TagType type) => throw new NotSupportedException();
    }

    public sealed class PictureInfo
    {
        public enum PIC_TYPE { Front }
        public static PictureInfo fromBinaryData(byte[] bytes, PIC_TYPE type) => new();
    }
}

namespace ATL.AudioData
{
    public static class MetaDataIOFactory
    {
        public enum TagType { ID3V2 }
    }
}
namespace ZLinq
{
    public static class Extensions
    {
        public static IEnumerable<T> AsValueEnumerable<T>(this IEnumerable<T> source) => source;
    }
}
namespace Windows.Storage
{
    public class StorageFile(string path)
    {
        public string Path => path;
        public string Name => global::System.IO.Path.GetFileName(path);
        public string FileType => global::System.IO.Path.GetExtension(path);
        public static Task<StorageFile> GetFileFromPathAsync(string path) => Task.FromResult(new StorageFile(path));
    }
    public interface IStorageItem { string Path { get; } }
    public class StorageFolder(string path) : IStorageItem
    {
        public string Path => path;
        public string Name => global::System.IO.Path.GetFileName(path);
        public static Task<StorageFolder> GetFolderFromPathAsync(string path) => Task.FromResult(new StorageFolder(path));
        public Task<List<StorageFile>> GetFilesAsync() => Task.FromResult(Directory.GetFiles(path).Select(p => new StorageFile(p)).ToList());
        public Task<List<StorageFolder>> GetFoldersAsync() => Task.FromResult(Directory.GetDirectories(path).Select(p => new StorageFolder(p)).ToList());
    }
}
namespace WinUIMusicPlayer
{
    public static class App
    {
        public static IServiceProvider Services { get; set; } = null!;
        public static TestWindow MainWindow { get; } = new();
        public static Microsoft.Extensions.Logging.ILogger<T> GetLogger<T>() => Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;
    }
}
namespace WinUIMusicPlayer.Model
{
    public class Music
    {
        public int SongId { get; set; }
        [SQLite.Ignore] public int? SongPreferredMusicId { get; set; }
        [SQLite.Ignore] public bool HasVersionLyrics { get; set; }
        [SQLite.Ignore] public bool IsRemoteCached { get; set; }
        public long MetadataRevision { get; set; }
        public string CodecId { get; set; } = "test";
        public int EncodingKind { get; set; }
        /// <summary>标题取自文件名时为 true，旧库没有记录来源时为空。</summary>
        public bool? TitleFromFileName { get; set; }
        public bool IsMissing { get; set; }
        public bool IsDetached { get; set; }
        public int? CueSheetId { get; set; }
        public string CuePath { get; set; } = "";
        public int CueTrackNo { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public bool CueMappingActive { get; set; }
        public string CueSourceTitle { get; set; } = "";
        public bool CueReusedWhole { get; set; }
        public bool IsCueContainer { get; set; }
        [SQLite.Ignore] public bool IsCueTrack => CueTrackNo > 0;
        [SQLite.Ignore] public bool CanEditFile => !IsRemote && !IsCueTrack && !IsCueContainer;
        [SQLite.Ignore] public string LocalTrackKey => IsCueTrack ? CuePath + "|" + CueTrackNo : Path;
        public string CoverOverridePath { get; set; } = "";
        public long CoverAudioWriteTicks { get; set; }
        public string CoverSourceStamp { get; set; } = "";
        public string ImageHash { get; set; } = "";
        public int SourceId { get; set; }
        [SQLite.Ignore] public bool IsRemote => SourceId != 0;
        [SQLite.Ignore] public string? EmbeddedLyrics { get; set; }
        [SQLite.PrimaryKey, SQLite.AutoIncrement] public int Id { get; set; }
        public string Path { get; set; } = "";
        public string? LocalLocatorKey { get => SourceId == 0 ? GetLocalLocatorKey(Path) : null; set { } }
        public string? CueLocatorKey { get => SourceId == 0 ? GetLocalLocatorKey(CuePath, System.IO.Path.GetDirectoryName(Path)) : null; set { } }
        internal static string? GetLocalLocatorKey(string? path, string? directory = null) => LocalMusicLocator.GetKey(path, directory);
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public string Album { get; set; } = "";
        public string AlbumArtist { get; set; } = "";
        public string Genre { get; set; } = "";
        public string Composer { get; set; } = "";
        public string Lyricist { get; set; } = "";
        public string Conductor { get; set; } = "";
        public string CatalogNumber { get; set; } = "";
        public bool AdditionalMetadataRead { get; set; }
        public string FolderPath { get; set; } = "";
        public string LastLevelFolderPath { get; set; } = "";
        public string Extension { get; set; } = "";
        public TimeSpan Duration { get; set; }
        public DateTime CreateTime { get; set; }
        public DateTime UpdateTime { get; set; }
        public int BitDepth { get; set; }
        public int BitRate { get; set; }
        public int SampleRate { get; set; }
        public int Channel { get; set; }
        public int TrackNumber { get; set; }
        public int DiskNumber { get; set; }
        public int Year { get; set; }
        public int Order { get; set; }
        public int PlayCount { get; set; }
        public bool IsFavorite { get; set; }
        public int LyricsOffsetMs { get; set; }
    }
    public class UsbDeviceMusic : Music
    {
        public string UniqueDeviceId { get; set; } = "";
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        public static Action<Model.Music, FileStream> WriteMetadata = (music, file) =>
        {
            byte[] data = System.Text.Encoding.UTF8.GetBytes(music.Title);
            file.Write(data);
            file.SetLength(file.Position);
        };
        public static bool LastPreserveLyrics;
        public static Model.Music? LastWrittenMusic;
        public static void SaveMetaData(Model.Music music, FileStream file, byte[]? cover, string? lyrics, bool preserveLyrics = false)
        {
            LastPreserveLyrics = preserveLyrics;
            LastWrittenMusic = music;
            WriteMetadata(music, file);
        }
        public static string GetString(string key) => key;
        public static string SanitizeFileName(string name, char[] invalid)
        {
            foreach (char character in invalid) name = name.Replace(character, '_');
            return name;
        }
        public static TaskCompletionSource SlowFile = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static TaskCompletionSource SlowFileEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static int Reads;
        public static Task<byte[]?> GetRawImage(Model.Music song) => Task.FromResult<byte[]?>(null);
        public static bool ScanCueSources;
        public static bool IsMusicFile(string extension) => extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
            ScanCueSources && extension.ToLowerInvariant() is ".wav" or ".flac" or ".aiff" or ".aif" or ".aifc" or ".m4a" or ".ape" or ".wv";
        public static async Task<(Model.Music?, string?)> GetMusicInfo(Windows.Storage.StorageFile file)
        {
            if (file.Name.StartsWith("slow"))
            {
                SlowFileEntered.TrySetResult();
                await SlowFile.Task;
            }
            Interlocked.Increment(ref Reads);
            if (file.Name.StartsWith("broken")) throw new IOException("Test read failure");
            return (new Model.Music
            {
                Path = file.Path, Title = file.Name, FolderPath = global::System.IO.Path.GetDirectoryName(file.Path)!,
                LastLevelFolderPath = new DirectoryInfo(global::System.IO.Path.GetDirectoryName(file.Path)!).Name,
                UpdateTime = File.GetLastWriteTime(file.Path), Duration = TimeSpan.FromSeconds(2),
                BitDepth = ScanCueSources ? 48 : 0, EncodingKind = ScanCueSources ? 2 : 0,
                CodecId = ScanCueSources && file.FileType.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ? "MPEG-4" : "",
                SampleRate = Path.GetExtension(file.Path).Equals(".flac", StringComparison.OrdinalIgnoreCase) ? 0 : 48_000
            }, "[00:01.00]lyrics");
        }
    }
}

namespace WinUIMusicPlayer.Utils
{
    internal static class LocalCoverSource
    {
        internal static void ClearCache() { }
        internal static void InvalidatePath(string path) { }
        internal static bool IsCandidate(string path) => Path.GetFileName(path).Equals("cover.jpg", StringComparison.OrdinalIgnoreCase);
        internal static string GetRevision(string directory, bool verifyContent, CancellationToken token, IReadOnlyList<string>? candidates = null)
        {
            string path = Path.Combine(directory, "cover.jpg");
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
    }
}

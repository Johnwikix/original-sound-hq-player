using System.Collections.ObjectModel;

namespace WinUIMusicPlayer.Model
{
    public sealed record Music(int Id = 0, string Path = "") : System.ComponentModel.INotifyPropertyChanged
    {
        public string LocalTrackKey => Path;
        public bool IsCueTrack => CueTrackNo > 0;
        public bool IsCueContainer { get; set; }
        public string CuePath { get; set; } = "";
        public int CueTrackNo { get; set; }
        public bool CueMappingActive { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public TimeSpan Duration { get; set; }
        public int SongId { get; init; }
        public int? SongPreferredMusicId { get; init; }
        public bool IsMissing { get; set; }
        public bool IsDetached { get; init; }
        public bool IsRemoteCached { get; init; }
        public string ImageHash { get; init; } = "";
        public string CodecId { get; init; } = "";
        public int BitDepth { get; set; }
        public bool? TitleFromFileName { get; set; }
        public int EncodingKind { get; init; }
        public int SampleRate { get; init; }
        public int BitRate { get; init; }
        public int Channel { get; init; }
        public int SourceId { get; init; }
        public Music? ArtistTileSource { get; init; }
        public bool IsRemote => SourceId != 0;
        public string Author { get; init; } = "artist";
        public string Album { get; init; } = "album";
        public string Extension => System.IO.Path.GetExtension(Path).TrimStart('.');
        public string Title { get; init; } = "title";
        private int _isExistOnDevice;
        public int IsExistOnDevice
        {
            get => _isExistOnDevice;
            set
            {
                if (_isExistOnDevice == value) return;
                _isExistOnDevice = value;
                PropertyChanged?.Invoke(this, new(nameof(IsExistOnDevice)));
            }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public string FolderPath { get; init; } = "folder";
        public string LastLevelFolderPath { get; init; } = "folder";
        public string AlbumArtist { get; set; } = "";
        public string Genre { get; set; } = "";
        public string Composer { get; set; } = "";
        public string Lyricist { get; set; } = "";
        public string Conductor { get; set; } = "";
        public string CatalogNumber { get; set; } = "";
        public bool AdditionalMetadataRead { get; set; }
        public int DiskNumber { get; init; }
        public int TrackNumber { get; init; }
        public int Order { get; init; }
        public int Year { get; init; }
        public DateTime CreateTime { get; init; }
        public DateTime UpdateTime { get; init; }
    }
    public sealed class BulkObservableCollection<T> : ObservableCollection<T>
    {
        public int FillCount { get; private set; }
        public void FillFrom(ReadOnlySpan<T> items)
        {
            FillCount++;
            Clear();
            foreach (var item in items) Add(item);
        }
        public BulkObservableCollection() { }
        public BulkObservableCollection(IEnumerable<T> items) : base(items) { }
        public void AddRange(IEnumerable<T> items) { foreach (var item in items) Add(item); }
        public void InsertRange(int index, IEnumerable<T> items) { foreach (var item in items) Insert(index++, item); }
        public void InsertRangeWithItemNotifications(int index, List<T> items) { foreach (var item in items) Insert(index++, item); }
        public void RemoveRangeWithItemNotifications(int index, int count) { while (count-- > 0) RemoveAt(index); }
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static partial class ToolUtils
    {
        public enum PlayMode { SingleLoop, ListLoop, RandomLoop, RepeatOff }
        public static string SanitizeFileName(string text, char[] invalid) => text;
        public static string ConvertLyrics(string text) => text;
        public static string GetFirstLetterAdvanced(string text) => text.Length == 0 ? "#" : text[..1];
    }
}
namespace WinUIMusicPlayer
{
    public static class App
    {
        public static TestWindow MainWindow { get; } = new();
        public static Microsoft.Extensions.Logging.ILogger<T> GetLogger<T>() => Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;
    }
    public sealed class TestWindow
    {
        public Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; } = new();
    }
}
namespace WinUIMusicPlayer.Services
{
    public sealed class AudioConverterService
    {
        public bool Succeed { get; set; }
        public static string GetExtensionForFormat(string format) => format;
        public async Task<bool> ConvertForExportAsync(Model.Music music, string path, string format, int rate, bool overwrite = true, Action<double>? reportProgress = null)
        {
            await Task.Yield();
            reportProgress?.Invoke(100);
            if (Succeed) await File.WriteAllTextAsync(path, "converted");
            return Succeed;
        }
    }
    public sealed partial class MusicDatabaseService
    {
        public bool FailLyrics { get; set; }
        public Task<Model.LyricsDocument> GetLyricsDocumentAsync(Model.Music music) => FailLyrics
            ? Task.FromException<Model.LyricsDocument>(new IOException("Fixture lyrics denied"))
            : Task.FromResult(Model.LyricsDocument.Empty);
    }
}
namespace WinUIMusicPlayer.Extensions
{
    public static class Extensions
    {
        public static WinUIMusicPlayer.Model.BulkObservableCollection<T> CreateShuffled<T>(this ObservableCollection<T> items)
            => new(items.Reverse());
    }
}

// USB progress/lifecycle tests do not request lyric content; format/IO behavior is covered by LyricsUnificationRegression.
// The Windows/MTP destination is exercised against a real phone by UsbTransferRegression.
namespace WinUIMusicPlayer.Helper
{
    public sealed class UsbPortableStorageWriter : IDisposable
    {
        public static int OpenCalls { get; set; }
        public static Exception? OpenError { get; set; }
        public static Task<UsbPortableStorageWriter> OpenAsync(Model.UsbStorageDevice device, string author, string album, CancellationToken token = default)
        {
            OpenCalls++;
            throw OpenError ?? new NotSupportedException("Use UsbTransferRegression for MTP integration.");
        }
        public Task CopyAsync(string source, bool overwrite = true) => throw new NotSupportedException();
        public Task<Model.UsbFileFingerprint> GetLastCopiedFingerprintAsync() => throw new NotSupportedException();
        public Task DeleteFileIfExistsAsync(string name) => throw new NotSupportedException();
        public void Dispose() { }
    }
}

namespace WinUIMusicPlayer.Services.Lyrics
{
    public class LyricsParser { public string ExportLrc(Model.LyricsDocument document) => ""; }
    public static class LyricsExporter
    {
        public static Task<string> SaveFilesAsync(string path, Model.LyricsDocument document, CancellationToken token) => Task.FromResult(path);
    }
}

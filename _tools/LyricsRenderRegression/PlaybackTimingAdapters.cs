using WinUIMusicPlayer.Model;

// The native test uses real sidecar IO and the production parser/projection. These
// dependencies are outside that path and fail if source selection unexpectedly calls them.
namespace WinUIMusicPlayer { internal static class AppData { public static string SystemLanguage => "en-US"; } }
namespace WinUIMusicPlayer.Model
{
    public sealed class Music
    {
        public int CueTrackNo { get; set; }
        public string CuePath { get; set; } = "";
        public bool IsCueTrack => CueTrackNo > 0;
        public string Title { get; set; } = "";
        public string LocalTrackKey => IsCueTrack ? $"{CuePath}|{CueTrackNo}" : Path;
        public int Id { get; set; }
        public int SourceId => 0;
        public string Path { get; set; } = "";
        public TimeSpan Duration { get; set; }
        public bool IsRemote => false;
        public string? EmbeddedLyrics => null;
    }
    public enum RemoteSourceKind { WebDav, Jellyfin, Navidrome, FeiNiu }
    public sealed class AutomaticLyricsRecord
    {
        public string TrackPath => throw new InvalidOperationException();
        public int SourceRevision => throw new InvalidOperationException();
        public long Revision => throw new InvalidOperationException();
        public string Lyrics => throw new InvalidOperationException();
        public LyricsFormat LyricsFormat => throw new InvalidOperationException();
        public LyricsDocument? ReadDocument() => throw new InvalidOperationException();
    }
    public sealed class WebDavSource
    {
        public RemoteSourceKind Kind { get; }
        public bool Enabled { get; }
    }
    internal static class AppSettings
    {
        public static string LocalLyricsFormatOrder => "krc,qrc,lrc,ttml";
        public static string LyricsSourceOrder => LyricsSourcePriority.DefaultOrder;
        public static bool IsAutoLyricsEnabled => false;
        public static bool IsLyricsPronunciationEnabled => true;
        public static bool IsMandarinPronunciationEnabled => true;
        public static bool IsCantonesePronunciationEnabled => true;
        public static bool IsJapanesePronunciationEnabled => true;
        public static bool IsKoreanPronunciationEnabled => true;
    }
}
namespace WinUIMusicPlayer.Services
{
    public sealed class MusicDatabaseService
    {
        public UnusedLyricsRepository Lyrics { get; } = new();
        public Task<WebDavSource?> GetRemoteSourceAsync(int id) => throw new InvalidOperationException("Unexpected remote source read");
    }
    public sealed class UnusedLyricsRepository
    {
        public Task<LyricsSnapshot> GetAsync(int id, CancellationToken token) => throw new InvalidOperationException("Unexpected database read");
        public Task<AutomaticLyricsRecord?> GetAutomaticAsync(int id, string kind) => throw new InvalidOperationException("Unexpected automatic cache read");
        public Task<bool> SaveAutomaticAsync(int id, string kind, string path, int sourceRevision, LyricsDocument document, long revision, CancellationToken token)
            => throw new InvalidOperationException("Unexpected automatic cache write");
        public Task<bool> SaveAsync(int id, LyricsDocument doc, long revision, string kind, string key = "", CancellationToken token = default, int expectedOwnerId = 0)
            => throw new InvalidOperationException("Unexpected database write");
    }
    public sealed class WebDavLibraryService
    {
        public Task<(LyricsDocument? Document, bool SourceAvailable, bool RequestFailed, int SourceRevision)> ReadLyricsDocumentAsync(
            Music music, RemoteSourceKind expectedKind, string order, CancellationToken token) => throw new InvalidOperationException("Unexpected remote lyrics access");
    }
    internal static class OneShotLyricsCache
    {
        public static Lyrics.LyricsCacheEntry? Load(string path) => throw new InvalidOperationException("Unexpected cache read");
        public static bool TrySave(string path, LyricsDocument document, long revision, string sourceKind = "Online") => throw new InvalidOperationException("Unexpected cache write");
    }
}
namespace WinUIMusicPlayer.Services.Lyrics
{
    // The production resolver requires the cache record's name as its boundary type.
    internal sealed record LyricsCacheEntry(LyricsDocument Document, long Revision, string SourceKind);
    public sealed class LyricsOnlineSearch
    {
        public Task<LyricsDocument?> SearchAsync(Music music, bool force, CancellationToken token) => throw new InvalidOperationException("Unexpected online search");
    }
}

using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("LyricsUiRegression")]

// Only external providers/application storage are substituted. Parsing, local file IO,
// SQLite repository, cache persistence and render models are production code.
namespace WinUIMusicPlayer
{
    public static class AppData { public static string SystemLanguage = "en-US"; }
}
namespace WinUIMusicPlayer.Model
{
    public class Music
    {
        [PrimaryKey] public int Id { get; set; }
        public int SongId { get; set; }
        [Ignore] public bool HasVersionLyrics { get; set; }
        public int SourceId { get; set; }
        [Ignore] public bool IsRemote => SourceId != 0;
        public string Path { get; set; } = "";
        public string Title { get; set; } = "Test";
        public string Author { get; set; } = "Author";
        public string Album { get; set; } = "Album";
        public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(10);
        public string? EmbeddedLyrics { get; set; }
        public bool IsLrcSearched { get; set; }
        public bool IsKrcSearched { get; set; }
        public int CueTrackNo { get; set; }
        public string CuePath { get; set; } = "";
        [Ignore] public bool IsCueTrack => CueTrackNo > 0;
        [Ignore] public string LocalTrackKey => IsCueTrack ? $"{CuePath}|{CueTrackNo}" : Path;
    }
    public static class AppSettings
    {
        public static string LocalLyricsFormatOrder = "krc,qrc,lrc,ttml";
        public static string LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
        public static bool IsAutoLyricsEnabled = true;
        public static bool IsLyricsPronunciationEnabled = true;
        public static bool IsMandarinPronunciationEnabled = true;
        public static bool IsCantonesePronunciationEnabled = true;
        public static bool IsJapanesePronunciationEnabled = true;
        public static bool IsKoreanPronunciationEnabled = true;
    }
}
namespace WinUIMusicPlayer.Services
{
    public class MusicDatabaseService(SQLiteAsyncConnection db, LyricsParser parser)
    {
        public LyricsRepository Lyrics { get; } = new(db, parser);
        public Dictionary<int, WebDavSource> RemoteSources { get; } = [];
        public SQLiteAsyncConnection GetDbConnection() => db;
        public Task<WebDavSource?> GetRemoteSourceAsync(int id) => Task.FromResult(RemoteSources.GetValueOrDefault(id));
        public Func<Task>? BeforeSave;
        public async Task SaveDetailsAsync(Music music, LyricsDocument document, long revision, CancellationToken token,
            bool lyricsChanged = true, int expectedOwnerId = 0, byte[]? cover = null)
        {
            if (BeforeSave is not null) await BeforeSave();
            await db.RunInTransactionAsync(connection =>
            {
                token.ThrowIfCancellationRequested();
                LyricsRepository.SaveInTransaction(connection, music.Id, document, revision, "User", lyricsChanged, expectedOwnerId);
                connection.Execute("UPDATE Music SET Title=? WHERE Id=?", music.Title, music.Id);
            });
        }
        public Task QueueMetadataWriteAsync(Music music, byte[]? cover, LyricsDocument document, long revision, CancellationToken token,
            bool lyricsChanged = true, int expectedOwnerId = 0) => SaveDetailsAsync(music, document, revision, token, lyricsChanged, expectedOwnerId);
    }
    public class WebDavLibraryService
    {
        public LyricsDocument? Result;
        public int Calls;
        public string? LastOrder;
        public RemoteSourceKind? LastKind;
        public bool SourceAvailable = true;
        public bool RequestFailed;
        public int SourceRevision;
        public Func<CancellationToken, Task<LyricsDocument?>>? Handler;
        public async Task<(LyricsDocument? Document, bool SourceAvailable, bool RequestFailed, int SourceRevision)> ReadLyricsDocumentAsync(
            Music music, RemoteSourceKind expectedKind, string order, CancellationToken token)
        {
            Calls++;
            LastOrder = order;
            LastKind = expectedKind;
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            return (Handler is not null ? await Handler(token) : Result, SourceAvailable, RequestFailed, SourceRevision);
        }
    }
    public static class OneShotLyricsCache
    {
        // Substitute the application storage path, but exercise actual JSON persistence and CAS.
        private static readonly LyricsCacheStore Store = new(
            Path.Combine(Environment.CurrentDirectory, "artifacts", "lyrics-cache-tests-" + Guid.NewGuid().ToString("N")), new());
        public static LyricsCacheEntry? Load(string path) => Store.Load(path);
        public static void Save(string path, LyricsDocument document) => Store.Save(path, document);
        public static bool SaveEdited(string path, LyricsDocument document, long revision) => Store.Save(path, document, revision, sourceKind: "User");
        public static bool TrySave(string path, LyricsDocument document, long revision, string sourceKind = "Online") => Store.Save(path, document, revision, sourceKind);
    }
}
namespace WinUIMusicPlayer.Services.Lyrics
{
    public class LyricsOnlineSearch
    {
        public int Calls;
        public Func<Music, bool, CancellationToken, Task<LyricsDocument?>> Handler = (_, _, _) => Task.FromResult<LyricsDocument?>(null);
        public Task<LyricsDocument?> SearchAsync(Music music, bool force, CancellationToken token)
        {
            Calls++;
            return Handler(music, force, token);
        }
    }
}

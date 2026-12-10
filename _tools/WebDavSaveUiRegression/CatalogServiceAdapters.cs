using System.ComponentModel;
using CommunityToolkit.WinUI;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services
{
    public sealed partial class WebDavLibraryService
    {
        internal Task GetScheduledScanForFixture(int sourceId)
        {
            lock (_gate) return _scans[sourceId].Work;
        }

        internal Task GetConfiguredScansForFixture()
        {
            lock (_gate) return _configuredScans;
        }
    }

    public partial class MusicDatabaseService(SQLiteAsyncConnection connection)
    {
        private readonly SQLiteAsyncConnection _dbConnection = connection;
        private readonly SemaphoreSlim _publication = new(1, 1);
        public Task WhenInitialized => Task.CompletedTask;
        public SongVersionStore Versions { get; } = new(connection);
        public LyricsRepository Lyrics { get; } = new(connection, new LyricsParser());
        internal AppViewModel? Projection { get; set; }

        internal async Task PublishLibraryChangesAsync(CancellationToken token)
        {
            await _publication.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Projection is { } projection)
                    await projection.PublishChangesAsync(_dbConnection).ConfigureAwait(false);
            }
            finally { _publication.Release(); }
        }

        internal async Task PublishRemoteScanBatchAsync(Action publish, CancellationToken token)
        {
            await _publication.WaitAsync(token).ConfigureAwait(false);
            try { await App.MainWindow.DispatcherQueue.EnqueueAsync(publish).ConfigureAwait(false); }
            finally { _publication.Release(); }
        }
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    // The actual WinUI dispatcher hosts the published songs. The shell's other pages are outside this fixture.
    public sealed class AppViewModel
    {
        private readonly MusicDatabaseService _database;
        private readonly DispatcherQueue _dispatcher;

        public AppViewModel(MusicDatabaseService database, DispatcherQueue dispatcher)
        {
            _database = database;
            _dispatcher = dispatcher;
            database.Projection = this;
        }

        public event Action? SongsSourceChanged;
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public TestState State { get; } = new();
        public List<Music> SongsSource { get; } = [];
        public List<Music> CurrentPlayingList { get; } = [];
        public Music? CurrentPlayingMusic => null;
        public bool PublishedOffUiThread { get; private set; }
        public int SnapshotPublications { get; private set; }
        public int IncrementalSnapshotPublications { get; private set; }
        public bool CanPublishState => true;
        public void RefreshPlayListSummaries() => PublishedOffUiThread |= !_dispatcher.HasThreadAccess;
        public Task RefreshPlayListSongMapping()
        {
            PublishedOffUiThread |= !_dispatcher.HasThreadAccess;
            return Task.CompletedTask;
        }

        public Music? FindById(int id) => SongsSource.Find(music => music.Id == id);

        public void AppendSongsBatch(List<Music> songs)
        {
            PublishedOffUiThread |= !_dispatcher.HasThreadAccess;
            SongsSource.AddRange(songs);
            SongsSourceChanged?.Invoke();
        }

        internal Task RefreshLibraryChangesAsync(CancellationToken token = default) => _database.PublishLibraryChangesAsync(token);

        internal async Task PublishChangesAsync(SQLiteAsyncConnection connection)
        {
            var delta = await LibraryChanges.ReadAsync(connection).ConfigureAwait(false);
            var snapshot = delta is null ? await LibraryChanges.ReadSnapshotAsync(connection).ConfigureAwait(false) : null;
            if (delta is { TrackIds.Count: 0, EntryIds.Count: 0 }) return;
            await _dispatcher.EnqueueAsync(() =>
            {
                SnapshotPublications++;
                PublishedOffUiThread |= !_dispatcher.HasThreadAccess;
                if (delta is not null)
                {
                    IncrementalSnapshotPublications++;
                    LibraryState.ApplyChangedRows(SongsSource, delta.TrackIds, delta.Tracks, static row => row.Id,
                        static (current, row) => current.MatchesLibraryRow(row) ? current : row);
                    LibraryState.RestoreTrackOrder(SongsSource);
                }
                else
                {
                    SongsSource.Clear();
                    SongsSource.AddRange(snapshot!.Music);
                }
                SongsSourceChanged?.Invoke();
            }).ConfigureAwait(false);
        }
    }

    public sealed class TestState
    {
        public TestPreferences Preferences { get; } = new();
    }
    public sealed class TestPreferences : ObservableObject { }
}

namespace WinUIMusicPlayer.Model
{
    public static class AppSettings
    {
        public static string MusicCoverCache { get; set; } = "";
        public static string[] ArtistSplitters => [];
    }
    public static class AppData { public static string SystemLanguage => "en"; }
}

namespace WinUIMusicPlayer.Services.WebDav
{
    public sealed record RemoteMetadata(string Title, string Artist, string Album, int Track, int Disc, int Year,
        int SampleRate, int Channels, int BitDepth, int BitRate, double DurationMs,
        AdditionalMusicMetadata? AdditionalMetadata = null, string CodecId = "", int EncodingKind = 0);

    public static class RemoteMetadataProbe
    {
        public static Func<RemoteMetadata>? ReadForFixture { get; set; }
        public static RemoteMetadata ReadMetadata(Stream input, string extension, CancellationToken token) =>
            ReadForFixture?.Invoke() ?? throw new InvalidOperationException("The WebDAV fixture disables native metadata reads.");
    }
}

namespace WinUIMusicPlayer.Reader
{
    public static class AudioCoverReader
    {
        public static byte[] ReadCover(Stream input, string extension) =>
            throw new InvalidOperationException("Only authenticated catalog cover endpoints are tested.");
    }
}

namespace WinUIMusicPlayer
{
    public static class App { public static Window MainWindow { get; set; } = null!; }
}

namespace WinUIMusicPlayer.Helper
{
    internal static class PlaybackCoverImage
    {
        public const string CacheSuffix = "_display1280_v2.png";
        private const string LegacyCacheSuffix = "_display1536_v1.png";
        public static string GetCachePath(string path) => path + CacheSuffix;
        public static string? GetDisplayCacheSuffix(string path) =>
            path.EndsWith(CacheSuffix, StringComparison.OrdinalIgnoreCase) ? CacheSuffix :
            path.EndsWith(LegacyCacheSuffix, StringComparison.OrdinalIgnoreCase) ? LegacyCacheSuffix : null;
    }
}

namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils { public static string GetString(string key) => key; }
}

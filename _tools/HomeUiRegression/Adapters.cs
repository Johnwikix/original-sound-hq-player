using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SQLite;
using System.Windows.Input;
using System.Xml.Linq;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;

namespace AnimatedWin2dControls.Messages { }
namespace Microsoft.Xaml.Interactivity { }
namespace WinUIMusicPlayer.Behaviors { }
namespace WinUIMusicPlayer
{
    public static class App
    {
        public static IServiceProvider Services { get; set; } = null!;
        public static CoverFixtureMainWindow MainWindow { get; set; } = null!;
        public static ILogger<T> GetLogger<T>() => FixtureLogger<T>.Instance;
    }
}
internal sealed class FixtureLogger<T> : ILogger<T>
{
    internal static FixtureLogger<T> Instance { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(level)) File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "native-diagnostics.log"), formatter(state, error) + Environment.NewLine + error + Environment.NewLine);
    }
}
namespace WinUIMusicPlayer.Model
{
    public enum PlaylistCreationOrigin { Local, FeiNiu, Jellyfin, Navidrome, M3u8 }
    public sealed class PlayList
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public PlaylistCreationOrigin CreationOrigin { get; set; }
    }

    public static class AppSettings
    {
        public static string LyricsSourceOrder => "file,database,online,feiniu";
        public static string[] ArtistSplitters { get; } = [";", "/"];
        public static string MusicCoverCache { get; set; } = Path.Combine(AppContext.BaseDirectory, "covers");
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        internal static string FindRawCachePath(string imageHash) => Services.WebDav.WebDavCachePaths.FindCover(AppSettings.MusicCoverCache, imageHash);
        internal static string GetDisplayCoverCachePath(string rawPath) =>
            Path.Combine(Path.GetDirectoryName(rawPath)!, Path.GetFileNameWithoutExtension(rawPath) + "_display1536_v1.png");
        private static readonly Dictionary<string, string> Text = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "home-resources.resw"))
            .Root!.Elements("data").ToDictionary(x => x.Attribute("name")!.Value, x => x.Element("value")!.Value);
        public static string GetString(string key) => Text.TryGetValue(key, out var value) ? value : throw new Exception("Missing resource " + key);
        public static async Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> ConvertByteArrayToBitmapImage(byte[] bytes, int maxSize = 0)
        {
            if (bytes.Length == 0) return null;
            try
            {
                using var stream = new MemoryStream(bytes, false);
                var image = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = maxSize };
                await image.SetSourceAsync(System.IO.WindowsRuntimeStreamExtensions.AsRandomAccessStream(stream));
                return image;
            }
            catch (Exception) { return null; }
        }
        public static void OpenFileInExplorer(string path) { }
        internal static Music? EditorCoverTarget;
        internal static Func<CancellationToken, Task<byte[]?>>? EditorCoverRead;
        public static Task<(Music, string)> GetMusicInfo(Windows.Storage.StorageFile file)
            => Task.FromResult((new Music { Path = file.Path }, "[00:01.000]Embedded fixture"));
        public static int RawActive;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte[]> Artwork = new();
        public static void PrepareArtwork(int id, int width = 256, int height = 256)
        {
            var bytes = new byte[54 + width * height * 4];
            bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), -height);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28), 32);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int p = 54 + (y * width + x) * 4;
                    double wave = Math.Sin(x * .018 + y * .025 + id) * .5 + .5;
                    bytes[p] = (byte)(40 + (id * 51 % 130) + wave * 50);
                    bytes[p + 1] = (byte)(30 + (id * 23 % 120) + y * .15);
                    bytes[p + 2] = (byte)(45 + (id * 71 % 135) + wave * 45);
                    bytes[p + 3] = 255;
                }
            Artwork[id] = bytes;
        }
        public static void PrepareCenteredArtwork(int id)
        {
            PrepareArtwork(id);
            var bytes = Artwork[id];
            for (int y = 0; y < 256; y++)
                for (int x = 0; x < 256; x++)
                {
                    int p = 54 + (y * 256 + x) * 4;
                    bytes[p] = (byte)(x > 170 ? 220 : 20);
                    bytes[p + 1] = (byte)(x >= 85 && x <= 170 ? 220 : 20);
                    bytes[p + 2] = (byte)(x < 85 ? 220 : 20);
                }
        }
        public static async Task<byte[]?> GetRawImage(Music music, bool isManual = false, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref RawActive);
            try
            {
                if (ReferenceEquals(music, EditorCoverTarget) && EditorCoverRead is { } read) return await read(cancellationToken);
                await Task.Delay(60, cancellationToken);
                return Artwork.GetValueOrDefault(music.Id) ?? [];
            }
            finally { Interlocked.Decrement(ref RawActive); }
        }

        internal static async Task<CoverData?> ReadCoverAsync(CoverRequest request, CancellationToken token)
        {
            var bytes = await GetRawImage(request.Music, cancellationToken: token);
            return request.IsCurrent() ? new CoverData(bytes ?? [], request) : null;
        }
    }
    public static class BindUtils
    {
        public static double MusicRowOpacity(bool playable) => playable ? 1 : .5;
        public static Visibility GetHrMusicVisibility(int rate, int depth) => Visibility.Collapsed;
        public static string TimeSpanToTextConverter(TimeSpan time) => time.ToString();
        public static string IsExistOnDeviceGlyphConverter(int exists) => "\uE8FB";
        public static string MusicSourceGlyph(bool remote, bool offline, bool cached) => "\uE753";
        public static string MusicSourceLabel(bool remote, bool cached) => remote ? "Remote" : "Local";
        public static double BoolToOpacityReConverter(bool value) => value ? 0 : 1;
        public static double BoolToOpacityConverter(bool value) => value ? 1 : 0;
        public static bool BoolToBoolReConverter(bool value) => !value;
        public static Visibility BoolToVisibilityConverter(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        public static string FavouriteGlyphConverter(bool value) => value ? "\uEB52" : "\uEB51";
    }
}
namespace WinUIMusicPlayer.Services
{
    public static class MusicCommands
    {
        public static MusicDetailsRequest? LastDetailsPlay;
        public static IAsyncRelayCommand<MusicDetailsRequest> DetailsPlayCommand { get; } = new AsyncRelayCommand<MusicDetailsRequest>(request => { LastDetailsPlay = request; return Task.CompletedTask; });
        public static Music? LastRowMusic;
        public static PlayListMusicItem? LastPlaylistEntry;
        public static ICommand PlayCommand { get; } = new RelayCommand<Music>(music => LastRowMusic = music);
        public static IAsyncRelayCommand<PlayListMusicItem> PlayPlaylistEntryCommand { get; } = new AsyncRelayCommand<PlayListMusicItem>(entry =>
        {
            LastPlaylistEntry = entry;
            return Task.CompletedTask;
        }, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        public static ICommand UpdateFavouriteCommand { get; } = new RelayCommand<Music>(m =>
        {
            if (m is null) return;
            m.IsFavorite = !m.IsFavorite;
        });
        public static ICommand AddToPlayListCommand { get; } = new RelayCommand(() => { });
        public static Music? LastOpenedSource { get; private set; }
        public static ICommand OpenSourceCommand { get; } = new RelayCommand<Music>(music => LastOpenedSource = music);
        public static void OnLyricsOffsetChanged(Music music, int value) { }
    }
    public partial class MusicDatabaseService
    {
        public SongVersionStore Versions { get; private set; } = null!;
        public async Task PublishVersionStateAsync(int musicId)
        {
            var app = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ViewModel.AppViewModel>(App.Services);
            await app.RefreshSongsSourceAsync();
        }
        public async Task InitializeVersionsAsync()
        {
            Versions = new(_dbConnection);
            await Versions.InitializeAsync();
            await Lyrics.InitializeAsync();
        }
        public Task GetPlayListMusic() => Task.CompletedTask;
        private readonly SQLiteAsyncConnection _dbConnection;
        private Task _initialized = Task.CompletedTask;
        public Task PlaylistGate { get; set; } = Task.CompletedTask;
        public bool FailPlaylistAdd { get; set; }
        public int PlaylistAddsStarted;
        public async Task AddMusicToPlayList(int playlistId, int musicId)
        {
            PlaylistAddsStarted++;
            await PlaylistGate;
            if (FailPlaylistAdd) throw new IOException("fixture playlist failure");
            if (await _dbConnection.Table<PlayListMusic>().Where(item => item.PlayListId == playlistId && item.MusicId == musicId).FirstOrDefaultAsync() is not null) return;
            var last = await _dbConnection.Table<PlayListMusic>().Where(item => item.PlayListId == playlistId).OrderByDescending(item => item.Order).FirstOrDefaultAsync();
            await _dbConnection.InsertAsync(new PlayListMusic { PlayListId = playlistId, MusicId = musicId, Order = (last?.Order ?? 0) + 1 });
            NotifyRecommendationPreferencesChanged();
        }
        public void NotifyRecommendationPreferencesChanged() => RecommendationPreferencesChanged?.Invoke();
        public int QueriesStarted;
        public Task WhenInitialized { get { QueriesStarted++; return _initialized; } set => _initialized = value; }
        public MusicDatabaseService(SQLiteAsyncConnection database)
        {
            _dbConnection = database;
            Lyrics = new(database, new());
        }
        public WinUIMusicPlayer.Services.Lyrics.LyricsRepository Lyrics { get; }
        public SQLiteAsyncConnection GetDbConnection() => _dbConnection;
    }
    public sealed class PlaybackStatsService
    {
        public const double QualifiedRatio = .5;
        public event Action? StatsUpdated;
        public void Notify() => StatsUpdated?.Invoke();
    }
    public sealed class PlaybackCoordinator(WinUIMusicPlayer.ViewModel.AppViewModel app, PlaybackStatsService statistics)
    {
        public int LastId;
        public bool LastExactVersion;
        public async Task PlayAsync(Music music, long entryId = 0, bool exactVersion = false)
        {
            LastId = music.Id;
            LastExactVersion = exactVersion;
            app.CurrentPlayingMusic = music;
            statistics.Notify();
            await Task.Yield();
        }
    }
    public sealed partial class WebDavLibraryService
    {
        public event Action<int, bool>? SourceAvailabilityChanged;
        public void Notify(int id, bool offline) => SourceAvailabilityChanged?.Invoke(id, offline);
    }
}
namespace WinUIMusicPlayer.ViewModel
{
    public sealed class FixturePreferences : ObservableObject
    {
        public void Notify() => OnPropertyChanged("ArtistSplitSymbols");
    }
    public sealed class FixtureState
    {
        public LibraryState Library { get; } = new();
        public Services.AppLifecycle Lifecycle { get; } = new();
        public FixturePreferences Preferences { get; } = new();
    }
    public sealed class AppViewModel : ObservableObject
    {
        public FixtureState State { get; } = new();
        public List<Music> SongsSource => State.Library.Songs;
        public BulkObservableCollection<Music> FavoriteSongs { get; } = [];
        public BulkObservableCollection<PlayList> AllPlayList { get; } = [];
        public (Music Music, bool ExactFiles, int? SourceScope)? LastQueuedMusic { get; private set; }
        public void AddMusicToCurrentPlayList(Music music, bool exactFiles = false, int? sourceScope = null)
            => LastQueuedMusic = (music, exactFiles, sourceScope);
        public BulkObservableCollection<Music> SequentialPlayingList { get; set; } = [];
        public bool IsBackBtnEnable { get; set => SetProperty(ref field, value); }
        public bool IsPlaybackEngineReady { get; set => SetProperty(ref field, value); }
        public bool IsInitialized => State.Lifecycle.IsReady;
        public bool CanPublishState => State.Lifecycle.Phase != Services.AppPhase.Stopping;
        public bool CanStartPlayback => IsInitialized && IsPlaybackEngineReady;
        public Music? CurrentPlayingMusic
        {
            get => field;
            set
            {
                var previous = DisplayedPlaybackMusic;
                if (SetProperty(ref field, value) && !ReferenceEquals(previous, DisplayedPlaybackMusic))
                    OnPropertyChanged(nameof(DisplayedPlaybackMusic));
            }
        }
        public Music? PreviewPlaybackMusic
        {
            get => field;
            set
            {
                var previous = DisplayedPlaybackMusic;
                if (SetProperty(ref field, value) && !ReferenceEquals(previous, DisplayedPlaybackMusic))
                    OnPropertyChanged(nameof(DisplayedPlaybackMusic));
            }
        }
        public Music? DisplayedPlaybackMusic => PreviewPlaybackMusic ?? CurrentPlayingMusic;
        public bool IsPlaying { get; set => SetProperty(ref field, value); }
        public TimeSpan CurrentPlayingTime { get; set => SetProperty(ref field, value); }
        public Visibility LibraryEmptyVisibility { get; set; } = Visibility.Collapsed;
        public void NotifySongsSourceChanged() => SongsSourceChanged?.Invoke();
        public event Action? SongsSourceChanged;
        public event Action? SharedFavoriteChanged;
        public IReadOnlyList<Music>? FindMultipleVersions(int songId)
        {
            var versions = FindVersions(songId);
            return versions.Count > 1 ? versions : null;
        }
        public IReadOnlyList<Music> FindVersions(int songId) => SongsSource.Where(m => m.SongId == songId).ToArray();
        public Music? FindDisplayVersion(int songId, int source = -1) => Services.SongVersionPolicy.Order(FindVersions(songId), FindVersions(songId).FirstOrDefault()?.SongPreferredMusicId).FirstOrDefault();
        public Task RefreshSongsSourceAsync(CancellationToken token = default) => RefreshVersionsCoreAsync(token);
        internal Task RefreshLibraryChangesAsync(CancellationToken token = default) => RefreshVersionsCoreAsync(token);
        private async Task RefreshVersionsCoreAsync(CancellationToken token)
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Services.MusicDatabaseService>(App.Services);
            var songs = (await db.Versions.ReadLibraryAsync(false)).Music;
            token.ThrowIfCancellationRequested();
            Replace(songs);
        }
        public void RefreshAllViews() { }
        public void LoadLyricsToUI(Music music) { }
        public Music? FindById(int id) => SongsSource.Find(m => m.Id == id);
        public void Replace(List<Music> songs)
        {
            State.Library.Replace(songs);
            SongsSourceChanged?.Invoke();
            State.Library.NotifyChanged();
            LibraryEmptyVisibility = songs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    public sealed class AddFolderViewModel : ObservableObject
    {
        public bool IsScanning { get; set => SetProperty(ref field, value); }
        public IAsyncRelayCommand AddFolderCommand { get; } = new AsyncRelayCommand(() => Task.CompletedTask);
        public Task DropFoldersAsync(IReadOnlyList<Windows.Storage.IStorageItem> items) => Task.CompletedTask;
    }
}

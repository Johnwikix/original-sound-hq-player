using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

// SQLite persistence and both ViewModels are production code. Device playback, vault, cache and main app are adapters.
namespace WinUIMusicPlayer.Services
{
    public partial class MusicDatabaseService(SQLiteAsyncConnection connection)
    {
        private readonly SQLiteAsyncConnection _dbConnection = connection;
        public Task WhenInitialized => Task.CompletedTask;
        public SongVersionStore Versions { get; set; } = null!;
        public Lyrics.LyricsRepository Lyrics { get; } = new(connection, new Lyrics.LyricsParser());
    }
    public sealed record WebDavScanStatus(int SourceId, string Phase, int Found, int Tagged, string? Error = null);
    public sealed class WebDavLibraryService(MusicDatabaseService? database = null)
    {
        public CancellationToken StoppingToken => CancellationToken.None;
        public WebDavSource? Saved { get; private set; }
        public WebDavSource? Tested { get; private set; }
        public TaskCompletionSource? SaveGate { get; set; }
        public TaskCompletionSource? SaveStarted { get; set; }
        public TaskCompletionSource? TestGate { get; set; }
        public Exception? SaveFailure { get; set; }
        public int SaveCalls { get; private set; }
        public int ScanStarts { get; private set; }
        public string? SavedPassword { get; private set; }
        public event Action? SourcesChanged;
        public event Action<int, bool>? SourceAvailabilityChanged { add { } remove { } }
        public bool IsSourceOffline(int sourceId) => false;
        public event Action<WebDavScanStatus>? StatusChanged { add { } remove { } }
        public WebDavScanStatus? GetStatus(int sourceId) => null;
        public WebDavConnection Connect(WebDavSource source) => new(WebDavTransport.NormalizeRoot(source.BaseUri), source.UserName, "",
            string.IsNullOrEmpty(source.TrustedCertificateSha256) ? null : new(source.TrustedCertificateOrigin, source.TrustedCertificateSha256));
        public async Task TestSourceAsync(WebDavSource source, string? password, CancellationToken token)
        {
            await Task.Yield();
            if (TestGate is { } gate) await gate.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            Tested = source;
        }
        public Task CancelScanAsync(int id) => Task.CompletedTask;
        public async Task SaveSourceAsync(WebDavSource source, string? password)
        {
            SaveCalls++;
            await Task.Yield();
            SaveStarted?.TrySetResult();
            if (SaveGate is { } gate) await gate.Task;
            if (SaveFailure is { } failure) throw failure;
            if (database is not null) await database.SaveWebDavSourceAsync(source);
            Saved = source;
            SavedPassword = password;
            SourcesChanged?.Invoke();
        }
        internal async Task SaveAndScanSourceAsync(WebDavSource source, string? password)
        {
            await SaveSourceAsync(source, password);
            if (source.Enabled) ScanStarts++;
        }
        public async Task RemoveSourceAsync(WebDavSource source)
        {
            await database!.RemoveWebDavSourceAsync(source.Id);
            SourcesChanged?.Invoke();
        }
        public Task ScanAsync(WebDavSource source) => Task.CompletedTask;
        public WebDavCacheSettings? SavedCache { get; private set; }
        public async Task ApplyCacheSettingsAsync(WebDavCacheSettings settings)
        {
            if (database is not null) await database.SaveWebDavCacheSettingsAsync(settings);
            SavedCache = settings;
        }
    }
    public sealed class RemotePlaybackService { public Task StopSourceAsync(int sourceId) => Task.CompletedTask; }
    public sealed class LibraryQueries
    {
        public int Filter { get; private set; } = -1;
        public void SetSourceFilter(int id) => Filter = id;
    }
    public static class MusicCommands
    {
        public static void OnLyricsOffsetChanged(Music music, int value) { }
        public static ICommand PlayCommand => null!;
        public static ICommand UpdateFavouriteCommand => null!;
        public static ICommand AddToPlayListCommand => null!;
        public static ICommand OpenSourceCommand { get; } = new CommunityToolkit.Mvvm.Input.RelayCommand<WinUIMusicPlayer.Model.Music>(_ => { });
    }
}
namespace WinUIMusicPlayer.Services.WebDav
{
    public sealed class RemoteAudioCache { public long GetSize() => 0; public void Clear() { } }
    public sealed record RemoteMetadata(string Title, string Artist, string Album, int Track, int Disc, int Year,
        int SampleRate, int Channels, int BitDepth, int BitRate, double DurationMs, AdditionalMusicMetadata? AdditionalMetadata = null,
        string CodecId = "", int EncodingKind = 0);
}
namespace WinUIMusicPlayer.ViewModel
{
    public sealed class AppViewModel
    {
        public TestState State { get; } = new();
        public List<Music> SongsSource { get; } = [];
        public string MusicCoverCache => Path.GetTempPath();
        public Music? CurrentPlayingMusic => null;
        public int Refreshes { get; private set; }
        public void RefreshDataSource() => Refreshes++;
    }
    public sealed class TestState
    {
        public TestBrowse Browse { get; } = new();
        public TestPreferences Preferences { get; } = new();
    }
    public sealed class TestBrowse { public int SourceFilterId { get; set; } = -1; }
    public sealed class TestPreferences : ObservableObject { }
}
namespace WinUIMusicPlayer.Model { public static class AppSettings { public static string MusicCoverCache => ""; } }
namespace WinUIMusicPlayer { public static class App { public static Window MainWindow { get; set; } = null!; } }
namespace WinUIMusicPlayer.Helper
{
    public static class DialogHelper { public static Task<bool> ShowConfirmAsync(XamlRoot root, string key) => Task.FromResult(true); }
}
namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        public static string GetString(string key) => key switch
        {
            "WebDavCertificateDetails" => "{0}\n{1}\n{2}\n{3:g} — {4:g}\n{5}\n{6}",
            "MusicSourcesSaveFailed" => "Could not save {0}. Add or edit the source to try again.",
            _ => key
        };
    }
}
namespace AnimatedWin2dControls.Messages { public sealed class Unused { } }

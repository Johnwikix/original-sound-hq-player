using System.Collections.ObjectModel;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;
using CommunityToolkit.Mvvm.ComponentModel;

// Only the shell/library publication boundary, playback commands and raw artwork I/O are substituted.
// The page, statistics queries, observable rows, view model, behavior, WIC decode and WinRT source are production code.
namespace WinUIMusicPlayer.Model
{
    public sealed class Music : ObservableObject
    {
        [PrimaryKey] public int Id { get; set; }
        public int SongId { get; set; }
        public string Title { get; set; } = "Song";
        public string Author { get; set; } = "Artist";
        public string Album { get; set; } = "Album";
        public string Path { get; set => SetProperty(ref field, value); } = "";
        public long CoverAudioWriteTicks { get; set; }
        public string CoverSourceStamp { get; set => SetProperty(ref field, value); } = "";
        public string CoverOverridePath { get; set => SetProperty(ref field, value); } = "";
        public string Extension { get; set; } = "";
        public string LocalTrackKey => Path;
        public string ImageHash { get; set => SetProperty(ref field, value); } = "";
        public int SourceId { get; set; }
        [Ignore] public bool IsRemote { get => SourceId != 0; set => SourceId = value ? 1 : 0; }
        public int PlayCount { get; set; }
        public TimeSpan Duration { get; set; } = TimeSpan.FromMinutes(3);
    }
    public sealed class BulkObservableCollection<T>(IEnumerable<T> source) : ObservableCollection<T>(source);
}
namespace WinUIMusicPlayer.ViewModel
{
    public sealed class AppViewModel
    {
        public List<Music> SongsSource { get; } = [];
        public BulkObservableCollection<Music> SequentialPlayingList { get; set; } = new([]);
        public event Action? SongsSourceChanged;
        public event Action<long>? CurrentPlayingTimeChanged;
        public bool CanPublishState => true;
        public bool IsBackBtnEnable { get; set; }
        public bool IsPlaying => false;
        public bool TryFindById(int id, out Music? music)
        {
            music = SongsSource.Find(item => item.Id == id);
            return music is not null;
        }
        public void Publish(params Music[] songs)
        {
            SongsSource.Clear();
            SongsSource.AddRange(songs);
            SongsSourceChanged?.Invoke();
        }
    }
}
namespace WinUIMusicPlayer.ViewModel.Pages
{
    public sealed class MusicBrowseViewModel
    {
        public Task PlayMusic(Music music, bool IsChangeList) => Task.CompletedTask;
    }
}
namespace WinUIMusicPlayer.Services
{
    public sealed class MusicDatabaseService(SQLiteAsyncConnection connection)
    {
        public Task WhenInitialized => Task.CompletedTask;
        public SQLiteAsyncConnection GetDbConnection() => connection;
    }

    public sealed class WebDavLibraryService
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<int, (byte[] Bytes, bool CanMatch)> Covers = new();

        internal async Task<(byte[] Bytes, bool CanMatch)> ReadCoverResultAsync(CoverRequest music, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Covers.TryGetValue(music.Id, out var result)) return ([], false);
            string path = MatchedPath(music);
            return result.CanMatch && File.Exists(path)
                ? (await File.ReadAllBytesAsync(path, token), false)
                : result;
        }

        internal async Task<bool> CacheMatchedCoverAsync(CoverRequest music, byte[] picture, CancellationToken token, int generation)
        {
            if (!music.IsCurrent()) return false;
            string path = MatchedPath(music);
            await WinUIMusicPlayer.Helper.PlaybackCoverCache.StoreAsync(path, picture, token, generation);
            return music.IsCurrent();
        }

        private static string MatchedPath(CoverRequest music)
            => WebDavCachePaths.MatchedCover(Utils.AppSettings.MusicCoverCache, music.ImageHash.Length > 0 ? music.ImageHash : $"legacy-{music.Id}");
    }
}
namespace WinUIMusicPlayer.WebService
{
    public sealed class LrcService
    {
        public int MatchCount;
        public Func<Music, CancellationToken, Task<byte[]?>> MatchAsync { get; set; } = (_, _) => Task.FromResult<byte[]?>(null);

        public Task<byte[]?> GetMixedCoverImageAsync(string title, string author, string album, CancellationToken token)
        {
            Interlocked.Increment(ref MatchCount);
            return MatchAsync(new Music { Title = title, Author = author, Album = album }, token);
        }
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class AppSettings
    {
        public static string MusicCoverCache { get; set; } = "";
        public static bool IsAutoCoverEnabled { get; set; }
    }
    public static class CjkStringComparer
    {
        public static int Compare(string? left, string? right) => string.CompareOrdinal(left, right);
    }
    public partial class ToolUtils
    {
        public static string GetString(string key) => new Microsoft.Windows.ApplicationModel.Resources.ResourceLoader().GetString(key);
        internal static string FindRawCachePath(string hash) => WebDavCachePaths.FindCover(AppSettings.MusicCoverCache, hash);
        internal static string GetDisplayCoverCachePath(string rawPath) =>
            Path.Combine(Path.GetDirectoryName(rawPath)!, Path.GetFileNameWithoutExtension(rawPath) + "_display1536_v1.png");
        public static int Reads;
        public static TaskCompletionSource? ReadGate;
        public static Action<Music>? ReadStarted;
        internal static Func<CoverRequest, CancellationToken, Task<CoverData?>>? TestRead;
        internal static async Task<CoverData?> ReadCoverAsync(CoverRequest request, CancellationToken token)
        {
            byte[] bytes;
            if (TestRead is { } reader) return await reader(request, token);
            if (request.IsRemote && request.Path.StartsWith("remote://", StringComparison.Ordinal))
                bytes = await GetRemoteRawImageAsync(request, false, token);
            else
            {
                Interlocked.Increment(ref Reads);
                ReadStarted?.Invoke(request.Music);
                if (ReadGate is { } gate) await gate.Task.WaitAsync(token);
                bytes = await File.ReadAllBytesAsync(request.Path, token);
            }
            return request.IsCurrent() ? new CoverData(bytes, request) : null;
        }
    }
}

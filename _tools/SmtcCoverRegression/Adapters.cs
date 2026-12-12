using System.Windows.Input;
using Microsoft.Extensions.Logging.Abstractions;

namespace WinUIMusicPlayer
{
    internal static class App
    {
        internal static TestWindow MainWindow { get; } = new();
        internal static IServiceProvider Services => throw new InvalidOperationException("Unexpected service lookup.");
    }
    internal sealed class TestWindow { internal TestDispatcher DispatcherQueue { get; } = new(); }
    internal sealed class TestDispatcher
    {
        internal bool TryEnqueue(Action action) { action(); return true; }
    }
}
namespace WinUIMusicPlayer.Model
{
    public sealed class Music
    {
        public int Id { get; init; }
        public int SourceId => 0;
        public string Path { get; init; } = "";
        public string Extension { get; init; } = "";
        public string Title { get; init; } = "";
        public string Author { get; init; } = "";
        public string Album { get; init; } = "";
        public string ImageHash { get; set; } = "";
        public string CoverOverridePath { get; set; } = "";
        public long CoverAudioWriteTicks { get; set; }
        public string CoverSourceStamp { get; set; } = "";
        public bool IsRemote => false;
    }
    internal static class AppData { internal static bool IsPlaying => false; }
    internal static class AppSettings
    {
        public static string MusicCoverCache { get; set; } = "";
        public static bool IsAutoCoverEnabled { get; set; }
    }
}
namespace WinUIMusicPlayer.ViewModel { internal sealed class NamespaceMarker; }
namespace WinUIMusicPlayer.Services
{
    public sealed class PlaybackCommands
    {
        public ICommand ToggleCommand { get; } = new TestCommand();
        public ICommand PlayCommand { get; } = new TestCommand();
        public ICommand PauseCommand { get; } = new TestCommand();
        public ICommand NextCommand { get; } = new TestCommand();
        public ICommand PreviousCommand { get; } = new TestCommand();
        public ICommand SeekCommand { get; } = new TestCommand();
    }
    internal sealed class TestCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
    }
    internal sealed class MusicDatabaseService
    {
        internal sealed record Connection(string DatabasePath);
        internal Connection GetDbConnection() => throw new InvalidOperationException("Unexpected database lookup.");
        internal Task<bool> UpdateCoverSourceAsync(int id, string path, string expectedStamp, string expectedOverride,
            string expectedHash, string revision, string hash, long expectedAudioTicks, long audioTicks,
            string title, string author, string album) => throw new InvalidOperationException("Unexpected cover metadata update.");
    }
}
namespace WinUIMusicPlayer.Utils
{
    public partial class ToolUtils
    {
        private static readonly NullLogger _logger = NullLogger.Instance;
        private static readonly HashSet<string> FastReadExtensions = new(StringComparer.OrdinalIgnoreCase) { "mp3" };

        private static Task<byte[]> GetRemoteRawImageAsync(CoverRequest request, bool isManual, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected remote cover lookup.");
    }
}
namespace WinUIMusicPlayer.Services.WebDav
{
    public sealed record WebDavEntry(string Href, string Name, bool IsDirectory, long Length, string ETag, DateTimeOffset? Modified);
}
namespace WinUIMusicPlayer.WebService
{
    internal sealed class LrcService
    {
        internal Task<byte[]?> GetMixedCoverImageAsync(string title, string author, string album, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected online cover match.");
    }
}
namespace CommunityToolkit.WinUI
{
    internal static class TestDispatcherExtensions
    {
        internal static Task<T> EnqueueAsync<T>(this WinUIMusicPlayer.TestDispatcher dispatcher, Func<T> action) =>
            throw new InvalidOperationException("Unexpected dispatcher callback.");
    }
}

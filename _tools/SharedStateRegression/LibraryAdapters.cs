using System.Collections.Generic;

namespace WinUIMusicPlayer.State
{
    public sealed class AppState
    {
        public Services.AppLifecycle Lifecycle { get; } = new();
        public LibraryState Library { get; } = new();
        public BrowseState Browse { get; } = new();
        public LibraryViews LibraryViews { get; } = new();
    }
    public sealed class LibraryViews
    {
        public Model.BulkObservableCollection<Model.Music> ListSongs { get; } = new();
        public Model.BulkObservableCollection<Model.Music> AlbumSongs { get; } = new();
        public Model.BulkObservableCollection<Model.Music> ArtistSongs { get; } = new();
        public Model.BulkObservableCollection<Model.Music> FolderSongs { get; } = new();
        internal bool IsSongListActive { get; set; }
        internal bool IsAlbumPageActive { get; set; }
        internal bool IsArtistPageActive { get; set; }
        internal bool IsFolderPageActive { get; set; }
        public bool IsSongListPreparing { get; set; }
        public Microsoft.UI.Xaml.Data.CollectionViewSource AlbumPageSource { get; } = new();
        public Microsoft.UI.Xaml.Data.CollectionViewSource ArtistPageSource { get; } = new();
    }
}
namespace WinUIMusicPlayer.Model
{
    public sealed class SortOption { public object Tag { get; set; } = "DefaultOrder"; }
    public sealed class PlayList { }
    public sealed class PlayListMusicItem
    {
        public int EntryId { get; set; }
        public int? RequestedMusicId { get; set; }
        public Music Music { get; set; } = new(1, "");
        public int PlayListOrder { get; set; }
        public bool IsUnavailable { get; set; }
    }
    public sealed record PlaylistLink(int MusicId, int PlayListId, int Order)
    {
        public int Id { get; init; }
        public int SongId { get; init; }
        public int? RequestedMusicId { get; init; }
        public string? RemoteTrackGuid { get; init; }
        public int? RemoteSourceId { get; init; }
    }
    public static partial class AppData { public static List<PlaylistLink> AllPlayListMusics { get; } = []; }
}
namespace WinUIMusicPlayer.Utils
{
    public static class AppSettings { public static string ArtistSplitSymbols { get; set; } = ";"; }
    public static class ArtistHelper
    {
        public static string[] GetArtistNames(string name) => name.Split(';');
        public static Model.Music CreateArtistTile(Model.Music music, string artist) => music with { Author = artist, ArtistTileSource = music };
    }

}
namespace WinUIMusicPlayer.Helper { public class Unused { } }
namespace Microsoft.UI.Xaml.Data { public sealed class CollectionViewSource { public object? Source { get; set; } } }
namespace CommunityToolkit.WinUI
{
    public static class DispatchExtensions
    {
        public static Task EnqueueAsync(this Microsoft.UI.Dispatching.DispatcherQueue dispatcher, Action work)
        {
            return dispatcher.EnqueueAsync(() => { work(); return Task.CompletedTask; });
        }
        public static Task EnqueueAsync(this Microsoft.UI.Dispatching.DispatcherQueue dispatcher, Func<Task> work)
        {
            if (dispatcher.HasThreadAccess) return work();
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcher.TryEnqueue(async () =>
            {
                try { await work(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
            });
            return completion.Task;
        }
    }
}

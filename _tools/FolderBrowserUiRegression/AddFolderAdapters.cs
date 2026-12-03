using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Model
{
    public enum RemoteSourceKind { WebDav, Jellyfin, Navidrome, FeiNiu }
}

namespace WinUIMusicPlayer.Helper
{
    public static class DialogHelper
    {
        public static Task<bool> ShowConfirmAsync(XamlRoot root, string key) => Task.FromResult(false);
    }
}
namespace WinUIMusicPlayer.Services
{
    public sealed partial class MusicDatabaseService
    {
        private readonly List<Music> _committedSongs = [];
        public Func<int, CancellationToken, ValueTask<Music>>? ReadScannedSong { get; set; }
        public Task<List<Folder>> GetFoldersWithSongCountsAsync(CancellationToken token) =>
            Task.FromResult(Roots.Select(folder => new Folder
            {
                Id = folder.Id, Path = folder.Path, Name = folder.Name, Type = folder.Type,
                SongCount = _committedSongs.Count(song => LibraryPath.IsWithin(song.Path, folder.Path))
            }).ToList());
        public Task<Folder?> GetFolder(int id) => Task.FromResult(Roots.Find(folder => folder.Id == id));
        public Task<int> CountSongsInFolderAsync(string path) => throw new NotSupportedException();
        public Task RescanFolder(int id, Func<IReadOnlyList<Music>, Task> onBatch, Action<int> onFilesChecked) =>
            throw new NotSupportedException();
        public Task RemoveFolder(int id) => throw new NotSupportedException();

        public async Task CheckFolderBeforeAdd(StorageFolder folder, Func<Folder, Task> onFolderInserted,
            Func<IReadOnlyList<Music>, Task> onBatchInserted)
        {
            var root = new Folder { Id = 1, Name = folder.Name, Path = folder.Path };
            var dispatcher = App.MainWindow.DispatcherQueue;
            await dispatcher.EnqueueAsync(() => Roots.Add(root));
            await onFolderInserted(root);
            await ScanPipeline.RunAsync(new[] { 0, 1, 2 }, ReadScannedSong!, batch =>
            {
                _committedSongs.AddRange(batch);
                return onBatchInserted(batch);
            }, TimeSpan.Zero);
        }

        public async Task<List<Music>> ReadCommittedSongsAsync()
        {
            await Task.Yield();
            return new(_committedSongs);
        }
    }
}
namespace WinUIMusicPlayer.View.SubView
{
    public sealed partial class WebDavSourcesControl : UserControl
    {
        public Task ShowAddAsync(RemoteSourceKind kind) => Task.CompletedTask;
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using Windows.Foundation;

namespace WinUIMusicPlayer
{
    public static class App
    {
        public static IServiceProvider Services { get; set; } = null!;
    }
}

namespace WinUIMusicPlayer.Model
{
    public enum RemoteSourceKind { WebDav, Jellyfin, Navidrome, FeiNiu }
    public enum PlaylistCreationOrigin { Local, FeiNiu }
    public sealed record WebDavSource(int Id, string Name, bool Enabled = true, RemoteSourceKind Kind = RemoteSourceKind.FeiNiu);
}

namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        internal static IReadOnlyDictionary<string, string>? CombinedStrings { get; set; }
        public static string GetString(string key) => CombinedStrings?.TryGetValue(key, out string? value) == true ? value : key switch
        {
            "MusicSourcesFeiNiu" => "FeiNiu Music",
            "FeiNiuSyncOtherPlaylists" => "Manage other playlists",
            "FeiNiuSyncChoosePlaylists" => "Choose playlists",
            "FeiNiuSyncLocalPlaylist" => "Local playlists",
            "FeiNiuSyncRemotePlaylist" => "FeiNiu playlists",
            "FeiNiuSyncSource" => "FeiNiu connection",
            "FeiNiuSyncNoSources" => "No enabled FeiNiu connections.",
            "FeiNiuSyncNoLocalPlaylists" => "No local playlists.",
            "FeiNiuSyncNoRemotePlaylists" => "No FeiNiu playlists.",
            "FeiNiuSyncPublishPlaylist" => "Publish local playlist",
            "FeiNiuSyncImportPlaylist" => "Import FeiNiu playlist",
            "FeiNiuSyncPreviewBinding" => "Preview pairing",
            "FeiNiuSyncBindingPreview" => "Local {0}: {1}; FeiNiu {2}: {3}",
            "FeiNiuSyncUseCloudName" => "Use FeiNiu name {0}",
            "FeiNiuSyncBoundPlaylistName" => "{0} (paired)",
            "FeiNiuSyncReadOnlyPlaylistName" => "{0} (read-only)",
            "FeiNiuSyncRemotePlaylistPermissionPending" => "{0} (editing permission unverified)",
            "FeiNiuSyncPreviewPermissionPending" => "Pairing may add eligible tracks when full editing permission has not been verified.",
            "FeiNiuSyncPendingPlaylistName" => "{0} (pending)",
            "PlaylistNameWithOrigin" => "{0}, {1}",
            "CloseButton" => "Cancel",
            _ => key
        };
    }
    public static class BindUtils
    {
        public static Visibility BoolToVisibilityConverter(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        public static Visibility BoolToVisibilityReConverter(bool value) => value ? Visibility.Collapsed : Visibility.Visible;
    }
}

namespace WinUIMusicPlayer.Helper
{
    internal static class DialogHelper
    {
        internal static ContentDialog? Latest { get; set; }

        public static IAsyncOperation<ContentDialogResult> ShowThemedAsync(this ContentDialog dialog, XamlRoot root)
        {
            dialog.XamlRoot = root;
            Latest = dialog;
            return dialog.ShowAsync();
        }
    }
}

namespace WinUIMusicPlayer.Services.RemoteSources
{
    internal sealed class FeiNiuSyncException : Exception { public string Failure => "InvalidResponse"; }
}

namespace WinUIMusicPlayer.Services
{
    public sealed record FeiNiuSyncSettings(int SourceId = 0, bool FavoritesEnabled = true,
        bool PlaylistsEnabled = true, bool PlaybackEnabled = true, string AccountKey = "");
    public sealed record FeiNiuSyncStatus(bool IsBusy = false, DateTime? LastSuccessUtc = null,
        int Pending = 0, int Conflicts = 0, string? Problem = null, int PlaybackPending = 0,
        int PlaybackUncertain = 0, int PlaybackUnsent = 0, int SourceId = 0);
    public sealed record FeiNiuLocalPlaylist(int Id, string Name, bool IsBound,
        PlaylistCreationOrigin CreationOrigin = PlaylistCreationOrigin.Local, bool IsPendingCreate = false, string? RemoteGuid = null,
        string Disambiguator = "");
    public sealed record FeiNiuRemotePlaylist(string Guid, string Name, bool IsBound, bool IsOwned, bool IsEditable,
        bool CanPair = true, string Disambiguator = "");
    public sealed record FeiNiuSyncPlaylists(IReadOnlyList<FeiNiuLocalPlaylist> Local, IReadOnlyList<FeiNiuRemotePlaylist> Remote,
        string AccountKey = "");
    public sealed record FeiNiuPlaylistPreview(IReadOnlyList<string> LocalTracks, IReadOnlyList<string> RemoteTracks);
    public sealed record FeiNiuSyncIssue(long Id, string Kind, string Title, bool CanKeepLocal = false, bool CanUseRemote = false,
        bool CanRetry = false, int SongId = 0, int LocalPlaylistId = 0, string? RemoteGuid = null);
    public sealed record FeiNiuTrackChoice(string Guid, string Name);
    public sealed record FeiNiuSameNameSyncResult(int Paired = 0, int AlreadyPaired = 0, int NeedsChoice = 0, int Skipped = 0,
        int AwaitingPermission = 0);
    public enum FeiNiuIssueResolution { KeepLocal, UseRemote, Retry }

    public sealed class AppLifecycle
    {
        public bool IsReady => true;
        public CancellationToken StoppingToken => CancellationToken.None;
        public event EventHandler? Changed { add { } remove { } }
    }
    public sealed class ApplicationTasks
    {
        public bool TryRunCommittedAsync(Func<Task> operation, out Task completion)
        {
            completion = operation();
            return true;
        }
    }
    public sealed class MusicDatabaseService
    {
        internal List<WebDavSource> Sources { get; set; } = [new(1, "Fnos")];
        public async Task<List<WebDavSource>> GetRemoteSourcesAsync()
        {
            await Task.Yield();
            return [.. Sources];
        }
    }
    public sealed class WebDavLibraryService
    {
        public event Action? SourcesChanged;
        internal void NotifySourcesChanged() => SourcesChanged?.Invoke();
    }
    public sealed class FeiNiuSyncService
    {
        internal FeiNiuSyncPlaylists Playlists { get; set; } = new([], []);
        internal IReadOnlyList<FeiNiuTrackChoice> Tracks { get; set; } = [];
        internal IReadOnlyList<FeiNiuSyncIssue> Issues { get; set; } = [];
        internal TaskCompletionSource? PlaylistWait { get; set; }
        internal TaskCompletionSource? TrackWait { get; set; }
        internal int TrackReads { get; private set; }
        internal string AccountKey { get; set; } = "";
        internal (int SourceId, int LocalId, string RemoteGuid, string AccountKey)? LastDeletion { get; private set; }
        internal int ListReads { get; private set; }
        internal int Writes { get; private set; }
        internal int ChosenTracks { get; private set; }
        internal int SettingsWrites { get; private set; }

        public event Action<FeiNiuSyncStatus>? Changed;
        internal void NotifyStatus(int sourceId) => Changed?.Invoke(new(SourceId: sourceId));
        public FeiNiuSyncSettings GetSettings(int sourceId) => new(sourceId, AccountKey: AccountKey);
        public FeiNiuSyncStatus GetStatus(int sourceId) => new(SourceId: sourceId);
        public Task<IReadOnlyList<FeiNiuSyncSettings>> GetSettingsForSourcesAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<FeiNiuSyncSettings>>([]);
        public Task<FeiNiuSameNameSyncResult> SyncSameNamePlaylistsAsync(int id, CancellationToken token) =>
            Task.FromResult(new FeiNiuSameNameSyncResult());
        public Task SyncNowAsync(int id, CancellationToken token) => Task.CompletedTask;
        public Task ConfigureAsync(int id, bool favorites, bool playlists, bool playback)
        {
            SettingsWrites++;
            return Task.CompletedTask;
        }

        public async Task<FeiNiuSyncPlaylists> GetPlaylistsAsync(int id, CancellationToken token)
        {
            ListReads++;
            if (PlaylistWait is not null) await PlaylistWait.Task.WaitAsync(token);
            await Task.Yield();
            return Playlists;
        }
        public Task<FeiNiuPlaylistPreview> PreviewPlaylistAsync(int id, int local, string remote, CancellationToken token) =>
            Task.FromResult(new FeiNiuPlaylistPreview(new[] { "local song" }, new[] { "remote song" }));
        public Task PublishPlaylistAsync(int id, int local, CancellationToken token) => Write();
        public Task ImportPlaylistAsync(int id, string remote, CancellationToken token) => Write();
        public Task BindPlaylistAsync(int id, int local, string remote, string name, CancellationToken token) => Write();
        public Task DetachPlaylistAsync(int id, int local, bool deleteRemote, CancellationToken token) => Write();
        public Task DeletePlaylistPairAsync(int id, int local, string remote, string account, CancellationToken token)
        {
            LastDeletion = (id, local, remote, account);
            return Write();
        }
        public Task<IReadOnlyList<FeiNiuSyncIssue>> GetIssuesAsync(int id, CancellationToken token) => Task.FromResult(Issues);
        public async Task<IReadOnlyList<FeiNiuTrackChoice>> GetTrackChoicesAsync(int id, int song, CancellationToken token)
        {
            TrackReads++;
            if (TrackWait is { } wait) await wait.Task;
            return Tracks;
        }
        public Task ChooseTrackAsync(int id, int song, string track, CancellationToken token)
        {
            ChosenTracks++;
            return Write();
        }
        public Task ResolveIssueAsync(int id, long issue, FeiNiuIssueResolution resolution, CancellationToken token) => Write();

        private Task Write()
        {
            Writes++;
            return Task.CompletedTask;
        }
    }
}

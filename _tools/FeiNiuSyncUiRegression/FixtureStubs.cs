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
    public enum PlaylistCreationOrigin { Local, FeiNiu, Jellyfin, Navidrome, M3u8 }
    public sealed record WebDavSource(int Id, string Name, bool Enabled = true, RemoteSourceKind Kind = RemoteSourceKind.FeiNiu);
    public sealed class Music;
}

namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        internal static IReadOnlyDictionary<string, string> Strings { get; set; } = null!;
        public static string GetString(string key) => Strings[key];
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
            return dialog.ShowWithLayoutAsync();
        }
    }
}

namespace WinUIMusicPlayer.Services.RemoteSources
{
    internal sealed class RemoteSyncException : Exception { public string Failure => "InvalidResponse"; }
}

namespace WinUIMusicPlayer.Services
{
    public enum RemoteSyncMode { PullOnly = 0, Bidirectional = 1 }

    public sealed record RemoteSyncSettings(int SourceId = 0, bool FavoritesEnabled = true,
        bool PlaylistsEnabled = true, bool PlaybackEnabled = true, string AccountKey = "",
        RemoteSyncMode SyncMode = RemoteSyncMode.PullOnly)
    {
        internal bool Enabled => FavoritesEnabled || PlaylistsEnabled || PlaybackEnabled;
        internal bool AutoPushEnabled => SyncMode == RemoteSyncMode.Bidirectional;
    }
    public enum RemoteSyncOutcome { Succeeded, NoChanges, Partial, Failed, Cancelled }
    public readonly record struct RemoteSyncOperationResult(RemoteSyncOutcome Outcome, string? Problem = null);

    public sealed record RemoteSyncStatus(bool IsBusy = false, DateTime? LastSuccessUtc = null,
        int Pending = 0, int Conflicts = 0, string? Problem = null, int PlaybackPending = 0,
        int PlaybackUncertain = 0, int PlaybackUnsent = 0, int SourceId = 0);
    public sealed record RemoteLocalPlaylist(int Id, string Name, bool IsBound,
        PlaylistCreationOrigin CreationOrigin = PlaylistCreationOrigin.Local, bool IsPendingCreate = false, string? RemoteGuid = null,
        string Disambiguator = "");
    public sealed record RemotePlaylistSummary(string Guid, string Name, bool IsBound, bool IsOwned, bool IsEditable,
        bool CanPair = true, string Disambiguator = "", bool CanDelete = false, bool CanImport = true);
    public sealed record RemoteSyncPlaylists(IReadOnlyList<RemoteLocalPlaylist> Local, IReadOnlyList<RemotePlaylistSummary> Remote,
        string AccountKey = "");
    public sealed record RemotePlaylistPreview(IReadOnlyList<string> LocalTracks, IReadOnlyList<string> RemoteTracks);
    public readonly record struct RemotePlaylistCoverage(int LocalEntries, int MatchedEntries, int MatchTargets, int PresentTargets);
    public sealed record RemoteSyncIssue(long Id, string Kind, string Title, bool CanKeepLocal = false, bool CanUseRemote = false,
        bool CanRetry = false, int SongId = 0, int LocalPlaylistId = 0, string? RemoteGuid = null);
    public sealed record RemoteTrackChoice(string Guid, string Name);
    public sealed record RemoteSameNameSyncResult(int Paired = 0, int AlreadyPaired = 0, int NeedsChoice = 0, int Skipped = 0,
        int AwaitingPermission = 0);
    public enum RemoteIssueResolution { KeepLocal, UseRemote, Retry }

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
    public sealed class RemoteSyncService
    {
        internal Dictionary<int, RemoteSyncSettings> Settings { get; } = [];
        internal Dictionary<int, RemoteSyncStatus> Statuses { get; } = [];
        internal RemoteSyncPlaylists Playlists { get; set; } = new([], []);
        internal IReadOnlyList<RemoteTrackChoice> Tracks { get; set; } = [];
        internal IReadOnlyList<RemoteSyncIssue> Issues { get; set; } = [];
        internal TaskCompletionSource? PlaylistWait { get; set; }
        internal TaskCompletionSource? PreviewWait { get; set; }
        internal TaskCompletionSource? TrackWait { get; set; }
        internal TaskCompletionSource? PullWait { get; set; }
        internal (int Source, string Account, string[] Guids)? LastPull { get; private set; }
        internal bool MarkPulled { get; set; }
        internal (int Source, int Local, string Remote, string Account)? LastCoverage { get; private set; }
        internal int TrackReads { get; private set; }
        internal string AccountKey { get; set; } = "";
        internal (int SourceId, int LocalId, string RemoteGuid, string AccountKey)? LastDeletion { get; private set; }
        internal (int SourceId, int LocalId, string RemoteGuid, string AccountKey)? LastDetach { get; private set; }
        internal int ListReads { get; private set; }
        internal int Writes { get; private set; }
        internal int ChosenTracks { get; private set; }
        internal int SettingsWrites { get; private set; }
        internal int PushCalls { get; private set; }
        internal int LastPushSourceId { get; private set; }

        public event Action<RemoteSyncStatus>? Changed;
        internal void NotifyStatus(int sourceId) => Changed?.Invoke(GetStatus(sourceId));
        public RemoteSyncSettings GetSettings(int sourceId) =>
            Settings.GetValueOrDefault(sourceId, new(sourceId)) with { AccountKey = AccountKey };
        public RemoteSyncStatus GetStatus(int sourceId) => Statuses.GetValueOrDefault(sourceId, new(SourceId: sourceId));
        public Task<IReadOnlyList<RemoteSyncSettings>> GetSettingsForSourcesAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<RemoteSyncSettings>>([]);
        public Task<RemoteSameNameSyncResult> SyncSameNamePlaylistsAsync(int id, CancellationToken token) =>
            Task.FromResult(new RemoteSameNameSyncResult());
        internal RemoteSyncOperationResult ManualSyncResult { get; set; } = new(RemoteSyncOutcome.Succeeded);
        public Task<RemoteSyncOperationResult> SyncNowAsync(int id, CancellationToken token) => Task.FromResult(ManualSyncResult);
        public Task<RemoteSyncOperationResult> PushNowAsync(int id, CancellationToken token)
        {
            PushCalls++;
            LastPushSourceId = id;
            return Task.FromResult(ManualSyncResult);
        }
        public async Task ConfigureAsync(int id, bool favorites, bool playlists, bool playback)
        {
            await Task.Yield();
            var previous = GetSettings(id);
            Settings[id] = new(id, favorites, playlists, playback, AccountKey, previous.SyncMode);
            SettingsWrites++;
            NotifyStatus(id);
        }
        public async Task ConfigureAsync(int id, bool favorites, bool playlists, bool playback, RemoteSyncMode syncMode)
        {
            await Task.Yield();
            Settings[id] = new(id, favorites, playlists, playback, AccountKey, syncMode);
            SettingsWrites++;
            NotifyStatus(id);
        }

        public async Task<RemoteSyncPlaylists> GetPlaylistsAsync(int id, CancellationToken token)
        {
            ListReads++;
            if (PlaylistWait is not null) await PlaylistWait.Task.WaitAsync(token);
            await Task.Yield();
            return Playlists;
        }
        public async Task<RemotePlaylistPreview> PreviewPlaylistAsync(int id, int local, string remote, CancellationToken token)
        {
            if (PreviewWait is { } wait) await wait.Task.WaitAsync(token);
            return new(new[] { "local song" }, new[] { "remote song" });
        }
        public async Task<RemotePlaylistCoverage> CheckPlaylistCoverageAsync(int id, int local, string remote,
            string account, CancellationToken token)
        {
            LastCoverage = (id, local, remote, account);
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            return new(4, 3, 2, 1);
        }

        public Task PublishPlaylistAsync(int id, int local, CancellationToken token) => Write();
        public async Task<int> PullPlaylistsAsync(int id, IReadOnlyList<string> remote, string account, CancellationToken token)
        {
            LastPull = (id, account, remote.ToArray());
            await Write();
            if (PullWait is { } wait) await wait.Task.WaitAsync(token);
            await Task.Yield();
            if (MarkPulled)
                Playlists = Playlists with { Remote = Playlists.Remote.Select(item => remote.Contains(item.Guid)
                    ? item with { CanImport = false, IsBound = item.IsEditable } : item).ToArray() };
            return remote.Count;
        }
        public Task BindPlaylistAsync(int id, int local, string remote, string name, CancellationToken token) => Write();
        public Task DetachPlaylistPairAsync(int id, int local, string remote, string account, CancellationToken token)
        {
            LastDetach = (id, local, remote, account);
            return Write();
        }
        public Task DeletePlaylistPairAsync(int id, int local, string remote, string account, CancellationToken token)
        {
            LastDeletion = (id, local, remote, account);
            return Write();
        }
        public Task<IReadOnlyList<RemoteSyncIssue>> GetIssuesAsync(int id, CancellationToken token) => Task.FromResult(Issues);
        public async Task<IReadOnlyList<RemoteTrackChoice>> GetTrackChoicesAsync(int id, int song, CancellationToken token)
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
        public Task ResolveIssueAsync(int id, long issue, RemoteIssueResolution resolution, CancellationToken token) => Write();

        private Task Write()
        {
            Writes++;
            return Task.CompletedTask;
        }
    }
}

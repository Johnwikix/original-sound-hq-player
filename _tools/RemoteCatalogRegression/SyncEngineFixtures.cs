using System.Collections.Concurrent;
using System.ComponentModel;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services
{
    public sealed partial class WebDavLibraryService(MusicDatabaseService database) : IDisposable
    {
        private readonly object _gate = new();
        private readonly HashSet<int> _changingSources = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly Microsoft.Extensions.Logging.ILogger<WebDavLibraryService> logger =
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebDavLibraryService>.Instance;
        private readonly CatalogFixture _catalog = new();
        private readonly Dictionary<int, CatalogSession> _sessions = [];
        internal event Action? SourcesChanged;
        internal void NotifySourcesChanged() => SourcesChanged?.Invoke();

        internal void Connect(WebDavSource source, IRemoteSyncProvider provider, CatalogSession session)
        {
            _catalog.Providers[provider.Kind] = provider;
            _sessions.Add(source.Id, session);
        }

        private static Task RunSourceOperationAsync(Func<Task> operation) => operation();

        private Task<CatalogSession> ConnectCatalogAsync(WebDavSource source, IRemoteSyncProvider provider, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(_sessions[source.Id]);
        }

        partial void CancelSyncOperations(int sourceId);

        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }

        private sealed class CatalogFixture
        {
            internal Dictionary<RemoteSourceKind, IRemoteSyncProvider> Providers { get; } = [];
            internal IRemoteMediaProvider Get(RemoteSourceKind kind) => Providers[kind];
            internal void Forget(WebDavSource source) { }
        }
    }

    internal sealed class IpcService
    {
        internal ProgressSnapshot Snapshot { get; set; }
        internal bool TryGetProgressSnapshot(out ProgressSnapshot progress)
        {
            progress = Snapshot;
            return true;
        }
    }

    internal sealed class PlaybackCoordinator
    {
        internal event Action? PlaybackSelecting;
        internal event Action<Music, long, CancellationToken>? TrackStarted;
        internal event Action<PlaybackEnded>? LocalPlaybackEnded;
        internal event Action<Music, ProgressSnapshot>? PlaybackConfirmed;
        internal long LocalPlaybackOccurrence { get; set; } = 1;
        internal void Confirm(Music music, ProgressSnapshot progress) => PlaybackConfirmed?.Invoke(music, progress);
        internal void Select(Music music)
        {
            PlaybackSelecting?.Invoke();
            TrackStarted?.Invoke(music, 0, default);
        }
        internal void End(PlaybackEnded ended) => LocalPlaybackEnded?.Invoke(ended);
    }

    internal sealed class RemotePlaybackService
    {
        internal event Action<ProgressSnapshot>? PlaybackCompleted;
        internal event Action<Music, ProgressSnapshot, bool>? PlaybackStarted;
        internal void Confirm(Music music, ProgressSnapshot progress) => PlaybackStarted?.Invoke(music, progress, false);
        internal void End(ProgressSnapshot final) => PlaybackCompleted?.Invoke(final);
    }
}

namespace WinUIMusicPlayer.State
{
    internal sealed class AppState
    {
        internal PlaybackState Playback { get; } = new();
    }

    internal sealed class PlaybackState : INotifyPropertyChanged
    {
        private bool _isPlaying;
        internal bool IsPlaying
        {
            get => _isPlaying;
            set
            {
                _isPlaying = value;
                PropertyChanged?.Invoke(this, new(nameof(IsPlaying)));
            }
        }

        internal Music? CurrentPlayingMusic { get; set; }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}

namespace Microsoft.UI.Dispatching
{
    internal sealed class DispatcherQueue
    {
        private readonly SynchronizationContext _context = SynchronizationContext.Current ?? throw new InvalidOperationException();
        internal DispatcherQueueTimer Timer { get; } = new();
        internal DispatcherQueueTimer CreateTimer() => Timer;
        internal bool TryEnqueue(Action action)
        {
            _context.Post(static state => ((Action)state!)(), action);
            return true;
        }
    }

    internal sealed class DispatcherQueueTimer
    {
        internal TimeSpan Interval { get; set; }
        internal event Action<DispatcherQueueTimer, object>? Tick;
        private bool _active;
        internal void Start() => _active = true;
        internal void Stop() => _active = false;
        internal void Advance()
        {
            if (_active) Tick?.Invoke(this, EventArgs.Empty);
        }
    }
}

internal sealed class TestDispatcher : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback callback, object? state)
    {
        try { _queue.Add((callback, state)); }
        catch (InvalidOperationException) when (_queue.IsAddingCompleted) { }
    }

    internal static Task RunAsync(Func<Task> action) => Task.Run(() =>
    {
        var dispatcher = new TestDispatcher();
        var previous = Current;
        SetSynchronizationContext(dispatcher);
        try
        {
            var run = action();
            _ = run.ContinueWith(_ => dispatcher._queue.CompleteAdding(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            foreach (var item in dispatcher._queue.GetConsumingEnumerable()) item.Callback(item.State);
            run.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
            dispatcher._queue.Dispose();
        }
    });
}

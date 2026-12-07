using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using System;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

/// <summary>Captures the UI-owned playback state and sends immutable snapshots to the background writer.</summary>
public sealed class PlaybackStatePersistence(MusicDatabaseService db, AppViewModel appvm, ILogger<PlaybackStatePersistence> logger)
{
    private readonly PlaybackCheckpointWriter _writer = new(
        snapshot => db.PlaybackCheckpoints.Write(snapshot),
        error => logger.LogError(error, "保存播放状态失败"));
    private SavePlayState? _lastCaptured;
    private (int MusicId, long EntryId)? _confirmedSelection;
    private long _queueVersion;
    private long _lastRawQueueEntryId;
    private bool _finishing;

    internal void InitializeSelection()
    {
        if (appvm.CurrentPlayingMusic is { Id: > 0 } music)
            _confirmedSelection = (music.Id, appvm.State.Queue.CurrentEntryId);
    }

    internal void ConfirmSelection(MainWindow window, Music music)
    {
        if (music.Id <= 0) return;
        _confirmedSelection = (music.Id, appvm.State.Queue.CurrentEntryId);
        RequestCheckpoint(window);
    }

    /// <summary>Request a save on the UI thread after a confirmed selection or state change.</summary>
    public void RequestCheckpoint(MainWindow window)
    {
        if (_finishing || !db.IsStartupPlaybackRestored) return;
        _writer.Request(Capture(window));
    }

    /// <summary>Capture final UI state, then wait for the same writer to flush and stop.</summary>
    public Task SaveAsync(MainWindow window)
    {
        if (_finishing) return _writer.FinishAsync(null);
        _finishing = true;
        return _writer.FinishAsync(db.IsStartupPlaybackRestored ? Capture(window) : null);
    }

    private SavePlayState Capture(MainWindow window)
    {
        var queue = appvm.State.Queue;
        var last = _lastCaptured ?? db.CurrentPlayState;
        long entryId = _confirmedSelection?.EntryId ?? last?.CurrentQueueEntryId ?? 0;
        var snapshot = new SavePlayState
        {
            SchemaVersion = PlaybackCheckpointStore.SchemaVersion,
            PlayMode = appvm.CurrentPlayMode,
            // Queue and preference edits may occur while a track is still opening.
            LastPlayedMusicId = _confirmedSelection?.MusicId ?? last?.LastPlayedMusicId,
            Volume = appvm.Volume,
            SortOrder = appvm.SelectedSortOption?.Tag?.ToString() ?? "DefaultOrder"
        };

        var queueCheckpoint = _lastCaptured is null
            ? db.GetRestoredQueueCheckpoint(queue.PersistenceVersion)
            : _queueVersion == queue.PersistenceVersion ? _lastCaptured : null;
        if (queueCheckpoint is not null)
        {
            snapshot.QueueCheckpointId = queueCheckpoint.QueueCheckpointId;
            snapshot.CopyQueueFrom(queueCheckpoint);
        }
        else
        {
            snapshot.QueueCheckpointId = Guid.NewGuid();
            snapshot.QueueRequestedVersionIds = queue.CaptureRequestedVersions();
            snapshot.QueueSourceScopes = queue.CaptureSourceScopes();
            snapshot.QueuePlaylistEntryIds = queue.CapturePlaylistEntries();
            snapshot.QueueEntryIds = queue.CaptureEntryIds();
            snapshot.QueueOrderIds = queue.CaptureOrderIds();
            snapshot.QueueMusicIds = queue.CaptureMusicIds();
        }
        if (entryId > 0)
        {
            if (_lastCaptured is not null && _queueVersion == queue.PersistenceVersion && entryId == _lastRawQueueEntryId)
                snapshot.CurrentQueueEntryId = _lastCaptured.CurrentQueueEntryId;
            else if (snapshot.QueueEntryIds is { } ids && Array.IndexOf(ids, entryId) >= 0)
                snapshot.CurrentQueueEntryId = entryId;
        }
        _lastRawQueueEntryId = entryId;
        _queueVersion = queue.PersistenceVersion;

        CaptureWindow(window, last, snapshot);
        _lastCaptured = snapshot;
        return snapshot;
    }

    private static void CaptureWindow(MainWindow window, SavePlayState? last, SavePlayState snapshot)
    {
        var appWindow = window.AppWindow;
        var presenter = appWindow?.Presenter;

        if (last is { HasWindowBounds: true, WindowWidth: > 0, WindowHeight: > 0 })
            SetBounds(last.WindowX, last.WindowY, last.WindowWidth, last.WindowHeight);

        if (presenter is OverlappedPresenter overlapped)
        {
            if (overlapped.State == OverlappedPresenterState.Restored)
            {
                var position = appWindow!.Position;
                var size = appWindow.Size;
                SetBounds(position.X, position.Y, size.Width, size.Height);
            }
            else if (overlapped.State == OverlappedPresenterState.Maximized)
            {
                // The current window's restored rectangle also preserves its monitor when maximized.
                snapshot.IsMaximized = true;
                if (window.HasTrackedBounds)
                {
                    var tracked = window.TrackedBounds;
                    SetBounds(tracked.X, tracked.Y, tracked.Width, tracked.Height);
                }
            }
        }
        else if (presenter?.Kind != AppWindowPresenterKind.FullScreen)
            snapshot.IsMaximized = last?.IsMaximized ?? false;

        void SetBounds(int x, int y, int width, int height)
        {
            if (width <= 0 || height <= 0) return;
            snapshot.HasWindowBounds = true;
            snapshot.WindowX = x;
            snapshot.WindowY = y;
            snapshot.WindowWidth = width;
            snapshot.WindowHeight = height;
        }
    }
}

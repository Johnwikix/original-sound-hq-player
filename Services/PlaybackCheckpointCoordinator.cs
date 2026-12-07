using BassPlayerIpc.Shared;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;

namespace WinUIMusicPlayer.Services;

/// <summary>Saves confirmed selections and changes to the queue and preferences.</summary>
internal sealed class PlaybackCheckpointCoordinator(
    AppState state, PlaybackCoordinator playback, RemotePlaybackService remote, PlaybackStatePersistence persistence)
{
    private MainWindow? _window;
    private DispatcherQueueTimer? _preferenceTimer;
    private bool _checkpointQueued;
    private bool _stopped;

    internal void Start(MainWindow window)
    {
        if (_window is not null) return;
        _window = window;
        persistence.InitializeSelection();
        _preferenceTimer = window.DispatcherQueue.CreateTimer();
        _preferenceTimer.Interval = TimeSpan.FromMilliseconds(400);
        _preferenceTimer.IsRepeating = false;
        _preferenceTimer.Tick += OnPreferenceTimer;

        state.Queue.PropertyChanged += OnQueueChanged;
        state.Playback.PropertyChanged += OnPlaybackChanged;
        state.Browse.PropertyChanged += OnBrowseChanged;
        playback.PlaybackConfirmed += OnPlaybackConfirmed;
        remote.PlaybackStarted += OnRemotePlaybackStarted;
        window.AppWindow.Changed += OnWindowChanged;
        window.EndingSession += Checkpoint;
    }

    private void OnQueueChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(PlaybackQueueState.PersistenceVersion) or nameof(PlaybackQueueState.Mode)) || _stopped ||
            _checkpointQueued || _window is not { } window) return;
        // Queue operations may update multiple related properties in the same dispatcher turn.
        _checkpointQueued = window.DispatcherQueue.TryEnqueue(() =>
        {
            _checkpointQueued = false;
            Checkpoint();
        });
    }

    private void OnPlaybackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PlaybackState.Volume)) DebouncePreferences();
    }

    private void OnBrowseChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(BrowseState.SelectedSortOption)) DebouncePreferences();
    }

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange) DebouncePreferences();
    }

    private void DebouncePreferences()
    {
        _preferenceTimer?.Stop();
        _preferenceTimer?.Start();
    }

    private void OnPreferenceTimer(DispatcherQueueTimer sender, object args) => Checkpoint();
    private void OnPlaybackConfirmed(Music music, ProgressSnapshot _) => CheckpointSelection(music);
    private void OnRemotePlaybackStarted(Music music, ProgressSnapshot _, bool resumed) => CheckpointSelection(music);

    private void CheckpointSelection(Music music)
    {
        if (!_stopped && _window is { } window && state.Lifecycle.IsReady &&
            ReferenceEquals(music, state.Playback.CurrentPlayingMusic))
            persistence.ConfirmSelection(window, music);
    }

    private void Checkpoint()
    {
        if (!_stopped && _window is { } window && state.Lifecycle.IsReady)
            persistence.RequestCheckpoint(window);
    }

    internal Task StopAsync()
    {
        if (_stopped || _window is not { } window) return Task.CompletedTask;
        _stopped = true;
        _preferenceTimer!.Stop();
        _preferenceTimer.Tick -= OnPreferenceTimer;
        state.Queue.PropertyChanged -= OnQueueChanged;
        state.Playback.PropertyChanged -= OnPlaybackChanged;
        state.Browse.PropertyChanged -= OnBrowseChanged;
        playback.PlaybackConfirmed -= OnPlaybackConfirmed;
        remote.PlaybackStarted -= OnRemotePlaybackStarted;
        window.AppWindow.Changed -= OnWindowChanged;
        window.EndingSession -= Checkpoint;
        return Task.CompletedTask;
    }

    internal Task SaveAsync() => _window is { } window ? persistence.SaveAsync(window) : Task.CompletedTask;
}

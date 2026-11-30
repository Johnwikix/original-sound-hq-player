using BassPlayerIpc.Shared;
using System;

namespace WinUIMusicPlayer.Services.LastFm;

/// <summary>One confirmed playback occurrence, independent of the local statistics policy.</summary>
public sealed class LastFmListenSession(LastFmTrack track, ProgressSnapshot initial, long startedAt)
{
    private ProgressSnapshot _previous = initial;
    public Guid Id { get; } = Guid.NewGuid();
    public LastFmTrack Track { get; private set; } = track;
    public long StartedAt { get; } = startedAt;
    public double ListenedMilliseconds { get; private set; }
    public bool Enqueued { get; set; }
    public bool EnqueuePending { get; set; }
    public bool NowPlayingSent { get; set; }
    public bool IsQualified => Track.DurationSeconds > 30
        && ListenedMilliseconds >= Math.Min(Track.DurationSeconds * 500.0, 240000);

    public void Rebase(ProgressSnapshot snapshot) => _previous = snapshot;

    public void Observe(ProgressSnapshot current)
    {
        var previous = _previous;
        _previous = current;
        if (current.TotalMs > 0)
        {
            int seconds = (int)Math.Clamp(Math.Ceiling(current.TotalMs / 1000.0), 0, int.MaxValue);
            if (seconds != Track.DurationSeconds) Track = Track with { DurationSeconds = seconds };
        }
        ListenedMilliseconds += PlaybackRenderClock.MeasureMilliseconds(previous, current, 2000, long.MaxValue);
    }
}

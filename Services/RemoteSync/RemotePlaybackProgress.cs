using System;
using BassPlayerIpc.Shared;

namespace WinUIMusicPlayer.Services.RemoteSync;

internal sealed class RemotePlaybackProgress(ProgressSnapshot initial)
{
    private ProgressSnapshot _last = initial;
    private long _durationMs = Math.Max(initial.TotalMs, 0);
    private double _listenedMilliseconds;

    public long GaplessToken => _last.GaplessToken;
    public long DurationMs => _durationMs;
    public long ListenedMs => (long)_listenedMilliseconds;
    public long PositionMs => Math.Max(_last.CurrentMs, 0);
    public bool HasFirstProgress { get; private set; }

    public void Rebase(ProgressSnapshot progress)
    {
        _last = progress;
        if (progress.TotalMs > 0) _durationMs = progress.TotalMs;
    }

    public bool Advance(ProgressSnapshot current)
    {
        var previous = _last;
        Rebase(current);
        double rendered = PlaybackRenderClock.MeasureMilliseconds(previous, current, 3000, 3000);
        if (rendered <= 0) return false;
        HasFirstProgress = true;
        _listenedMilliseconds += rendered;
        return true;
    }
}

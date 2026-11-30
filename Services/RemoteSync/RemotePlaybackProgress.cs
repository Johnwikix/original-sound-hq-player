using System;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.RemoteSync;

internal sealed class RemotePlaybackProgress(ProgressSnapshot initial)
{
    private ProgressSnapshot _last = initial;
    private long _durationMs = Math.Max(initial.TotalMs, 0);
    private double _listenedMilliseconds;
    private bool _naturalEndEligible = initial.CurrentMs <= 1000;

    public long GaplessToken => _last.GaplessToken;
    public long DurationMs => _durationMs;
    public long ListenedMs => (long)_listenedMilliseconds;
    public long PositionMs => Math.Max(_last.CurrentMs, 0);
    public bool HasFirstProgress { get; private set; }
    public bool ThresholdReached { get; private set; }

    public void Rebase(ProgressSnapshot progress)
    {
        if (progress.SeekId != _last.SeekId) _naturalEndEligible = false;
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
        if (_durationMs > 0)
        {
            double threshold = _durationMs > 30_000
                ? Math.Min(_durationMs * 0.5, 240_000)
                : Math.Max(5_000, _durationMs * 0.5);
            ThresholdReached |= _listenedMilliseconds >= threshold;
        }
        return true;
    }

    public void CompleteNaturally()
    {
        if (_naturalEndEligible && HasFirstProgress && _durationMs is > 0 and <= 30_000) ThresholdReached = true;
    }

    public bool IsQualified(RemotePlaybackTriggerMode mode) => mode switch
    {
        RemotePlaybackTriggerMode.FirstProgress => HasFirstProgress,
        RemotePlaybackTriggerMode.ListeningThreshold => ThresholdReached,
        _ => false
    };
}

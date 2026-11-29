using System;
using System.Diagnostics;
using BassPlayerIpc.Shared;

namespace WinUIMusicPlayer.Services.FeiNiuSync;

internal sealed class FeiNiuPlaybackProgress(ProgressSnapshot initial)
{
    private ProgressSnapshot _last = initial;

    public long GaplessToken => _last.GaplessToken;

    public void Rebase(ProgressSnapshot progress) => _last = progress;

    public bool Advance(ProgressSnapshot current)
    {
        var previous = _last;
        _last = current;
        if (!previous.Playing || !current.Playing || previous.Epoch != current.Epoch || previous.SeekId != current.SeekId ||
            previous.GaplessToken != current.GaplessToken || previous.PlaybackId != current.PlaybackId)
            return false;
        long advanced = current.CurrentMs - previous.CurrentMs;
        double elapsed = (current.Timestamp - previous.Timestamp) * 1000.0 / Stopwatch.Frequency;
        double rate = double.IsFinite(current.PlaybackRate) ? Math.Clamp(current.PlaybackRate, 0.25, 5) : 1;
        // Only samples corroborated by the playback clock count. Seek, prebuffer, and elapsed UI time aren't playback.
        return elapsed is > 0 and <= 3000 && advanced is > 0 and <= 3000 && advanced <= elapsed * rate + 250;
    }
}

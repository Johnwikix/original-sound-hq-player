using System;
using System.Diagnostics;
using BassPlayerIpc.Shared;

namespace WinUIMusicPlayer.Services;

internal static class PlaybackRenderClock
{
    // 只读取值类型时钟快照。每次采样无需堆分配，也不借用 UI 定时器的推进量。
    internal static double MeasureMilliseconds(ProgressSnapshot previous, ProgressSnapshot current,
        double maxElapsedMs, long maxAdvancedMs)
    {
        if (!previous.Playing || !current.Playing || previous.Epoch != current.Epoch || previous.SeekId != current.SeekId ||
            previous.GaplessToken != current.GaplessToken || previous.PlaybackId != current.PlaybackId)
            return 0;
        long advanced = current.CurrentMs - previous.CurrentMs;
        double elapsed = (current.Timestamp - previous.Timestamp) * 1000.0 / Stopwatch.Frequency;
        double rate = double.IsFinite(current.PlaybackRate) ? Math.Clamp(current.PlaybackRate, 0.25, 5) : 1;
        return elapsed > 0 && elapsed <= maxElapsedMs && advanced > 0 && advanced <= maxAdvancedMs &&
            advanced <= elapsed * rate + 250 ? Math.Min(elapsed, advanced / rate) : 0;
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using AnimatedWin2dControls.Controls;

namespace AnimatedWin2dControls.Renderer;

internal sealed class PlaybackSpectrumSignal
{
    private const int SnapshotTimeoutMs = 150;
    private const int HistoryIntervalMs = 16;
    private const int HistoryCapacity = PlaybackSpectrumOptions.MaximumDelayMs / HistoryIntervalMs + 3;
    private const float AttackRetentionAt60Hz = .62f;
    private const float ReleaseRetentionAt60Hz = .89f;
    private const float TrailAttackRetentionAt60Hz = .84f;
    private const float TrailReleaseRetentionAt60Hz = .945f;
    private const float BassAttackRetentionAt60Hz = .70f;
    private const float BassReleaseRetentionAt60Hz = .90f;
    private const float SilentLevel = .001f;
    private const float NoiseFloor = .0008f;
    private const float SoftCeiling = 1.65f;
    private const float BreathingRange = .05f;

    private readonly record struct Band(float FirstBin, float LastBin, float RightWeight, float Gain);

    // 每个启用的画布持有一组缓冲区。逐帧复用，延迟历史只引用已有的不可变 IPC 数据。
    private readonly float[] _levels = new float[PlaybackSpectrumOptions.MaximumCount];
    private readonly float[] _trailLevels = new float[PlaybackSpectrumOptions.MaximumCount];
    private readonly float[] _target = new float[PlaybackSpectrumOptions.MaximumCount];
    private readonly float[] _temporal = new float[PlaybackSpectrumOptions.MaximumCount];
    private readonly float[] _trailTemporal = new float[PlaybackSpectrumOptions.MaximumCount];
    private readonly float[] _scratch = new float[PlaybackSpectrumOptions.MaximumCount];
    private readonly Band[] _bands = new Band[PlaybackSpectrumOptions.MaximumCount];
    private Queue<PlaybackSpectrumFrame>? _history;
    private PlaybackSpectrumFrame _selected;
    private long _epoch = -1;
    private long _lastQueuedAt = -HistoryIntervalMs;
    private long _mappedSequence;
    private int _delayMs;
    private int _sampleRate;
    private int _fftSize;
    private int _count;
    private int _sensitivity;
    private float _targetBass;
    private float _bass;
    private bool _hasTrail;

    public ReadOnlySpan<float> Levels => _levels.AsSpan(0, _count);
    public ReadOnlySpan<float> TrailLevels => _trailLevels.AsSpan(0, _count);
    public float BreathingScale { get; private set; } = 1;
    public bool HasEnergy { get; private set; }

    public void Update(PlaybackSpectrumFrame latest, long nowMs, TimeSpan elapsed, PlaybackSpectrumOptions options)
    {
        if (latest.Sequence != 0 && (_epoch != latest.Epoch || !latest.IsAvailable))
        {
            if (_epoch != latest.Epoch || _selected.IsAvailable || _history?.Count > 0)
                ClearFrames();
            _epoch = latest.Epoch;
        }

        if (_delayMs != options.DelayMs)
        {
            ClearFrames();
            _delayMs = options.DelayMs;
            if (_delayMs == 0) _history = null;
        }

        if (_delayMs == 0)
        {
            _selected = latest;
        }
        else
        {
            long due = nowMs - _delayMs;
            if (latest.IsAvailable && nowMs - latest.ReceivedAtMs <= SnapshotTimeoutMs &&
                latest.ReceivedAtMs - _lastQueuedAt >= HistoryIntervalMs)
            {
                _history ??= new Queue<PlaybackSpectrumFrame>(HistoryCapacity);
                if (_history.Count == HistoryCapacity) _history.Dequeue();
                _history.Enqueue(latest);
                _lastQueuedAt = latest.ReceivedAtMs;
            }
            while (_history?.TryPeek(out var next) == true && next.ReceivedAtMs <= due)
                _selected = _history.Dequeue();
        }

        if (_count != options.Count)
        {
            Array.Clear(_temporal);
            Array.Clear(_trailTemporal);
            Array.Clear(_trailLevels);
            _hasTrail = false;
            _sampleRate = 0;
        }
        int count = options.Count;
        bool remap = _count != count || _sensitivity != options.Sensitivity;
        _count = count;
        _sensitivity = options.Sensitivity;
        bool available = _selected.IsAvailable && nowMs - _selected.ReceivedAtMs <= _delayMs + SnapshotTimeoutMs;
        if (available && (remap || _mappedSequence != _selected.Sequence))
        {
            MapFrame(_selected);
            _mappedSequence = _selected.Sequence;
        }
        else if (!available && (_mappedSequence != 0 || remap))
        {
            Array.Clear(_target);
            _targetBass = 0;
            _mappedSequence = 0;
        }

        // 以 60 Hz 下的非对称起落系数为基准，按实际帧间隔更新主波形和余韵拖尾。
        float frames = Math.Clamp((float)elapsed.TotalSeconds * 60f, 0f, 6f);
        float attack = 1f - MathF.Pow(AttackRetentionAt60Hz, frames);
        float release = 1f - MathF.Pow(ReleaseRetentionAt60Hz, frames);
        float trailAttack = 1f - MathF.Pow(TrailAttackRetentionAt60Hz, frames);
        float trailRelease = 1f - MathF.Pow(TrailReleaseRetentionAt60Hz, frames);
        bool trailMode = options.Style == SpectrumStyle.Curve;

        for (int i = 0; i < count; i++)
        {
            float current = _temporal[i];
            float target = _target[i];
            float level = float.Lerp(current, target, target > current ? attack : release);
            _temporal[i] = target == 0f && level < SilentLevel ? 0f : level;

            if (trailMode)
            {
                float trailCurrent = _trailTemporal[i];
                float trailTarget = _temporal[i];
                float trail = float.Lerp(trailCurrent, trailTarget,
                    trailTarget > trailCurrent ? trailAttack : trailRelease);
                _trailTemporal[i] = trailTarget == 0f && trail < SilentLevel ? 0f : trail;
            }
        }

        if (!trailMode && _hasTrail)
        {
            _trailTemporal.AsSpan(0, count).Clear();
            _trailLevels.AsSpan(0, count).Clear();
            _hasTrail = false;
        }

        // 时间平滑与空间多轮二项滤波各读一组缓冲区，环绕封面时首尾相邻。
        bool wrap = options.Placement == SpectrumPlacement.AroundArtwork;
        int primaryPasses = trailMode ? Math.Clamp(2 + count / 32, 2, 6) : (count > 48 ? 2 : 1);
        bool primaryHasEnergy = SmoothSpatial(_temporal.AsSpan(0, count), _levels.AsSpan(0, count),
            _scratch.AsSpan(0, count), wrap, primaryPasses);
        bool trailHasEnergy = false;
        if (trailMode)
        {
            int trailPasses = Math.Min(primaryPasses + 1, 7);
            trailHasEnergy = SmoothSpatial(_trailTemporal.AsSpan(0, count), _trailLevels.AsSpan(0, count),
                _scratch.AsSpan(0, count), wrap, trailPasses);
        }

        _hasTrail = trailHasEnergy;
        HasEnergy = primaryHasEnergy || trailHasEnergy;

        float bassFollow = _targetBass > _bass
            ? 1f - MathF.Pow(BassAttackRetentionAt60Hz, frames)
            : 1f - MathF.Pow(BassReleaseRetentionAt60Hz, frames);
        _bass = float.Lerp(_bass, _targetBass, bassFollow);
        if (_targetBass == 0f && _bass < SilentLevel) _bass = 0f;
        BreathingScale = options.Breathing
            ? 1 + _bass * BreathingRange * (options.BreathingIntensity * .01f)
            : 1;
    }

    private void ClearFrames()
    {
        _history?.Clear();
        _lastQueuedAt = -HistoryIntervalMs;
        _selected = default;
        _mappedSequence = 0;
        _targetBass = 0;
        _bass = 0;
        _hasTrail = false;
        Array.Clear(_target);
        Array.Clear(_temporal);
        Array.Clear(_trailTemporal);
        Array.Clear(_trailLevels);
    }

    private void MapFrame(PlaybackSpectrumFrame frame)
    {
        var left = frame.Left.Span;
        var right = frame.Right.Span;
        int lastBin = Math.Min(left.Length, right.Length) - 1;
        if (_sampleRate != frame.SampleRate || _fftSize != frame.FftSize)
            ConfigureBands(frame.SampleRate, frame.FftSize);

        float sensitivity = _sensitivity * .01f;
        for (int i = 0; i < _count; i++)
        {
            Band band = _bands[i];
            float first = Math.Clamp(band.FirstBin, 1, lastBin);
            float last = Math.Clamp(band.LastBin, first, lastBin);
            float leftLevel = band.RightWeight < 1 ? MeasureBand(left, first, last) : 0;
            float rightLevel = band.RightWeight > 0 ? MeasureBand(right, first, last) : 0;
            float magnitude = MathF.Max(0f, float.Lerp(leftLevel, rightLevel, band.RightWeight) - NoiseFloor);
            float raw = MathF.Sqrt(magnitude * band.Gain * 2.8f) * sensitivity;
            _target[i] = SoftCeiling * MathF.Tanh(raw / SoftCeiling);
        }

        // 沿用极光之环的低频平均能量。双声道 IPC 只传幅度，使用左右幅度的均值。
        int bassBins = Math.Min(250 * _fftSize / _sampleRate, lastBin);
        float bassSum = 0;
        for (int i = 1; i <= bassBins; i++)
            bassSum += MathF.Min(1, (left[i] + right[i]) * 8f);
        _targetBass = bassBins == 0 ? 0 : bassSum / bassBins;
    }

    private void ConfigureBands(int sampleRate, int fftSize)
    {
        _sampleRate = sampleRate;
        _fftSize = fftSize;
        float upperHz = MathF.Min(16000, sampleRate * .45f);
        float lowerHz = MathF.Min(40, upperHz);
        float ratio = upperHz / lowerHz;
        float firstBin = lowerHz * fftSize / sampleRate;
        if (_count == 1)
        {
            _bands[0] = new(firstBin, upperHz * fftSize / sampleRate, .5f, 1f);
            return;
        }

        int leftCount = (_count + 1) / 2;
        for (int i = 0; i < _count; i++)
        {
            bool isLeft = i < leftCount;
            int sideCount = isLeft ? leftCount : _count - leftCount;
            int frequencyIndex = isLeft ? leftCount - 1 - i : i - leftCount;
            float low = firstBin * MathF.Pow(ratio, frequencyIndex / (float)sideCount);
            float high = firstBin * MathF.Pow(ratio, (frequencyIndex + 1f) / sideCount);

            // 两端的声道接缝向双声道平均值过渡，中间保留各自的声道。
            float distance = MathF.Min(frequencyIndex + .5f, sideCount - frequencyIndex - .5f);
            float blend = Math.Clamp(distance / MathF.Max(4f, sideCount * .12f), 0, 1);
            blend *= blend * (3 - 2 * blend);
            float normalizedFreq = (frequencyIndex + .5f) / sideCount;
            float gain = float.Lerp(.68f, 2.35f, MathF.Pow(normalizedFreq, .80f));
            _bands[i] = new(low, high, .5f + (isLeft ? -.5f : .5f) * blend, gain);
        }
    }

    private static bool SmoothSpatial(ReadOnlySpan<float> source, Span<float> destination, Span<float> scratch,
        bool wrap, int passes)
    {
        int count = source.Length;
        if (count == 0) return false;
        if (passes <= 0)
        {
            source.CopyTo(destination);
            for (int i = 0; i < count; i++)
                if (destination[i] >= SilentLevel) return true;
            return false;
        }

        ReadOnlySpan<float> read = source;
        Span<float> write = (passes & 1) == 1 ? destination : scratch;
        bool hasEnergy = false;

        for (int pass = 0; pass < passes; pass++)
        {
            bool lastPass = pass == passes - 1;
            if (lastPass) hasEnergy = false;

            for (int i = 0; i < count; i++)
            {
                int previous = i == 0 ? (wrap ? count - 1 : 0) : i - 1;
                int next = i + 1 == count ? (wrap ? 0 : count - 1) : i + 1;
                float level = (read[previous] + read[next]) * .25f + read[i] * .5f;
                write[i] = level;
                if (lastPass) hasEnergy |= level >= SilentLevel;
            }

            if (!lastPass)
            {
                read = write;
                write = write == destination ? scratch : destination;
            }
        }

        return hasEnergy;
    }

    private static float MeasureBand(ReadOnlySpan<float> bins, float first, float last)
    {
        float firstSample = Sample(bins, first);
        float lastSample = Sample(bins, last);
        if (last - first <= 1f)
        {
            float midSample = Sample(bins, (first + last) * .5f);
            float rms3 = MathF.Sqrt((firstSample * firstSample + midSample * midSample + lastSample * lastSample) / 3f);
            float peak3 = MathF.Max(firstSample, MathF.Max(midSample, lastSample));
            return rms3 * .65f + peak3 * .35f;
        }

        int start = (int)MathF.Floor(first) + 1;
        int end = Math.Min((int)MathF.Ceiling(last) - 1, bins.Length - 1);
        double sumSquares = firstSample * firstSample + lastSample * lastSample;
        float peak = MathF.Max(firstSample, lastSample);
        int samples = 2;
        for (int i = start; i <= end; i++)
        {
            float value = bins[i];
            sumSquares += value * value;
            peak = MathF.Max(peak, value);
            samples++;
        }

        float rms = MathF.Sqrt((float)(sumSquares / samples));
        return rms * .65f + peak * .35f;
    }

    private static float Sample(ReadOnlySpan<float> bins, float position)
    {
        int index = (int)position;
        return float.Lerp(bins[index], bins[Math.Min(index + 1, bins.Length - 1)], position - index);
    }
}

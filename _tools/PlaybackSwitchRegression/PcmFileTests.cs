using AudioPlayer.Decode;
using AudioPlayer.Playback;
using System.Diagnostics;

internal static unsafe partial class Program
{
    private static void RunDtsWaveTests()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "dts-cd.wav");
        Run("DTS-CD WAV: decode six channels, drain and seek", () =>
        {
            const int sampleRate = 44100;
            const int channels = 6;
            const int expectedFrames = 31 * 512;
            using var decoder = new PcmDecoder();
            Require(decoder.Open(path, 88200, 0, experimentalSurround51: true), "DTS WAV failed to open");
            Require(decoder.SampleRate == sampleRate && decoder.Channels == channels && decoder.ChannelMask == 0x60F,
                "DTS WAV lost its 44.1 kHz 5.1(side) layout");
            Require(decoder.TotalMs == 360, "DTS WAV duration changed");

            var samples = new double[expectedFrames * channels];
            Require(ReadPcmFrames(decoder, samples) == expectedFrames, "DTS WAV did not decode every frame");
            Span<double> frame = stackalloc double[channels];
            Require(decoder.Read(frame) == 0, "DTS WAV has extra frames or unstable EOF");

            ReadOnlySpan<double> settled = samples.AsSpan(4096 * channels, 8192 * channels);
            int[] frequencies = [440, 550, 660, 70, 770, 880];
            for (int channel = 0; channel < channels; channel++)
                Require(ToneAmplitude(settled, sampleRate, channels, channel, frequencies[channel]) > (channel == 3 ? 0.02 : 0.1),
                    $"DTS WAV channel {channel} is missing its {frequencies[channel]} Hz tone");

            Require(decoder.SeekToMs(180), "DTS WAV failed to seek after EOF");
            Span<double> afterSeek = samples.AsSpan(0, 4096 * channels);
            Require(ReadPcmFrames(decoder, afterSeek) == 4096
                && ToneAmplitude(afterSeek[(512 * channels)..], sampleRate, channels, 0, 440) > 0.1,
                "DTS WAV did not resume decoding the tone after seeking");
        });

        Run("DTS-CD WAV: shared playback renders the decoded stereo downmix", () =>
        {
            var engine = Engine("WasapiShared");
            SetTestInput(engine, path);
            using var session = OpenTestSession(engine, path, false, null);
            Require(session is { Kind: RenderKind.Pcm, Channels: 2, SampleRate: 44100 },
                "DTS WAV did not open as a 44.1 kHz stereo PCM session");

            const int frames = 12288;
            var samples = new double[frames * 2];
            Require(SpinWait.SpinUntil(() => session!.ReadyFrames >= frames || session.DecodeFailure != null, 2000),
                "DTS WAV stereo session did not prebuffer");
            Require(session!.DecodeFailure == null, $"DTS WAV stereo decode failed: {session.DecodeFailure?.Message}");
            session.FillPcm(samples, frames);
            Require(session.FramesPlayed == frames, "DTS WAV stereo session did not render every requested frame");

            ReadOnlySpan<double> settled = samples.AsSpan(4096 * 2);
            double leftSurround = ToneAmplitude(settled, session.SampleRate, 2, 0, 770);
            double rightSurround = ToneAmplitude(settled, session.SampleRate, 2, 1, 880);
            Require(leftSurround > 0.04 && rightSurround > 0.04
                && ToneAmplitude(settled, session.SampleRate, 2, 1, 770) < 0.01
                && ToneAmplitude(settled, session.SampleRate, 2, 0, 880) < 0.01,
                "DTS WAV stereo output lost or swapped the decoded surround tones");
        });
    }

    private static int ReadPcmFrames(PcmDecoder decoder, Span<double> samples)
    {
        int frames = 0;
        while (!samples.IsEmpty)
        {
            int read = decoder.Read(samples);
            if (read == 0) break;
            frames += read;
            samples = samples[(read * decoder.Channels)..];
        }
        return frames;
    }

    private static double ToneAmplitude(ReadOnlySpan<double> samples, int sampleRate, int channels, int channel, int frequency)
    {
        double radiansPerFrame = 2 * Math.PI * frequency / sampleRate;
        int frames = samples.Length / channels;
        double sine = 0;
        double cosine = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            var (sin, cos) = Math.SinCos(frame * radiansPerFrame);
            double sample = samples[frame * channels + channel];
            sine += sample * sin;
            cosine += sample * cos;
        }
        return 2 * Math.Sqrt(sine * sine + cosine * cosine) / frames;
    }

    private static void RunPcmFileTests(string path, long? expectedFrames = null)
    {
        foreach (int? rate in new int?[] { null, 44100 })
        foreach (int? channels in new int?[] { null, 2 })
            Run($"PCM file: rate={rate}, channels={channels}, decode/EOF/seek", () =>
            {
                using var decoder = new PcmDecoder();
                Require(decoder.Open(path, 88200, 0, forceRate: rate, forceChannels: channels), "Open failed");
                Require(rate == null || decoder.SampleRate == rate, "wrong output sample rate");
                Require(channels == null || decoder.Channels == channels, "wrong output channel count");
                var buffer = new double[4096 * decoder.Channels];
                long frames = 0;
                double peak = 0;
                int count;
                while ((count = decoder.Read(buffer)) > 0)
                {
                    Require(count <= 4096, "oversized read");
                    frames += count;
                    foreach (double sample in buffer.AsSpan(0, count * decoder.Channels))
                    {
                        Require(double.IsFinite(sample), "non-finite PCM");
                        peak = Math.Max(peak, Math.Abs(sample));
                    }
                    Require(frames < (decoder.TotalMs / 1000.0 + 5) * decoder.SampleRate, "decode exceeds duration");
                }
                Require(peak > 0.00001, "silent or empty decode");
                Require(Math.Abs(frames * 1000.0 / decoder.SampleRate - decoder.TotalMs) < 200,
                    $"truncated PCM: {frames} frames, expected {decoder.TotalMs} ms");
                Require(expectedFrames == null || frames == expectedFrames, $"expected {expectedFrames} valid PCM frames, got {frames}");
                Require(decoder.Read(buffer) == 0, "EOF not stable");
                Require(decoder.SeekToMs(decoder.TotalMs / 2) && decoder.Read(buffer) > 0, "seek after EOF failed");
                Require(decoder.SeekToMs(0) && decoder.Read(buffer) > 0, "rewind failed");
                Console.WriteLine($"Decoded {frames} frames, {decoder.SampleRate} Hz/{decoder.Channels}ch, peak={peak:F4}");
            });
        foreach (string mode in new[] { "DirectSound", "WasapiShared", "ASIO", "WasapiExclusivePush", "WasapiExclusiveEvent" })
            Run($"PCM file: {mode} session advances", () =>
            {
                var engine = Engine(mode);
                SetTestInput(engine, path);
                using var session = OpenTestSession(engine, path, false, null);
                Require(session != null && session.Kind == RenderKind.Pcm, "PCM session did not open");
                if (mode == "WasapiShared") Require(session!.Channels <= 2, "shared output did not downmix");
                CheckProgress(session!);
            });

        foreach (bool fade in new[] { false, true })
            Run($"PCM file: DirectSound fade={fade}, drain and seek after EOF", () =>
            {
                var engine = Engine("DirectSound");
                engine.IsFadingEnabled = fade;
                using var session = OpenTestSession(engine, path, false, null);
                Require(session != null, "PCM session did not open");
                var buffer = new double[4096 * session!.Channels];
                var deadline = Stopwatch.StartNew();
                while (!session.IsDrained && deadline.ElapsedMilliseconds < 15000)
                {
                    Require(session.DecodeFailure == null, $"decoder stopped: {session.DecodeFailure?.Message}");
                    long before = session.FramesPlayed;
                    session.FillPcm(buffer, 4096);
                    if (session.FramesPlayed == before) Thread.Sleep(1);
                }
                Require(session.IsDrained, "session never reached natural EOF");
                Require(Math.Abs(session.CurrentMs - session.TotalMs) < 200, "valid PCM was lost before EOF");
                session.RequestSeek(0, seekId: 1);
                Require(SpinWait.SpinUntil(() => Volatile.Read(ref session.CompletedSeekId) == 1 && session.ReadyFrames > 0, 2000),
                    "seek after EOF did not restart decoding");
                CheckProgress(session);
            });
    }
}

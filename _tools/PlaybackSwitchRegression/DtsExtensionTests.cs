using AudioPlayer.Decode;
using AudioPlayer.Playback;
using FFmpeg.AutoGen;
using System.Buffers.Binary;

internal static unsafe partial class Program
{
    private static void RunDtsExtensionTests(bool fullDecoder = false)
    {
        const int coreFrames = 5120;
        string fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        string core = Path.Combine(fixtures, "dts-core.dts");
        foreach (var (file, profile, rate, channels, frames, hasCore) in new[]
        {
            ("dts-express.dts", ffmpeg.AV_PROFILE_DTS_EXPRESS, 48000, 3, 57344, false),
            ("dts-xll.dts", ffmpeg.AV_PROFILE_DTS_HD_MA, 48000, 2, coreFrames, false),
            ("dts-core-xll.dts", ffmpeg.AV_PROFILE_DTS_HD_MA, 48000, 2, coreFrames, true),
            ("dts-core-x96.dts", ffmpeg.AV_PROFILE_DTS_96_24, 96000, 6, coreFrames * 2, true),
        })
        {
            string path = Path.Combine(fixtures, file);
            Run($"{file}: native decoder profile and core_only option", () =>
                CheckDtsNativeDecode(path, fullDecoder, hasCore, profile, rate, channels));

            Run($"{file}: playback {(fullDecoder ? "decodes the extension" : hasCore ? "matches bare DTS Core" : "rejects coreless DTS")}", () =>
            {
                if (fullDecoder)
                    ReadExpectedPcm(path, rate, channels, frames);
                else if (hasCore)
                    Require(ReadExpectedPcm(path, 48000, 6, coreFrames).AsSpan()
                        .SequenceEqual(ReadExpectedPcm(core, 48000, 6, coreFrames)),
                        "Decoded samples differ from the identical standalone Core");
                else
                    CheckDtsRejected(path);
            });
        }

        byte[] express = File.ReadAllBytes(Path.Combine(fixtures, "dts-express.dts"));
        const int corePacketBytes = 1024;
        byte[] corePacket = File.ReadAllBytes(core)[..corePacketBytes];
        foreach (int padding in new[] { 0, 4 })
        {
            Run($"DTS Express with {padding} leading padding bytes: retain the first substream boundary", () =>
                CheckDtsNativeDecode(Path.Combine(fixtures, "dts-express.dts"), fullDecoder, false,
                    ffmpeg.AV_PROFILE_DTS_EXPRESS, 48000, 3, padding, corePacket));
        }

        string paddedCore = Path.Combine(fixtures, "dts-core-padded.mp4");
        Run("DTS Core in MP4: accept leading padding in each demuxed packet", () =>
            CheckDtsNativeDecode(paddedCore, fullDecoder, true, ffmpeg.AV_PROFILE_DTS, 48000, 6));
        Run("DTS Core in MP4: padded and bare Core render the same PCM", () =>
        {
            Require(ReadExpectedPcm(paddedCore, 48000, 6, coreFrames).AsSpan()
                .SequenceEqual(ReadExpectedPcm(core, 48000, 6, coreFrames)),
                "Padded Core decoded differently from bare Core");
            Require(ReadSharedCore(paddedCore, coreFrames).AsSpan()
                .SequenceEqual(ReadSharedCore(core, coreFrames)),
                "Padded Core played differently from bare Core in shared output");
        });

        Run($"DTS Express in PCM-tagged WAV: {(fullDecoder ? "decodes the LBR signal" : "rejects the compressed bytes")}", () =>
        {
            string wavePath = Path.Combine(AppContext.BaseDirectory, $"dts-express-{Guid.NewGuid():N}.wav");
            try
            {
                WriteDtsPcmTaggedWave(wavePath, express);
                if (fullDecoder)
                    ReadExpectedPcm(wavePath, 48000, 3, 57344);
                else
                    CheckDtsRejected(wavePath);
            }
            finally { File.Delete(wavePath); }
        });

        Run("DTS Express single-frame WAV: identify a valid EXSS header", () =>
        {
            const int expressFrameBytes = 536;
            string wavePath = Path.Combine(AppContext.BaseDirectory, $"dts-express-short-{Guid.NewGuid():N}.wav");
            try
            {
                WriteDtsPcmTaggedWave(wavePath, express.AsSpan(0, expressFrameBytes));
                if (fullDecoder)
                    ReadExpectedPcm(wavePath, 48000, 2, expressFrameBytes / 4); // Upstream probes the short payload as PCM.
                else
                    CheckDtsRejected(wavePath);
            }
            finally { File.Delete(wavePath); }
        });

        byte[] invalidHeader = express[..28];
        invalidHeader[12] ^= 0x80; // Invalidate the protected EXSS header.
        foreach (int prefixLength in new[] { 0, 4, invalidHeader.Length })
        {
            Run($"Plain PCM WAV: preserve PCM with {prefixLength} DTS-like prefix bytes", () =>
            {
                string path = Path.Combine(AppContext.BaseDirectory, $"plain-pcm-{Guid.NewGuid():N}.wav");
                try
                {
                    WriteTransitionWave(path, 48000, coreFrames);
                    ReadOnlySpan<byte> prefix = invalidHeader.AsSpan(0, prefixLength);
                    using (var stream = File.OpenWrite(path))
                    {
                        stream.Position = 44; // PCM payload offset in WriteTransitionWave.
                        stream.Write(prefix);
                    }
                    double[] samples = ReadExpectedPcm(path, 48000, 2, coreFrames);
                    for (int i = 0; i < samples.Length; i++)
                    {
                        double expected = i < prefixLength / 2
                            ? BinaryPrimitives.ReadInt16LittleEndian(prefix[(i * 2)..]) / 32768.0
                            : i % 2 == 0 ? 0.25 : -0.5;
                        Require(samples[i] == expected, $"PCM WAV sample {i} changed");
                    }
                }
                finally { File.Delete(path); }
            });
        }
    }

    private static double[] ReadExpectedPcm(string path, int rate, int channels, int frames)
    {
        using var decoder = new PcmDecoder();
        Require(decoder.Open(path, 88200, 0, experimentalSurround51: true), "PCM decoder failed to open");
        Require(decoder.SampleRate == rate && decoder.Channels == channels,
            $"Expected {rate} Hz/{channels}ch, got {decoder.SampleRate} Hz/{decoder.Channels}ch");
        if (channels == 6)
            Require(decoder.ChannelMask == 0x60F, "DTS Core 5.1(side) channel layout changed");

        var samples = new double[frames * channels];
        Require(ReadPcmFrames(decoder, samples) == frames, $"Expected {frames} decoded PCM frames");
        Span<double> remaining = stackalloc double[channels];
        Require(decoder.Read(remaining) == 0, "Decoder produced more PCM frames than expected");
        Require(samples.All(double.IsFinite) && samples.Any(sample => Math.Abs(sample) > 0.0001),
            "Decoder produced silence or non-finite samples");
        return samples;
    }

    private static void CheckDtsRejected(string path)
    {
        var engine = Engine("WasapiShared");
        SetTestInput(engine, path);
        using var session = OpenTestSession(engine, path, false, null);
        Require(session == null, "Coreless DTS opened a PCM playback session");
    }

    private static double[] ReadSharedCore(string path, int frames)
    {
        var engine = Engine("WasapiShared");
        SetTestInput(engine, path);
        using var session = OpenTestSession(engine, path, false, null);
        Require(session is { Kind: RenderKind.Pcm, SampleRate: 48000, Channels: 2 },
            "DTS Core did not open in a 48 kHz shared stereo session");
        Require(SpinWait.SpinUntil(() => session!.ReadyFrames >= frames || session.DecodeFailure != null, 2000),
            "DTS Core shared session did not prebuffer");
        Require(session!.DecodeFailure == null, $"DTS Core shared session decode failed: {session.DecodeFailure?.Message}");
        var samples = new double[frames * 2];
        session.FillPcm(samples, frames);
        Require(session.FramesPlayed == frames, "DTS Core shared session lost frames");
        return samples;
    }

    private static void CheckDtsNativeDecode(string path, bool fullDecoder, bool hasCore,
        int profile, int rate, int channels, int padding = 0, byte[]? trailingCore = null)
    {
        AVFormatContext* format = null;
        AVCodecContext* context = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        try
        {
            Require(ffmpeg.avformat_open_input(&format, path, null, null) >= 0, "DTS demuxer failed to open");
            Require(format->nb_streams == 1 && format->streams[0]->codecpar->codec_id == AVCodecID.AV_CODEC_ID_DTS,
                "Fixture was not identified as DTS");
            int expectedProfile = fullDecoder ? profile : ffmpeg.AV_PROFILE_DTS;
            int expectedRate = fullDecoder ? rate : 48000;
            int expectedChannels = fullDecoder ? channels : 6;
            if (fullDecoder || hasCore)
            {
                Require(ffmpeg.avformat_find_stream_info(format, null) >= 0, "Could not probe DTS stream");
                AVCodecParameters* parameters = format->streams[0]->codecpar;
                Require(parameters->profile == expectedProfile && parameters->sample_rate == expectedRate,
                    $"Unexpected DTS stream metadata: profile={parameters->profile}, {parameters->sample_rate} Hz");
            }
            var decoder = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_DTS);
            Require(decoder != null, "DTS decoder was not registered");
            context = ffmpeg.avcodec_alloc_context3(decoder);
            Require(context != null, "Could not allocate DTS decoder");
            context->err_recognition = ffmpeg.AV_EF_CRCCHECK | ffmpeg.AV_EF_EXPLODE;
            int optionResult = ffmpeg.av_opt_set_int(context->priv_data, "core_only", 0, 0);
            Require(optionResult == (fullDecoder ? 0 : ffmpeg.AVERROR_OPTION_NOT_FOUND),
                $"Unexpected result setting core_only=0: {optionResult}");

            Require(ffmpeg.avcodec_open2(context, decoder, null) == 0, "Could not initialize DTS decoder");
            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            Require(packet != null && frame != null, "Could not allocate DTS packet/frame");
            Require(ffmpeg.av_read_frame(format, packet) == 0 && packet->size > 0, "DTS demuxer yielded no packet");
            if (trailingCore != null)
            {
                int originalSize = packet->size;
                Require(ffmpeg.av_grow_packet(packet, padding + trailingCore.Length) == 0, "Could not extend the DTS packet");
                Span<byte> bytes = new(packet->data, packet->size);
                bytes[..originalSize].CopyTo(bytes[padding..]);
                bytes[..padding].Clear();
                trailingCore.CopyTo(bytes[(originalSize + padding)..]);
            }

            int result = ffmpeg.avcodec_send_packet(context, packet);
            if (result >= 0)
                result = ffmpeg.avcodec_receive_frame(context, frame);
            if (fullDecoder || hasCore)
            {
                Require(result == 0, $"DTS packet did not decode: {result}");
                Require(context->profile == expectedProfile && frame->sample_rate == expectedRate
                    && frame->ch_layout.nb_channels == expectedChannels && frame->nb_samples > 0,
                    $"Unexpected DTS output: profile={context->profile}, {frame->sample_rate} Hz/{frame->ch_layout.nb_channels}ch");
            }
            else
                Require(result == ffmpeg.AVERROR_INVALIDDATA, $"Coreless packet must fail without PCM: {result}");
        }
        finally
        {
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avcodec_free_context(&context);
            ffmpeg.avformat_close_input(&format);
        }
    }

    private static void WriteDtsPcmTaggedWave(string path, ReadOnlySpan<byte> payload)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + payload.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1); // PCM tag
        writer.Write((ushort)2);
        writer.Write(48000);
        writer.Write(48000 * 4);
        writer.Write((ushort)4);
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(payload.Length);
        writer.Write(payload);
    }
}

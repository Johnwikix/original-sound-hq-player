using System.Text;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

internal static class WaveSourceChecks
{
    internal static void Run(string directory)
    {
        const int sampleRate = 48000;
        foreach (var (tag, containerBits, validBits, subformat, depth, codec, kind) in new[]
        {
            (1, 16, 16, 1, 16, "pcm_s16le", 1),
            (1, 24, 24, 1, 24, "pcm_s24le", 1),
            (3, 32, 32, 3, 32, "pcm_f32le", 1),
            (0xfffe, 24, 20, 1, 20, "pcm_s24le", 1),
            (0xfffe, 32, 24, 1, 24, "pcm_s32le", 1),
            (0xfffe, 32, 32, 3, 32, "pcm_f32le", 1),
            (6, 8, 8, 6, 0, "pcm_alaw", 2),
            (0xfffe, 8, 8, 7, 0, "pcm_mulaw", 2),
            (0x4567, 16, 16, 0, 0, "wave-unsupported", 0)
        })
        {
            string path = Path.Combine(directory, $"wave-{tag}-{containerBits}-{validBits}-{subformat}.wav");
            using (var output = new BinaryWriter(File.Create(path), Encoding.ASCII))
            {
                ushort align = (ushort)(2 * (containerBits / 8));
                int fmtLength = tag == 0xfffe ? 40 : 16;
                output.Write("RIFF"u8); output.Write(4 + 8 + fmtLength + 8 + align); output.Write("WAVEfmt "u8);
                output.Write(fmtLength); output.Write((ushort)tag); output.Write((ushort)2);
                output.Write(sampleRate); output.Write(sampleRate * align); output.Write(align);
                output.Write((ushort)containerBits);
                if (tag == 0xfffe)
                {
                    output.Write((ushort)22); output.Write((ushort)validBits); output.Write(3);
                    output.Write(subformat);
                    output.Write(new byte[] { 0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71 });
                }
                output.Write("data"u8); output.Write((int)align); output.Write(new byte[align]);
            }

            var wave = WaveSourceFormat.ReadFile(path);
            Require(wave is { SampleRate: sampleRate, Channels: 2 } && wave.Value.BitDepth == depth
                && wave.Value.CodecId == codec && wave.Value.EncodingKind == kind, $"WAV {tag}/{containerBits}/{validBits}");
            var music = new Music { Extension = "WAV", BitDepth = containerBits, SampleRate = sampleRate,
                BitRate = 2304, CodecId = "WAV", EncodingKind = 1 };
            Require(!SourceAudioFormat.Describe(music).Contains(" bit"), "generic old WAV must wait for actual codec");
            music.BitDepth = wave!.Value.BitDepth;
            music.CodecId = wave.Value.CodecId;
            music.EncodingKind = wave.Value.EncodingKind;
            string summary = SourceAudioFormat.Describe(music);
            Require(depth == 0 ? !summary.Contains(" bit") : summary.Contains($"{depth} bit"), summary);
        }

        Require(SourceAudioFormat.QualityBadge("FLAC", "flac", 1, 48000, 16, 2) == "48k", "FLAC 16/48");
        Require(SourceAudioFormat.QualityBadge("WAV", "pcm_s16le", 1, 48000, 16, 2) == "48k", "PCM 16/48");
        Require(SourceAudioFormat.QualityBadge("WAV", "pcm_s24le", 1, 44100, 24, 2) == "24b", "fractional kHz");
        Require(SourceAudioFormat.QualityBadge("FLAC", "flac", 1, 128000, 16, 2) == "16b", "four-character kHz");
        Require(SourceAudioFormat.QualityBadge("FLAC", "flac", 1, 44100, 16, 2) == "CD", "CD priority");
        Require(SourceAudioFormat.QualityBadge("WAV", "pcm_s24le", 1, 48000, 24, 2) == "HQ", "HQ priority");
        Require(SourceAudioFormat.QualityBadge("DSF", "dsf", 1, 2822400, 1, 2) == "DSD", "DSD priority");
        Require(SourceAudioFormat.QualityBadge("WAV", "pcm_alaw", 1, 48000, 8, 2) == "", "A-law is not linear PCM");
        Console.WriteLine("PASS: WAV source fmt, true valid bits and exact quality badges.");
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}


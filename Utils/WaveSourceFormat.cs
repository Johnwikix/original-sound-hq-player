using System;
using System.Buffers.Binary;
using System.IO;

namespace WinUIMusicPlayer.Utils;

internal readonly record struct WaveSourceFormat(int SampleRate, int Channels, int BlockAlign, int BitDepth, string CodecId, int EncodingKind)
{
    private const string UnsupportedCodec = "wave-unsupported";
    private static ReadOnlySpan<byte> WaveSubformatTail => [0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71];

    internal static bool IsWave(ReadOnlySpan<char> extension)
        => extension.TrimStart('.').Equals("wav", StringComparison.OrdinalIgnoreCase);

    internal static bool IsLinearPcm(ReadOnlySpan<char> codec)
        => codec.Equals("pcm_u8", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("pcm_s16le", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("pcm_s24le", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("pcm_s32le", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("pcm_s64le", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("pcm_f32le", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("pcm_f64le", StringComparison.OrdinalIgnoreCase);

    internal static WaveSourceFormat? ReadFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static WaveSourceFormat? Read(Stream stream)
    {
        if (!stream.CanSeek) return null;
        long originalPosition = stream.Position;
        try
        {
            Span<byte> header = stackalloc byte[12];
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
                !header[8..].SequenceEqual("WAVE"u8)) return null;
            bool riff = header[..4].SequenceEqual("RIFF"u8);
            if (!riff && !header[..4].SequenceEqual("RF64"u8) && !header[..4].SequenceEqual("BW64"u8)) return null;
            long limit = riff ? originalPosition + 8 + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) : stream.Length;
            if (limit > stream.Length) return null;

            // Metadata chunks can precede fmt. Seek over payloads, and bound work for malformed input.
            for (int chunk = 0; chunk < 128 && stream.Position <= limit - 8; chunk++)
            {
                if (stream.ReadAtLeast(header[..8], 8, throwOnEndOfStream: false) != 8) return null;
                long length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
                long padded = length + (length & 1);
                if (padded > limit - stream.Position) return null;
                if (header[..4].SequenceEqual("fmt "u8))
                {
                    Span<byte> fmt = stackalloc byte[40];
                    int needed = (int)Math.Min(length, fmt.Length);
                    return stream.ReadAtLeast(fmt[..needed], needed, throwOnEndOfStream: false) == needed
                        && TryParse(fmt[..needed], out var format) ? format : null;
                }
                stream.Seek(padded, SeekOrigin.Current);
            }
            return null;
        }
        finally
        {
            stream.Position = originalPosition;
        }
    }

    internal static bool TryParse(ReadOnlySpan<byte> fmt, out WaveSourceFormat format)
    {
        format = default;
        if (fmt.Length < 16) return false;
        int tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
        int rate = BinaryPrimitives.ReadInt32LittleEndian(fmt[4..]);
        int blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt[12..]);
        int depth = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
        if (channels == 0 || rate <= 0 || blockAlign == 0) return false;

        bool extensible = tag == 0xFFFE;
        int validBits = depth;
        if (extensible)
        {
            if (fmt.Length < 40 || BinaryPrimitives.ReadUInt16LittleEndian(fmt[16..]) < 22 ||
                !fmt[26..40].SequenceEqual(WaveSubformatTail))
            {
                format = new(rate, channels, blockAlign, 0, UnsupportedCodec, 0);
                return true;
            }
            tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[24..]);
            validBits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[18..]);
        }

        int containerBits = blockAlign / channels * 8;
        string? linearCodec = tag switch
        {
            1 when blockAlign % channels == 0 && depth > 0 && depth <= containerBits => containerBits switch
            {
                8 => "pcm_u8", 16 => "pcm_s16le", 24 => "pcm_s24le", 32 => "pcm_s32le", 64 => "pcm_s64le", _ => null
            },
            3 when blockAlign % channels == 0 && depth == containerBits => depth switch
            {
                32 => "pcm_f32le", 64 => "pcm_f64le", _ => null
            },
            _ => null
        };
        if (linearCodec is not null)
        {
            int bits = tag == 3 && (validBits == 0 || validBits == depth) ? depth
                : tag == 1 && validBits > 0 && validBits <= depth ? validBits : 0;
            format = new(rate, channels, blockAlign, bits, linearCodec, 1);
            return true;
        }

        string? lossyCodec = tag switch
        {
            2 => "adpcm_ms", 6 => "pcm_alaw", 7 => "pcm_mulaw", 0x11 => "adpcm_ima_wav",
            0x50 => "mp2", 0x55 => "mp3", 0xFF => "aac",
            _ => null
        };
        format = new(rate, channels, blockAlign, 0, lossyCodec ?? UnsupportedCodec, lossyCodec is null ? 0 : 2);
        return true;
    }
}

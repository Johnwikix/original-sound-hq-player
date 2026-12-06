using System;
using System.Globalization;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

/// <summary>Formats stored file metadata for display, including compressed file bit rates.</summary>
internal static class SourceAudioFormat
{
    internal static string Describe(Music music)
    {
        string extension = music.Extension.Trim().TrimStart('.').ToUpperInvariant();
        ReadOnlySpan<char> codec = CodecName(music.CodecId);
        bool sourceIsLossy = music.EncodingKind == 2 || IsLossyCodec(codec);
        string detail;
        if (!sourceIsLossy && IsDsd(extension, codec, music.BitDepth))
        {
            int multiplier = GetDsdMultiplier(music.SampleRate);
            detail = multiplier > 0 ? $"DSD{multiplier}" : "DSD";
            if (extension == detail || extension == "DSD") extension = "";
        }
        else
        {
            string sampleRate = music.SampleRate > 0
                ? (music.SampleRate / 1000m).ToString("0.##", CultureInfo.CurrentCulture) + " kHz" : "";
            string bitDepth = !sourceIsLossy && IsLossless(extension, codec, music.EncodingKind) && music.BitDepth > 0
                ? $"{music.BitDepth} bit" : "";
            detail = Join(bitDepth, sampleRate, " / ");
        }
        return Join(Join(extension, detail, " · "), FormatBitRate(music.BitRate), " · ");
    }

    internal static bool IsLossy(Music music)
    {
        // Legacy rows can identify a codec by its extension alone (for example, MP3).
        ReadOnlySpan<char> extension = music.Extension.AsSpan().Trim().TrimStart('.');
        return music.EncodingKind == 2 || IsLossyCodec(CodecName(music.CodecId))
            || music.EncodingKind == 0 && IsLossyCodec(extension);
    }

    internal static string FormatBitRate(int kbps)
    {
        if (kbps <= 0) return "";
        decimal value = kbps;
        string unit = "kbps";
        if (kbps >= 1000)
        {
            value = Math.Round(kbps / 1000m, 2, MidpointRounding.AwayFromZero);
            unit = "Mbps";
            // Carry after rounding as well (for example, 999995 kbps becomes 1 Gbps).
            if (value >= 1000)
            {
                value = Math.Round(kbps / 1000000m, 2, MidpointRounding.AwayFromZero);
                unit = "Gbps";
            }
        }
        return value.ToString("0.##", CultureInfo.CurrentCulture) + " " + unit;
    }

    internal static string QualityBadge(string? extension, string? codecId, int encodingKind, int sampleRate, int bitDepth, int channels)
    {
        ReadOnlySpan<char> format = extension.AsSpan().Trim().TrimStart('.');
        ReadOnlySpan<char> codec = CodecName(codecId);
        if (encodingKind == 2 || IsLossyCodec(codec)) return "";
        if (IsDsd(format, codec, bitDepth)) return "DSD";
        if (sampleRate <= 0 || bitDepth <= 0 || !IsLossless(format, codec, encodingKind)) return "";
        if (sampleRate >= 48000 && bitDepth >= 24) return "HR";
        if (sampleRate == 44100 && bitDepth == 16 && channels == 2) return "CD";
        return "SQ";
    }

    private static bool IsDsd(ReadOnlySpan<char> extension, ReadOnlySpan<char> codec, int bitDepth)
    {
        return extension.Equals("DSF", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("DFF", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("DSD", StringComparison.OrdinalIgnoreCase)
            || codec.StartsWith("DSD", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("DST", StringComparison.OrdinalIgnoreCase)
            || bitDepth == 1 && extension.Equals("WV", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetDsdMultiplier(int sampleRate)
    {
        // Old fallback rows may contain FFmpeg's packed-byte rate. Match only exact standard rates.
        if (sampleRate > 0 && sampleRate < 2822400) sampleRate *= 8;
        return sampleRate switch
        {
            2822400 or 3072000 => 64,
            5644800 or 6144000 => 128,
            11289600 or 12288000 => 256,
            22579200 or 24576000 => 512,
            45158400 or 49152000 => 1024,
            _ => 0
        };
    }

    private static bool IsLossless(ReadOnlySpan<char> extension, ReadOnlySpan<char> codec, int encodingKind)
    {
        // Older WAV metadata can label any RIFF codec as lossless and store the container width.
        if (WaveSourceFormat.IsWave(extension)) return WaveSourceFormat.IsLinearPcm(codec);
        if (encodingKind != 0) return encodingKind == 1;
        // Legacy rows can lack a codec. File types like WAV, AIFF and M4A can carry lossy audio.
        return codec.StartsWith("PCM_", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMA LOSSLESS", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMALOSSLESS", StringComparison.OrdinalIgnoreCase)
            || IsLosslessFormat(codec)
            || IsLosslessFormat(extension);
    }

    private static bool IsLosslessFormat(ReadOnlySpan<char> format)
        => format.Equals("FLAC", StringComparison.OrdinalIgnoreCase)
            || format.Equals("ALAC", StringComparison.OrdinalIgnoreCase)
            || format.Equals("APE", StringComparison.OrdinalIgnoreCase)
            || format.Equals("TAK", StringComparison.OrdinalIgnoreCase)
            || format.Equals("TTA", StringComparison.OrdinalIgnoreCase);

    private static bool IsLossyCodec(ReadOnlySpan<char> codec)
        => codec.StartsWith("ADPCM_", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("AAC", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("MP2", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("MP3", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("OPUS", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("VORBIS", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("AC3", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("EAC3", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMAV1", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMAV2", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMAPRO", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMAVOICE", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("PCM_ALAW", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("PCM_MULAW", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("PCM_VIDC", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> CodecName(string? value)
    {
        ReadOnlySpan<char> codec = value.AsSpan().Trim();
        const string ffmpegPrefix = "AV_CODEC_ID_";
        return codec.StartsWith(ffmpegPrefix, StringComparison.OrdinalIgnoreCase) ? codec[ffmpegPrefix.Length..] : codec;
    }

    private static string Join(string first, string second, string separator)
        => first.Length == 0 ? second : second.Length == 0 ? first : first + separator + second;
}

using System;
using System.Collections.Generic;
using BassPlayerIpc.Shared;

namespace WinUIMusicPlayer.Utils;

internal static class OutputDeviceText
{
    internal static string Waiting => FormatStatus(ToolUtils.GetString("OutputWaiting"));

    internal static string Format(ActualOutputMode mode, ConfirmedAudioOutput? output, string? deviceName)
    {
        if (mode == ActualOutputMode.None) return Waiting;
        var modeText = mode switch
        {
            ActualOutputMode.Shared => ToolUtils.GetString("WasapiSharedText"),
            ActualOutputMode.Exclusive when output is { ExclusivePush: true } => ToolUtils.GetString("WasapiExclusivePushText"),
            ActualOutputMode.Exclusive when output.HasValue => ToolUtils.GetString("WasapiExclusiveEventText"),
            ActualOutputMode.Exclusive => ToolUtils.GetString("OutputWasapiExclusive"),
            ActualOutputMode.Asio => "ASIO",
            _ => ""
        };
        var format = output is { } detail
            ? FormatTransport(mode, detail)
            : ToolUtils.GetString("OutputFormatUnavailable");
        if (string.IsNullOrWhiteSpace(deviceName)) deviceName = ToolUtils.GetString("OutputDeviceNameUnavailable");
        return FormatStatus($"{deviceName} · {modeText} · {format}");
    }

    private static string FormatStatus(string text) => string.Format(ToolUtils.GetString("OutputActualStatus"), text);

    private static string FormatTransport(ActualOutputMode mode, ConfirmedAudioOutput output)
    {
        var stream = FormatStream(output.Stream);
        return output.Transport switch
        {
            OutputTransport.Pcm when mode == ActualOutputMode.Shared => FormatSharedPcm(output, stream),
            OutputTransport.Pcm => $"PCM · {stream}",
            OutputTransport.Dop => $"DoP · {FormatDsdRate(output.DsdBitRate)} · {string.Format(ToolUtils.GetString("OutputCarrier"), stream)}",
            OutputTransport.NativeDsd => $"Native DSD · {FormatDsdRate(output.DsdBitRate)} · {stream}",
            OutputTransport.Eac3 => $"E-AC-3 · {string.Format(ToolUtils.GetString("OutputCarrier"), stream)}",
            _ => ToolUtils.GetString("OutputFormatUnavailable")
        };
    }

    private static string FormatSharedPcm(ConfirmedAudioOutput output, string stream)
    {
        var mix = string.Format(ToolUtils.GetString("OutputMixFormat"), FormatStream(output.SharedMix));
        if (output.Stream == output.SharedMix) return $"PCM · {mix}";
        return $"PCM · {mix} · {string.Format(ToolUtils.GetString("OutputSubmittedFormat"), stream)}";
    }

    private static string FormatDsdRate(int rate)
    {
        if (rate <= 0) return ToolUtils.GetString("OutputFormatUnavailable");
        int multiplier = rate % 44100 == 0 ? rate / 44100 : rate % 48000 == 0 ? rate / 48000 : 0;
        string bitRate = $"{rate / 1000000.0:0.####} MHz";
        return multiplier > 0 ? $"DSD{multiplier} ({bitRate})" : bitRate;
    }

    private static string FormatStream(OutputStreamFormat stream)
    {
        var parts = new List<string>(3);
        if (stream.SampleRate > 0) parts.Add($"{stream.SampleRate / 1000.0:0.###} kHz");
        if (stream.ValidBits > 0)
        {
            var depth = stream.Encoding == OutputSampleEncoding.Float
                ? string.Format(ToolUtils.GetString("OutputFloatBitDepth"), stream.ValidBits)
                : string.Format(ToolUtils.GetString("OutputBitDepth"), stream.ValidBits);
            if (stream.ContainerBits > stream.ValidBits)
                depth = string.Format(ToolUtils.GetString("OutputContainerBitDepth"), depth, stream.ContainerBits);
            parts.Add(depth);
        }
        if (stream.Channels > 0) parts.Add(string.Format(ToolUtils.GetString("OutputChannels"), stream.Channels));
        return parts.Count > 0 ? string.Join(" / ", parts) : ToolUtils.GetString("OutputFormatUnavailable");
    }
}

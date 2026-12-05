using System;
using System.Collections.Generic;
using BassPlayerIpc.Shared;

namespace WinUIMusicPlayer.Utils;

/// <summary>实际输出的设备标题及模式与格式的两种排版。</summary>
public readonly record struct ActualOutputPresentation(string Heading, string DetailLines, string InlineDetails);

internal static class OutputDeviceText
{
    private const string FieldSeparator = " · ";

    internal static ActualOutputPresentation Waiting => new(FormatStatus(ToolUtils.GetString("OutputWaiting")), string.Empty, string.Empty);

    internal static ActualOutputPresentation Format(ActualOutputMode mode, ConfirmedAudioOutput? output, string? deviceName)
    {
        if (mode == ActualOutputMode.None) return Waiting;
        var modeText = mode switch
        {
            ActualOutputMode.Shared => ToolUtils.GetString("WasapiSharedText"),
            ActualOutputMode.Exclusive when output is { ExclusivePush: true } => ToolUtils.GetString("WasapiExclusivePushText"),
            ActualOutputMode.Exclusive when output.HasValue => ToolUtils.GetString("WasapiExclusiveEventText"),
            ActualOutputMode.Exclusive => ToolUtils.GetString("OutputWasapiExclusive"),
            ActualOutputMode.Asio => "ASIO",
            _ => null
        };
        var (transport, parameters) = output is { } detail
            ? FormatTransport(mode, detail)
            : (null, ToolUtils.GetString("OutputFormatUnavailable"));
        if (string.IsNullOrWhiteSpace(deviceName)) deviceName = ToolUtils.GetString("OutputDeviceNameUnavailable");
        var status = FormatStatus(deviceName);
        var protocol = (modeText, transport) switch
        {
            (null, _) => transport,
            (_, null) => modeText,
            _ => $"{modeText}{FieldSeparator}{transport}"
        };
        var details = protocol is null ? parameters : $"{protocol}\n{parameters}";
        return new(status, $"\n{details}", FieldSeparator + details.Replace("\n", FieldSeparator, StringComparison.Ordinal));
    }

    private static string FormatStatus(string text) => string.Format(ToolUtils.GetString("OutputActualStatus"), text);

    private static (string? Transport, string Parameters) FormatTransport(ActualOutputMode mode, ConfirmedAudioOutput output)
    {
        var stream = FormatStream(output.Stream);
        return output.Transport switch
        {
            OutputTransport.Pcm when mode == ActualOutputMode.Shared => ("PCM", FormatSharedPcm(output, stream)),
            OutputTransport.Pcm => ("PCM", stream),
            OutputTransport.Dop => ("DoP", $"{FormatDsdRate(output.DsdBitRate)}\n{string.Format(ToolUtils.GetString("OutputCarrier"), stream)}"),
            OutputTransport.NativeDsd => ("Native DSD", $"{FormatDsdRate(output.DsdBitRate)}\n{stream}"),
            OutputTransport.Eac3 => ("E-AC-3", string.Format(ToolUtils.GetString("OutputCarrier"), stream)),
            _ => (null, ToolUtils.GetString("OutputFormatUnavailable"))
        };
    }

    private static string FormatSharedPcm(ConfirmedAudioOutput output, string stream)
    {
        var mix = string.Format(ToolUtils.GetString("OutputMixFormat"), FormatStream(output.SharedMix));
        if (output.Stream == output.SharedMix) return mix;
        return $"{mix}\n{string.Format(ToolUtils.GetString("OutputSubmittedFormat"), stream)}";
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

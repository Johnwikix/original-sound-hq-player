namespace BassPlayerIpc.Shared;

public enum OutputTransport : byte { None, Pcm, Dop, NativeDsd, Eac3 }
public enum OutputSampleEncoding : byte { Unknown, Integer, Float }

/// <summary>Format that was submitted or reported by the active audio client. Zero denotes an unknown field.</summary>
public readonly record struct OutputStreamFormat(
    int SampleRate, ushort Channels, byte ValidBits, byte ContainerBits, OutputSampleEncoding Encoding);

/// <summary>Details captured from the backend that successfully opened the active output.</summary>
public readonly record struct ConfirmedAudioOutput(
    string? DeviceName, OutputTransport Transport, OutputStreamFormat Stream,
    OutputStreamFormat SharedMix = default, int DsdBitRate = 0, bool ExclusivePush = false);

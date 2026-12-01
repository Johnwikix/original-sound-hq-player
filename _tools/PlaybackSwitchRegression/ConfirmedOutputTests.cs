using AudioPlayer.Interop;
using BassPlayerIpc.Shared;

internal static unsafe partial class Program
{
    private static void RunConfirmedOutputTests()
    {
        Run("Output: device details and formats survive IPC, and v9 does not infer a format", CheckOutputStateProtocol);
        Run("Output: explicit stop hides the last negotiated device with the stream still retained", CheckStoppedOutput);
    }

    private static void CheckOutputStateProtocol()
    {
        var submitted = new OutputStreamFormat(44100, 2, 32, 32, OutputSampleEncoding.Float);
        var mix = new OutputStreamFormat(48000, 2, 24, 32, OutputSampleEncoding.Integer);
        var details = new ConfirmedAudioOutput("USB 输出设备 🎧", OutputTransport.Pcm, submitted, mix);
        var state = new DspState(0, false, 2, LoudnessStatus.Off, 0, double.NaN,
            SampleRate: 88200, OutputDeviceId: "actual-endpoint", ActualOutput: ActualOutputMode.Shared)
        {
            ConfirmedOutput = details
        };
        var bytes = new byte[DspProtocol.StateSize];
        DspProtocol.WriteState(bytes, state);
        Require(DspProtocol.ReadState(bytes) == state && bytes.Length <= IpcConstants.MaxResponseSize,
            "output details do not survive as part of the response");

        bytes[3] = 9;
        var legacy = DspProtocol.ReadState(bytes.AsSpan(0, 320));
        Require(legacy.ActualOutput == ActualOutputMode.Shared && legacy.OutputDeviceId == "actual-endpoint"
            && legacy.ConfirmedOutput == null, "a v9 DSP state invented output format details");

        var carrier = new OutputStreamFormat(176400, 2, 24, 32, OutputSampleEncoding.Integer);
        var longName = string.Concat(Enumerable.Repeat("桌🎧", 90));
        foreach (var detail in new[]
        {
            new ConfirmedAudioOutput(longName, OutputTransport.Dop, carrier, DsdBitRate: 2822400, ExclusivePush: true),
            new ConfirmedAudioOutput("ASIO", OutputTransport.NativeDsd, new(0, 2, 0, 0, OutputSampleEncoding.Unknown), DsdBitRate: 5644800)
        })
        {
            DspProtocol.WriteState(bytes, state with { ConfirmedOutput = detail });
            var received = DspProtocol.ReadState(bytes).ConfirmedOutput!.Value;
            Require(received.DeviceName is { Length: > 0 } && detail.DeviceName!.StartsWith(received.DeviceName, StringComparison.Ordinal),
                "bounded device name was not preserved as valid UTF-8");
            Require(received == (detail with { DeviceName = received.DeviceName }), "bitstream fields changed in transit");
        }
        DspProtocol.WriteState(bytes, state with { ConfirmedOutput = null, ActualOutput = ActualOutputMode.None });
        Require(DspProtocol.ReadState(bytes).ConfirmedOutput == null, "old output details survived in the reused payload");
    }

    private static void CheckStoppedOutput()
    {
        var engine = Engine("WasapiShared");
        Set(engine, "_streamLock", new object());
        var output = new WasapiOutput(false, false);
        var confirmed = new ConfirmedAudioOutput("Actual speakers", OutputTransport.Pcm,
            new(48000, 2, 32, 32, OutputSampleEncoding.Float));
        Set(output, "<DeviceId>k__BackingField", "test-endpoint");
        Set(output, "<ConfirmedOutput>k__BackingField", confirmed);
        Set(engine, "_output", output);
        Require(engine.GetDspState().ConfirmedOutput == confirmed, "live output was omitted");
        engine.MusicEnd();
        var stopped = engine.GetDspState();
        Require(stopped.ActualOutput == ActualOutputMode.None && stopped.ConfirmedOutput == null,
            "stopped output still appeared active");
        Require(stopped.OutputDeviceId == "test-endpoint", "stopping disturbed retained device correction identity");
    }
}

using System.Diagnostics;
using BassPlayerIpc.Shared;

internal static partial class PlaybackCheckpointRegression
{
    private static int RunNative(string executable, string libraries, string output, string scenario)
    {
        const int sampleRate = 48_000;
        string trial = NewCase(Path.GetFullPath(output), "native-" + Guid.NewGuid().ToString("N"));
        string first = Path.Combine(trial, "seek.wav");
        string second = Path.Combine(trial, "replacement.wav");
        WriteSilentWave(first, sampleRate, 20);
        WriteSilentWave(second, sampleRate, 24);

        string scope = "checkpoint-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE", scope);
        if (IpcConstants.Scope != "_" + scope) throw new InvalidOperationException("The player IPC namespace was not isolated");
        using var owner = new Mutex(true, IpcConstants.ClientAliveMutexName, out bool created);
        if (!created) throw new InvalidOperationException("The isolated client mutex already exists");
        string engineDirectory = NewCase(trial, "player");
        string isolatedExecutable = Path.Combine(engineDirectory, "AudioPlayer.exe");
        File.Copy(Path.GetFullPath(executable), isolatedExecutable);
        foreach (string library in Directory.EnumerateFiles(Path.GetFullPath(libraries), "*.dll"))
            File.Copy(library, Path.Combine(engineDirectory, Path.GetFileName(library)));
        string wavPack = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executable))!, "wavpackdll.dll");
        if (File.Exists(wavPack)) File.Copy(wavPack, Path.Combine(engineDirectory, "wavpackdll.dll"));
        var start = new ProcessStartInfo(isolatedExecutable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = trial,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var server = Process.Start(start) ?? throw new InvalidOperationException("Could not launch isolated AudioPlayer");
        var log = server.StandardOutput.ReadToEndAsync();
        var errors = server.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(ChildTimeout);
            using var control = PipeCommandClient.ConnectAsync(IpcConstants.ControlPipeName, timeout.Token).GetAwaiter().GetResult();
            using var state = PipeStateClient.ConnectAsync(IpcConstants.StatePipeName, timeout.Token).GetAwaiter().GetResult();
            Check(control.InstanceId == state.InstanceId && !server.HasExited, "connected to the isolated real AudioPlayer command and telemetry pipes");
            state.Start();
            var response = new byte[IpcConstants.MaxResponseSize];
            var settings = new byte[BinarySerializer.IpcSettingSize];
            int settingLength = BinarySerializer.WriteIpcSetting(settings, new()
            {
                OutputMode = "WasapiShared", BassOutputDeviceId = -1, Latency = 100, Volume = 0,
                CacheRoot = trial
            });
            byte[] dsp = new byte[DspProtocol.SettingsSize];
            DspProtocol.WriteSettings(dsp, new() { GaplessPlayback = false });
            var clip = new AudioInput(first, new(4L * sampleRate, 14L * sampleRate, sampleRate));
            var replacementClip = new AudioInput(second, new(6L * sampleRate, 17L * sampleRate, sampleRate));
            bool result = scenario switch
            {
                "normal" => RunInput("normal file", new(first), null, 20_000),
                "cue" => RunInput("exact CUE range", clip, null, 10_000),
                "settings-normal" => RunInput("normal file after output settings were changed", new(first), null, 20_000, changeSetting: true),
                "settings-cue" => RunInput("CUE range after output settings were changed", clip, null, 10_000, changeSetting: true),
                "replace-normal" => RunInput("pending CUE replaced by another normal file", clip, new(second), 24_000),
                "replace-cue" => RunInput("pending normal file explicitly replaced by another CUE range", new(first), replacementClip, 11_000,
                    explicitOccurrence: 42),
                "paused-seek" => RunInput("normal file resumed and manually sought after pause", new(first), null, 20_000, seekAfterPause: true),
                _ => throw new ArgumentException("Unknown native case: " + scenario)
            };
            return result ? 0 : 1;

            void Prepare(AudioInput input)
            {
                if (input.SampleRange is not null)
                {
                    Send(CommandId.SetAudioInput, AudioInputProtocol.Write(input));
                    return;
                }
                Span<byte> url = stackalloc byte[BinarySerializer.SetMusicUrlRequestSize];
                BinarySerializer.WriteSetMusicUrlRequest(url, new() { Url = input.Path });
                Send(CommandId.SetMusicUrl, url);
            }

            bool RunInput(string label, AudioInput input, AudioInput? replace, long expectedDuration, bool changeSetting = false,
                long explicitOccurrence = 0, bool seekAfterPause = false)
            {
                Prepare(input);
                Span<byte> seek = stackalloc byte[BinarySerializer.ChangePositionRequestSize];
                Send(CommandId.UpdateSettings, settings.AsSpan(0, settingLength));
                Send(CommandId.UpdateDsp, dsp);
                if (changeSetting)
                {
                    int length = BinarySerializer.WriteIpcSetting(settings, new()
                    {
                        OutputMode = "WasapiShared", BassOutputDeviceId = -1, Latency = 200, Volume = 0,
                        IsSettingChanged = true, CacheRoot = trial
                    });
                    Send(CommandId.UpdateSettings, settings.AsSpan(0, length));
                }
                if (replace is { } alternate && explicitOccurrence == 0) Prepare(alternate);
                ProgressSnapshot telemetry = default;
                if (state.TryGetProgress(out telemetry) && telemetry.Playing)
                    throw new InvalidOperationException("Preparation unexpectedly started playback");
                if (explicitOccurrence > 0 && replace is { } selected)
                    Send(CommandId.PlayAudioInput, AudioInputProtocol.WriteOccurrence(explicitOccurrence, selected));
                else
                    Send(CommandId.PlayButton, [], MessageTypeId.PlayState);
                bool started = SpinWait.SpinUntil(() => state.TryGetProgress(out telemetry) && telemetry.Playing &&
                    telemetry.TotalMs == expectedDuration && telemetry.PlaybackId == explicitOccurrence, TimeSpan.FromSeconds(6));
                bool correct = started && telemetry.CurrentMs is >= 0 and < 800;
                Console.WriteLine($"{(correct ? "PASS" : "FAIL")}: {label} started={started}, position={telemetry.CurrentMs} ms, duration={telemetry.TotalMs} ms");
                if (started)
                {
                    Send(CommandId.PlayButton, [], MessageTypeId.PlayState);
                    if (!SpinWait.SpinUntil(() => state.TryGetProgress(out var paused) && !paused.Playing, TimeSpan.FromSeconds(3)))
                        throw new TimeoutException("Player did not report pause");
                    if (seekAfterPause)
                    {
                        BinarySerializer.WriteChangePositionRequest(seek, new() { PositionMs = 7_000, SeekId = 73 });
                        Send(CommandId.ChangePosition, seek);
                        bool reported = SpinWait.SpinUntil(() => state.TryGetProgress(out var paused) && !paused.Playing &&
                            paused.SeekId == 73 && paused.CurrentMs is >= 7_000 and < 7_800, TimeSpan.FromSeconds(5));
                        Check(reported, "paused player confirms a manual seek and its position over the real state pipe");
                    }
                }
                return correct;
            }

            void Send(CommandId command, ReadOnlySpan<byte> payload, MessageTypeId expected = MessageTypeId.Success)
            {
                var (type, _) = control.RequestAsync(command, payload, response, timeoutMs: 5_000).GetAwaiter().GetResult();
                if (type != expected) throw new InvalidOperationException($"{command}: {type}");
            }
        }
        finally
        {
            owner.ReleaseMutex();
            if (!server.WaitForExit(8_000))
            {
                // Only the test's own Process handle, in a randomly isolated IPC namespace.
                server.Kill();
                server.WaitForExit(5_000);
            }
            Console.WriteLine(log.GetAwaiter().GetResult());
            string diagnostics = errors.GetAwaiter().GetResult();
            if (diagnostics.Length > 0) Console.Error.WriteLine(diagnostics);
        }
    }

    private static void WriteSilentWave(string path, int sampleRate, int seconds)
    {
        const short channels = 2;
        const short bits = 16;
        const short block = channels * bits / 8;
        int dataSize = sampleRate * seconds * block;
        using var output = new BinaryWriter(File.Create(path));
        output.Write("RIFF"u8);
        output.Write(36 + dataSize);
        output.Write("WAVEfmt "u8);
        output.Write(16);
        output.Write((short)1);
        output.Write(channels);
        output.Write(sampleRate);
        output.Write(sampleRate * block);
        output.Write(block);
        output.Write(bits);
        output.Write("data"u8);
        output.Write(dataSize);
        output.BaseStream.SetLength(output.BaseStream.Position + dataSize);
    }
}

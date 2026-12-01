using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using BassPlayerIpc.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;
using static WinUIMusicPlayer.Utils.ToolUtils;

internal static class MixedPlaybackChecks
{
    public static async Task RunAsync(string origin, string playerPath, string workspace)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var token = timeout.Token;
        Directory.CreateDirectory(workspace);
        string fixture = Path.Combine(workspace, "fixture.wav");
        if (origin == "feiniu") WriteTone(fixture, 8000, 660, 48000, 2);
        CandidateStall? candidateStall = null;
        await using var feiNiu = origin == "feiniu" ? await StartFeiNiuAsync(fixture, () => Volatile.Read(ref candidateStall), token) : null;
        if (feiNiu is not null)
        {
            await CheckCandidateOpenCancellationAsync(StallStage.Authentication);
            await CheckCandidateOpenCancellationAsync(StallStage.Headers);
        }

        using var mutex = new Mutex(true, IpcConstants.ClientAliveMutexName, out bool ownsMutex);
        Check(ownsMutex, "private playback mutex");
        try
        {
            playerPath = Path.GetFullPath(playerPath);
            var options = new ProcessStartInfo(playerPath)
            {
                WorkingDirectory = Path.GetDirectoryName(playerPath)!,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string key in options.Environment.Keys.Where(key => key.StartsWith("MIXED_", StringComparison.Ordinal)).ToArray())
                options.Environment.Remove(key);
            using var process = Process.Start(options) ?? throw new InvalidOperationException("AudioPlayer did not start");
            try
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(TimeSpan.FromSeconds(10));
                using var control = await PipeCommandClient.ConnectAsync(IpcConstants.ControlPipeName, startup.Token);
                using var statePipe = await PipeStateClient.ConnectAsync(IpcConstants.StatePipeName, startup.Token);
                startup.CancelAfter(Timeout.InfiniteTimeSpan);
                Check(control.InstanceId == statePipe.InstanceId, "mixed playback IPC connection");
                statePipe.Start();
                byte[] settings = new byte[1024];
                int count = BinarySerializer.WriteIpcSetting(settings, new()
                {
                    OutputMode = "WasapiShared", BassOutputDeviceId = -1, Latency = 100, Volume = 0,
                    DsdGain = 6, DsdPcmFreq = 88200
                });
                await SendAsync(CommandId.UpdateSettings, settings.AsMemory(0, count));
                long peakBytes = process.PrivateMemorySize64;
                long peakWorkingSet = process.WorkingSet64;
                int scenarioNumber = 0;
                bool crossCatalog = origin == "jellyfin-navidrome";
                if (crossCatalog)
                {
                    await ScenarioAsync("natural Jellyfin → Navidrome", true, false, false, TrackTransitionStyle.Crossfade);
                    await ScenarioAsync("Next Navidrome → Jellyfin", false, true, false, TrackTransitionStyle.Smart);
                }
                else
                {
                    if (origin == "feiniu")
                        await ScenarioAsync("rapid Next during sequential network read", false, true, true, TrackTransitionStyle.Crossfade,
                            rapidNext: true);
                    await ScenarioAsync("natural local → remote", false, false, false, TrackTransitionStyle.Crossfade);
                    await ScenarioAsync("natural remote → local", true, false, false, TrackTransitionStyle.Smart);
                    await ScenarioAsync("Next local → remote", false, true, false, TrackTransitionStyle.Smart);
                    await ScenarioAsync("Next remote → local", true, true, false, TrackTransitionStyle.Crossfade);
                    await ScenarioAsync("Next delayed network candidate", false, true, true, TrackTransitionStyle.Crossfade);
                    await ScenarioAsync("natural end with delayed network candidate", false, false, true, TrackTransitionStyle.Smart);
                    if (origin == "webdav")
                    {
                        await ScenarioAsync("Next between two network occurrences", true, true, false, TrackTransitionStyle.Crossfade, remotePair: true);
                        await ScenarioAsync("ordered receipt with delayed telemetry", false, false, false, TrackTransitionStyle.Crossfade,
                            delayedTelemetry: true);
                    }
                }
                Console.WriteLine($"SAMPLE {origin} native process peak sampled private bytes {peakBytes}, working set {peakWorkingSet}");

                async Task ScenarioAsync(string label, bool startRemote, bool manual, bool weakNetwork, TrackTransitionStyle style,
                    bool remotePair = false, bool delayedTelemetry = false, bool rapidNext = false)
                {
                    AppSettings.Dsp = AppSettings.Dsp with
                    {
                        GaplessPlayback = true, TransitionStyle = style, CrossfadeMilliseconds = 1200
                    };
                    byte[] dsp = new byte[DspProtocol.SettingsSize];
                    DspProtocol.WriteSettings(dsp, AppSettings.Dsp);
                    await SendAsync(CommandId.UpdateDsp, dsp);
                    using var transport = new WebDavTransport();
                    using var http = new RemoteMediaHttp();
                    var cache = new RemoteAudioCache();
                    cache.Configure(false, Path.Combine(workspace, "cache"), 32L * 1024 * 1024);
                    await using var library = new WebDavLibraryService(new(), transport, cache, NullLogger<WebDavLibraryService>.Instance);
                    var remoteSong = await ConfigureSourceAsync(crossCatalog ? "jellyfin" : origin, feiNiu,
                        library, transport, http, token);
                    string local = Path.Combine(workspace, $"local-{++scenarioNumber}.wav");
                    WriteTone(local, 6500, 440, remoteSong.SampleRate, remoteSong.Channel);
                    var localSong = new Music(2) { Path = local, Duration = TimeSpan.FromMilliseconds(6500), Title = "Local validation track" };
                    var current = startRemote ? remoteSong : localSong;
                    var target = startRemote ? localSong : remoteSong;
                    var tail = localSong;
                    if (rapidNext)
                    {
                        string last = Path.Combine(workspace, "rapid-next-tail.wav");
                        WriteTone(last, 6500, 550, remoteSong.SampleRate, remoteSong.Channel);
                        tail = new Music(4) { Path = last, Duration = localSong.Duration, Title = "Later queue occurrence" };
                    }
                    if (remotePair) target = new Music(3, 10) { Path = remoteSong.Path, Duration = remoteSong.Duration };
                    if (crossCatalog)
                    {
                        var navidromeSong = await ConfigureSourceAsync("navidrome", null, library, transport, http, token, sourceId: 11);
                        Check(navidromeSong.SampleRate == remoteSong.SampleRate && navidromeSong.Channel == remoteSong.Channel,
                            "cross-server test tracks have matching sample layouts");
                        current = startRemote ? remoteSong : navidromeSong;
                        target = startRemote ? navidromeSong : remoteSong;
                    }
                    var state = new AppViewModel
                    {
                        CurrentPlayingList = remotePair || crossCatalog || rapidNext ? [current, target, tail] : [current, target],
                        CurrentPlayMode = PlayMode.ListLoop
                    };
                    library.Attach(state);
                    var statistics = new PlaybackStatsService();
                    var remote = new RemotePlaybackService(library, cache, state, statistics, NullLogger<RemotePlaybackService>.Instance);
                    // Observe real bridge leases in the source-linked host, including allocations in a stalled open.
                    var slots = (SemaphoreSlim)typeof(RemotePlaybackService).GetField("_sessionSlots",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(remote)!;
                    int capacity = slots.CurrentCount;
                    int peakLeases = 0, transitionPeakLeases = 0;
                    var player = new BassPlayerCommandService();
                    var ipc = new IpcService();
                    var lifecycle = new AppLifecycle();
                    using var coordinator = new PlaybackCoordinator(state, player, statistics, new(lifecycle),
                        new(lifecycle, NullLogger<ShutdownCoordinator>.Instance), NullLogger<PlaybackCoordinator>.Instance, remote, library, ipc);
                    // One player spans the scenarios, so keep its plan tokens distinct across test hosts.
                    long planSeed = (long)scenarioNumber << 24;
                    typeof(PlaybackCoordinator).GetField("_nextToken", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(coordinator, planSeed);
                    remote.Ended += () => _ = coordinator.AdvanceAfterEndAsync();
                    var committed = new List<(Music Music, long Position)>();
                    coordinator.TrackStarted += (music, position, _) => committed.Add((music, position));
                    player.OnPlay = music =>
                    {
                        byte[] payload = new byte[BinarySerializer.PlayOccurrenceSize];
                        int length = BinarySerializer.WritePlayOccurrence(payload, player.LastPlaybackId, music.Path);
                        SendAsync(CommandId.PlayOccurrence, payload.AsMemory(0, length)).GetAwaiter().GetResult();
                    };
                    ipc.QueueReply = async () =>
                    {
                        GaplessRequest request = ipc.Queued[^1];
                        byte[] reply = await SendAsync(CommandId.QueueNext, request.Write());
                        return reply.Length == 16 && BinaryPrimitives.ReadInt64LittleEndian(reply.AsSpan(8)) == request.Epoch;
                    };
                    ipc.CancelReply = async () => BinaryPrimitives.ReadInt64LittleEndian(
                        await SendAsync(CommandId.QueueNext, new GaplessRequest(0, 0, "").Write()));
                    long orderedReceiptPosition = 0;
                    ipc.ScopedCancelReply = async (epoch, candidateToken) =>
                    {
                        byte[] response = await SendAsync(CommandId.QueueNext, new GaplessRequest(epoch, candidateToken, "").Write());
                        long position = response.Length == 24 ? BinaryPrimitives.ReadInt64LittleEndian(response.AsSpan(16)) : 0;
                        orderedReceiptPosition = Math.Max(orderedReceiptPosition, position);
                        return (BinaryPrimitives.ReadInt64LittleEndian(response), BinaryPrimitives.ReadInt64LittleEndian(response.AsSpan(8)), position);
                    };
                    var manualRequests = new HashSet<long>();
                    ipc.ManualReply = async request =>
                    {
                        byte[] payload;
                        if (manualRequests.Add(request.Token)) payload = request.Write();
                        else
                        {
                            payload = new byte[TransitionNowQuery.Size];
                            TransitionNowQuery.Write(payload, request.Epoch, request.Token);
                        }
                        return (TransitionNowStatus)(await SendAsync(CommandId.TransitionNow, payload))[0];
                    };
                    bool overlap = false;
                    int handoffs = 0;
                    long handoffPosition = 0;
                    long overlapPosition = 0;
                    long nextMemorySample = 0;
                    bool deferTelemetry = delayedTelemetry;
                    byte[]? delayedHandoff = null;
                    var engineCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var dispatcher = App.MainWindow.DispatcherQueue;
                    void Sample()
                    {
                        if (!statePipe.TryGetProgress(out var progress)) return;
                        if (deferTelemetry && progress.GaplessToken > planSeed) return;
                        ipc.Progress = progress;
                        if (progress.TransitionToken > 0)
                        {
                            overlap = true;
                            overlapPosition = Math.Max(overlapPosition, progress.TransitionCurrentMs);
                        }
                        int leases = capacity - slots.CurrentCount;
                        peakLeases = Math.Max(peakLeases, leases);
                        // ListLoop can start the following preload as soon as the target commits.
                        if (committed.Count < 2) transitionPeakLeases = Math.Max(transitionPeakLeases, leases);
                        long now = Environment.TickCount64;
                        if (now < nextMemorySample) return;
                        nextMemorySample = now + 100;
                        process.Refresh();
                        peakBytes = Math.Max(peakBytes, process.PrivateMemorySize64);
                        peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
                    }
                    void OnNotification(MessageTypeId type, ReadOnlyMemory<byte> data)
                    {
                        byte[] bytes = data.ToArray();
                        dispatcher.TryEnqueue(() =>
                        {
                            Sample();
                            if (type == MessageTypeId.GaplessTransition)
                            {
                                handoffs++;
                                if (bytes.Length == 24) handoffPosition = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16));
                                if (deferTelemetry)
                                {
                                    delayedHandoff = bytes;
                                    engineCommitted.TrySetResult();
                                    return;
                                }
                            }
                            ipc.ReceiveNative(type, bytes);
                            if (remote.IsActive) return;
                            if (type == MessageTypeId.PlayState)
                                state.IsPlaying = BinarySerializer.ReadPlayStateResponse(bytes).IsPlaying;
                            if (type == MessageTypeId.PlayEnded && PlaybackEnded.TryRead(bytes, out var ended) && coordinator.TryAcceptLocalEnd(ended))
                            {
                                state.IsPlaying = false;
                                _ = coordinator.AdvanceAfterEndAsync();
                            }
                        });
                    }
                    var timer = dispatcher.CreateTimer();
                    timer.Interval = TimeSpan.FromMilliseconds(25);
                    timer.Tick += (_, _) => Sample();
                    statePipe.NotificationReceived += OnNotification;
                    timer.Start();
                    var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (rapidNext) Volatile.Write(ref candidateStall, new(StallStage.Sequential));
                    else if (weakNetwork) library.StalledPreload = stalled;
                    try
                    {
                        Console.WriteLine($"RUN {origin} {style} {label}");
                        await coordinator.PlayAtAsync(0);
                        // Let the automatic preloader prime a healthy incoming network track before testing Next.
                        long total = await WaitForPlayingAsync(current, manual && !weakNetwork && !current.IsRemote ? 3000 : 150);
                        if (weakNetwork && !rapidNext) await stalled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                        if (current.IsRemote && (!manual || crossCatalog) && total > 10000)
                        {
                            await coordinator.RunTransitionControlAsync(() => remote.SeekAsync(total - 4500));
                            if (manual) await WaitForPlayingAsync(current, (int)(total - 3300));
                        }
                        if (manual)
                        {
                            var advance = coordinator.PlayNextAsync();
                            if (rapidNext)
                                await candidateStall!.Started.Task.WaitAsync(TimeSpan.FromSeconds(1), token);
                            if (weakNetwork)
                            {
                                await Task.Delay(300, token);
                                Check(state.CurrentPlayingMusic == current && state.IsPlaying, "delayed preload preserves current playback while transition waits");
                            }
                            if (rapidNext)
                            {
                                var second = coordinator.PlayNextAsync();
                                await Task.WhenAll(advance, second).WaitAsync(TimeSpan.FromSeconds(10), token);
                                await candidateStall!.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                                var probeLifetime = await candidateStall.ProbeDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                                Check(probeLifetime < TimeSpan.FromSeconds(1.5), "discarded no-Range probe disconnects without draining the response body");
                                target = tail;
                            }
                            await advance.WaitAsync(TimeSpan.FromSeconds(10), token);
                        }
                        if (delayedTelemetry)
                        {
                            await engineCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                            Check(state.CurrentPlayingMusic == current, "host has not observed the native handoff");
                            bool controlRan = false;
                            await coordinator.RunTransitionControlAsync(() =>
                            {
                                controlRan = true;
                                return Task.CompletedTask;
                            });
                            Check(controlRan && committed.Count == 2 && orderedReceiptPosition > 0
                                && committed[1].Position == orderedReceiptPosition, "ordered receipt commits the played position before media control");
                            deferTelemetry = false;
                            ipc.ReceiveNative(MessageTypeId.GaplessTransition, delayedHandoff!);
                        }
                        await WaitForPlayingAsync(target, 180);
                        await Task.Delay(300, token);
                        Check(committed.Count == 2 && committed[0].Music == current && committed[1].Music == target,
                            "exactly one occurrence for each track");
                        if (rapidNext) Check(handoffs <= 1, "a stalled candidate cannot produce an extra native handoff");
                        else Check(weakNetwork ? !overlap && handoffs == 0 : overlap && handoffs == 1 && committed[1].Position > 0,
                                $"expected {(weakNetwork ? "direct fallback" : "overlap and positive handoff position")}, overlap={overlapPosition}ms, "
                                + $"handoffs={handoffs}, engine position={handoffPosition}ms, committed position={committed[1].Position}ms");
                        process.Refresh();
                        peakBytes = Math.Max(peakBytes, process.PrivateMemorySize64);
                        Check(transitionPeakLeases == (remotePair || crossCatalog ? 2 : 1) && peakLeases <= 2,
                            $"unexpected bridge leases: transition peak {transitionPeakLeases}, overall peak {peakLeases}");
                        Console.WriteLine($"PASS {origin} {style} {label}, one target commit, overlap={overlap}, handoffs={handoffs}, start={committed[1].Position}ms, peak bridges={peakLeases}");
                    }
                    finally
                    {
                        Volatile.Write(ref candidateStall, null);
                        statePipe.NotificationReceived -= OnNotification;
                        timer.Stop();
                        await coordinator.StopGaplessForShutdownAsync();
                        coordinator.Dispose();
                        await remote.StopForShutdownAsync();
                        Check(slots.CurrentCount == capacity, "remote bridge leases return to baseline after shutdown");
                        await SendAsync(CommandId.MusicEnd, ReadOnlyMemory<byte>.Empty);
                    }

                    async Task<long> WaitForPlayingAsync(Music music, int minimumMs)
                    {
                        var watch = Stopwatch.StartNew();
                        while (watch.Elapsed < TimeSpan.FromSeconds(12))
                        {
                            var progress = music.IsRemote ? remote.GetProgress() : ipc.Progress;
                            if (state.CurrentPlayingMusic == music && progress is { Playing: true } p && p.CurrentMs >= minimumMs)
                                return p.TotalMs;
                            await Task.Delay(25, token);
                        }
                        throw new TimeoutException($"{origin} {label}: timed out waiting for {(music.IsRemote ? "remote" : "local")} render "
                            + $"(selected={state.CurrentPlayingMusic?.Id}, starts={committed.Count}, available={state.RemotePlaybackStatus})");
                    }
                }

                async Task<byte[]> SendAsync(CommandId command, ReadOnlyMemory<byte> payload)
                {
                    byte[] result = new byte[IpcConstants.MaxResponseSize];
                    var (status, written) = await control.RequestAsync(command, payload.Span, result, token: token).ConfigureAwait(false);
                    Check(status == MessageTypeId.Success, $"native {command} returned {status}");
                    return result[..written];
                }
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
        finally { mutex.ReleaseMutex(); }

        async Task CheckCandidateOpenCancellationAsync(StallStage stage)
        {
            using var transport = new WebDavTransport();
            using var http = new RemoteMediaHttp();
            var cache = new RemoteAudioCache();
            cache.Configure(false, Path.Combine(workspace, "cache"), 32L * 1024 * 1024);
            await using var library = new WebDavLibraryService(new(), transport, cache, NullLogger<WebDavLibraryService>.Instance);
            var song = await ConfigureSourceAsync("feiniu", feiNiu, library, transport, http, token);
            var track = library.LiveSources[song.SourceId];
            var provider = new FeiNiuProvider(http);
            library.LiveSources[song.SourceId] = track with
            {
                Open = async (start, end, foreground, ct) =>
                {
                    var session = await provider.AuthenticateAsync(new Uri(feiNiu!.Urls.Single()), "fixture", "fixture", ct);
                    return await provider.OpenAudioAsync(session, track.Row.Href, start, end, foreground, ct);
                }
            };
            var remote = new RemotePlaybackService(library, cache, new(), new(), NullLogger<RemotePlaybackService>.Instance);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var stall = new CandidateStall(stage);
            Volatile.Write(ref candidateStall, stall);
            try
            {
                Task opening = remote.OpenTransitionCandidateAsync(song, cancel.Token);
                await stall.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                await cancel.CancelAsync();
                try { await opening.WaitAsync(TimeSpan.FromSeconds(3), token); }
                catch (OperationCanceledException) when (opening.IsCanceled) { }
                Check(opening.IsCanceled, "candidate cancellation completes the outstanding open");
                await stall.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                Console.WriteLine($"PASS feiniu {stage} response cancelled and upstream disconnected");
            }
            finally
            {
                Volatile.Write(ref candidateStall, null);
                await remote.StopForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5), token);
            }
        }
    }

    private static async Task<Music> ConfigureSourceAsync(string origin, WebApplication? feiNiu,
        WebDavLibraryService library, WebDavTransport transport, RemoteMediaHttp http, CancellationToken token, int sourceId = 10)
    {
        string prefix = sourceId == 10 ? "MIXED_SOURCE_" : "MIXED_SECOND_";
        string address = feiNiu?.Urls.Single() ?? Environment.GetEnvironmentVariable(prefix + "URL")
            ?? throw new InvalidOperationException("Missing " + prefix + "URL");
        var root = WebDavTransport.NormalizeRoot(address);
        Check(root.IsLoopback, "test source is local");
        string user = Environment.GetEnvironmentVariable(prefix + "USER") ?? "fixture";
        string secret = Environment.GetEnvironmentVariable(prefix + "PASSWORD") ?? "fixture";
        if (origin == "webdav")
        {
            var connection = new WebDavConnection(root, "", "");
            library.LiveConnection = connection;
            await foreach (var entry in transport.ListAsync(connection, "", token))
            {
                if (entry.Name != "network.wav") continue;
                library.Entry = entry;
                library.Extension = "wav";
                return new(1, sourceId)
                {
                    Duration = TimeSpan.FromSeconds(8), Title = "WebDAV validation track", SampleRate = 48000, Channel = 2
                };
            }
            throw new InvalidOperationException("WebDAV source requires network.wav");
        }
        IRemoteMediaProvider provider = origin switch
        {
            "jellyfin" => new JellyfinProvider(http),
            "navidrome" => new NavidromeProvider(http),
            "feiniu" => new FeiNiuProvider(http),
            _ => throw new ArgumentException("Unknown test origin")
        };
        var session = await provider.AuthenticateAsync(root, user, secret, token);
        await provider.ProbeAsync(session, token);
        await foreach (var track in provider.EnumerateAsync(session, token))
        {
            if (track.Extension is not ("flac" or "wav") || track.Duration.TotalMilliseconds < 8000
                || track.SampleRate is < 44100 or > 192000 || track.Channels is < 1 or > 2) continue;
            string resourcePath = $"remote://{sourceId}/track/{Uri.EscapeDataString(track.Id)}";
            var entry = new WebDavEntry(track.Id, "Validation track", false, track.Length, "", null);
            library.LiveSources.Add(sourceId, new(provider.Kind, new(entry, false, track.Extension, resourcePath),
                ct => provider.ProbeAsync(session, ct), (start, end, foreground, ct) => provider.OpenAudioAsync(session, track.Id, start, end, foreground, ct)));
            return new(sourceId + 1, sourceId)
            {
                Path = resourcePath, Duration = track.Duration,
                Title = "Catalog validation track", SampleRate = track.SampleRate, Channel = track.Channels
            };
        }
        throw new InvalidOperationException("Catalog source requires an audio track at least eight seconds long");
    }

    private static async Task<WebApplication> StartFeiNiuAsync(string path, Func<CandidateStall?> getStall, CancellationToken token)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        const string api = "/music/api/v1";
        const string sessionToken = "mixed-playback-fixture";
        app.Use(async (request, next) =>
        {
            bool authenticated = request.Request.Path == api + "/user/password-login"
                ? request.Request.Headers.ContainsKey("authx")
                : request.Request.Cookies["music-token"] == sessionToken;
            if (!authenticated)
            {
                request.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                return;
            }
            await next(request);
        });
        app.MapPost(api + "/user/password-login", async (HttpContext context) =>
        {
            if (getStall() is { Stage: StallStage.Authentication } stall)
            {
                context.Response.ContentType = "application/json";
                await context.Response.StartAsync(context.RequestAborted);
                await HoldResponseAsync(context, stall);
                return;
            }
            await Results.Json(new { code = 0, data = new { userToken = sessionToken } }).ExecuteAsync(context);
        });
        app.MapGet(api + "/track/list", () => Results.Json(new
        {
            code = 0,
            data = new
            {
                total = 1,
                list = new[] { new { guid = "fixture", title = "FeiNiu validation track", duration = 8000,
                    audioSpec = new { format = "wav", size = new FileInfo(path).Length, sampleRate = 48000, channel = 2 } } }
            }
        }));
        byte[] prefix = (await File.ReadAllBytesAsync(path, token))[..(220 * 1024)];
        app.MapGet(api + "/track/stream", async (HttpContext context) =>
        {
            if (getStall() is not { Stage: StallStage.Headers or StallStage.Sequential } stall)
            {
                await Results.File(path, "audio/wav", enableRangeProcessing: true).ExecuteAsync(context);
                return;
            }
            if (stall.Stage == StallStage.Headers)
            {
                await HoldResponseAsync(context, stall);
                return;
            }
            bool probe = string.Equals(context.Request.Headers.Range.ToString(), "bytes=0-0", StringComparison.Ordinal);
            // Ignore Range. The unbounded probe body and partial PCM body leave separately observable sockets.
            long opened = Stopwatch.GetTimestamp();
            context.Response.ContentType = "audio/wav";
            await context.Response.StartAsync(context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            if (!probe)
            {
                await context.Response.Body.WriteAsync(prefix, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
            await HoldResponseAsync(context, stall, probe ? opened : null);
        });
        try
        {
            await app.StartAsync(token);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static async Task HoldResponseAsync(HttpContext context, CandidateStall stall, long? probeOpened = null)
    {
        if (probeOpened is null) stall.Started.TrySetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (probeOpened is long opened) stall.ProbeDisconnected.TrySetResult(Stopwatch.GetElapsedTime(opened));
            else stall.Disconnected.TrySetResult();
        }
    }

    private enum StallStage { Authentication, Headers, Sequential }

    private sealed class CandidateStall(StallStage stage)
    {
        public StallStage Stage { get; } = stage;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<TimeSpan> ProbeDisconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static void WriteTone(string path, int durationMs, double toneHz, int sampleRate, int channels)
    {
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        int samples = durationMs * sampleRate / 1000;
        int bytesPerFrame = sizeof(short) * channels;
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * bytesPerFrame);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * bytesPerFrame);
        writer.Write((short)bytesPerFrame);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * bytesPerFrame);
        for (int i = 0; i < samples; i++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * toneHz * i / sampleRate) * 2000);
            for (int channel = 0; channel < channels; channel++) writer.Write(value);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

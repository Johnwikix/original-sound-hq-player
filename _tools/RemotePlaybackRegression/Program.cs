using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;

Environment.SetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE", "dav-recovery-" + Guid.NewGuid().ToString("N"));
using var ui = new UiContext();
SynchronizationContext.SetSynchronizationContext(ui);
App.MainWindow.DispatcherQueue.Attach();
Task run = args is ["mixed", string origin, string player, string workspace]
    ? MixedPlaybackChecks.RunAsync(origin, player, workspace)
    : RunAsync();
ui.Run(run);
await run;

static async Task RunAsync()
{
    await using var peer = new PlaybackPeer();
    var origin = new Fixture();
    using var transport = new WebDavTransport();
    string directory = Path.Combine(Path.GetTempPath(), "dav-recovery-" + Guid.NewGuid().ToString("N"));
    var cache = new RemoteAudioCache();
    cache.Configure(false, directory, 32L * 1024 * 1024);
    var state = new AppViewModel();
    var network = new Music(1, 10);
    var network2 = new Music(2, 10);
    var local = new Music(3);
    state.CurrentPlayingList = [network, network2, local];
    await using var library = new WebDavLibraryService(new(), transport, cache, NullLogger<WebDavLibraryService>.Instance)
        { Root = origin.Root };
    library.Attach(state);
    library.MissingAtOrigin = network.Id;
    Check(!await library.CanPlayAsync(network, true, default) && library.Connects == 0,
        "reachable server cannot make an uncached missing track playable or trigger a source probe");
    library.MissingAtOrigin = 0;
    var statistics = new PlaybackStatsService();
    var remote = new RemotePlaybackService(library, cache, state, statistics, NullLogger<RemotePlaybackService>.Instance);
    var player = new BassPlayerCommandService();
    var lifecycle = new AppLifecycle();
    using var coordinator = new PlaybackCoordinator(state, player, statistics, new(lifecycle),
        new(lifecycle, NullLogger<ShutdownCoordinator>.Instance), NullLogger<PlaybackCoordinator>.Instance, remote, library, new IpcService());
    int sourceNotifications = 0;
    network.PropertyChanged += (_, change) =>
    {
        if (change.PropertyName != nameof(Music.IsRemoteOffline)) return;
        Check(App.MainWindow.DispatcherQueue.HasThreadAccess, "song availability notification stays on UI thread");
        sourceNotifications++;
    };
    int failures = 0;
    int confirmedStarts = 0;
    remote.PlaybackStarted += (music, snapshot, _) =>
    {
        Check(App.MainWindow.DispatcherQueue.HasThreadAccess && music.IsRemote && snapshot.Playing && snapshot.Epoch < 0,
            "Last.fm WebDAV confirmation uses actual streaming state and UI dispatcher");
        confirmedStarts++;
    };
    remote.Failed += (_, _, _) => failures++;
    state.CurrentPlayingMusic = network;
    state.State.Queue.SelectEntry(state.State.Queue.EntryIdAt(0), network);
    Check(peer.Prepares == 0, "restoring a WebDAV selection does not open its stream before Play");
    await coordinator.ResumeCurrentAsync();
    await WaitAsync(() => state.IsPlaying);
    Check(peer.LastPreparePositionMs == 0, "first explicit Play starts the restored WebDAV track at its beginning");
    Check(confirmedStarts == 1, "first real WebDAV playback confirms one Last.fm occurrence");
    Check((await peer.ReadAsync(0, 1023)).AsSpan().SequenceEqual(origin.Bytes.AsSpan(0, 1024)), "real streaming session supplies origin bytes");
    await origin.DisposeAsync();
    try { await peer.ReadAsync(2 * 1024 * 1024, 2 * 1024 * 1024 + 1023); }
    catch (HttpRequestException) { }
    await WaitAsync(() => state.CurrentPlayingMusic == local);
    Check(library.IsSourceOffline(10) && network.IsRemoteOffline && network2.IsRemoteOffline && sourceNotifications == 1,
        "origin disconnect publishes source and song state through production library");
    Check(player.Played.SequenceEqual([local]) && peer.Prepares == 1 && failures == 1,
        "source read failure advances once to local while decoder still reports Playing");
    int connectsAfterFailure = library.Connects;
    await coordinator.PlayAtAsync(0);
    Check(library.Connects == connectsAfterFailure && state.CurrentPlayingMusic == local,
        "next click within failure deadline does not reconnect the offline source");

    // Seed a complete exact-version cache, with all credential access deliberately rejected.
    cache.Configure(true, directory, 32L * 1024 * 1024);
    await using (var writer = cache.Acquire(network.Path, library.Entry)!)
    {
        for (int offset = 0; offset < origin.Bytes.Length; offset += 65536)
        {
            int count = Math.Min(65536, origin.Bytes.Length - offset);
            Check(writer.TryWrite(offset, origin.Bytes.AsSpan(offset, count)), "cache fixture write");
            while (!writer.Contains(offset, count)) await Task.Delay(1);
        }
    }
    library.RejectCredentials = true;
    await coordinator.PlayAtAsync(0);
    await WaitAsync(() => state.IsPlaying);
    Check(network.IsRemoteCached && network.IsPlayable && library.Connects == connectsAfterFailure,
        "offline cache selection bypasses real availability probe and credential lookup");
    Check((await peer.ReadAsync(0, origin.Bytes.Length - 1)).AsSpan().SequenceEqual(origin.Bytes),
        "real IPC session plays complete cached bytes with origin shut down");
    library.MissingAtOrigin = network.Id;
    Check(await library.CanPlayAsync(network, true, default) && library.Connects == connectsAfterFailure,
        "confirmed missing origin is still playable from the complete file cache");
    library.MissingAtOrigin = 0;
    cache.Clear();
    Check((await peer.ReadAsync(0, 1023)).Length == 1024, "clearing cache preserves current playback lease");
    await coordinator.PlayAsync(local);
    Check(!cache.HasCompleteFile(network.Path, library.Entry), "old cache lease is released after switching local");
    await coordinator.PlayAtAsync(0);
    Check(!network.IsRemoteCached && state.CurrentPlayingMusic == local && library.Connects == connectsAfterFailure,
        "stale cache icon is rechecked and cleared without probing during cooldown");

    // A decoder failure is recoverable but does not prove a source outage.
    var secondOrigin = new Fixture();
    library.Root = secondOrigin.Root;
    library.RejectCredentials = false;
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying);
    Check(!library.IsSourceOffline(10), "explicit retry bypasses cooldown and restores source status");
    Check(peer.LastPreparePositionMs == 0, "direct WebDAV selection starts at the beginning");
    library.MissingTrack = 99;
    await coordinator.PlayAsync(new Music(99, 10));
    Check(state.CurrentPlayingMusic == network, "failed pending selection preserves current streaming session");
    peer.FailDecoder();
    await WaitAsync(() => state.CurrentPlayingMusic == network2 && peer.Prepares == 4 && state.IsPlaying && state.State.Playback.PendingSelection is null);
    peer.FailDecoder();
    await WaitAsync(() => state.CurrentPlayingMusic == local);
    Check(true, "failed pending selection leaves current session monitoring and recovery alive");
    Check(!library.IsSourceOffline(10) && failures == 3, "decoder failures skip tracks without marking healthy source offline");
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying);
    await remote.SetIntentAsync(false);
    peer.FailDecoder();
    await WaitAsync(() => failures == 4);
    Check(state.CurrentPlayingMusic == network && !remote.WantsPlay, "failure while paused does not auto-advance or resume playback");
    await remote.StopAsync();
    cache.Clear();
    cache.Configure(false, directory, 32L * 1024 * 1024);
    peer.SetPosition(12000);
    await coordinator.PlayAsync(network);
    await WaitAsync(() => remote.GetProgress()?.CurrentMs == 12000);
    await remote.SetIntentAsync(false);
    await secondOrigin.DisposeAsync();
    try { await peer.ReadAsync(2 * 1024 * 1024, 2 * 1024 * 1024 + 1023); }
    catch (HttpRequestException) { }
    await WaitAsync(() => failures == 5);
    Check(library.IsSourceOffline(10) && !state.IsPlaying, "paused stream failure marks the WebDAV source offline");
    await remote.StopAsync(preserveFailedProgress: true);
    Check(remote.GetProgress()?.CurrentMs == 12000, "stopping an interrupted source keeps its progress snapshot available to the UI");
    await using var recoveredOrigin = new Fixture();
    library.Root = recoveredOrigin.Root;
    long presentedPosition = -1;
    coordinator.TrackStarted += (_, positionMs, _) => presentedPosition = positionMs;
    Task resume = coordinator.ResumeCurrentAsync();
    Check(remote.GetProgress()?.CurrentMs == 12000, "resume request never exposes a zero progress snapshot");
    await resume;
    Check(state.State.Queue.RequestedVersion(state.State.Queue.CurrentEntryId) == 0,
        "resuming an automatic song uses the current file without pinning its future queue occurrence");
    Check(presentedPosition == 12000 && peer.LastPreparePositionMs == 12000, "play after interrupted WebDAV session presents and prepares at the last rendered position");
    await WaitAsync(() => state.IsPlaying && !library.IsSourceOffline(10));
    await coordinator.PlayAsync(network);
    Check(presentedPosition == 0 && peer.LastPreparePositionMs == 0, "explicitly selecting the same song still starts from its beginning");
    await WaitAsync(() => remote.GetProgress()?.CurrentMs == 12000);
    await remote.SetIntentAsync(false);
    peer.SetPosition(0);
    peer.FailDecoder();
    await WaitAsync(() => failures == 6);
    await coordinator.ResumeCurrentAsync();
    Check(peer.LastPreparePositionMs == 12000, "failed decoder reply cannot erase the last rendered position");
    await remote.StopAsync();
    Check(remote.GetProgress() is null, "explicit stop releases the held remote progress snapshot");
    peer.SetPosition(0);
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying && remote.GetProgress() is { CurrentMs: 0, PlaybackId: > 0 });
    long zeroOccurrence = remote.GetProgress()!.Value.PlaybackId;
    await remote.SetIntentAsync(false);
    await WaitAsync(() => !state.IsPlaying);
    peer.FailDecoder();
    await WaitAsync(() => failures == 7);
    await coordinator.ResumeCurrentAsync();
    await WaitAsync(() => state.IsPlaying && remote.GetProgress() is { CurrentMs: 0, PlaybackId: > 0 });
    Check(remote.GetProgress()!.Value.PlaybackId == zeroOccurrence, "zero-position remote stream recreation preserves playback occurrence");
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying && remote.GetProgress() is { CurrentMs: 0, PlaybackId: > 0 });
    Check(remote.GetProgress()!.Value.PlaybackId != zeroOccurrence, "explicit replay receives a different playback occurrence");
    await remote.StopAsync();
    library.SourceKind = RemoteSourceKind.Jellyfin;
    library.Extension = "flac";
    library.Entry = library.Entry with { Href = "/dav/opaque-track-id", Length = -1, ETag = "" };
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying && state.State.Playback.CanSeekRemote);
    Check(peer.LastSource is { CanSeek: true, FileExtension: ".flac" } && peer.LastSource.ContentLength == recoveredOrigin.Bytes.Length,
        "catalog stream uses probed size and metadata extension across IPC");
    var segment = await peer.RequestAsync(1024, 2047);
    Check(segment.Status == 206 && segment.Bytes.AsSpan().SequenceEqual(recoveredOrigin.Bytes.AsSpan(1024, 1024)),
        "catalog stream serves the requested range through the real loopback bridge");

    library.SourceKind = RemoteSourceKind.Navidrome;
    library.Entry = library.Entry with { Href = "/dav/no-range" };
    await coordinator.PlayAsync(network2);
    await WaitAsync(() => state.IsPlaying);
    Check(peer.LastSource is { CanSeek: false } && !state.State.Playback.CanSeekRemote,
        "sequential catalog input disables seeking even when length is known");
    var sequential = await peer.RequestAsync(0, 0);
    Check(sequential.Status == 200 && sequential.Bytes.AsSpan().SequenceEqual(recoveredOrigin.Bytes),
        "initial FFmpeg range on a sequential source returns a full response");
    Check((await peer.RequestAsync(1, 2)).Status == 416, "sequential bridge rejects a nonzero range");

    var blockedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    library.BlockAudioOpening = blockedRead;
    var reading = peer.RequestAsync(0, 0);
    await blockedRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var stopReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var acknowledgeStop = new ManualResetEventSlim())
    {
        peer.StopBarrier = () =>
        {
            stopReceived.TrySetResult();
            if (!acknowledgeStop.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("test did not release Stop acknowledgement");
        };
        Task stopping = remote.StopAsync();
        try
        {
            await stopReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await reading.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("expected the interrupted bridge read to fail");
            }
            catch (HttpRequestException) { }
            Check(!stopping.IsCompleted, "Stop closes the sequential bridge even while the native acknowledgement is pending");
        }
        finally
        {
            acknowledgeStop.Set();
            await stopping;
            peer.StopBarrier = null;
        }
    }

    int preparesBeforeStop = peer.Prepares;
    var blockedProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    library.BlockAudioOpening = blockedProbe;
    Task opening = coordinator.PlayAsync(network2);
    await blockedProbe.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await remote.StopSourceAsync(11);
    Check(!opening.IsCompleted && remote.IsActive, "disabling another source preserves the in-flight selection");
    await remote.StopSourceAsync(network2.SourceId).WaitAsync(TimeSpan.FromSeconds(5));
    await opening;
    Check(peer.Prepares == preparesBeforeStop && remote.GetProgress() is null,
        "stopping during origin range probing cancels preparation before opening a decoder");

    // Both the occupied candidate and a queued waiter must leave when the service shuts down.
    var stalledCandidate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    library.BlockAudioOpening = stalledCandidate;
    var activeOpening = remote.OpenTransitionCandidateAsync(network, default);
    await stalledCandidate.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var queuedOpening = remote.OpenTransitionCandidateAsync(network2, default);
    await remote.StopForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
    await CheckCancelledAsync(activeOpening);
    await CheckCancelledAsync(queuedOpening);
    await CheckCancelledAsync(remote.OpenTransitionCandidateAsync(network2, default));
    Check(true, "shutdown cancels the active and queued opens and rejects new candidates");

    library.BlockAudioOpening = null;
    var orphan = new RemotePlaybackService(library, cache, state, statistics, NullLogger<RemotePlaybackService>.Instance);
    var openedCandidate = await orphan.OpenTransitionCandidateAsync(network, default);
    await orphan.StopForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
    await orphan.ReleaseTransitionCandidateAsync(openedCandidate);
    using var loopback = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    try
    {
        using var response = await loopback.GetAsync(openedCandidate.Source.Location);
        throw new InvalidOperationException("shutdown left the candidate bridge accepting requests");
    }
    catch (HttpRequestException) { }
    Check(true, "shutdown closes a prepared candidate and shares concurrent retirement");
    cache.Clear();
    Console.WriteLine("PASS: remote recovery integration completed");
}

static async Task CheckCancelledAsync(Task task)
{
    try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (OperationCanceledException) { return; }
    throw new InvalidOperationException("expected remote candidate opening to be cancelled");
}

static async Task WaitAsync(Func<bool> condition)
{
    long deadline = Environment.TickCount64 + 5000;
    while (!condition())
    {
        if (Environment.TickCount64 > deadline) throw new TimeoutException("remote regression condition");
        await Task.Delay(5);
    }
}
static void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
    if (message != "cache fixture write") Console.WriteLine("PASS: " + message);
}

sealed class UiContext : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));
    public void Run(Task task)
    {
        long deadline = Environment.TickCount64 + 90000;
        while (!task.IsCompleted)
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("remote regression stalled");
            if (_queue.TryTake(out var item, 50)) item.Callback(item.State);
        }
    }
    public void Dispose() => _queue.Dispose();
}

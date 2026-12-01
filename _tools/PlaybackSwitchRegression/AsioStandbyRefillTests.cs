using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioPlayer.Interop;
using AudioPlayer.Playback;
using BassPlayerIpc.Shared;

internal static unsafe partial class Program
{
    private static void CheckAsioStandbyRefill() => WithAsioOutput((output, engine) =>
    {
        const int rate = 48000, channels = 2, block = 480;
        const int standbyFrames = 16800, capacity = rate * 2, overlapFrames = 4800;
        var controlLock = new object();
        Set(engine, "_streamLock", controlLock);
        using var first = TransitionSession(engine, rate, rate * 2, .25, .25);
        using var next = Source(engine, RenderKind.Pcm, rate);
        var ring = new PcmRing(channels, capacity, block, -1, block, nativeStorage: true, standbyFrames: standbyFrames);
        Set(next, "_pcmRing", ring);
        Set(next, "_standbyBuffer", true);
        Set(next, "<StandbyOverlapFrames>k__BackingField", overlapFrames);
        Set(next, "_activeInitialBufferFrames", block);
        Set(next, "_activeResumeBufferFrames", block);
        next.ConfigureStandbyDsp(first);
        var source = new GaplessSource(first);
        Set(engine, "_session", first);
        Set(engine, "_gaplessSource", source);
        Set(output, "_source", source);
        Set(output, "_bufferSize", block);
        Set(output, "_outputChannelCount", 1);
        Set(output, "_pcmScratch", new double[block * channels]);
        Set(output, "_postOutput", false);

        // Driver registration uses the real unmanaged callbacks. The fixture supplies one native float channel.
        float* device = (float*)NativeMemory.AllocZeroed(block, sizeof(float));
        Set(output, "_bufferInfos", new AsioBufferInfo[] { new() { Buffer0 = (nint)device } });
        Set(output, "_channelInfos", new AsioChannelInfo[] { new() { Type = AsioConstants.AsioStFloat32Lsb } });
        var callback = (delegate* unmanaged[Stdcall]<int, int, void>)_asioCallbacks.BufferSwitch;
        // The device is already running by the time a standby track can enter the mix.
        for (int i = 0; i < 10; i++) callback(0, 0);
        var input = StereoFrames(rate * 2, .375, .375);
        Require(source.Queue(next, 17, TrackTransitionStyle.Crossfade, 100, transitionNow: true), "standby queue rejected");
        var producer = Task.Run(() => ring.Push(input, input.Length / channels, static () => false));
        using var holderReady = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (controlLock)
            {
                holderReady.Set();
                release.Wait(5000);
            }
        });
        try
        {
            Require(holderReady.Wait(2000)
                && SpinWait.SpinUntil(() => ring.ReadyFrames == standbyFrames, 2000), "fixture did not fill the native prefix");
            long firstBytes = 0, overlapBytes = 0, promoteBytes = 0, steadyBytes = 0;
            long maxTicks = 0;
            int overlapBlocks = overlapFrames / block;
            int blocks = standbyFrames / block + 30;
            for (int i = 0; i < blocks; i++)
            {
                if (i >= overlapBlocks && !SpinWait.SpinUntil(() => ring.ReadyFrames >= block, 1000))
                    throw new InvalidOperationException($"ASIO stalled at {i * block * 1000 / rate} ms before control adoption");
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                callback(0, 0);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (i == 0) firstBytes = allocated;
                else if (i < overlapBlocks - 1) overlapBytes += allocated;
                else if (i == overlapBlocks - 1) promoteBytes = allocated;
                else steadyBytes += allocated;
                maxTicks = Math.Max(maxTicks, elapsed);
                Require(device[0] is >= .25f and <= .375f && device[block - 1] is >= .25f and <= .375f,
                    "ASIO callback produced silence or an invalid sample during handoff");
            }
            Require(!output.IsFailed && source.Current == next && source.CompletedToken == 17 && ring.CapacityFrames == standbyFrames,
                "ASIO did not finish the handoff in the bounded prefix");
            Require(!holder.IsCompleted, "ASIO callback did not finish while the control lock was held");
            Require(firstBytes == 0 && overlapBytes == 0 && promoteBytes == 0 && steadyBytes == 0,
                $"render allocated managed bytes ({firstBytes} first / {overlapBytes} overlap / {promoteBytes} promote / {steadyBytes} steady)");
            Console.WriteLine($"ASIO native callback {blocks} x {block} frames, first/overlap/promote/steady managed bytes "
                + $"{firstBytes}/{overlapBytes}/{promoteBytes}/{steadyBytes}, max {maxTicks * 1e6 / Stopwatch.Frequency:F1} us");
            release.Set();
            holder.GetAwaiter().GetResult();
            engine.SynchronizeGapless();
            Require(ring.CapacityFrames == capacity, "control adoption did not restore normal capacity");
        }
        finally
        {
            release.Set();
            holder.GetAwaiter().GetResult();
            ring.Dispose();
            producer.GetAwaiter().GetResult();
            NativeMemory.Free(device);
        }
    }, initializeStreaming: false);
}

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.UI.Xaml.Media.Imaging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer;

public sealed partial class App
{
    private async Task CheckQueueCacheDuringStalledReadsAsync(byte[] png)
    {
        string localFile = Path.Combine(AppSettings.MusicCoverCache, "local-audio.fixture");
        Directory.CreateDirectory(AppSettings.MusicCoverCache);
        File.WriteAllBytes(localFile, [1]);
        var localDisk = new Music
        {
            Id = 9100,
            Path = localFile,
            ImageHash = "local-disk-stall-fixture",
            CoverAudioWriteTicks = File.GetLastWriteTimeUtc(localFile).Ticks
        };
        var remoteDisk = QueuedCover(9101, "remote-disk-stall-fixture");
        var remoteWarm = QueuedCover(9102, "remote-warm-stall-fixture");
        ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData(png, request));
        foreach (var cover in new[] { localDisk, remoteDisk, remoteWarm })
            Check(await CoverLoadQueue.EnqueueAsync(cover, default) is WriteableBitmap, $"primed {cover.ImageHash}");
        CoverLoadQueue.ClearMemoryCache();
        Check(await CoverLoadQueue.EnqueueAsync(remoteWarm, default) is WriteableBitmap, "primed the warm pixel entry");

        var started = Signal();
        var release = Signal();
        var reads = new ConcurrentQueue<int>();
        int blockedReads = 0;
        ToolUtils.TestRead = async (request, _) =>
        {
            reads.Enqueue(request.Id);
            if (request.Id is >= 9200 and < 9205)
            {
                if (Interlocked.Increment(ref blockedReads) == 5) started.TrySetResult();
                await release.Task;
            }
            return new CoverData(png, request);
        };

        using var abandoned = new CancellationTokenSource();
        var blocking = Enumerable.Range(9200, 4).Select(id =>
            CoverLoadQueue.EnqueueAsync(new Music { Id = id, Path = localFile }, abandoned.Token))
            .Append(CoverLoadQueue.EnqueueAsync(QueuedCover(9204), abandoned.Token)).ToArray();
        Task[] queued = [];
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            queued = Enumerable.Range(9300, 70).SelectMany(id => new[]
            {
                CoverLoadQueue.EnqueueAsync(new Music { Id = id, Path = localFile }, abandoned.Token),
                CoverLoadQueue.EnqueueAsync(QueuedCover(id + 100), abandoned.Token)
            }).ToArray();

            var elapsed = Stopwatch.StartNew();
            var cacheHits = new[] { localDisk, remoteDisk, remoteWarm }.Select(async cover =>
            {
                var image = await CoverLoadQueue.EnqueueAsync(cover, default);
                return (Name: cover.ImageHash, Image: image, Milliseconds: elapsed.Elapsed.TotalMilliseconds);
            }).ToArray();
            var allHits = Task.WhenAll(cacheHits);
            bool completedBeforeRelease = await Task.WhenAny(allHits, Task.Delay(TimeSpan.FromSeconds(2))) == allHits;
            int beforeRelease = cacheHits.Count(task => task.IsCompletedSuccessfully);
            abandoned.Cancel();
            release.TrySetResult();
            var hits = await allHits.WaitAsync(TimeSpan.FromSeconds(5));
            _checks.Add($"CACHE DURING STALL: {beforeRelease}/3 hits before release; " +
                string.Join(", ", hits.Select(hit => $"{hit.Name} {hit.Milliseconds:F1} ms")) +
                $"; origin starts {reads.Count}, cache hits re-read from origin {reads.Count(id => id is >= 9100 and <= 9102)}");
            Check(completedBeforeRelease && hits.All(hit => hit.Image is WriteableBitmap bitmap && ReadGreen(bitmap) == 128),
                "local and remote disk thumbnails plus warm remote pixels complete while both origin lanes are full");
            Check(!reads.Any(id => id is >= 9100 and <= 9102),
                "cache hits never invoke the encoded reader under saturated origin load");
            Check(reads.Count == 5, "canceling saturated producers prevents every abandoned queued read");
        }
        finally
        {
            abandoned.Cancel();
            release.TrySetResult();
            await Task.WhenAll(blocking.Cast<Task>().Concat(queued).Select(Canceled));
        }
    }

    private async Task CheckQueueForegroundAsync(byte[] png)
    {
        var blocked = Signal();
        var release = Signal();
        var reads = new ConcurrentQueue<int>();
        ToolUtils.TestRead = async (request, _) =>
        {
            reads.Enqueue(request.Id);
            if (request.Id == 9500)
            {
                blocked.TrySetResult();
                await release.Task;
            }
            return new CoverData(png, request);
        };

        using var previousTab = new CancellationTokenSource();
        var inFlight = CoverLoadQueue.EnqueueAsync(QueuedCover(9500), previousTab.Token);
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var unrelated = Enumerable.Range(9510, 2).Select(id => CoverLoadQueue.EnqueueAsync(QueuedCover(id), default)).ToArray();
            var shared = QueuedCover(9600);
            var oldPage = Enumerable.Range(9601, 69).Select(id => CoverLoadQueue.EnqueueAsync(QueuedCover(id), previousTab.Token))
                .Prepend(CoverLoadQueue.EnqueueAsync(shared, previousTab.Token)).ToArray();

            previousTab.Cancel();
            var elapsed = Stopwatch.StartNew();
            var foreground = Enumerable.Range(9700, 11).Select(id => QueuedCover(id)).Prepend(shared)
                .Select(cover => CoverLoadQueue.EnqueueVisibleAsync(CoverRequest.Capture(cover), MainWindow.DispatcherQueue,
                    default, 150, prioritize: false, readColor: false, foreground: true)).ToArray();
            var priority = CoverLoadQueue.EnqueueAsync(QueuedCover(9800), default, prioritize: true);
            release.TrySetResult();
            await Task.WhenAll(foreground.Cast<Task>().Concat(unrelated).Append(priority)).WaitAsync(TimeSpan.FromSeconds(5));

            int[] starts = reads.ToArray();
            int firstRow = Array.IndexOf(starts, shared.Id);
            int unrelatedRow = Array.IndexOf(starts, 9510);
            _checks.Add($"FOREGROUND AFTER CANCEL: origin order {string.Join(",", starts)}; completed {elapsed.Elapsed.TotalMilliseconds:F1} ms");
            Check(foreground.All(task => task.Result.Source is WriteableBitmap) &&
                await priority is WriteableBitmap && starts.Count(id => id == shared.Id) == 1 &&
                firstRow > 1 && starts[1] == 9800 && unrelatedRow > firstRow && unrelatedRow <= 5,
                "new foreground rows advance after a detail cover and make progress with older ordinary work");
            Check(starts.Length == 16 && !starts.Any(id => id is >= 9601 and <= 9669) &&
                (await Task.WhenAll(oldPage.Select(Canceled))).All(canceled => canceled) && await Canceled(inFlight),
                "old tab work and backpressure are canceled while its shared artwork can rejoin immediately");
        }
        finally
        {
            previousTab.Cancel();
            release.TrySetResult();
        }
    }

    private async Task CheckLegacyThumbnailAsync()
    {
        const int cachedSize = 200;
        var png = await MakeArtwork(320, 320, 64);
        var music = QueuedCover(9900, "legacy-thumbnail-fixture");
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(new CoverData(png, request));
        };
        var original = await CoverLoadQueue.EnqueueArtworkAsync(music, default, cachedSize);
        string current = CoverLoadQueue.GetThumbCachePath(music.ImageHash, cachedSize);
        string old = Path.Combine(AppSettings.MusicCoverCache, "Cache", Path.GetFileName(current));
        File.Move(current, old);
        CoverLoadQueue.ClearMemoryCache();

        var legacy = await CoverLoadQueue.EnqueueArtworkAsync(music, default, cachedSize);
        Check(original.Source is WriteableBitmap { PixelWidth: cachedSize } &&
            legacy.Source is WriteableBitmap { PixelWidth: cachedSize } && reads == 1 &&
            File.Exists(old) && !File.Exists(current),
            "legacy exact-size thumbnails display without rereading the original or rewriting the cache");
        var larger = await CoverLoadQueue.EnqueueArtworkAsync(music, default, 240);
        Check(larger.Source is WriteableBitmap { PixelWidth: 240 } && reads == 2,
            "a larger cover gets the requested source resolution");
    }

    private async Task CheckTransientQueueFailureAsync(byte[] png)
    {
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            if (Interlocked.Increment(ref reads) == 1) throw new IOException("fixture source temporarily unavailable");
            return Task.FromResult<CoverData?>(new CoverData(request.Id == 9950 ? png : [], request));
        };
        var music = QueuedCover(9950);
        var failure = await CoverLoadQueue.EnqueueArtworkAsync(music, default, 150);
        var retry = await CoverLoadQueue.EnqueueArtworkAsync(music, default, 150);
        var missing = await CoverLoadQueue.EnqueueArtworkAsync(QueuedCover(9951), default, 150);
        Check(failure.Version is null && retry.Source is WriteableBitmap &&
            missing is { Version: not null, Source: null } && reads == 3,
            "transient source failures can be retried and differ from successful empty artwork");
    }
}

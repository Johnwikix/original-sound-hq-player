using AnimatedWin2dControls.Impressionist;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.UI.Xaml.Media.Imaging;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer;

public sealed partial class App
{
    private async Task CheckOversizedLegacyThumbnailAsync()
    {
        var list = QueuedCover(4870, "legacy-large-list");
        var report = QueuedCover(4871, "legacy-large-report");
        string cache = Path.Combine(AppSettings.MusicCoverCache, "Cache");
        string listLegacy = Path.Combine(cache, "Thumbnails", list.ImageHash + "_1536.bmp");
        string reportLegacy = Path.Combine(cache, report.ImageHash + "_1536.bmp");
        string listCurrent = CoverLoadQueue.GetThumbCachePath(list.ImageHash, 1280);
        string reportCurrent = CoverLoadQueue.GetThumbCachePath(report.ImageHash, 1280);
        await SeedAsync(listLegacy, 1536, 384);
        await SeedAsync(reportLegacy, 384, 1536);
        var previousReader = ToolUtils.TestRead;
        ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData([], request));
        try
        {
            var art = await CoverLoadQueue.EnqueueArtworkAsync(list, default, 1280);
            Check(art is { Source: WriteableBitmap bitmap, PixelWidth: 1280, PixelHeight: 320 } &&
                ReadGreen(bitmap) == 96 && ReadAlpha(bitmap, 0) == 128,
                "list artwork scales the only legacy 1536 thumbnail to 1280 without losing aspect or alpha");
            var listPixels = await CoverThumbnail.TryReadAsync(listCurrent, 1280, default);
            Check(listPixels is { Width: 1280, Height: 320 }, "list artwork publishes a readable 1280 thumbnail");

            using var poster = await ListeningReportImages.DecodeCoverAsync(report.ImageHash, default);
            Check(poster is { PixelWidth: 64, PixelHeight: 256 },
                "listening report renders the only legacy 1536 thumbnail within its poster cover size");
            var posterPixels = await CoverThumbnail.TryReadAsync(reportCurrent, 1280, default);
            Check(posterPixels is { Width: 320, Height: 1280 }, "listening report also publishes a readable 1280 thumbnail");
        }
        finally { ToolUtils.TestRead = previousReader; }

        static Task SeedAsync(string path, int width, int height)
        {
            byte[] pixels = new byte[width * height * 4];
            for (int offset = 0; offset < pixels.Length; offset += 4)
            {
                pixels[offset + 1] = 96;
                pixels[offset + 3] = 128;
            }
            return CoverThumbnail.WriteAsync(path, new(width, height, pixels),
                static (temporary, destination) => File.Move(temporary, destination, overwrite: true), default);
        }
    }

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

        int previousSize = CoverLoadQueue.CoverSize;
        CoverLoadQueue.CoverSize = cachedSize;
        try
        {
            ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData([], request));
            CoverLoadQueue.ClearMemoryCache();
            using var report = await ListeningReportImages.DecodeCoverAsync(music.ImageHash, default);
            Check(report is { PixelWidth: cachedSize, PixelHeight: cachedSize },
                "a listening report reuses the configured-size legacy thumbnail when no original is cached");
            var grid = await CoverLoadQueue.EnqueueArtworkAsync(music, default, 240);
            Check(grid.IsFallback && grid.Version?.ImageHash == music.ImageHash &&
                grid.Source is WriteableBitmap { PixelWidth: cachedSize } offline && legacy.Source is WriteableBitmap legacyBitmap &&
                ReadGreen(offline) == ReadGreen(legacyBitmap) && ReadAlpha(offline, 0) == ReadAlpha(legacyBitmap, 0) &&
                !File.Exists(CoverLoadQueue.GetThumbCachePath(music.ImageHash, 240)),
                "an offline 240-pixel tile can show its 200-pixel legacy thumbnail without publishing an upscaled cache file");

            CoverLoadQueue.CoverSize = 240;
            CoverLoadQueue.ClearMemoryCache();
            using var resizedReport = await ListeningReportImages.DecodeCoverAsync(music.ImageHash, default);
            var resizedGrid = await CoverLoadQueue.EnqueueArtworkAsync(music, default, CoverLoadQueue.CoverSize);
            Check(resizedReport is { PixelWidth: cachedSize } && resizedGrid is
                { Source: WriteableBitmap { PixelWidth: cachedSize }, IsFallback: true } &&
                !File.Exists(CoverLoadQueue.GetThumbCachePath(music.ImageHash, 240)),
                "increasing the configured size preserves valid legacy artwork in tiles and the listening report");

            // The common 200-pixel fallback also works after the prior selection is no longer in memory.
            CoverLoadQueue.CoverSize = 224;
            CoverLoadQueue.CoverSize = 240;
            CoverLoadQueue.ClearMemoryCache();
            Check(CoverLoadQueue.GetThumbnailFallbackSizes(240).SequenceEqual([300, 400, 224, 200, 150, 100]),
                "cold fallback considers larger and smaller historical sizes in resolution order");
            var oldSize = await CoverLoadQueue.EnqueueArtworkAsync(music, default, CoverLoadQueue.CoverSize);
            Check(oldSize is { Source: WriteableBitmap { PixelWidth: cachedSize }, IsFallback: true },
                "the previous 200-pixel preference need not be retained in memory to reuse its thumbnail");
        }
        finally { CoverLoadQueue.CoverSize = previousSize; }

        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(new CoverData(png, request));
        };
        var larger = await CoverLoadQueue.EnqueueArtworkAsync(music, default, 240);
        Check(!larger.IsFallback && larger.Source is WriteableBitmap { PixelWidth: 240 } && reads == 2,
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

    private async Task CheckArbitraryLegacyThumbnailAsync()
    {
        const int wanted = 240;
        const int historical = 173;
        const int published = 181;
        var old = QueuedCover(9930, "fixture-arbitrary-legacy");
        var fresh = QueuedCover(9931, "fixture-new-index-publication");
        int oldSize = CoverLoadQueue.CoverSize;
        string oldRoot = AppSettings.MusicCoverCache;
        AppSettings.MusicCoverCache = Path.Combine(oldRoot, "historical-sizes");
        CoverLoadQueue.CoverSize = wanted;
        try
        {
            string current = CoverLoadQueue.GetThumbCachePath(old.ImageHash, historical);
            string legacy = Path.Combine(AppSettings.MusicCoverCache, "Cache", Path.GetFileName(current));
            await SeedThumbnailAsync(legacy, historical);
            ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData([], request));
            var first = CoverLoadQueue.EnqueueArtworkAsync(old, default, wanted);
            var second = CoverLoadQueue.EnqueueArtworkAsync(old, default, wanted);
            var report = ListeningReportImages.DecodeCoverAsync(old.ImageHash, default);
            using (var preview = await report)
            {
                Check(preview is { PixelWidth: historical } && (await Task.WhenAll(first, second)).All(result => result is
                    { Source: WriteableBitmap { PixelWidth: historical }, IsFallback: true }),
                    "concurrent tiles and the report restore an arbitrary historical 173-pixel legacy file for a 240-pixel preference");
            }

            byte[] png = await MakeArtwork(260, 260, 128);
            ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData(png, request));
            var created = await CoverLoadQueue.EnqueueArtworkAsync(fresh, default, published);
            Check(created.Source is WriteableBitmap { PixelWidth: published }, "new indexed-size fixture is published by the real queue");
            CoverLoadQueue.ClearMemoryCache();
            ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData([], request));
            var next = await CoverLoadQueue.EnqueueArtworkAsync(fresh, default, wanted);
            Check(next is { Source: WriteableBitmap { PixelWidth: published }, IsFallback: true },
                "a thumbnail published after the initial disk inspection becomes an available fallback");

            using (PlaybackCoverCache.BeginClear())
            {
                CoverLoadQueue.ClearMemoryCache();
                File.Delete(legacy);
            }
            const int replaced = 175;
            await SeedThumbnailAsync(CoverLoadQueue.GetThumbCachePath(old.ImageHash, replaced), replaced);
            var afterClear = await CoverLoadQueue.EnqueueArtworkAsync(old, default, wanted);
            Check(afterClear is { Source: WriteableBitmap { PixelWidth: replaced }, IsFallback: true },
                "a cache clear invalidates the old size index and reads current files in the new generation");
        }
        finally
        {
            AppSettings.MusicCoverCache = oldRoot;
            CoverLoadQueue.CoverSize = oldSize;
        }

        static Task SeedThumbnailAsync(string path, int size)
        {
            var pixels = new byte[size * size * 4];
            Array.Fill(pixels, (byte)255);
            return CoverThumbnail.WriteAsync(path, new(size, size, pixels),
                static (temporary, destination) => File.Move(temporary, destination), default);
        }
    }
}

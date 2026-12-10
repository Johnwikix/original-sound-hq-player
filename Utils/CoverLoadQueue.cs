using AnimatedWin2dControls.Impressionist;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.UI;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Utils;

internal static class CoverLoadQueue
{
    private const int OrdinaryCapacity = 64;
    private const int ForegroundReserve = 8;
    private const int PriorityReserve = 8;
    private const int PriorityBurst = 4;
    private const int ThumbnailWorkers = 2;
    private const int LocalWorkers = 4;
    private const int PixelCacheBudget = 8 * 1024 * 1024;
    private const int MaxCachedCoverBytes = 512 * 1024;
    private const int MaxCachedCovers = 512;
    private const int DefaultCoverSize = 150;
    private static readonly int[] CommonThumbnailSizes = [100, DefaultCoverSize, 200, 300, 400];
    private static readonly ILogger _logger = App.GetLogger<LogCategory>();
    private sealed class LogCategory;

    private static readonly Lock Gate = new();
    private static readonly Lane Thumbnails = new(TryReadThumbnailAsync);
    private static readonly Lane Local = new(LoadAndDecodeAsync);
    private static readonly Lane Remote = new(LoadAndDecodeAsync);
    private static readonly Dictionary<PixelKey, LinkedListNode<CacheEntry>> PixelCache = [];
    private static readonly LinkedList<CacheEntry> Recency = [];
    private static readonly ThumbnailSizeIndex HistoricalSizes = new();
    private static Task? _workers;
    private static bool _stopped;
    private static int _cachedBytes;
    private static long _cacheEpoch;
    private static string? _cacheRoot;
    private static int _coverSize = DefaultCoverSize;
    private static int _previousCoverSize = DefaultCoverSize;

    public static int CoverSize
    {
        get => Volatile.Read(ref _coverSize);
        set
        {
            int previousSize = Interlocked.Exchange(ref _coverSize, value);
            if (previousSize != value)
            {
                Volatile.Write(ref _previousCoverSize, previousSize);
                CoverSizeChanged?.Invoke();
            }
        }
    }

    internal static event Action? CoverSizeChanged;

    private readonly record struct RequestKey(CoverRequest Version, int Size, long Epoch);
    private readonly record struct PixelKey(string Hash, int Size);
    private readonly record struct CacheEntry(PixelKey Key, CoverThumbnail.Pixels Pixels);
    private readonly record struct DecodedCover(CoverRequest Version, CoverThumbnail.Pixels? Pixels);

    private enum WorkPriority { Ordinary, Foreground, Priority }

    private sealed class WorkList(int capacity)
    {
        internal readonly LinkedList<Pending> Requests = [];
        internal readonly int Capacity = capacity;
        internal int Admissions;
    }

    private sealed class Lane(Func<Pending, CancellationToken, Task<DecodedCover?>> load)
    {
        private readonly WorkList _ordinary = new(OrdinaryCapacity);
        private readonly WorkList _foreground = new(ForegroundReserve);
        private readonly WorkList _priority = new(PriorityReserve);
        private int _consecutivePreferred;
        private int _consecutivePriority;

        internal readonly Func<Pending, CancellationToken, Task<DecodedCover?>> Load = load;
        internal readonly Dictionary<RequestKey, Pending> Pending = [];
        internal TaskCompletionSource? WorkAvailable;
        internal TaskCompletionSource? SpaceAvailable;

        internal WorkList ForPriority(WorkPriority priority) => priority switch
        {
            WorkPriority.Priority => _priority,
            WorkPriority.Foreground => _foreground,
            _ => _ordinary
        };

        internal Pending? Take()
        {
            var list = _ordinary;
            if (_ordinary.Requests.Count == 0 || _consecutivePreferred < PriorityBurst)
            {
                if (_priority.Requests.Count > 0 &&
                    (_foreground.Requests.Count == 0 || _consecutivePriority < PriorityBurst)) list = _priority;
                else if (_foreground.Requests.Count > 0) list = _foreground;
            }

            if (list.Requests.First is not { } node) return null;
            _consecutivePreferred = list == _ordinary || _ordinary.Requests.Count == 0
                ? 0 : Math.Min(PriorityBurst, _consecutivePreferred + 1);
            if (list == _priority && _foreground.Requests.Count > 0)
                _consecutivePriority = Math.Min(PriorityBurst, _consecutivePriority + 1);
            else if (list != _ordinary)
                _consecutivePriority = 0;

            list.Requests.RemoveFirst();
            var request = node.Value;
            request.Node = null;
            ReleaseAdmission(request);
            return request;
        }

        internal void ReleaseAdmission(Pending request)
        {
            request.Admission.Admissions--;
            SignalSpace();
        }

        internal void SignalWork()
        {
            WorkAvailable?.TrySetResult();
            WorkAvailable = null;
        }

        internal void SignalSpace()
        {
            SpaceAvailable?.TrySetResult();
            SpaceAvailable = null;
        }

        internal void Stop()
        {
            foreach (var request in Pending.Values) Retire(request);
            Pending.Clear();
            SignalWork();
            SignalSpace();
        }
    }

    private sealed class Pending(Lane lane, RequestKey key, string root, int diskGeneration, WorkPriority priority)
    {
        internal readonly CancellationTokenSource WorkCancellation = new();
        internal readonly TaskCompletionSource<DecodedCover?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Lane Lane = lane;
        internal readonly RequestKey Key = key;
        internal readonly string CacheRoot = root;
        internal readonly int DiskGeneration = diskGeneration;
        internal readonly WorkList Admission = lane.ForPriority(priority);
        internal WorkPriority Priority = priority;
        internal Pending? OriginRequest;
        internal Task? Canceling;
        internal LinkedListNode<Pending>? Node;
        internal int Waiters;
    }

    private sealed class Waiter(Pending request)
    {
        private Pending? _pending = request;

        internal void Release()
        {
            lock (Gate)
            {
                if (_pending is not { } pending) return;
                _pending = null;
                if (--pending.Waiters == 0 && RemovePending(pending)) Retire(pending);
            }
        }
    }

    internal readonly record struct CoverArtwork(ImageSource? Source, Color EdgeColor, CoverRequest? Version,
        bool IsFallback = false, int PixelWidth = 0, int PixelHeight = 0);

    public static async Task<ImageSource?> EnqueueAsync(Music music, CancellationToken token, bool prioritize = false)
    {
        var artwork = await EnqueueVisibleAsync(CoverRequest.Capture(music), App.MainWindow.DispatcherQueue,
            token, CoverSize, prioritize, readColor: false).ConfigureAwait(false);
        return artwork.Source;
    }

    public static Task<CoverArtwork> EnqueueArtworkAsync(Music music, CancellationToken token, int pixelSize) =>
        EnqueueVisibleAsync(CoverRequest.Capture(music), App.MainWindow.DispatcherQueue, token, pixelSize,
            prioritize: false, readColor: true);

    internal static async Task<CoverArtwork> EnqueueVisibleAsync(CoverRequest version, DispatcherQueue dispatcher,
        CancellationToken token, int pixelSize, bool prioritize, bool readColor, bool foreground = false)
    {
        var priority = prioritize ? WorkPriority.Priority : foreground ? WorkPriority.Foreground : WorkPriority.Ordinary;
        int size = NormalizeSize(pixelSize);
        var decoded = await EnqueuePixelsAsync(version, size, priority, token).ConfigureAwait(false);
        bool isFallback = false;
        if (decoded?.Pixels is null && version.IsCurrent() && CanUseThumbnail(version))
        {
            // The requested resolution may be new for this display. An existing thumbnail remains
            // useful when the current original is unavailable, including when the source is offline.
            var commonSizes = GetThumbnailFallbackSizes(size);
            var fallback = await ReadFallbackAsync(commonSizes).ConfigureAwait(false);
            if (fallback is null && version.IsCurrent())
            {
                var historicalSizes = await GetOtherCachedThumbnailSizesAsync(version.ImageHash, size, commonSizes, token)
                    .ConfigureAwait(false);
                fallback = await ReadFallbackAsync(historicalSizes).ConfigureAwait(false);
            }
            if (fallback is not null)
            {
                decoded = fallback;
                isFallback = true;
            }

            async Task<DecodedCover?> ReadFallbackAsync(IReadOnlyList<int> sizes)
            {
                for (int i = 0; i < sizes.Count; i++)
                {
                    var alternative = await EnqueuePixelsAsync(version, sizes[i], priority, token, thumbnailOnly: true)
                        .ConfigureAwait(false);
                    if (alternative is not null) return alternative;
                }
                return null;
            }
        }
        token.ThrowIfCancellationRequested();
        if (decoded is not { } result || !result.Version.IsCurrent()) return default;
        if (result.Pixels is not { } pixels) return new(null, default, result.Version);

        var color = readColor ? ReadEdgeColor(pixels) : default;
        if (dispatcher.HasThreadAccess) return CreateArtwork(result.Version, pixels, color, isFallback, token);
        return await dispatcher.EnqueueAsync(() => CreateArtwork(result.Version, pixels, color, isFallback, token),
            prioritize ? DispatcherQueuePriority.High : DispatcherQueuePriority.Normal)
            .WaitAsync(token).ConfigureAwait(false);
    }

    // A bitmap belongs to the dispatcher and consumer that requested it. Its native backing
    // storage is independent of all other consumers and of the queue's managed pixel cache.
    private static CoverArtwork CreateArtwork(CoverRequest version, CoverThumbnail.Pixels pixels, Color color, bool isFallback,
        CancellationToken token)
    {
        if (token.IsCancellationRequested || Volatile.Read(ref _stopped) || !version.IsCurrent()) return default;
        var bitmap = new WriteableBitmap(pixels.Width, pixels.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(pixels.Bytes);
        bitmap.Invalidate();
        return new(bitmap, color, version, isFallback, pixels.Width, pixels.Height);
    }

    private static async Task<DecodedCover?> EnqueuePixelsAsync(CoverRequest version, int size, WorkPriority priority, CancellationToken token,
        bool thumbnailOnly = false)
    {
        var origin = version.IsRemote ? Remote : Local;
        bool probeCache = CanUseThumbnail(version);
        Pending? probeMiss = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Pending? request = null;
            Waiter? waiter = null;
            CancellationTokenRegistration registration = default;
            Task? space = null;
            lock (Gate)
            {
                if (_stopped || !version.IsCurrent()) return null;
                RefreshCacheRoot();
                var key = new RequestKey(version, size, _cacheEpoch);
                if (probeCache && string.IsNullOrWhiteSpace(_cacheRoot)) probeCache = false;
                if (thumbnailOnly && (!probeCache || PlaybackCoverCache.IsClearing)) return null;
                if (probeCache && !PlaybackCoverCache.IsClearing &&
                    PixelCache.TryGetValue(new(version.ImageHash, size), out var cached) &&
                    version.IsKnownLocalCacheCurrent())
                {
                    Recency.Remove(cached);
                    Recency.AddFirst(cached);
                    return new(version, cached.Value.Pixels);
                }

                var lane = origin;
                // Share one origin attempt with all the waiters of this probe, even if it has
                // completed before a later waiter resumes (for example, an empty result).
                if (probeMiss?.OriginRequest is { } forwarded && forwarded.Key == key && !forwarded.Result.Task.IsCanceled)
                    request = forwarded;
                else if ((thumbnailOnly || !origin.Pending.TryGetValue(key, out request)) && probeCache)
                {
                    lane = Thumbnails;
                    lane.Pending.TryGetValue(key, out request);
                }
                else probeCache = false;

                if (request is not null)
                {
                    if (priority > request.Priority && request.Node is { } node)
                    {
                        request.Priority = priority;
                        node.List!.Remove(node);
                        lane.ForPriority(priority).Requests.AddLast(node);
                    }
                }
                else
                {
                    var admission = lane.ForPriority(priority);
                    if (admission.Admissions < admission.Capacity)
                    {
                        request = new Pending(lane, key, _cacheRoot!, PlaybackCoverCache.Generation, priority);
                        lane.Pending.Add(key, request);
                        request.Node = admission.Requests.AddLast(request);
                        admission.Admissions++;
                        StartWorkers();
                        lane.SignalWork();
                    }
                    else
                    {
                        // Waiting producers have no queue entry or work CTS until a slot opens.
                        space = (lane.SpaceAvailable ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                    }
                }

                if (request is not null)
                {
                    if (probeMiss is not null) probeMiss.OriginRequest = request;
                    request.Waiters++;
                    if (token.CanBeCanceled)
                    {
                        waiter = new Waiter(request);
                        registration = token.UnsafeRegister(static state => ((Waiter)state!).Release(), waiter);
                    }
                }
            }

            if (space is not null)
            {
                await space.WaitAsync(token).ConfigureAwait(false);
                continue;
            }

            DecodedCover? decoded;
            try { decoded = await request!.Result.Task.WaitAsync(token).ConfigureAwait(false); }
            finally
            {
                registration.Dispose();
                waiter?.Release();
            }

            if (decoded is not null || !probeCache || thumbnailOnly) return decoded;
            probeMiss = request;
            probeCache = false;
        }
    }

    private static void StartWorkers()
    {
        if (_workers is not null) return;
        var workers = new Task[ThumbnailWorkers + LocalWorkers + 1];
        for (int i = 0; i < ThumbnailWorkers; i++)
            workers[i] = Task.Run(() => WorkerAsync(Thumbnails));
        for (int i = ThumbnailWorkers; i < workers.Length - 1; i++)
            workers[i] = Task.Run(() => WorkerAsync(Local));
        workers[^1] = Task.Run(() => WorkerAsync(Remote));
        _workers = Task.WhenAll(workers);
    }

    private static bool RemovePending(Pending request)
    {
        var pending = request.Lane.Pending;
        return pending.TryGetValue(request.Key, out var registered) && ReferenceEquals(registered, request) &&
            pending.Remove(request.Key);
    }

    // Gate is held. Retirement removes the instance before a future waiter can join.
    private static void Retire(Pending request)
    {
        if (request.Node is { } node)
        {
            node.List!.Remove(node);
            request.Node = null;
            request.WorkCancellation.Dispose();
            request.Lane.ReleaseAdmission(request);
        }
        else
        {
            request.Canceling = request.WorkCancellation.CancelAsync();
        }
        request.Result.TrySetCanceled();
    }

    private static async Task WorkerAsync(Lane lane)
    {
        while (true)
        {
            Pending? request;
            Task? work = null;
            lock (Gate)
            {
                if (_stopped) return;
                request = lane.Take();
                if (request is null)
                    work = (lane.WorkAvailable ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            if (work is not null)
                await work.ConfigureAwait(false);
            else
                await ProcessAsync(request!).ConfigureAwait(false);
        }
    }

    private static async Task ProcessAsync(Pending request)
    {
        var token = request.WorkCancellation.Token;
        DecodedCover? result = null;
        try
        {
            result = await request.Lane.Load(request, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "封面加载失败 {Path}", request.Key.Version.Path);
        }
        finally
        {
            Task? canceling;
            lock (Gate)
            {
                RemovePending(request);
                if (token.IsCancellationRequested) request.Result.TrySetCanceled(token);
                else request.Result.TrySetResult(result);
                canceling = request.Canceling;
            }
            try
            {
                if (canceling is not null) await canceling.ConfigureAwait(false);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "取消封面加载失败"); }
            finally { request.WorkCancellation.Dispose(); }
        }
    }

    // Thumbnail I/O is bounded separately from the audio and network lanes. A cache miss hands
    // off to those lanes only after releasing its thumbnail worker and the probe's queue slot.
    private static readonly SemaphoreSlim LegacyThumbnailMigration = new(1, 1);

    internal static Task<CoverThumbnail.Pixels?> MigrateLegacyThumbnailAsync(string hash, int storedSize, CancellationToken token) =>
        MigrateLegacyThumbnailAsync(AppSettings.MusicCoverCache, hash, storedSize, PlaybackCoverCache.Generation, token);

    private static async Task<CoverThumbnail.Pixels?> MigrateLegacyThumbnailAsync(string root, string hash, int storedSize,
        int generation, CancellationToken token, Pending? request = null)
    {
        const int limit = CoverImageLimits.MaxOutputDimension;
        if (storedSize <= limit || storedSize > CoverThumbnail.LegacyMaxDimension ||
            string.IsNullOrWhiteSpace(root) || !WebDavCachePaths.IsCoverKey(hash)) return null;
        await LegacyThumbnailMigration.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanMigrate()) return null;
            var cache = new DirectoryInfo(Path.Combine(root, "Cache"));
            if (!OwnsThumbnailDirectory(cache)) return null;
            var thumbnails = new DirectoryInfo(Path.Combine(cache.FullName, "Thumbnails"));
            bool hasThumbnailDirectory = OwnsThumbnailDirectory(thumbnails);
            string destination = GetThumbCachePath(root, hash, limit);
            if (hasThumbnailDirectory && CanRead(destination) &&
                await CoverThumbnail.TryReadAsync(destination, limit, token).ConfigureAwait(false) is { } existing)
                return CanMigrate() ? existing : null;

            if (hasThumbnailDirectory &&
                await ReadAndMigrateAsync(GetThumbCachePath(root, hash, storedSize)).ConfigureAwait(false) is { } current)
                return current;
            return await ReadAndMigrateAsync(GetLegacyThumbCachePath(root, hash, storedSize)).ConfigureAwait(false);

            bool CanRead(string path)
            {
                var file = new FileInfo(path);
                return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    (request is null || request.Key.Version.IsLocalCacheCurrent(path, token));
            }

            async Task<CoverThumbnail.Pixels?> ReadAndMigrateAsync(string path)
            {
                if (!CanRead(path)) return null;
                var source = new FileInfo(path);
                if (!source.Exists || (source.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                var pixels = await CoverThumbnail.TryReadLegacyResizedAsync(path, limit, token).ConfigureAwait(false);
                if (pixels is null || !CanMigrate() || !SourceIsCurrent()) return null;

                bool published = false;
                // A junction must not receive newly generated files, even when the old source is valid.
                if (!thumbnails.Exists || hasThumbnailDirectory)
                {
                    try
                    {
                        await CoverThumbnail.WriteAsync(destination, pixels, (temporary, target) =>
                        {
                            if (!CanMigrate() || !SourceIsCurrent() ||
                                !OwnsThumbnailDirectory(new DirectoryInfo(thumbnails.FullName))) return;
                            // The old timestamp is part of the freshness check for library rows without an audio stamp.
                            File.SetLastWriteTimeUtc(temporary, source.LastWriteTimeUtc);
                            published = PlaybackCoverCache.TryPublish(temporary, target, generation);
                            if (published) HistoricalSizes.Record(root, generation, hash, limit);
                        }, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogDebug(ex, "无法迁移旧缩略图缓存 {Path}", path);
                    }
                }

                return CanMigrate() && (published ? CanRead(destination) : SourceIsCurrent()) ? pixels : null;

                bool SourceIsCurrent()
                {
                    var current = new FileInfo(path);
                    return CanRead(path) && current.Exists && current.Length == source.Length &&
                        current.LastWriteTimeUtc == source.LastWriteTimeUtc;
                }
            }
        }
        finally
        {
            LegacyThumbnailMigration.Release();
        }

        bool CanMigrate() => !token.IsCancellationRequested && !Volatile.Read(ref _stopped) &&
            !PlaybackCoverCache.IsClearing && generation == PlaybackCoverCache.Generation && root == AppSettings.MusicCoverCache &&
            (request is null || CanPublish(request.Key.Version, request, token));
    }

    private static async Task<DecodedCover?> TryReadThumbnailAsync(Pending request, CancellationToken token)
    {
        var version = request.Key.Version;
        int size = request.Key.Size;
        token.ThrowIfCancellationRequested();
        if (!version.IsCurrent()) return null;
        if (size > CoverImageLimits.MaxOutputDimension)
        {
            var migrated = await MigrateLegacyThumbnailAsync(request.CacheRoot, version.ImageHash, size,
                request.DiskGeneration, token, request).ConfigureAwait(false);
            if (migrated is null || !CanPublish(version, request, token)) return null;
            RememberPixels(new(version.ImageHash, CoverImageLimits.MaxOutputDimension), migrated, request.Key.Epoch);
            return new(version, migrated);
        }

        var key = new PixelKey(version.ImageHash, size);
        string path = GetThumbCachePath(request.CacheRoot, version.ImageHash, size);
        var cached = GetCachedPixels(key, request.Key.Epoch);
        var pixels = await ReadThumbnailFileAsync(path, request, cached, token).ConfigureAwait(false)
            ?? await ReadThumbnailFileAsync(GetLegacyThumbCachePath(request.CacheRoot, version.ImageHash, size),
                request, cached, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (pixels is null || !CanPublish(version, request, token)) return null;
        RememberPixels(key, pixels, request.Key.Epoch);
        return new(version, pixels);
    }

    private static async Task<CoverThumbnail.Pixels?> ReadThumbnailFileAsync(string path, Pending request,
        CoverThumbnail.Pixels? cached, CancellationToken token)
    {
        // Check for a thumbnail before probing an audio file or a directory on the source volume.
        if (!File.Exists(path) || !request.Key.Version.IsLocalCacheCurrent(path, token)) return null;
        return cached ?? await CoverThumbnail.TryReadAsync(path, request.Key.Size, token).ConfigureAwait(false);
    }

    private static async Task<DecodedCover?> LoadAndDecodeAsync(Pending request, CancellationToken token)
    {
        var version = request.Key.Version;
        int size = request.Key.Size;
        token.ThrowIfCancellationRequested();
        if (!version.IsCurrent()) return null;
        var raw = await ToolUtils.ReadCoverAsync(version, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (raw is not { } data || !data.Version.IsCurrent()) return null;
        if (!CoverImageLimits.IsEncodedSizeSupported(data.Bytes.Length)) return new(data.Version, null);

        var pixels = await DecodeAsync(data.Bytes, size, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!data.Version.IsCurrent()) return null;
        if (pixels is not null && TryGetThumbCachePath(request.CacheRoot, data.Version, size) is { } destination &&
            CanPublish(data.Version, request, token))
        {
            try
            {
                await CoverThumbnail.WriteAsync(destination, pixels, (temporary, path) =>
                {
                    if (CanPublish(data.Version, request, token) &&
                        PlaybackCoverCache.TryPublish(temporary, path, request.DiskGeneration))
                        HistoricalSizes.Record(request.CacheRoot, request.DiskGeneration, data.Version.ImageHash, size);
                }, token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "无法写入缩略图缓存 {Path}", destination);
            }
            if (CanPublish(data.Version, request, token))
                RememberPixels(new(data.Version.ImageHash, size), pixels, request.Key.Epoch);
        }
        return data.Version.IsCurrent() ? new(data.Version, pixels) : null;
    }

    private static bool CanPublish(CoverRequest version, Pending request, CancellationToken token)
    {
        if (token.IsCancellationRequested || !version.IsCurrent() || PlaybackCoverCache.IsClearing ||
            request.DiskGeneration != PlaybackCoverCache.Generation) return false;
        lock (Gate)
            return !_stopped && request.Key.Epoch == _cacheEpoch && request.CacheRoot == AppSettings.MusicCoverCache;
    }

    private static async Task<CoverThumbnail.Pixels?> DecodeAsync(byte[] bytes, int size, CancellationToken token)
    {
        using var input = new MemoryStream(bytes, writable: false);
        using var stream = input.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        uint width = decoder.PixelWidth;
        uint height = decoder.PixelHeight;
        if (!CoverImageLimits.IsSourceSizeSupported(width, height)) return null;
        var (scaledWidth, scaledHeight) = CoverImageLimits.LimitSize(width, height, (uint)size, (uint)size);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform
            {
                ScaledWidth = scaledWidth,
                ScaledHeight = scaledHeight,
                InterpolationMode = BitmapInterpolationMode.Fant
            },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
        width = (uint)bitmap.PixelWidth;
        height = (uint)bitmap.PixelHeight;
        if (width == 0 || height == 0 || width > size || height > size) return null;
        var pixels = GC.AllocateUninitializedArray<byte>(checked((int)(width * height * 4)));
        bitmap.CopyToBuffer(pixels.AsBuffer());
        return new((int)width, (int)height, pixels);
    }

    private static Color ReadEdgeColor(CoverThumbnail.Pixels cover)
    {
        long red = 0, green = 0, blue = 0;
        int count = 0;
        int xStep = Math.Max(1, cover.Width / 32);
        int yStep = Math.Max(1, cover.Height / 16);
        for (int y = 0; y < cover.Height; y += yStep)
        for (int x = 0; x < Math.Max(1, cover.Width / 8); x += xStep)
        {
            int p = (y * cover.Width + x) * 4;
            int alpha = cover.Bytes[p + 3];
            if (alpha < 128) continue;
            blue += cover.Bytes[p] * 255 / alpha;
            green += cover.Bytes[p + 1] * 255 / alpha;
            red += cover.Bytes[p + 2] * 255 / alpha;
            count++;
        }

        return count == 0 ? Color.FromArgb(255, 32, 32, 32)
            : Color.FromArgb(255, (byte)(red / count), (byte)(green / count), (byte)(blue / count));
    }

    private static CoverThumbnail.Pixels? GetCachedPixels(PixelKey key, long epoch)
    {
        lock (Gate)
        {
            if (epoch != _cacheEpoch || !PixelCache.TryGetValue(key, out var node)) return null;
            Recency.Remove(node);
            Recency.AddFirst(node);
            return node.Value.Pixels;
        }
    }

    private static void RememberPixels(PixelKey key, CoverThumbnail.Pixels pixels, long epoch)
    {
        int bytes = pixels.Bytes.Length;
        if (bytes > MaxCachedCoverBytes) return;
        lock (Gate)
        {
            if (_stopped || epoch != _cacheEpoch || PixelCache.ContainsKey(key)) return;
            while (_cachedBytes + bytes > PixelCacheBudget || PixelCache.Count >= MaxCachedCovers)
            {
                var last = Recency.Last!;
                PixelCache.Remove(last.Value.Key);
                _cachedBytes -= last.Value.Pixels.Bytes.Length;
                Recency.RemoveLast();
            }
            PixelCache.Add(key, Recency.AddFirst(new CacheEntry(key, pixels)));
            _cachedBytes += bytes;
        }
    }

    private static void RefreshCacheRoot()
    {
        string root = AppSettings.MusicCoverCache ?? "";
        if (root == _cacheRoot) return;
        _cacheRoot = root;
        ClearPixelCache();
        HistoricalSizes.Invalidate(root);
    }

    internal static void ClearMemoryCache()
    {
        lock (Gate)
        {
            ClearPixelCache();
            if (PlaybackCoverCache.IsClearing) HistoricalSizes.Invalidate();
        }
    }

    private static void ClearPixelCache()
    {
        _cacheEpoch++;
        PixelCache.Clear();
        Recency.Clear();
        _cachedBytes = 0;
    }

    internal static int NormalizeSize(int size) => size <= 0
        ? (int)CoverImageLimits.MaxOutputDimension
        : Math.Min(size, (int)CoverImageLimits.MaxOutputDimension);

    internal static List<int> GetThumbnailFallbackSizes(int requestedSize)
    {
        // A cold fallback only probes the last preferences and common existing cache sizes.
        // Matching a single cover never needs to enumerate the cache directory.
        List<int> sizes = new(CommonThumbnailSizes.Length + 2);
        Add(NormalizeSize(CoverSize));
        Add(NormalizeSize(Volatile.Read(ref _previousCoverSize)));
        foreach (int size in CommonThumbnailSizes) Add(size);
        SortSizes(sizes, requestedSize);
        return sizes;

        void Add(int size)
        {
            if (size != requestedSize && !sizes.Contains(size)) sizes.Add(size);
        }
    }

    internal static async Task<List<int>> GetOtherCachedThumbnailSizesAsync(string hash, int requestedSize,
        List<int> alreadyTried, CancellationToken token)
    {
        var sizes = await HistoricalSizes.GetAsync(AppSettings.MusicCoverCache, hash, token).ConfigureAwait(false);
        sizes.RemoveAll(size => size == requestedSize || alreadyTried.Contains(size));
        SortSizes(sizes, requestedSize);
        return sizes;
    }

    private static void SortSizes(List<int> sizes, int requestedSize)
    {
        // Prefer the smallest thumbnail that fits the request, then try smaller images by size.
        sizes.Sort((left, right) => Rank(left).CompareTo(Rank(right)));
        int Rank(int size)
        {
            const int limit = CoverImageLimits.MaxOutputDimension;
            if (size > limit) return 2 * limit + size;
            return size >= requestedSize ? size - requestedSize : limit + requestedSize - size;
        }
    }

    internal static int GetPhysicalSize(double width, double height, double scale, int preferredSize)
    {
        if (preferredSize <= 0) return NormalizeSize(0);
        int physicalSize = (int)Math.Clamp(Math.Ceiling(Math.Max(width, height) * scale), 1, CoverImageLimits.MaxOutputDimension);
        const int sizeStep = 16;
        return NormalizeSize(physicalSize <= preferredSize ? preferredSize : (physicalSize + sizeStep - 1) / sizeStep * sizeStep);
    }

    internal static string GetThumbCachePath(string imageHash, int coverSize)
    {
        string root = AppSettings.MusicCoverCache;
        return !string.IsNullOrWhiteSpace(root) && WebDavCachePaths.IsCoverKey(imageHash)
            ? GetThumbCachePath(root, imageHash, NormalizeSize(coverSize))
            : "";
    }

    internal static (string Current, string Legacy) GetThumbCachePaths(string imageHash, int coverSize)
    {
        string root = AppSettings.MusicCoverCache;
        if (string.IsNullOrWhiteSpace(root) || !WebDavCachePaths.IsCoverKey(imageHash)) return ("", "");
        int size = NormalizeSize(coverSize);
        return (GetThumbCachePath(root, imageHash, size), GetLegacyThumbCachePath(root, imageHash, size));
    }

    private static bool CanUseThumbnail(CoverRequest version) =>
        WebDavCachePaths.IsCoverKey(version.ImageHash) &&
        (version.CoverOverridePath.Length == 0 || WebDavCachePaths.IsVersionCoverKey(version.ImageHash) &&
            Path.GetFileNameWithoutExtension(version.CoverOverridePath) == version.ImageHash);

    private static string? TryGetThumbCachePath(string root, CoverRequest version, int coverSize) =>
        !string.IsNullOrWhiteSpace(root) && CanUseThumbnail(version)
            ? GetThumbCachePath(root, version.ImageHash, coverSize)
            : null;

    private static string GetThumbCachePath(string root, string imageHash, int size) =>
        Path.Combine(root, "Cache", "Thumbnails", FormattableString.Invariant($"{imageHash}_{size}.bmp"));

    private static string GetLegacyThumbCachePath(string root, string imageHash, int size) =>
        Path.Combine(root, "Cache", FormattableString.Invariant($"{imageHash}_{size}.bmp"));

    private static bool OwnsThumbnailDirectory(DirectoryInfo directory) =>
        directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0;

    private sealed class ThumbnailSizeIndex
    {
        private const int MaxIndexedThumbnails = 32_768;
        private static readonly EnumerationOptions ScanOptions = new()
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };

        private sealed class Inventory(string root, int generation)
        {
            internal readonly string Root = root;
            internal readonly int Generation = generation;
            internal readonly Dictionary<string, List<int>> Sizes = new(StringComparer.OrdinalIgnoreCase);
            internal Task Work = Task.CompletedTask;
            internal int Count;
            internal volatile bool Retired;

            internal void Record(string hash, int size)
            {
                if (Count >= MaxIndexedThumbnails) return;
                if (!Sizes.TryGetValue(hash, out var sizes)) Sizes.Add(hash, sizes = new(1));
                if (sizes.Contains(size)) return;
                sizes.Add(size);
                Count++;
            }
        }

        private readonly Lock _gate = new();
        private Inventory? _active;
        private Task _lastScan = Task.CompletedTask;
        private bool _stopped;

        internal async Task<List<int>> GetAsync(string root, string hash, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(root) || !WebDavCachePaths.IsCoverKey(hash)) return [];
            Inventory inventory;
            lock (_gate)
            {
                if (_stopped || PlaybackCoverCache.IsClearing) return [];
                int generation = PlaybackCoverCache.Generation;
                if (_active is not { } active || active.Generation != generation || active.Root != root)
                {
                    if (_active is { } previous) previous.Retired = true;
                    active = new(root, generation);
                    var previousScan = _lastScan;
                    active.Work = _lastScan = Task.Run(async () =>
                    {
                        await previousScan.ConfigureAwait(false);
                        if (!active.Retired) Inspect(active);
                    });
                    _active = active;
                }
                inventory = active;
            }

            await inventory.Work.WaitAsync(token).ConfigureAwait(false);
            lock (_gate)
                return !inventory.Retired && inventory.Generation == PlaybackCoverCache.Generation &&
                    inventory.Sizes.TryGetValue(hash, out var sizes) ? new(sizes) : [];
        }

        private void Inspect(Inventory inventory)
        {
            try
            {
                var cache = new DirectoryInfo(Path.Combine(inventory.Root, "Cache"));
                if (!OwnsThumbnailDirectory(cache)) return;
                InspectDirectory(cache, inventory);
                var thumbnails = new DirectoryInfo(Path.Combine(cache.FullName, "Thumbnails"));
                if (!inventory.Retired && OwnsThumbnailDirectory(thumbnails)) InspectDirectory(thumbnails, inventory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { _logger.LogDebug(ex, "无法建立旧缩略图尺寸索引"); }
        }

        private void InspectDirectory(DirectoryInfo directory, Inventory inventory)
        {
            foreach (var file in directory.EnumerateFiles("*.bmp", ScanOptions))
            {
                if (inventory.Retired) return;
                string name = file.Name;
                int separator = name.LastIndexOf('_');
                if (separator is <= 0 or > 128 || !name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)) continue;
                var sizeText = name.AsSpan(separator + 1, name.Length - separator - ".bmp".Length - 1);
                if (sizeText.Length is < 1 or > 4 || sizeText[0] == '0' ||
                    !int.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out int size) ||
                    size > CoverThumbnail.LegacyMaxDimension) continue;
                string hash = name[..separator];
                if (!WebDavCachePaths.IsCoverKey(hash)) continue;
                lock (_gate)
                {
                    if (inventory.Retired || inventory.Count >= MaxIndexedThumbnails) return;
                    inventory.Record(hash, size);
                }
            }
        }

        internal void Record(string root, int generation, string hash, int size)
        {
            lock (_gate)
                if (_active is { } inventory && inventory.Root == root && inventory.Generation == generation)
                    inventory.Record(hash, size);
        }

        internal void Invalidate(string? currentRoot = null)
        {
            lock (_gate)
            {
                if (_active is { } inventory && inventory.Root != currentRoot) Retire(inventory);
            }
        }

        internal Task Stop()
        {
            lock (_gate)
            {
                _stopped = true;
                if (_active is { } inventory) Retire(inventory);
                return _lastScan;
            }
        }

        private void Retire(Inventory inventory)
        {
            inventory.Retired = true;
            _active = null;
        }
    }

    public static async Task ShutdownAsync()
    {
        Task workers;
        lock (Gate)
        {
            if (!_stopped)
            {
                _stopped = true;
                Thumbnails.Stop();
                Local.Stop();
                Remote.Stop();
                ClearPixelCache();
            }
            workers = Task.WhenAll(_workers ?? Task.CompletedTask, HistoricalSizes.Stop());
        }
        try { await workers.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (TimeoutException) { _logger.LogWarning("封面加载队列超过退出等待时限"); }
    }
}

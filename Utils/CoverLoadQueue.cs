using AnimatedWin2dControls.Impressionist;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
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
    private static readonly ILogger _logger = App.GetLogger<LogCategory>();
    private sealed class LogCategory;

    private static readonly Lock Gate = new();
    private static readonly Lane Thumbnails = new(TryReadThumbnailAsync);
    private static readonly Lane Local = new(LoadAndDecodeAsync);
    private static readonly Lane Remote = new(LoadAndDecodeAsync);
    private static readonly Dictionary<PixelKey, LinkedListNode<CacheEntry>> PixelCache = [];
    private static readonly LinkedList<CacheEntry> Recency = [];
    private static Task? _workers;
    private static bool _stopped;
    private static int _cachedBytes;
    private static long _cacheEpoch;
    private static string? _cacheRoot;
    private static int _coverSize = 150;

    public static int CoverSize
    {
        get => Volatile.Read(ref _coverSize);
        set
        {
            if (Interlocked.Exchange(ref _coverSize, value) != value)
                CoverSizeChanged?.Invoke();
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

    internal readonly record struct CoverArtwork(ImageSource? Source, Color EdgeColor, CoverRequest? Version);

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
        var decoded = await EnqueuePixelsAsync(version, NormalizeSize(pixelSize), priority, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (decoded is not { } result || !result.Version.IsCurrent()) return default;
        if (result.Pixels is not { } pixels) return new(null, default, result.Version);

        var color = readColor ? ReadEdgeColor(pixels) : default;
        if (dispatcher.HasThreadAccess) return CreateArtwork(result.Version, pixels, color, token);
        return await dispatcher.EnqueueAsync(() => CreateArtwork(result.Version, pixels, color, token),
            prioritize ? DispatcherQueuePriority.High : DispatcherQueuePriority.Normal)
            .WaitAsync(token).ConfigureAwait(false);
    }

    // A bitmap belongs to the dispatcher and consumer that requested it. Its native backing
    // storage is independent of all other consumers and of the queue's managed pixel cache.
    private static CoverArtwork CreateArtwork(CoverRequest version, CoverThumbnail.Pixels pixels, Color color, CancellationToken token)
    {
        if (token.IsCancellationRequested || Volatile.Read(ref _stopped) || !version.IsCurrent()) return default;
        var bitmap = new WriteableBitmap(pixels.Width, pixels.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(pixels.Bytes);
        bitmap.Invalidate();
        return new(bitmap, color, version);
    }

    private static async Task<DecodedCover?> EnqueuePixelsAsync(CoverRequest version, int size, WorkPriority priority, CancellationToken token)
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
                else if (!origin.Pending.TryGetValue(key, out request) && probeCache)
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

            if (decoded is not null || !probeCache) return decoded;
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
    private static async Task<DecodedCover?> TryReadThumbnailAsync(Pending request, CancellationToken token)
    {
        var version = request.Key.Version;
        int size = request.Key.Size;
        token.ThrowIfCancellationRequested();
        if (!version.IsCurrent()) return null;
        var key = new PixelKey(version.ImageHash, size);
        string path = GetThumbCachePath(request.CacheRoot, version.ImageHash, size);
        var cached = GetCachedPixels(key, request.Key.Epoch);
        var pixels = await ReadThumbnailFileAsync(path, request, cached, token).ConfigureAwait(false)
            ?? await ReadThumbnailFileAsync(GetLegacyThumbCachePath(request.CacheRoot, version.ImageHash, size),
                request, cached, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (pixels is null || !version.IsCurrent()) return null;
        if (CanPublish(version, request, token)) RememberPixels(key, pixels, request.Key.Epoch);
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
                    if (CanPublish(data.Version, request, token))
                        PlaybackCoverCache.TryPublish(temporary, path, request.DiskGeneration);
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
    }

    internal static void ClearMemoryCache()
    {
        lock (Gate) ClearPixelCache();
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

    public static async Task ShutdownAsync()
    {
        Task? workers;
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
            workers = _workers;
        }
        if (workers is null) return;
        try { await workers.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (TimeoutException) { _logger.LogWarning("封面加载队列超过退出等待时限"); }
    }
}

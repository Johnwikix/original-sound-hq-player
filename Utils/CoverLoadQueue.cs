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
    private const int PriorityReserve = 8;
    private const int PriorityBurst = 4;
    private const int PixelCacheBudget = 8 * 1024 * 1024;
    private const int MaxCachedCoverBytes = 512 * 1024;
    private const int MaxCachedCovers = 512;
    private static readonly ILogger _logger = App.GetLogger<LogCategory>();
    private sealed class LogCategory;

    private static readonly Lock Gate = new();
    private static readonly Lane Local = new();
    private static readonly Lane Remote = new();
    private static readonly Dictionary<RequestKey, Pending> PendingRequests = [];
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

    private sealed class Lane
    {
        internal readonly LinkedList<Pending> Ordinary = [];
        internal readonly LinkedList<Pending> Priority = [];
        internal TaskCompletionSource? WorkAvailable;
        internal TaskCompletionSource? SpaceAvailable;
        internal int ConsecutivePriority;
        internal int OrdinaryAdmissions;
        internal int PriorityAdmissions;

        internal void ReleaseAdmission(Pending request)
        {
            if (request.PriorityAdmission) PriorityAdmissions--;
            else OrdinaryAdmissions--;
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
    }

    private sealed class Pending(RequestKey key, string root, int diskGeneration, bool priorityAdmission)
    {
        internal readonly CancellationTokenSource WorkCancellation = new();
        internal readonly TaskCompletionSource<DecodedCover?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly RequestKey Key = key;
        internal readonly string CacheRoot = root;
        internal readonly int DiskGeneration = diskGeneration;
        internal readonly bool PriorityAdmission = priorityAdmission;
        internal Task? Canceling;
        internal LinkedListNode<Pending>? Node;
        internal int Waiters;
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
        CancellationToken token, int pixelSize, bool prioritize, bool readColor)
    {
        var decoded = await EnqueuePixelsAsync(version, NormalizeSize(pixelSize), prioritize, token).ConfigureAwait(false);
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

    private static async Task<DecodedCover?> EnqueuePixelsAsync(CoverRequest version, int size, bool prioritize, CancellationToken token)
    {
        Lane lane = version.IsRemote ? Remote : Local;
        Pending? request;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task space;
            lock (Gate)
            {
                if (_stopped || !version.IsCurrent()) return null;
                RefreshCacheRoot();
                var key = new RequestKey(version, size, _cacheEpoch);
                if (PendingRequests.TryGetValue(key, out request))
                {
                    request.Waiters++;
                    if (prioritize && request.Node?.List == lane.Ordinary)
                    {
                        lane.Ordinary.Remove(request.Node);
                        lane.Priority.AddLast(request.Node);
                    }
                    break;
                }

                if (prioritize ? lane.PriorityAdmissions < PriorityReserve : lane.OrdinaryAdmissions < OrdinaryCapacity)
                {
                    request = new Pending(key, _cacheRoot!, PlaybackCoverCache.Generation, prioritize) { Waiters = 1 };
                    PendingRequests.Add(key, request);
                    request.Node = (prioritize ? lane.Priority : lane.Ordinary).AddLast(request);
                    if (prioritize) lane.PriorityAdmissions++;
                    else lane.OrdinaryAdmissions++;
                    StartWorkers();
                    lane.SignalWork();
                    break;
                }

                // Backpressure belongs to the caller. Saturated producers have no queue entry,
                // work CTS or pending dictionary registration until a slot is available.
                space = (lane.SpaceAvailable ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await space.WaitAsync(token).ConfigureAwait(false);
        }

        try { return await request.Result.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            lock (Gate)
            {
                if (--request.Waiters == 0 && RemovePending(request))
                    Retire(lane, request);
            }
        }
    }

    private static void StartWorkers()
    {
        if (_workers is not null) return;
        var workers = new Task[5];
        for (int i = 0; i < workers.Length - 1; i++)
            workers[i] = Task.Run(() => WorkerAsync(Local));
        workers[^1] = Task.Run(() => WorkerAsync(Remote));
        _workers = Task.WhenAll(workers);
    }

    private static bool RemovePending(Pending request)
    {
        if (!PendingRequests.TryGetValue(request.Key, out var registered) || !ReferenceEquals(registered, request))
            return false;
        return PendingRequests.Remove(request.Key);
    }

    // Gate is held. Retirement removes the instance before a future waiter can join.
    private static void Retire(Lane lane, Pending request)
    {
        if (request.Node is { } node)
        {
            node.List!.Remove(node);
            request.Node = null;
            request.WorkCancellation.Dispose();
            lane.ReleaseAdmission(request);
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
            Pending? request = null;
            Task? work = null;
            lock (Gate)
            {
                if (_stopped) return;
                if (lane.Priority.First is { } first &&
                    (lane.ConsecutivePriority < PriorityBurst || lane.Ordinary.Count == 0))
                {
                    request = first.Value;
                    lane.Priority.RemoveFirst();
                    lane.ConsecutivePriority = Math.Min(PriorityBurst, lane.ConsecutivePriority + 1);
                }
                else if (lane.Ordinary.First is { } ordinary)
                {
                    request = ordinary.Value;
                    lane.Ordinary.RemoveFirst();
                    lane.ConsecutivePriority = 0;
                }

                if (request is null)
                    work = (lane.WorkAvailable ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                else
                {
                    request.Node = null;
                    lane.ReleaseAdmission(request);
                }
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
            result = await LoadAndDecodeAsync(request, token).ConfigureAwait(false);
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

    private static async Task<DecodedCover?> LoadAndDecodeAsync(Pending request, CancellationToken token)
    {
        var version = request.Key.Version;
        int size = request.Key.Size;
        token.ThrowIfCancellationRequested();
        if (!version.IsCurrent()) return null;
        if (TryGetThumbCachePath(request.CacheRoot, version, size) is { } path &&
            version.IsLocalCacheCurrent(path, token))
        {
            var key = new PixelKey(version.ImageHash, size);
            var cached = GetCachedPixels(key, request.Key.Epoch)
                ?? await CoverThumbnail.TryReadAsync(path, size, token).ConfigureAwait(false);
            if (cached is not null)
            {
                token.ThrowIfCancellationRequested();
                if (!version.IsCurrent()) return null;
                if (CanPublish(version, request, token)) RememberPixels(key, cached, request.Key.Epoch);
                return new(version, cached);
            }
        }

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

    private static string? TryGetThumbCachePath(string root, CoverRequest version, int coverSize) =>
        !string.IsNullOrEmpty(root) && WebDavCachePaths.IsCoverKey(version.ImageHash) &&
        (string.IsNullOrEmpty(version.CoverOverridePath) ||
            WebDavCachePaths.IsVersionCoverKey(version.ImageHash) &&
            Path.GetFileNameWithoutExtension(version.CoverOverridePath) == version.ImageHash)
            ? GetThumbCachePath(root, version.ImageHash, coverSize)
            : null;

    private static string GetThumbCachePath(string root, string imageHash, int size) =>
        Path.Combine(root, "Cache", "Thumbnails", FormattableString.Invariant($"{imageHash}_{size}.bmp"));

    public static async Task ShutdownAsync()
    {
        Task? workers;
        lock (Gate)
        {
            if (!_stopped)
            {
                _stopped = true;
                foreach (var request in PendingRequests.Values)
                    Retire(request.Key.Version.IsRemote ? Remote : Local, request);
                PendingRequests.Clear();
                Local.SignalWork();
                Remote.SignalWork();
                Local.SignalSpace();
                Remote.SignalSpace();
                ClearPixelCache();
            }
            workers = _workers;
        }
        if (workers is null) return;
        try { await workers.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (TimeoutException) { _logger.LogWarning("封面加载队列超过退出等待时限"); }
    }
}

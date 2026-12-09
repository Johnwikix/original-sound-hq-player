using AnimatedWin2dControls.Impressionist;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WinUIMusicPlayer.Helper;

public static class ImageHelper
{
    private static readonly ILogger _logger = App.GetLogger<ImageHelperLogMarker>();
    private sealed class ImageHelperLogMarker { }

    internal static async Task<ImageSource?> DecodeFileToBitmapAsync(
        string path, CancellationToken token, uint maxPixelSize = 0,
        ColorManagementMode colorManagement = ColorManagementMode.DoNotColorManage,
        DispatcherQueue? dispatcher = null)
    {
        dispatcher ??= App.MainWindow.DispatcherQueue;
        SoftwareBitmap? bitmap = null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                1, FileOptions.Asynchronous);
            if (!CoverImageLimits.IsEncodedSizeSupported(file.Length)) return null;
            using var stream = file.AsRandomAccessStream();
            bitmap = await DecodeSoftwareBitmapAsync(stream, maxPixelSize, maxPixelSize, colorManagement, token).ConfigureAwait(false);
            if (bitmap is null) return null;
            var ownedBitmap = bitmap;
            bitmap = null;
            return await CreateSoftwareBitmapSourceAsync(ownedBitmap, dispatcher, token, disposeInput: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "无法解码封面文件");
            return null;
        }
        finally
        {
            bitmap?.Dispose();
        }
    }

    internal static async Task<ImageSource?> DecodeApplicationAssetAsync(
        string assetName, CancellationToken token, DispatcherQueue? dispatcher = null, uint maxPixelSize = 0)
    {
        dispatcher ??= App.MainWindow.DispatcherQueue;
        SoftwareBitmap? bitmap = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", assetName);
            if (File.Exists(path)) return await DecodeFileToBitmapAsync(path, token, maxPixelSize,
                dispatcher: dispatcher).ConfigureAwait(false);

            var file = await StorageFile.GetFileFromApplicationUriAsync(new Uri($"ms-appx:///Assets/{assetName}"))
                .AsTask(token).ConfigureAwait(false);
            using var stream = await file.OpenReadAsync().AsTask(token).ConfigureAwait(false);
            bitmap = await DecodeSoftwareBitmapAsync(stream, maxPixelSize, maxPixelSize,
                ColorManagementMode.DoNotColorManage, token).ConfigureAwait(false);
            if (bitmap is null) return null;
            var ownedBitmap = bitmap;
            bitmap = null;
            return await CreateSoftwareBitmapSourceAsync(ownedBitmap, dispatcher, token, disposeInput: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "无法解码默认封面");
            return null;
        }
        finally
        {
            bitmap?.Dispose();
        }
    }

    private static async Task<SoftwareBitmap?> DecodeSoftwareBitmapAsync(IRandomAccessStream stream,
        uint maxWidth, uint maxHeight, ColorManagementMode colorManagement, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stream.Size is 0 or > CoverImageLimits.MaxEncodedBytes) return null;
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        uint rawWidth = decoder.PixelWidth, rawHeight = decoder.PixelHeight;
        if (!CoverImageLimits.IsSourceSizeSupported(rawWidth, rawHeight)) return null;
        // WIC scales in the original coordinate system before applying EXIF orientation.
        var transform = CreateTransform(rawWidth, rawHeight, maxWidth, maxHeight);
        var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, colorManagement).AsTask(token).ConfigureAwait(false);
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
        {
            bitmap.Dispose();
            return null;
        }
        if (token.IsCancellationRequested)
        {
            bitmap.Dispose();
            token.ThrowIfCancellationRequested();
        }
        return bitmap;
    }

    internal static BitmapTransform CreateLongestSideTransform(uint width, uint height, uint maxPixelSize) =>
        CreateTransform(width, height, maxPixelSize, maxPixelSize);

    internal static BitmapTransform CreateWidthLimitTransform(uint width, uint height, uint targetWidth) =>
        CreateTransform(width, height, targetWidth, CoverImageLimits.MaxOutputDimension);

    private static BitmapTransform CreateTransform(uint width, uint height, uint maxWidth, uint maxHeight)
    {
        var (scaledWidth, scaledHeight) = CoverImageLimits.LimitSize(width, height, maxWidth, maxHeight);
        var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
        if (scaledWidth != width || scaledHeight != height)
        {
            transform.ScaledWidth = scaledWidth;
            transform.ScaledHeight = scaledHeight;
        }
        return transform;
    }

    // The caller retains its SoftwareBitmap for export or shaders. XAML only owns its independent pixel buffer.
    internal static WriteableBitmap CopyToImageSource(SoftwareBitmap bitmap)
    {
        var source = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
        bitmap.CopyToBuffer(source.PixelBuffer);
        source.Invalidate();
        return source;
    }

    internal static WriteableBitmap CopyToImageSource(int width, int height, ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != (long)width * height * 4) throw new ArgumentException("Invalid BGRA8 pixels.", nameof(pixels));
        var bitmap = new WriteableBitmap(width, height);
        using var target = bitmap.PixelBuffer.AsStream();
        target.Write(pixels);
        bitmap.Invalidate();
        return bitmap;
    }

    internal static Task<ImageSource?> CreateImageSourceAsync(CoverThumbnail.Pixels pixels,
        DispatcherQueue dispatcher, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<ImageSource?>(token);
        var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, pixels.Width, pixels.Height, BitmapAlphaMode.Premultiplied);
        try
        {
            bitmap.CopyFromBuffer(pixels.Bytes.AsBuffer());
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        return CreateSoftwareBitmapSourceAsync(bitmap, dispatcher, token, disposeInput: true);
    }

    internal static Task<ImageSource?> CreateSoftwareBitmapSourceAsync(
        SoftwareBitmap bitmap, DispatcherQueue dispatcher, CancellationToken token, bool disposeInput = false)
    {
        if (token.IsCancellationRequested)
        {
            if (disposeInput) bitmap.Dispose();
            return Task.FromCanceled<ImageSource?>(token);
        }

        if (dispatcher.HasThreadAccess)
            return AwaitWithOwnedCancellationAsync(
                BuildSoftwareBitmapSourceAsync(bitmap, token, disposeInput), dispatcher, token);

        var completion = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try
            {
                completion.TrySetResult(await BuildSoftwareBitmapSourceAsync(bitmap, token, disposeInput));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                completion.TrySetCanceled(token);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }))
        {
            if (disposeInput) bitmap.Dispose();
            completion.TrySetResult(null);
        }
        return AwaitWithOwnedCancellationAsync(completion.Task, dispatcher, token);
    }

    private static async Task<ImageSource?> BuildSoftwareBitmapSourceAsync(
        SoftwareBitmap bitmap, CancellationToken token, bool disposeInput)
    {
        SoftwareBitmapSource? source = null;
        try
        {
            if (token.IsCancellationRequested) return null;
            source = new SoftwareBitmapSource();
            // Keep the input bitmap alive until WinUI finishes transferring pixels.
            await source.SetBitmapAsync(bitmap);
            if (token.IsCancellationRequested) return null;
            var completed = source;
            source = null;
            return completed;
        }
        finally
        {
            source?.Dispose();
            if (disposeInput) bitmap.Dispose();
        }
    }

    private static async Task<ImageSource?> AwaitWithOwnedCancellationAsync(
        Task<ImageSource?> task, DispatcherQueue dispatcher, CancellationToken token)
    {
        try
        {
            return await task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = task.ContinueWith(static (completed, state) =>
            {
                if (completed.IsFaulted)
                {
                    _ = completed.Exception;
                    return;
                }
                if (completed.IsCompletedSuccessfully && completed.Result is { } orphan)
                    DisposeOnDispatcher(orphan, (DispatcherQueue)state!);
            }, dispatcher, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static void DisposeOnDispatcher(ImageSource source, DispatcherQueue dispatcher)
    {
        if (source is not IDisposable disposable) return;
        if (dispatcher.HasThreadAccess)
        {
            try { disposable.Dispose(); }
            catch { }
            return;
        }
        if (!dispatcher.TryEnqueue(() =>
        {
            try { disposable.Dispose(); }
            catch { }
        }))
        {
            try { disposable.Dispose(); }
            catch { }
        }
    }
}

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
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                1, FileOptions.Asynchronous);
            if (!CoverImageLimits.IsEncodedSizeSupported(file.Length)) return null;
            using var stream = file.AsRandomAccessStream();
            var pixels = await DecodePixelsAsync(stream, maxPixelSize, maxPixelSize, colorManagement, token).ConfigureAwait(false);
            return pixels is null ? null : await CreateImageSourceAsync(pixels, dispatcher, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "无法解码封面文件");
            return null;
        }
    }

    internal static async Task<ImageSource?> DecodeApplicationAssetAsync(
        string assetName, CancellationToken token, DispatcherQueue? dispatcher = null, uint maxPixelSize = 0)
    {
        dispatcher ??= App.MainWindow.DispatcherQueue;
        try
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", assetName);
            if (File.Exists(path)) return await DecodeFileToBitmapAsync(path, token, maxPixelSize,
                dispatcher: dispatcher).ConfigureAwait(false);

            var file = await StorageFile.GetFileFromApplicationUriAsync(new Uri($"ms-appx:///Assets/{assetName}"))
                .AsTask(token).ConfigureAwait(false);
            using var stream = await file.OpenReadAsync().AsTask(token).ConfigureAwait(false);
            var pixels = await DecodePixelsAsync(stream, maxPixelSize, maxPixelSize,
                ColorManagementMode.DoNotColorManage, token).ConfigureAwait(false);
            return pixels is null ? null : await CreateImageSourceAsync(pixels, dispatcher, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "无法解码默认封面");
            return null;
        }
    }

    private static async Task<CoverThumbnail.Pixels?> DecodePixelsAsync(IRandomAccessStream stream,
        uint maxWidth, uint maxHeight, ColorManagementMode colorManagement, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stream.Size is 0 or > CoverImageLimits.MaxEncodedBytes) return null;
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        uint rawWidth = decoder.PixelWidth, rawHeight = decoder.PixelHeight;
        if (!CoverImageLimits.IsSourceSizeSupported(rawWidth, rawHeight)) return null;
        var (width, height) = CoverImageLimits.LimitSize(rawWidth, rawHeight, maxWidth, maxHeight);
        // WIC scales in the original coordinate system before applying EXIF orientation.
        var transform = new BitmapTransform
        {
            ScaledWidth = width, ScaledHeight = height, InterpolationMode = BitmapInterpolationMode.Fant
        };
        if (rawWidth != rawHeight && decoder.OrientedPixelWidth == rawHeight) (width, height) = (height, width);
        var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, colorManagement).AsTask().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var bytes = provider.DetachPixelData();
        return bytes.Length == width * height * 4 ? new((int)width, (int)height, bytes) : null;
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
        if (dispatcher.HasThreadAccess)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult<ImageSource?>(CopyToImageSource(pixels.Width, pixels.Height, pixels.Bytes));
        }

        var completion = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                completion.TrySetResult(CopyToImageSource(pixels.Width, pixels.Height, pixels.Bytes));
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
            completion.TrySetResult(null);
        return completion.Task.WaitAsync(token);
    }
}

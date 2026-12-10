using AnimatedWin2dControls.Impressionist;
using System.Runtime.InteropServices.WindowsRuntime;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services.WebDav;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

internal static class ListeningReportImages
{
    internal const int Width = 1080;
    internal const int Height = 1350;
    internal const uint CoverSize = 256;

    internal static Task<SoftwareBitmap?> DecodeCoverAsync(string? hash, CancellationToken token)
    {
        if (!WebDavCachePaths.IsCoverKey(hash))
            return Task.FromResult<SoftwareBitmap?>(null);
        return Task.Run(() => DecodeCachedCoverAsync(hash!, token), token);
    }

    private static async Task<SoftwareBitmap?> DecodeCachedCoverAsync(string hash, CancellationToken token)
    {
        string? path = ToolUtils.FindRawCachePath(hash);
        if (path.Length > 0 && !File.Exists(path))
            path = PlaybackCoverImage.FindExistingDisplayPath(ToolUtils.GetDisplayCoverCachePath(path));
        if (await DecodeFileAsync(path, token).ConfigureAwait(false) is { } cover) return cover;

        int configuredSize = CoverLoadQueue.NormalizeSize(CoverLoadQueue.CoverSize);
        if (await DecodeThumbnailAsync(hash, configuredSize, token).ConfigureAwait(false) is { } preferred) return preferred;
        var commonSizes = CoverLoadQueue.GetThumbnailFallbackSizes(configuredSize);
        if (await DecodeAlternativesAsync(commonSizes).ConfigureAwait(false) is { } common) return common;
        var historical = await CoverLoadQueue.GetOtherCachedThumbnailSizesAsync(hash, configuredSize, commonSizes, token)
            .ConfigureAwait(false);
        return await DecodeAlternativesAsync(historical).ConfigureAwait(false);

        async Task<SoftwareBitmap?> DecodeAlternativesAsync(List<int> sizes)
        {
            foreach (int size in sizes)
                if (await DecodeThumbnailAsync(hash, size, token).ConfigureAwait(false) is { } thumbnail) return thumbnail;
            return null;
        }
    }

    private static async Task<SoftwareBitmap?> DecodeFileAsync(string? path, CancellationToken token)
    {
        try
        {
            if (File.Exists(path))
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    1, FileOptions.Asynchronous);
                if (CoverImageLimits.IsEncodedSizeSupported(file.Length))
                {
                    using var stream = file.AsRandomAccessStream();
                    var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (CoverImageLimits.IsSourceSizeSupported(decoder.PixelWidth, decoder.PixelHeight))
                        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                            ImageHelper.CreateLongestSideTransform(decoder.PixelWidth, decoder.PixelHeight, CoverSize),
                            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)
                            .AsTask().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException ||
            ((uint)ex.HResult & 0xffffff00u) == 0x88982f00u) { }
        return null;
    }

    private static async Task<SoftwareBitmap?> DecodeThumbnailAsync(string hash, int size, CancellationToken token)
    {
        CoverThumbnail.Pixels? pixels;
        if (size > CoverImageLimits.MaxOutputDimension)
        {
            var migrated = await CoverLoadQueue.MigrateLegacyThumbnailAsync(hash, size, token).ConfigureAwait(false);
            if (migrated is null) return null;
            pixels = CoverThumbnail.Resize(migrated, (int)CoverSize, token);
        }
        else
        {
            var (path, legacy) = CoverLoadQueue.GetThumbCachePaths(hash, size);
            pixels = await CoverThumbnail.TryReadAsync(path, (int)CoverSize, token).ConfigureAwait(false) ??
                await CoverThumbnail.TryReadAsync(legacy, (int)CoverSize, token).ConfigureAwait(false);
            if (pixels is null)
                return size <= CoverSize ? null : await DecodeFileAsync(path, token).ConfigureAwait(false) ??
                    await DecodeFileAsync(legacy, token).ConfigureAwait(false);
        }
        var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, pixels.Width, pixels.Height, BitmapAlphaMode.Premultiplied);
        try
        {
            bitmap.CopyFromBuffer(pixels.Bytes.AsBuffer());
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    internal static async Task<string?> PickPathAsync(WindowId owner, string suggestedName, CancellationToken token)
    {
        var picker = new FileSavePicker(owner)
        {
            SuggestedFileName = suggestedName,
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            DefaultFileExtension = ".png"
        };
        picker.FileTypeChoices.Add("PNG", [".png"]);
        return (await picker.PickSaveFileAsync().AsTask(token))?.Path;
    }

    internal static async Task SaveAsync(string path, SoftwareBitmap bitmap, CancellationToken token)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.part");
        try
        {
            token.ThrowIfCancellationRequested();
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.Asynchronous))
            using (var output = file.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask().ConfigureAwait(false);
                encoder.SetSoftwareBitmap(bitmap);
                // 分数缩放可能使取整后的位图短一两个像素，编码时补足固定 PNG 画幅。
                if (bitmap.PixelWidth != Width || bitmap.PixelHeight != Height)
                {
                    encoder.BitmapTransform.ScaledWidth = Width;
                    encoder.BitmapTransform.ScaledHeight = Height;
                }
                await encoder.FlushAsync().AsTask().ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            // 同目录重命名提交，原文件保持完整直到编码成功。
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

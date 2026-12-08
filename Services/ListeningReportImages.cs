using AnimatedWin2dControls.Impressionist;
using System.Runtime.InteropServices.WindowsRuntime;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services.WebDav;
using System;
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
        string path = ToolUtils.FindRawCachePath(hash);
        if (path.Length > 0 && !File.Exists(path)) path = ToolUtils.GetDisplayCoverCachePath(path);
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

        string thumbPath = CoverLoadQueue.GetThumbCachePath(hash, 150);
        var pixels = await CoverThumbnail.TryReadAsync(thumbPath, (int)CoverSize, token).ConfigureAwait(false);
        if (pixels is null) return null;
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

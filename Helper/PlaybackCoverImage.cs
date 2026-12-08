using AnimatedWin2dControls.Impressionist;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace WinUIMusicPlayer.Helper;

/// <summary>详情页与 SMTC 共用的封面文件。像素由 WIC 持有，不复制到托管大数组。</summary>
internal static class PlaybackCoverImage
{
    internal const uint MaxPixelSize = CoverImageLimits.MaxOutputDimension;
    internal const string CacheSuffix = "_display1536_v1.png";
    // 限制冷缓存下的原生解码峰值，并合并两个消费者对同一文件的首次生成。
    private static readonly SemaphoreSlim DecodeGate = new(1, 1);

    internal static string GetCachePath(string rawPath)
        => Path.Combine(Path.GetDirectoryName(rawPath)!,
            Path.GetFileNameWithoutExtension(rawPath) + CacheSuffix);

    internal static async Task<string> GetOrCreateAsync(string rawPath, CancellationToken token, string? generatedPath = null)
    {
        token.ThrowIfCancellationRequested();
        int generation = PlaybackCoverCache.Generation;
        string cachePath = generatedPath ?? GetCachePath(rawPath);
        if (IsCurrent(cachePath, rawPath)) return cachePath;

        await DecodeGate.WaitAsync(token).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            if (IsCurrent(cachePath, rawPath)) return cachePath;
            using var file = new FileStream(rawPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous);
            if (!CoverImageLimits.IsEncodedSizeSupported(file.Length)) throw new InvalidDataException("Unsupported cover size.");
            long originalSize = file.Length;
            DateTime originalWriteTime = File.GetLastWriteTimeUtc(file.SafeFileHandle);
            using var input = file.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(input).AsTask().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!CoverImageLimits.IsSourceSizeSupported(decoder.PixelWidth, decoder.PixelHeight))
                throw new InvalidDataException("Unsupported cover dimensions.");
            uint longest = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
            if (longest <= MaxPixelSize) return rawPath;

            var (width, height) = CoverImageLimits.LimitSize(decoder.PixelWidth, decoder.PixelHeight, MaxPixelSize, MaxPixelSize);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform
                {
                    ScaledWidth = width,
                    ScaledHeight = height,
                    InterpolationMode = BitmapInterpolationMode.Fant
                }, ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".part";
                using (var outputFile = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.Asynchronous))
                using (var output = outputFile.AsRandomAccessStream())
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output)
                        .AsTask().ConfigureAwait(false);
                    encoder.SetSoftwareBitmap(bitmap);
                    await encoder.FlushAsync().AsTask().ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                var current = new FileInfo(rawPath);
                if (!current.Exists || current.Length != originalSize || current.LastWriteTimeUtc != originalWriteTime)
                    throw new InvalidOperationException("The artwork changed during display cache generation.");
                if (!CoverImageLimits.IsEncodedSizeSupported(new FileInfo(temporary).Length))
                    throw new InvalidDataException("Display cover exceeds the encoded size limit.");
                return PlaybackCoverCache.TryPublish(temporary, cachePath, generation) ? cachePath : rawPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The bounded source remains usable when the cache location is read-only or busy.
                return rawPath;
            }
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            DecodeGate.Release();
        }
    }

    internal static bool IsCurrent(string cachePath, string rawPath)
    {
        try
        {
            return File.Exists(rawPath) && File.GetLastWriteTimeUtc(cachePath) >= File.GetLastWriteTimeUtc(rawPath) &&
                IsValidCache(cachePath);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static bool IsValidCache(string cachePath)
    {
        try
        {
            if (!File.Exists(cachePath)) return false;
            using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!CoverImageLimits.IsEncodedSizeSupported(stream.Length)) return false;
            Span<byte> header = stackalloc byte[24];
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504E470D0A1A0A ||
                BinaryPrimitives.ReadUInt64BigEndian(header[8..]) != 0x0000000D49484452) return false;
            uint width = BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
            uint height = BinaryPrimitives.ReadUInt32BigEndian(header[20..]);
            return width is > 0 and <= MaxPixelSize && height is > 0 and <= MaxPixelSize;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

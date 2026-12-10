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
    internal const string CacheSuffix = "_display1280_v2.png";
    internal const string LegacyCacheSuffix = "_display1536_v1.png";
    private const uint LegacyMaxPixelSize = 1536;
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
        if (IsReady(cachePath, rawPath)) return cachePath;

        await DecodeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsReady(cachePath, rawPath)) return cachePath;

            var original = new FileInfo(rawPath);
            original.Refresh();
            try
            {
                return await CreateDisplayAsync(rawPath, cachePath, generation, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsSourceReadFailure(ex))
            {
                // The previous display file may be the only readable copy of this source revision.
                string? legacy = FindExistingDisplayPath(cachePath, rawPath, allowCurrent: false);
                if (legacy is null) throw;
                return await CreateDisplayAsync(legacy, cachePath, generation, token, original).ConfigureAwait(false);
            }
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    private static async Task<string> CreateDisplayAsync(string sourcePath, string cachePath, int generation,
        CancellationToken token, FileInfo? unavailableRaw = null)
    {
        using var file = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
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
        if (unavailableRaw is null && longest <= MaxPixelSize)
        {
            // A successful header read can still precede a failed pixel decode. Probe only
            // when an old display could recover a damaged small source.
            if (FindExistingDisplayPath(cachePath, sourcePath, allowCurrent: false) is not null)
            {
                using var probe = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    new BitmapTransform { ScaledWidth = 1, ScaledHeight = 1 }, ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            return sourcePath;
        }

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

        string? temporary = null;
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
            var current = new FileInfo(sourcePath);
            if (!current.Exists || current.Length != originalSize || current.LastWriteTimeUtc != originalWriteTime ||
                (unavailableRaw is not null && !MatchesSource(unavailableRaw)))
                throw new InvalidOperationException("The artwork changed during display cache generation.");
            if (!CoverImageLimits.IsEncodedSizeSupported(new FileInfo(temporary).Length))
                throw new InvalidDataException("Display cover exceeds the encoded size limit.");
            return PlaybackCoverCache.TryPublish(temporary, cachePath, generation) ? cachePath : sourcePath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // SMTC can open the source when the cache location is read-only or busy.
            return sourcePath;
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool MatchesSource(FileInfo original)
    {
        var current = new FileInfo(original.FullName);
        return original.Exists == current.Exists &&
            (!current.Exists || original.Length == current.Length && original.LastWriteTimeUtc == current.LastWriteTimeUtc);
    }

    private static bool IsSourceReadFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException ||
        ((uint)ex.HResult & 0xffffff00u) == 0x88982f00u;

    internal static bool IsCurrent(string cachePath, string rawPath)
    {
        try
        {
            return File.Exists(rawPath) && IsValidCache(cachePath, File.GetLastWriteTimeUtc(rawPath));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsReady(string cachePath, string rawPath) =>
        File.Exists(rawPath) ? IsCurrent(cachePath, rawPath) : IsValidCache(cachePath);

    internal static string? GetDisplayCacheSuffix(string path) =>
        path.EndsWith(CacheSuffix, StringComparison.OrdinalIgnoreCase) ? CacheSuffix :
        path.EndsWith(LegacyCacheSuffix, StringComparison.OrdinalIgnoreCase) ? LegacyCacheSuffix : null;

    internal static string? GetLegacyCachePath(string cachePath) =>
        cachePath.EndsWith(CacheSuffix, StringComparison.OrdinalIgnoreCase)
            ? cachePath[..^CacheSuffix.Length] + LegacyCacheSuffix : null;

    internal static string? FindExistingDisplayPath(string cachePath, string? rawPath = null, bool allowCurrent = true)
    {
        try
        {
            DateTime sourceTime = rawPath is null ? DateTime.MinValue : File.GetLastWriteTimeUtc(rawPath);
            if (allowCurrent && IsValidCache(cachePath, MaxPixelSize, sourceTime)) return cachePath;
            string? legacy = GetLegacyCachePath(cachePath);
            return legacy is not null && IsValidCache(legacy, LegacyMaxPixelSize, sourceTime) ? legacy : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static bool IsValidCache(string cachePath, DateTime sourceTime = default) =>
        IsValidCache(cachePath, MaxPixelSize, sourceTime);

    private static bool IsValidCache(string cachePath, uint maxPixelSize, DateTime sourceTime = default)
    {
        try
        {
            if (!File.Exists(cachePath)) return false;
            using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length < 57 || !CoverImageLimits.IsEncodedSizeSupported(stream.Length) ||
                (sourceTime != default && File.GetLastWriteTimeUtc(stream.SafeFileHandle) < sourceTime)) return false;
            Span<byte> header = stackalloc byte[24];
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504E470D0A1A0A ||
                BinaryPrimitives.ReadUInt64BigEndian(header[8..]) != 0x0000000D49484452) return false;
            uint width = BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
            uint height = BinaryPrimitives.ReadUInt32BigEndian(header[20..]);
            if (width == 0 || height == 0 || width > maxPixelSize || height > maxPixelSize) return false;

            // A header can survive an interrupted write. Require the terminal PNG chunk as well.
            Span<byte> end = header[..12];
            stream.Seek(-end.Length, SeekOrigin.End);
            stream.ReadExactly(end);
            return BinaryPrimitives.ReadUInt32BigEndian(end) == 0 &&
                BinaryPrimitives.ReadUInt64BigEndian(end[4..]) == 0x49454e44ae426082UL;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

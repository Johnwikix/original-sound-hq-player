using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace AnimatedWin2dControls.Impressionist;

public enum PaletteAlgorithm : byte
{
    KMeansPP,
    OctTree,
}

public static class PaletteExtractor
{
    public static async Task<PaletteResult?> ExtractFromBmpCacheAsync(
        string bmpCachePath,
        PaletteAlgorithm algorithm = PaletteAlgorithm.KMeansPP,
        CancellationToken ct = default,
        bool deterministicInit = true)
    {
        var colorDict = await ImagePixelSampler.SampleFromBmpCacheAsync(bmpCachePath, 10, ct);
        if (colorDict is null || colorDict.Count == 0) return null;
        return RunAlgorithm(colorDict, 4, algorithm, deterministicInit);
    }

    public static async Task<PaletteResult?> ExtractFromImageBytesAsync(
        byte[] imageBytes,
        PaletteAlgorithm algorithm = PaletteAlgorithm.KMeansPP,
        CancellationToken ct = default,
        bool deterministicInit = true)
    {
        if (!CoverImageLimits.IsEncodedSizeSupported(imageBytes.Length)) return null;

        try
        {
            using var memStream = new MemoryStream(imageBytes, writable: false);
            using var rasStream = memStream.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(rasStream).AsTask(ct);

            const uint MaxSize = 200;
            uint srcW = decoder.PixelWidth, srcH = decoder.PixelHeight;
            if (!CoverImageLimits.IsSourceSizeSupported(srcW, srcH)) return null;
            var (dstW, dstH) = CoverImageLimits.LimitSize(srcW, srcH, MaxSize, MaxSize);

            ct.ThrowIfCancellationRequested();

            var pd = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                new BitmapTransform
                {
                    ScaledWidth = dstW,
                    ScaledHeight = dstH,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                },
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(ct);

            var pixels = pd.DetachPixelData();
            ct.ThrowIfCancellationRequested();

            if (pixels.Length != dstW * dstH * 4) return null;
            var colorDict = ImagePixelSampler.SampleBgra8Pixels(pixels, (int)dstW, (int)dstH, 10);
            if (colorDict.Count == 0) return null;

            return RunAlgorithm(colorDict, 4, algorithm, deterministicInit);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException ||
            ((uint)ex.HResult & 0xffffff00u) == 0x88982f00u)
        {
            return null;
        }
    }

    public static PaletteResult ExtractFromBgra8Pixels(
        ReadOnlySpan<byte> bgra8Pixels, int width, int height,
        PaletteAlgorithm algorithm = PaletteAlgorithm.KMeansPP,
        bool deterministicInit = true)
    {
        var colorDict = ImagePixelSampler.SampleBgra8Pixels(bgra8Pixels, width, height, 10);
        return RunAlgorithm(colorDict, 4, algorithm, deterministicInit);
    }

    private static PaletteResult RunAlgorithm(
        Dictionary<Vector3, int> colorDict, int clusterCount, PaletteAlgorithm algorithm,
        bool deterministicInit = true)
    {
        return algorithm switch
        {
            PaletteAlgorithm.OctTree => OctTreePaletteGenerator.CreatePalette(
                colorDict, clusterCount, ignoreWhite: false),
            _ => KMeansPaletteGenerator.CreatePalette(
                colorDict, clusterCount, ignoreWhite: false, toLab: true,
                useKMeansPP: true, deterministicInit: deterministicInit),
        };
    }
}

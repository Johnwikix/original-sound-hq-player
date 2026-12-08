using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AnimatedWin2dControls.Impressionist;

internal static class ImagePixelSampler
{
    public static Dictionary<Vector3, int> SampleBgra8Pixels(
        ReadOnlySpan<byte> bgra8Pixels,
        int width, int height,
        int stride = 10)
    {
        int pixelCount = width * height;
        int estimatedUnique = Math.Max(16, pixelCount / stride / 4);
        var dict = new Dictionary<Vector3, int>(estimatedUnique);

        for (int i = 0; i < pixelCount; i += stride)
        {
            int offset = i * 4;
            byte b = bgra8Pixels[offset];
            byte g = bgra8Pixels[offset + 1];
            byte r = bgra8Pixels[offset + 2];
            byte a = bgra8Pixels[offset + 3];
            if (a == 0) continue;

            var color = new Vector3(r, g, b);
            ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(dict, color, out _);
            count++;
        }

        return dict;
    }

    public static async Task<Dictionary<Vector3, int>?> SampleFromBmpCacheAsync(
        string bmpCachePath, int stride = 10, CancellationToken ct = default)
    {
        var pixels = await CoverThumbnail.TryReadAsync(bmpCachePath, CoverImageLimits.MaxOutputDimension, ct)
            .ConfigureAwait(false);
        return pixels is null ? null : SampleBgra8Pixels(pixels.Bytes, pixels.Width, pixels.Height, stride);
    }
}

using System;

namespace AnimatedWin2dControls.Impressionist;

public static class CoverImageLimits
{
    public const int MaxEncodedBytes = 16 * 1024 * 1024;
    public const int MaxOutputDimension = 1536;
    public const ulong MaxSourcePixels = 64_000_000;

    public static bool IsSourceSizeSupported(uint width, uint height) =>
        width > 0 && height > 0 && (ulong)width * height <= MaxSourcePixels;

    public static bool IsEncodedSizeSupported(long bytes) => bytes is > 0 and <= MaxEncodedBytes;

    public static (uint Width, uint Height) LimitSize(uint width, uint height, uint maxWidth, uint maxHeight)
    {
        if (!IsSourceSizeSupported(width, height)) throw new ArgumentOutOfRangeException(nameof(width));
        maxWidth = maxWidth == 0 ? MaxOutputDimension : Math.Min(maxWidth, MaxOutputDimension);
        maxHeight = maxHeight == 0 ? MaxOutputDimension : Math.Min(maxHeight, MaxOutputDimension);
        double scale = Math.Min(1.0, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        return (Math.Max(1u, (uint)Math.Round(width * scale)), Math.Max(1u, (uint)Math.Round(height * scale)));
    }
}

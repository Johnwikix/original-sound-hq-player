#nullable enable

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AnimatedWin2dControls.Impressionist;

/// <summary>Reads the exact top-down premultiplied BGRA layout used by the thumbnail cache.</summary>
public static class CoverThumbnail
{
    private const int HeaderLength = 54;
    public const int LegacyMaxDimension = 1536;

    public sealed record Pixels(int Width, int Height, byte[] Bytes);

    public static Task<Pixels?> TryReadAsync(string path, int maxDimension, CancellationToken token)
    {
        int limit = Math.Min(maxDimension, CoverImageLimits.MaxOutputDimension);
        return ReadAsync(path, limit, limit, token);
    }

    public static Task<Pixels?> TryReadLegacyResizedAsync(string path, int maxDimension, CancellationToken token) =>
        ReadAsync(path, LegacyMaxDimension, Math.Min(maxDimension, CoverImageLimits.MaxOutputDimension), token);

    private static async Task<Pixels?> ReadAsync(string path, int sourceLimit, int outputLimit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(path) || outputLimit <= 0) return null;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 1, useAsync: true);
            var header = ArrayPool<byte>.Shared.Rent(HeaderLength);
            try
            {
                if (stream.Length < HeaderLength + 4) return null;
                await stream.ReadExactlyAsync(header.AsMemory(0, HeaderLength), token).ConfigureAwait(false);
                if (!TryReadHeader(header, stream.Length, sourceLimit, out int width, out int height)) return null;
                if (Math.Max(width, height) > outputLimit)
                    return await ResizeAsync(stream, width, height, outputLimit, token).ConfigureAwait(false);
                var bytes = GC.AllocateUninitializedArray<byte>(width * height * 4);
                await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                return new(width, height, bytes);
            }
            finally { ArrayPool<byte>.Shared.Return(header); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool IsValidCache(string path, DateTime earliestWrite)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length < HeaderLength + 4 || File.GetLastWriteTimeUtc(stream.SafeFileHandle) < earliestWrite)
                return false;
            Span<byte> header = stackalloc byte[HeaderLength];
            stream.ReadExactly(header);
            return TryReadHeader(header, stream.Length, CoverImageLimits.MaxOutputDimension, out _, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static Pixels Resize(Pixels source, int maxDimension, CancellationToken token)
    {
        if (Math.Max(source.Width, source.Height) <= maxDimension) return source;
        var (scaledWidth, scaledHeight) = CoverImageLimits.LimitSize((uint)source.Width, (uint)source.Height,
            (uint)maxDimension, (uint)maxDimension);
        int width = (int)scaledWidth, height = (int)scaledHeight, sourceStride = source.Width * 4;
        var pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        double xScale = (double)source.Width / width;
        double yScale = (double)source.Height / height;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            double sourceY = Math.Min((y + 0.5) * yScale - 0.5, source.Height - 1);
            int top = (int)sourceY;
            int bottom = Math.Min(top + 1, source.Height - 1);
            ScaleRow(source.Bytes.AsSpan(top * sourceStride, sourceStride), source.Bytes.AsSpan(bottom * sourceStride, sourceStride),
                pixels.AsSpan(y * width * 4, width * 4), xScale, source.Width, sourceY - top);
        }
        return new(width, height, pixels);
    }

    private static async Task<Pixels> ResizeAsync(FileStream stream, int sourceWidth, int sourceHeight,
        int limit, CancellationToken token)
    {
        var (scaledWidth, scaledHeight) = CoverImageLimits.LimitSize((uint)sourceWidth, (uint)sourceHeight, (uint)limit, (uint)limit);
        int width = (int)scaledWidth, height = (int)scaledHeight;
        int stride = sourceWidth * 4;
        var pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        // The old BMP stores premultiplied channels. Interpolating those channels directly
        // preserves transparency and needs only two source rows at a time.
        byte[] upper = ArrayPool<byte>.Shared.Rent(stride);
        byte[] lower = ArrayPool<byte>.Shared.Rent(stride);
        try
        {
            int previousLower = -1;
            double xScale = (double)sourceWidth / width;
            double yScale = (double)sourceHeight / height;
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                double sourceY = Math.Min((y + 0.5) * yScale - 0.5, sourceHeight - 1);
                int top = (int)sourceY;
                int bottom = Math.Min(top + 1, sourceHeight - 1);
                if (top == previousLower)
                    (upper, lower) = (lower, upper);
                else
                    await ReadRowAsync(upper, top).ConfigureAwait(false);
                if (bottom != top)
                    await ReadRowAsync(lower, bottom).ConfigureAwait(false);
                previousLower = bottom == top ? -1 : bottom;

                var row = pixels.AsSpan(y * width * 4, width * 4);
                ScaleRow(upper, bottom == top ? upper : lower, row, xScale, sourceWidth, sourceY - top);
            }
            return new(width, height, pixels);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(upper);
            ArrayPool<byte>.Shared.Return(lower);
        }

        ValueTask ReadRowAsync(byte[] buffer, int row)
        {
            stream.Position = HeaderLength + (long)row * stride;
            return stream.ReadExactlyAsync(buffer.AsMemory(0, stride), token);
        }
    }

    private static void ScaleRow(ReadOnlySpan<byte> upper, ReadOnlySpan<byte> lower, Span<byte> target,
        double xScale, int sourceWidth, double yWeight)
    {
        for (int x = 0; x < target.Length / 4; x++)
        {
            double sourceX = Math.Min((x + 0.5) * xScale - 0.5, sourceWidth - 1);
            int left = (int)sourceX;
            double xWeight = sourceX - left;
            int right = Math.Min(left + 1, sourceWidth - 1) * 4;
            left *= 4;
            for (int channel = 0; channel < 4; channel++)
            {
                double top = upper[left + channel] + (upper[right + channel] - upper[left + channel]) * xWeight;
                double bottom = lower[left + channel] + (lower[right + channel] - lower[left + channel]) * xWeight;
                target[x * 4 + channel] = (byte)(top + (bottom - top) * yWeight + 0.5);
            }
        }
    }

    private static bool TryReadHeader(ReadOnlySpan<byte> header, long length, int maxDimension, out int width, out int height)
    {
        width = BinaryPrimitives.ReadInt32LittleEndian(header[18..]);
        int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(header[22..]);
        height = 0;
        if (width <= 0 || width > maxDimension || signedHeight >= 0 || signedHeight < -maxDimension) return false;
        height = -signedHeight;
        int pixelBytes = width * height * 4;
        return length == HeaderLength + pixelBytes &&
            header[0] == (byte)'B' && header[1] == (byte)'M' &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[2..]) == length &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[6..]) == 0 &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[10..]) == HeaderLength &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[14..]) == 40 &&
            BinaryPrimitives.ReadUInt16LittleEndian(header[26..]) == 1 &&
            BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) == 32 &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[30..]) == 0 &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[34..]) == pixelBytes;
    }

    public static async Task WriteAsync(string path, Pixels pixels, Action<string, string> publish, CancellationToken token)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, bufferSize: 1, useAsync: true))
            {
                Span<byte> header = stackalloc byte[HeaderLength];
                header.Clear();
                header[0] = (byte)'B';
                header[1] = (byte)'M';
                BinaryPrimitives.WriteInt32LittleEndian(header[2..], HeaderLength + pixels.Bytes.Length);
                BinaryPrimitives.WriteInt32LittleEndian(header[10..], HeaderLength);
                BinaryPrimitives.WriteInt32LittleEndian(header[14..], 40);
                BinaryPrimitives.WriteInt32LittleEndian(header[18..], pixels.Width);
                BinaryPrimitives.WriteInt32LittleEndian(header[22..], -pixels.Height);
                BinaryPrimitives.WriteUInt16LittleEndian(header[26..], 1);
                BinaryPrimitives.WriteUInt16LittleEndian(header[28..], 32);
                BinaryPrimitives.WriteInt32LittleEndian(header[34..], pixels.Bytes.Length);
                stream.Write(header);
                await stream.WriteAsync(pixels.Bytes, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            publish(temporary, path);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

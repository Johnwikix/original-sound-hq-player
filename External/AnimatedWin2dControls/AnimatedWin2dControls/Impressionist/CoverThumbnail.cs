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

    public sealed record Pixels(int Width, int Height, byte[] Bytes);

    public static async Task<Pixels?> TryReadAsync(string path, int maxDimension, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 1, useAsync: true);
            var header = ArrayPool<byte>.Shared.Rent(HeaderLength);
            try
            {
                if (stream.Length < HeaderLength + 4) return null;
                await stream.ReadExactlyAsync(header.AsMemory(0, HeaderLength), token).ConfigureAwait(false);
                if (!TryReadHeader(header, stream.Length, maxDimension, out int width, out int height)) return null;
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

    private static bool TryReadHeader(ReadOnlySpan<byte> header, long length, int maxDimension, out int width, out int height)
    {
        width = BinaryPrimitives.ReadInt32LittleEndian(header[18..]);
        int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(header[22..]);
        maxDimension = Math.Min(maxDimension, CoverImageLimits.MaxOutputDimension);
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

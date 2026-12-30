using System.Buffers;
using System.Buffers.Binary;
using VisionPlatform.Contracts.Images;

namespace VisionPlatform.Imaging;

/// <summary>VFB1 local binary input. A clean end between frames is distinct from a truncated frame.</summary>
public static class RawFrameStream
{
    public static async ValueTask<(long Sequence, ImageFrame Image)?> ReadAsync(
        Stream stream, CancellationToken ct = default)
    {
        var header = new byte[32];
        if (await stream.ReadAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false) == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), ct).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("VFB1"u8)) throw new InvalidDataException("Expected a VFB1 frame header.");
        int Field(int offset) => BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset));
        int width = Field(4), height = Field(8), stride = Field(12), length = Field(20);
        var format = Field(16) switch
        {
            0 => PixelFormat.Mono8, 1 => PixelFormat.BayerRG8, 2 => PixelFormat.BayerGB8,
            3 => PixelFormat.RGB8, 4 => PixelFormat.BGR8,
            _ => throw new InvalidDataException("Unsupported VFB1 pixel format.")
        };
        var sequence = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24));
        var limit = format == PixelFormat.Mono8 ? ImageFile.MaximumLargeGrayPngPixels : ImageFile.DefaultMaximumPixels;
        if (width is < 1 or > 65536 || height is < 1 or > 65536 || (long)width * height > limit)
            throw new InvalidDataException($"VFB1 image {width}x{height} exceeds the supported dimensions.");
        var rowBytes = width * format.BytesPerPixel();
        if (stride < rowBytes || stride > 1024 * 1024 || (long)stride * height != length || length > 1 << 30)
            throw new InvalidDataException("Invalid VFB1 stride or payload size.");

        // Copy whole rows in bounded blocks, dropping source padding. Never hold a second full frame.
        ct.ThrowIfCancellationRequested();
        using var builder = new ImageFrameBuilder(width, height, format);
        var blockRows = Math.Min(height, (1024 * 1024) / stride);
        var buffer = ArrayPool<byte>.Shared.Rent(blockRows * stride);
        try
        {
            for (var first = 0; first < height; first += blockRows)
            {
                var rows = Math.Min(blockRows, height - first);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, rows * stride), ct).ConfigureAwait(false);
                for (var i = 0; i < rows; i++)
                    buffer.AsSpan(i * stride, rowBytes).CopyTo(builder.GetRowSpan(first + i));
            }
            ct.ThrowIfCancellationRequested();
            return (sequence, builder.Build());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}

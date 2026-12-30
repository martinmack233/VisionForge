using VisionPlatform.Contracts.Images;
using VisionPlatform.Imaging;
using Xunit;

namespace VisionPlatform.Imaging.Tests;

public sealed class RawFrameStreamTests
{
    private static byte[] Packet(int width, int height, int stride, int format, int length, long sequence, params byte[] pixels)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("VFB1"u8);
        writer.Write(width); writer.Write(height); writer.Write(stride);
        writer.Write(format); writer.Write(length); writer.Write(sequence);
        writer.Write(pixels);
        return stream.ToArray();
    }

    [Fact]
    public async Task BackToBackFramesUseTheirOwnStrideDimensionsFormatAndSequence()
    {
        var first = Packet(2, 2, 3, 0, 6, 1, 9, 8, 255, 7, 6, 255);
        var second = Packet(1, 1, 3, 4, 3, 4294967297, 2, 3, 4);
        using var stream = new MemoryStream([.. first, .. second]);
        var a = (await RawFrameStream.ReadAsync(stream))!.Value;
        using var gray = a.Image;
        Assert.Equal((1L, 2, 2, PixelFormat.Mono8), (a.Sequence, gray.Width, gray.Height, gray.PixelFormat));
        using var pixels = gray.Lease();
        Assert.Equal(new byte[] { 7, 6 }, pixels.GetRowSpan(1).ToArray());
        var b = (await RawFrameStream.ReadAsync(stream))!.Value;
        using var bgr = b.Image;
        Assert.Equal((4294967297L, 1, 1, PixelFormat.BGR8), (b.Sequence, bgr.Width, bgr.Height, bgr.PixelFormat));
        using var colors = bgr.Lease();
        Assert.Equal(new byte[] { 2, 3, 4 }, colors.GetRowSpan(0).ToArray());
        Assert.Null(await RawFrameStream.ReadAsync(stream));
    }

    [Theory]
    [InlineData(0, 2, 1, 0, 2)]
    [InlineData(16385, 65536, 16385, 0, 1073807360)]
    [InlineData(1, 65537, 1, 0, 65537)]
    [InlineData(1, 1, 1, 5, 1)]
    [InlineData(1, 1, 2, 3, 2)]
    [InlineData(2, 3, 2, 0, 5)]
    [InlineData(1, 1, int.MaxValue, 0, int.MaxValue)]
    public async Task InvalidMetadataRejectedBeforeReadingPixels(int w, int h, int stride, int format, int size)
    {
        using var stream = new MemoryStream(Packet(w, h, stride, format, size, 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => RawFrameStream.ReadAsync(stream).AsTask());
    }

    [Fact]
    public async Task TruncatedFrameAndCancellationNeverPublishPixels()
    {
        var before = FrameHandle.ActiveBytes;
        var incomplete = Packet(2, 2, 2, 0, 4, 1, 7, 8, 9);
        foreach (var data in new[] { incomplete[..17], incomplete })
        {
            using var stream = new MemoryStream(data);
            await Assert.ThrowsAsync<EndOfStreamException>(() => RawFrameStream.ReadAsync(stream).AsTask());
        }
        using var cancelled = new MemoryStream(incomplete);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RawFrameStream.ReadAsync(cancelled, new(true)).AsTask());
        Assert.Equal(before, FrameHandle.ActiveBytes);
    }
}

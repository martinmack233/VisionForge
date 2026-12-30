using System.Buffers.Binary;
using System.IO.Compression;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Imaging;
using Xunit;

namespace VisionPlatform.Imaging.Tests;

public sealed class LargeGrayPngTests
{
    [Theory]
    [InlineData(16384, 50000)]
    [InlineData(16384, 65536)]
    public void TallGrayPngPassesSizeCheckAndReachesDecoder(int width, int height)
    {
        // Stop before IDAT so testing a 1 GiB header needs no large allocation.
        var path = Path.GetTempFileName();
        try
        {
            using (var file = File.Create(path)) WriteHeader(file, width, height);
            var truncated = Assert.Throws<InvalidDataException>(() => ImageFile.LoadBounded(path));
            Assert.IsType<EndOfStreamException>(truncated.InnerException);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(16385, 65536, 0, 0, "1073741824")]
    [InlineData(16383, 65537, 0, 0, "65536")]
    [InlineData(16384, 50000, 2, 0, "100000000")]
    [InlineData(16384, 50000, 0, 1, "100000000")]
    public void OversizedOrNonStreamingPngStillFailsBeforeDecode(
        int width, int height, byte colorType, byte interlace, string limit)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var file = File.Create(path)) WriteHeader(file, width, height, colorType, interlace);
            var error = Assert.Throws<InvalidDataException>(() => ImageFile.LoadBounded(path));
            Assert.Contains(limit, error.Message);
            Assert.Null(error.InnerException);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void StreamingDecodePreservesBottomRowAndChecksBudgetAndCrc()
    {
        const int width = 3072, height = 32769;
        var directory = Directory.CreateTempSubdirectory("vision-large-png-");
        var path = Path.Combine(directory.FullName, "灰度.png");
        var before = FrameHandle.ActiveBytes;
        try
        {
            var encoded = MakePng(width, height);
            File.WriteAllBytes(path, encoded);
            Assert.Contains("99000000", Assert.Throws<InvalidDataException>(() =>
                ImageFile.LoadBounded(path, maximumPixels: 99_000_000)).Message);
            Assert.Equal(before, FrameHandle.ActiveBytes);
            using (var image = ImageFile.LoadBounded(path))
            {
                Assert.Equal((width, height, PixelFormat.Mono8), (image.Width, image.Height, image.PixelFormat));
                Assert.Equal(before + (long)width * height, FrameHandle.ActiveBytes);
                using var view = image.CreateView(width - 2, height - 1, 2, 1);
                using var pixels = view.Lease();
                Assert.Equal(new byte[] { 5, 6 }, pixels.GetRowSpan(0).ToArray());
            }
            Assert.Equal(before, FrameHandle.ActiveBytes);

            encoded[^13] ^= 1; // CRC of the second IDAT immediately before the 12-byte IEND.
            File.WriteAllBytes(path, encoded);
            Assert.Contains("CRC", Assert.Throws<InvalidDataException>(() => ImageFile.LoadBounded(path)).Message);
            Assert.Equal(before, FrameHandle.ActiveBytes);
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(directory.FullName);
        }
    }

    private static byte[] MakePng(int width, int height)
    {
        using var data = new MemoryStream();
        using (var compress = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[width + 1];
            for (var x = 0; x < width; x++) row[x + 1] = (byte)(x & 255);
            compress.Write(row);
            Array.Clear(row);
            row[0] = 2; // Up, copying the stored row without allocating further fixtures.
            for (var y = 1; y < height - 1; y++) compress.Write(row);
            row.AsSpan().Fill(1); // Sub.
            row[1] = 7;
            compress.Write(row);
        }

        using var png = new MemoryStream();
        WriteHeader(png, width, height);
        var bytes = data.ToArray();
        Chunk(png, "IDAT"u8, bytes.AsSpan(0, bytes.Length / 2));
        Chunk(png, "IDAT"u8, bytes.AsSpan(bytes.Length / 2));
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteHeader(Stream png, int width, int height, byte colorType = 0, byte interlace = 0)
    {
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = colorType;
        header[12] = interlace;
        Chunk(png, "IHDR"u8, header);
    }

    private static void Chunk(Stream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> bytes)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, bytes.Length);
        png.Write(word);
        png.Write(type);
        png.Write(bytes);
        var crc = uint.MaxValue;
        Append(type);
        Append(bytes);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        png.Write(word);

        void Append(ReadOnlySpan<byte> content)
        {
            foreach (var value in content)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0);
            }
        }
    }
}

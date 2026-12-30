using System.Buffers.Binary;

namespace VisionPlatform.Imaging;

// Read dimensions before invoking the native decoder. Format acceptance and decoded shape are checked separately.
internal static class ImageHeader
{
    internal readonly record struct Dimensions(long Width, long Height, bool IsStreamableGrayPng = false);

    public static Dimensions Read(Stream file, string path, CancellationToken ct)
    {
        try
        {
            Span<byte> header = stackalloc byte[8];
            file.ReadExactly(header[..4]);
            file.Position = 0;
            if (header[..4].SequenceEqual(new byte[] { 137, 80, 78, 71 })) return Png(file);
            if (header[..2].SequenceEqual("BM"u8)) return Other(Bmp(file));
            if (header[0] == 255 && header[1] == 216) return Other(Jpeg(file, ct));
            if (header[..2].SequenceEqual("II"u8) || header[..2].SequenceEqual("MM"u8)) return Other(Tiff(file, ct));
            if (Path.GetExtension(path).ToLowerInvariant() is ".png" or ".bmp" or ".jpg" or ".jpeg" or ".tif" or ".tiff")
                throw new InvalidDataException("图像文件头损坏或与扩展名不匹配。");
            throw new NotSupportedException("未知或不支持的图像格式。支持 PNG、BMP、JPEG 和经典 TIFF。");
        }
        catch (EndOfStreamException e) { throw new InvalidDataException("图像文件头截断或已损坏。", e); }

        static Dimensions Other((long Width, long Height) size) => new(size.Width, size.Height);
    }

    private static Dimensions Png(Stream file)
    {
        Span<byte> h = stackalloc byte[33];
        file.ReadExactly(h);
        if (!h[..8].SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 }) ||
            BinaryPrimitives.ReadUInt32BigEndian(h[8..]) != 13 || !h[12..16].SequenceEqual("IHDR"u8))
            throw new InvalidDataException("PNG 文件头无效。");
        if (h[24] != 8 || h[25] is not (0 or 2 or 3))
            throw new NotSupportedException("PNG 只支持 8 位灰度、RGB 或解码为三通道的索引色。");
        if (h[26] != 0 || h[27] != 0 || h[28] > 1 ||
            GrayPngDecoder.UpdateCrc(uint.MaxValue, h[12..29]) != ~BinaryPrimitives.ReadUInt32BigEndian(h[29..]))
            throw new InvalidDataException("PNG 文件头的方法或 CRC 校验无效。");
        return new(BinaryPrimitives.ReadUInt32BigEndian(h[16..]), BinaryPrimitives.ReadUInt32BigEndian(h[20..]), h[25] == 0 && h[28] == 0);
    }

    private static (long, long) Bmp(Stream file)
    {
        Span<byte> h = stackalloc byte[30];
        file.ReadExactly(h[..18]);
        var dib = BinaryPrimitives.ReadUInt32LittleEndian(h[14..]);
        if (dib == 12)
        {
            file.ReadExactly(h[18..26]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(h[24..]) is not (8 or 24)) throw new NotSupportedException("BMP 只支持 8 位索引/灰度或 24 位彩色。");
            return (BinaryPrimitives.ReadUInt16LittleEndian(h[18..]), BinaryPrimitives.ReadUInt16LittleEndian(h[20..]));
        }
        if (dib < 40) throw new InvalidDataException("BMP DIB 文件头无效。");
        file.ReadExactly(h[18..]);
        if (BinaryPrimitives.ReadUInt16LittleEndian(h[28..]) is not (8 or 24)) throw new NotSupportedException("BMP 只支持 8 位索引/灰度或 24 位彩色。");
        return (BinaryPrimitives.ReadInt32LittleEndian(h[18..]), Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(h[22..])));
    }

    private static (long, long) Jpeg(Stream file, CancellationToken ct)
    {
        file.Position = 2;
        Span<byte> data = stackalloc byte[6];
        for (var segment = 0; segment < 65536; segment++)
        {
            ct.ThrowIfCancellationRequested();
            if (Byte() != 255) break;
            int marker;
            do { marker = Byte(); } while (marker == 255);
            if (marker is 0xDA or 0xD9) break;
            if (marker == 1 || marker is >= 0xD0 and <= 0xD7) continue;
            file.ReadExactly(data[..2]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(data);
            if (length < 2 || length - 2 > file.Length - file.Position) break;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (length < 8) break;
                file.ReadExactly(data);
                if (data[0] != 8 || data[5] is not (1 or 3))
                    throw new NotSupportedException("JPEG 只支持 8 位灰度或三通道。");
                return (BinaryPrimitives.ReadUInt16BigEndian(data[3..]), BinaryPrimitives.ReadUInt16BigEndian(data[1..]));
            }
            file.Position += length - 2;
        }
        throw new InvalidDataException("JPEG 文件头中缺少有效的尺寸段。");
        int Byte() => file.ReadByte() is var b && b >= 0 ? b : throw new EndOfStreamException();
    }

    private static (long, long) Tiff(Stream file, CancellationToken ct)
    {
        Span<byte> h = stackalloc byte[12];
        file.ReadExactly(h[..8]);
        var little = h[0] == (byte)'I';
        ushort Read16(ReadOnlySpan<byte> v) => little ? BinaryPrimitives.ReadUInt16LittleEndian(v) : BinaryPrimitives.ReadUInt16BigEndian(v);
        uint Read32(ReadOnlySpan<byte> v) => little ? BinaryPrimitives.ReadUInt32LittleEndian(v) : BinaryPrimitives.ReadUInt32BigEndian(v);
        if (Read16(h[2..]) != 42) throw new NotSupportedException("仅支持经典 TIFF 的首张图像。");
        var offset = Read32(h[4..]);
        if (offset < 8 || offset > file.Length - 2) throw new InvalidDataException("TIFF 图像目录无效。");
        file.Position = offset;
        file.ReadExactly(h[..2]);
        var count = Read16(h);
        uint width = 0, height = 0;
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            file.ReadExactly(h);
            var tag = Read16(h);
            var type = Read16(h[2..]);
            if (tag is not (256 or 257) || type is not (3 or 4) || Read32(h[4..]) != 1) continue;
            uint value = type == 3 ? Read16(h[8..]) : Read32(h[8..]);
            if (tag == 256) width = value;
            else height = value;
        }
        if (width == 0 || height == 0) throw new InvalidDataException("TIFF 图像目录缺少尺寸。");
        return (width, height);
    }
}

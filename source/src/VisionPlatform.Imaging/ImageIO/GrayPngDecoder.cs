using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using VisionPlatform.Contracts.Images;

namespace VisionPlatform.Imaging;

/// <summary>Decodes non-interlaced grayscale PNG scanlines directly into the owned frame.</summary>
internal static class GrayPngDecoder
{
    public static ImageFrame Decode(Stream file, int width, int height, CancellationToken ct)
    {
        try
        {
            using var data = new ImageData(file, ct); // The caller has already validated and consumed IHDR.
            using var inflater = new ZLibStream(data, CompressionMode.Decompress, leaveOpen: true);
            using var frame = new ImageFrameBuilder(width, height, PixelFormat.Mono8);
            Span<byte> filter = stackalloc byte[1];
            for (var y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                inflater.ReadExactly(filter);
                var row = frame.GetRowSpan(y);
                inflater.ReadExactly(row);
                Unfilter(row, y == 0 ? default : frame.GetRowSpan(y - 1), filter[0]);
            }
            if (inflater.Read(filter) != 0) throw new InvalidDataException("PNG 解码行数超出文件头声明。");
            data.Finish();
            ct.ThrowIfCancellationRequested();
            return frame.Build();
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("PNG 图像数据截断或行数与文件头不一致。", ex); }
    }

    private static void Unfilter(Span<byte> row, ReadOnlySpan<byte> previous, int filter)
    {
        if (filter > 4) throw new InvalidDataException("PNG 行过滤类型无效。");
        if (filter == 0) return;
        if (previous.IsEmpty)
        {
            if (filter == 2) return;
            if (filter == 4) filter = 1;
            if (filter == 3)
            {
                for (var x = 1; x < row.Length; x++) row[x] = (byte)(row[x] + (row[x - 1] >> 1));
                return;
            }
        }
        switch (filter)
        {
            case 1:
                for (var x = 1; x < row.Length; x++) row[x] = (byte)(row[x] + row[x - 1]);
                break;
            case 2:
                var i = 0;
                for (; i <= row.Length - Vector<byte>.Count; i += Vector<byte>.Count)
                    (new Vector<byte>(row[i..]) + new Vector<byte>(previous[i..])).CopyTo(row[i..]);
                for (; i < row.Length; i++) row[i] = (byte)(row[i] + previous[i]);
                break;
            case 3:
                row[0] = (byte)(row[0] + (previous[0] >> 1));
                for (var x = 1; x < row.Length; x++) row[x] = (byte)(row[x] + ((row[x - 1] + previous[x]) >> 1));
                break;
            case 4:
                row[0] = (byte)(row[0] + previous[0]);
                for (var x = 1; x < row.Length; x++)
                {
                    var left = row[x - 1];
                    var above = previous[x];
                    var upperLeft = previous[x - 1];
                    var pa = Math.Abs(above - upperLeft);
                    var pb = Math.Abs(left - upperLeft);
                    var pc = Math.Abs(left + above - 2 * upperLeft);
                    row[x] = (byte)(row[x] + (pa <= pb && pa <= pc ? left : pb <= pc ? above : upperLeft));
                }
                break;
        }
    }

    private static readonly uint[] CrcTable = CreateCrcTable();
    private static uint[] CreateCrcTable()
    {
        var table = new uint[256 * 8];
        for (var i = 0; i < 256; i++)
        {
            var value = (uint)i;
            for (var bit = 0; bit < 8; bit++) value = (value >> 1) ^ ((value & 1) != 0 ? 0xedb88320u : 0);
            table[i] = value;
        }
        for (var row = 1; row < 8; row++)
            for (var i = 0; i < 256; i++)
            {
                var value = table[(row - 1) * 256 + i];
                table[row * 256 + i] = table[value & 255] ^ (value >> 8);
            }
        return table;
    }

    internal static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        var table = CrcTable;
        while (bytes.Length >= 8)
        {
            var first = BinaryPrimitives.ReadUInt32LittleEndian(bytes) ^ crc;
            crc = table[1792 + (first & 255)] ^ table[1536 + ((first >> 8) & 255)] ^
                  table[1280 + ((first >> 16) & 255)] ^ table[1024 + (first >> 24)] ^
                  table[768 + bytes[4]] ^ table[512 + bytes[5]] ^ table[256 + bytes[6]] ^ table[bytes[7]];
            bytes = bytes[8..];
        }
        foreach (var b in bytes) crc = table[(crc ^ b) & 255] ^ (crc >> 8);
        return crc;
    }

    /// <summary>Exposes just the contiguous IDAT payloads, checking each PNG chunk as it is consumed.</summary>
    private sealed class ImageData : Stream
    {
        private const uint Idat = 0x49444154, Iend = 0x49454e44, Transparency = 0x74524e53;
        private readonly Stream _file;
        private readonly CancellationToken _ct;
        private readonly byte[] _discard = new byte[16 * 1024];
        private uint _type, _crc;
        private int _remaining;

        public ImageData(Stream file, CancellationToken ct)
        {
            _file = file; _ct = ct;
            ReadHeader();
            while (_type != Idat) SkipAncillary();
        }

        public override int Read(Span<byte> buffer)
        {
            _ct.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            while (_type == Idat && _remaining == 0)
            {
                CheckCrc();
                ReadHeader();
            }
            // A valid zlib stream reaches its end marker without asking for input beyond IDAT.
            if (_type != Idat) throw new EndOfStreamException();
            var count = Math.Min(buffer.Length, _remaining);
            Consume(buffer[..count]);
            return count;
        }

        public void Finish()
        {
            while (_type == Idat)
            {
                if (_remaining != 0) throw new InvalidDataException("PNG IDAT 在 zlib 结束后仍有数据。");
                CheckCrc();
                ReadHeader();
            }
            while (_type != Iend) SkipAncillary();
            if (_remaining != 0) throw new InvalidDataException("PNG IEND 长度无效。");
            CheckCrc();
            if (_file.Position != _file.Length) throw new InvalidDataException("PNG IEND 后仍有数据。");
        }

        private void ReadHeader()
        {
            _ct.ThrowIfCancellationRequested();
            Span<byte> header = stackalloc byte[8];
            _file.ReadExactly(header);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length > int.MaxValue || length + 4L > _file.Length - _file.Position)
                throw new InvalidDataException("PNG 数据块长度无效。");
            _remaining = (int)length;
            _type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            _crc = UpdateCrc(uint.MaxValue, header[4..]);
        }

        private void SkipAncillary()
        {
            if (_type == Transparency) throw new NotSupportedException("超大灰度 PNG 不支持透明度。");
            if ((_type & 0x20000000) == 0) throw new InvalidDataException("PNG 数据块顺序无效或包含不支持的关键块。");
            while (_remaining > 0)
            {
                _ct.ThrowIfCancellationRequested();
                Consume(_discard.AsSpan(0, Math.Min(_discard.Length, _remaining)));
            }
            CheckCrc();
            ReadHeader();
        }

        private void Consume(Span<byte> data)
        {
            _file.ReadExactly(data);
            _crc = UpdateCrc(_crc, data);
            _remaining -= data.Length;
        }

        private void CheckCrc()
        {
            Span<byte> expected = stackalloc byte[4];
            _file.ReadExactly(expected);
            if (_crc != ~BinaryPrimitives.ReadUInt32BigEndian(expected))
                throw new InvalidDataException("PNG 数据块 CRC 校验失败。");
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

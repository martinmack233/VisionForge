using OpenCvSharp;
using VisionPlatform.Contracts.Images;

namespace VisionPlatform.Imaging;

public static class ImageFile
{
    /// <summary>Read local dimensions without allocating a decoded frame. Decoding may have additional constraints.</summary>
    public static (int Width, int Height) ReadDimensions(string path, CancellationToken ct = default)
    {
        if (OperatingSystem.IsWindows() && Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("读取图像需要本地路径。");
        ct.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var size = ImageHeader.Read(file, path, ct);
        return (checked((int)size.Width), checked((int)size.Height));
    }

    /// <summary>Decode with original depth; rejects unsupported 16-bit/alpha images. Raw Bayer requires an explicit format.</summary>
    public static ImageFrame Load(string path, PixelFormat? desired = null)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Image resource is missing.", path);
        // OpenCV's Windows filename APIs fail at MAX_PATH. A short template manifest
        // can still point to a longer content-addressed PNG after project relocation.
        if (NeedsManagedFileIo(path)) return LoadBounded(path, desired);
        using var decoded = Cv2.ImRead(path, ImreadModes.Unchanged);
        return ConvertDecoded(decoded, path, desired);
    }

    private static bool NeedsManagedFileIo(string path) =>
        OperatingSystem.IsWindows() && Path.GetFullPath(path).Length >= 260;

    private static ImageFrame ConvertDecoded(Mat decoded, string path, PixelFormat? desired)
    {
        if (decoded.Empty()) throw new InvalidDataException($"Unable to decode image: {path}");
        if (decoded.Depth() != MatType.CV_8U || decoded.Channels() is not (1 or 3))
            throw new NotSupportedException("Only 8-bit mono or three-channel images are supported.");
        if (desired is PixelFormat.BayerRG8 or PixelFormat.BayerGB8)
        {
            if (decoded.Channels() != 1) throw new InvalidDataException("Raw Bayer data must be stored as one channel.");
            return FrameFactory.CopyFromMat(decoded, desired.Value);
        }
        var sourceFormat = decoded.Channels() == 1 ? PixelFormat.Mono8 : PixelFormat.BGR8;
        using var source = FrameFactory.CopyFromMat(decoded, sourceFormat);
        if (desired is null || desired == sourceFormat) return source.Share();
        using var conversion = PixelFormatConverter.Convert(source, desired.Value);
        return conversion.Image.Share();
    }

    public const int DefaultMaximumPixels = 100_000_000;
    // One byte per Mono8 pixel. A 16K line scan can span the full 65,536-row limit.
    public const int MaximumLargeGrayPngPixels = 1 << 30;
    private const long RegularEncodedBytes = 256L * 1024 * 1024;
    private const long MaximumLargeGrayPngEncodedBytes = 1024L * 1024 * 1024;

    public static bool IsLargeGrayFrame(ImageFrame? image) => image is { PixelFormat: PixelFormat.Mono8 } &&
        (long)image.Width * image.Height > DefaultMaximumPixels;

    public static ImageFrame LoadBounded(string path, PixelFormat? desired = null,
        int maximumPixels = DefaultMaximumPixels, CancellationToken ct = default)
    {
        if (maximumPixels is < 1 or > DefaultMaximumPixels) throw new ArgumentOutOfRangeException(nameof(maximumPixels));
        if (OperatingSystem.IsWindows() && Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("读取图像需要本地路径。");
        ct.ThrowIfCancellationRequested();
        // Open once and pass bytes to OpenCV, including on Windows paths outside the ANSI code page.
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 4) throw new InvalidDataException("图像文件为空或已损坏。");
        var dimensions = ImageHeader.Read(file, path, ct);
        var large = file.Length > RegularEncodedBytes || dimensions.Height > 0 &&
            dimensions.Width > DefaultMaximumPixels / dimensions.Height;
        if (large && dimensions.IsStreamableGrayPng && desired is null or PixelFormat.Mono8)
        {
            var budget = maximumPixels == DefaultMaximumPixels ? MaximumLargeGrayPngPixels : maximumPixels;
            CheckSize(dimensions.Width, dimensions.Height, budget);
            if (dimensions.Width > 65536 || dimensions.Height > 65536 || file.Length > MaximumLargeGrayPngEncodedBytes)
                throw new InvalidDataException($"大图 PNG {dimensions.Width}×{dimensions.Height} 超出单边 65536 像素或 1 GiB 编码预算。");
            return GrayPngDecoder.Decode(file, (int)dimensions.Width, (int)dimensions.Height, ct);
        }
        if (file.Length > RegularEncodedBytes)
            throw new InvalidDataException("图像超出 256 MiB 编码预算。大图读取支持非交错 8 位灰度 PNG，输出格式请选择原始格式或 Mono8。");
        CheckSize(dimensions.Width, dimensions.Height, maximumPixels);
        file.Position = 0;
        var encoded = new byte[checked((int)file.Length)];
        for (var offset = 0; offset < encoded.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(1024 * 1024, encoded.Length - offset);
            file.ReadExactly(encoded.AsSpan(offset, count));
            offset += count;
        }
        using var pixels = Cv2.ImDecode(encoded, ImreadModes.Unchanged);
        ct.ThrowIfCancellationRequested();
        if (!pixels.Empty())
        {
            CheckSize(pixels.Width, pixels.Height, maximumPixels);
            if (pixels.Width != dimensions.Width || pixels.Height != dimensions.Height)
                throw new InvalidDataException("解码尺寸与文件头不一致。");
            if (pixels.Depth() != MatType.CV_8U || pixels.Channels() is not (1 or 3))
                throw new NotSupportedException("仅支持 8 位单通道或三通道图像，不自动丢弃 Alpha 或降低位深。");
        }
        return ConvertDecoded(pixels, path, desired);

        static void CheckSize(long width, long height, long maximum)
        {
            if (width <= 0 || height <= 0) throw new InvalidDataException("图像尺寸无效。");
            if (width > maximum / height) throw new InvalidDataException($"图像 {width}×{height} 超出 {maximum} 像素预算。");
        }
    }

    /// <summary>RGB is encoded with correct channel order. Bayer is saved as the original single-channel mosaic.</summary>
    public static void Save(ImageFrame image, string path)
    {
        ArgumentNullException.ThrowIfNull(image);
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (parent is not null) Directory.CreateDirectory(parent);
        using var converted = image.PixelFormat == PixelFormat.RGB8
            ? PixelFormatConverter.Convert(image, PixelFormat.BGR8) : null;
        using var pixels = new OpenCvImageLease(converted?.Image ?? image);
        if (NeedsManagedFileIo(path))
        {
            // Encode before opening the destination so a codec failure cannot truncate it.
            if (!Cv2.ImEncode(Path.GetExtension(path), pixels.Mat, out var bytes))
                throw new IOException($"Image save failed: {path}");
            File.WriteAllBytes(path, bytes);
        }
        else if (!Cv2.ImWrite(path, pixels.Mat)) throw new IOException($"Image save failed: {path}");
    }

    public static void Save(ImageFrame image, Stream destination, string extension, int jpegQuality = 95,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (extension is not (".png" or ".bmp" or ".jpg" or ".jpeg")) throw new NotSupportedException("可保存 PNG、BMP 或 JPEG。");
        if (jpegQuality is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(jpegQuality));
        ct.ThrowIfCancellationRequested();
        using var converted = image.PixelFormat == PixelFormat.RGB8 ? PixelFormatConverter.Convert(image, PixelFormat.BGR8).Image : null;
        using var pixels = new OpenCvImageLease(converted ?? image);
        int[] options = extension is ".jpg" or ".jpeg" ? [(int)ImwriteFlags.JpegQuality, jpegQuality] : [];
        if (!Cv2.ImEncode(extension, pixels.Mat, out var bytes, options)) throw new IOException("OpenCV 图像编码失败。");
        ct.ThrowIfCancellationRequested();
        destination.Write(bytes);
    }
}

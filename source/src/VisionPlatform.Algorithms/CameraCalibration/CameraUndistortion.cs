using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using OpenCvSharp;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Imaging;

namespace VisionPlatform.Algorithms.CameraCalibration;

public sealed record CameraUndistortionOptions
{
    [DisplayName("保留边界比例 Alpha（0..1）")] public double Alpha { get; init; }
    [DisplayName("仅裁切有效像素区域")] public bool CropValidRegion { get; init; }
    public void Validate()
    {
        if (!double.IsFinite(Alpha) || Alpha is < 0 or > 1)
            throw new ArgumentException("Alpha 须为 0..1 的有限值：0 优先有效像素，1 优先保留视野。");
    }
}

public sealed class CameraUndistortionGeometry
{
    public CameraCalibrationResource Calibration { get; }
    public Guid FrameId { get; }
    public string SourceCoordinateSpaceId { get; }
    public string OutputCoordinateSpaceId { get; }
    public int Width { get; }
    public int Height { get; }
    public int CropOffsetX { get; }
    public int CropOffsetY { get; }
    public double OutputFx { get; }
    public double OutputFy { get; }
    public double OutputCx { get; }
    public double OutputCy { get; }

    internal CameraUndistortionGeometry(CameraCalibrationResource calibration, ImageFrame image, Rect output, double[,] matrix)
    {
        Calibration = calibration; FrameId = image.FrameId; SourceCoordinateSpaceId = image.CoordinateSpace.Id;
        Width = output.Width; Height = output.Height;
        CropOffsetX = output.X; CropOffsetY = output.Y;
        OutputFx = matrix[0, 0]; OutputFy = matrix[1, 1];
        OutputCx = matrix[0, 2] - output.X; OutputCy = matrix[1, 2] - output.Y;
        var fingerprint = FormattableString.Invariant(
            $"{calibration.GeometryId}:{SourceCoordinateSpaceId}:{Width}:{Height}:{CropOffsetX}:{CropOffsetY}:{OutputFx:R}:{OutputFy:R}:{OutputCx:R}:{OutputCy:R}");
        OutputCoordinateSpaceId = "undistorted:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint))).ToLowerInvariant();
    }

    internal double[,] Matrix(int outputRowOffset = 0) =>
        new double[,] { { OutputFx, 0, OutputCx }, { 0, OutputFy, OutputCy - outputRowOffset }, { 0, 0, 1 } };
}

public sealed record UndistortedImage(ImageFrame Image, CameraUndistortionGeometry Geometry);

public static class CameraUndistortion
{
    public const int MaximumPointCount = 1_000_000;
    public static CameraUndistortionGeometry GetGeometry(ImageFrame image, CameraCalibrationResource calibration,
        CameraUndistortionOptions options, CancellationToken ct = default)
    {
        CameraCalibrationSolver.RequireImageFormat(image.PixelFormat);
        if (image.Width != calibration.Width || image.Height != calibration.Height ||
            image.CoordinateSpace.OriginX != 0 || image.CoordinateSpace.OriginY != 0 ||
            image.CoordinateSpace.Id.StartsWith("undistorted:", StringComparison.Ordinal))
            throw new ArgumentException("输入必须保持标定时的完整分辨率、(0,0) 原点和畸变源坐标；不自动缩放或重复校正。");
        options.Validate(); ct.ThrowIfCancellationRequested();
        var size = new Size(image.Width, image.Height);
        var full = new Rect(0, 0, size.Width, size.Height);
        var valid = full;
        var matrix = calibration.Distortion.All(value => value == 0)
            ? calibration.Matrix()
            : Cv2.GetOptimalNewCameraMatrix(calibration.Matrix(), calibration.Distortion.ToArray(), size,
                options.Alpha, size, out valid) ?? throw new InvalidOperationException("OpenCV 未生成输出内参。");
        if (options.CropValidRegion && (valid.Width <= 0 || valid.Height <= 0 || valid.X < 0 || valid.Y < 0 ||
            valid.Right > full.Right || valid.Bottom > full.Bottom))
            throw new InvalidOperationException("当前标定和 Alpha 无法得到非空的有效裁切范围。");
        if (matrix.Cast<double>().Any(value => !double.IsFinite(value)) || matrix[0, 0] <= 0 || matrix[1, 1] <= 0)
            throw new InvalidOperationException("去畸变输出内参无效。");
        ct.ThrowIfCancellationRequested();
        return new(calibration, image, options.CropValidRegion ? valid : full, matrix);
    }

    public static EdgePointSet Points(EdgePointSet points, CameraUndistortionGeometry geometry, CancellationToken ct = default)
    {
        if (!string.Equals(points.CoordinateSpaceId, geometry.SourceCoordinateSpaceId, StringComparison.Ordinal))
            throw new ArgumentException("输入点集不属于去畸变图像使用的源坐标空间。");
        return new(CorrectPixels(geometry.Calibration, points.Points, geometry.Matrix(), ct), geometry.OutputCoordinateSpaceId)
            { SourceFrameId = points.SourceFrameId ?? geometry.FrameId };
    }

    internal static IReadOnlyList<Point2D> NormalizeOriginalPixels(CameraCalibrationResource camera, IReadOnlyList<Point2D> pixels,
        CancellationToken ct = default) => CorrectPixels(camera, pixels, null, ct);

    private static IReadOnlyList<Point2D> CorrectPixels(CameraCalibrationResource camera, IReadOnlyList<Point2D> pixels,
        double[,]? outputMatrix, CancellationToken ct)
    {
        if (pixels.Count > MaximumPointCount)
            throw new ArgumentException("单次点集校正预算为 100 万点。");
        ct.ThrowIfCancellationRequested();
        if (pixels.Count == 0) return [];
        var source = new Vec2d[pixels.Count];
        for (var i = 0; i < source.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            var point = pixels[i];
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || point.X < 0 || point.Y < 0 ||
                point.X >= camera.Width || point.Y >= camera.Height)
                throw new ArgumentException("点集需包含标定尺寸内的有限源像素坐标。");
            source[i] = new Vec2d(point.X, point.Y);
        }
        using var input = Mat.FromArray(source);
        using var output = new Mat();
        using var original = Mat.FromArray(camera.Matrix());
        using var coefficients = Mat.FromArray(camera.Distortion.ToArray());
        using var destination = outputMatrix is null ? new Mat() : Mat.FromArray(outputMatrix);
        using var identity = Mat.FromArray(new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } });
        Cv2.UndistortPointsIter(input, output, original, coefficients, identity, destination,
            new TermCriteria(CriteriaTypes.Count | CriteriaTypes.Eps, 40, 1e-12));
        ct.ThrowIfCancellationRequested();
        if (!output.GetArray(out Vec2d[] mapped) || mapped.Length != source.Length ||
            mapped.Any(point => !double.IsFinite(point.Item0) || !double.IsFinite(point.Item1)))
            throw new InvalidOperationException("点集去畸变未能返回有限像素坐标。");
        return Array.AsReadOnly(mapped.Select(point => new Point2D(point.Item0, point.Item1)).ToArray());
    }
}

/// <summary>Session-owned remap cache. One native remap at a time so maps cannot be evicted while in use.</summary>
public sealed class CameraUndistortionMapCache : IDisposable
{
    public const long DefaultBudget = 96L * 1024 * 1024;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly LinkedList<Maps> _maps = new();
    private readonly long _budget;
    private long _retainedBytes;
    private bool _disposed;

    public CameraUndistortionMapCache(long budgetBytes = DefaultBudget)
    {
        if (budgetBytes is < 1_048_576 or > 268_435_456) throw new ArgumentOutOfRangeException(nameof(budgetBytes));
        _budget = budgetBytes;
    }
    public long RetainedBytes => Interlocked.Read(ref _retainedBytes);

    public UndistortedImage Apply(ImageFrame image, CameraCalibrationResource calibration,
        CameraUndistortionOptions options, CancellationToken ct = default)
    {
        var geometry = CameraUndistortion.GetGeometry(image, calibration, options, ct);
        _gate.Wait(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var input = new OpenCvImageLease(image);
            using var builder = new ImageFrameBuilder(geometry.Width, geometry.Height, image.PixelFormat,
                coordinateSpace: new(geometry.OutputCoordinateSpaceId));
            using var output = Mat.FromPixelData(builder.Height, builder.Width,
                image.PixelFormat == PixelFormat.Mono8 ? MatType.CV_8UC1 : MatType.CV_8UC3, builder.DataPointer, builder.Stride);
            var fullBytes = 8L * geometry.Width * geometry.Height;
            if (fullBytes <= _budget)
                Remap(input.Mat, output, GetMaps(geometry, fullBytes, ct));
            else
            {
                // Large output bands map against the full source with a shifted principal point
                // and no source clone. Each temporary map stays within the same byte budget.
                var rows = (int)(Math.Min(_budget, 32L * 1024 * 1024) / (8L * geometry.Width));
                for (var y = 0; y < geometry.Height; y += rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var height = Math.Min(rows, geometry.Height - y);
                    var bytes = 8L * geometry.Width * height;
                    EnsureRoom(bytes);
                    using var band = new Mat(output, new Rect(0, y, geometry.Width, height));
                    using var maps = GenerateMaps(geometry, y, height, bytes);
                    Remap(input.Mat, band, maps);
                }
            }
            ct.ThrowIfCancellationRequested();
            return new(builder.Build(image.FrameId, image.Timestamp), geometry);
        }
        finally { _gate.Release(); }
    }

    private Maps GetMaps(CameraUndistortionGeometry geometry, long bytes, CancellationToken ct)
    {
        for (var node = _maps.First; node is not null; node = node.Next)
        {
            if (node.Value.Key != geometry.OutputCoordinateSpaceId) continue;
            _maps.Remove(node); _maps.AddFirst(node); return node.Value;
        }
        EnsureRoom(bytes);
        var maps = GenerateMaps(geometry, 0, geometry.Height, bytes);
        if (ct.IsCancellationRequested) { maps.Dispose(); ct.ThrowIfCancellationRequested(); }
        _maps.AddFirst(maps);
        Interlocked.Add(ref _retainedBytes, bytes);
        return maps;
    }

    private void EnsureRoom(long bytes)
    {
        while (RetainedBytes + bytes > _budget && _maps.Last is { } node)
        {
            _maps.RemoveLast();
            Interlocked.Add(ref _retainedBytes, -node.Value.Bytes);
            node.Value.Dispose();
        }
    }

    private static Maps GenerateMaps(CameraUndistortionGeometry geometry, int rowOffset, int rows, long bytes)
    {
        using var original = Mat.FromArray(geometry.Calibration.Matrix());
        using var coefficients = Mat.FromArray(geometry.Calibration.Distortion.ToArray());
        using var destination = Mat.FromArray(geometry.Matrix(rowOffset));
        using var identity = Mat.FromArray(new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } });
        var maps = new Maps(geometry.OutputCoordinateSpaceId, bytes);
        try
        {
            Cv2.InitUndistortRectifyMap(original, coefficients, identity, destination,
                new Size(geometry.Width, rows), MatType.CV_32FC1, maps.X, maps.Y);
            return maps;
        }
        catch { maps.Dispose(); throw; }
    }

    private static void Remap(Mat source, Mat output, Maps maps) =>
        Cv2.Remap(source, output, maps.X, maps.Y, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var map in _maps) map.Dispose();
            _maps.Clear(); Interlocked.Exchange(ref _retainedBytes, 0);
        }
        finally { _gate.Release(); }
    }

    private sealed class Maps(string key, long bytes) : IDisposable
    {
        public string Key { get; } = key;
        public long Bytes { get; } = bytes;
        public Mat X { get; } = new();
        public Mat Y { get; } = new();
        public void Dispose() { X.Dispose(); Y.Dispose(); }
    }
}

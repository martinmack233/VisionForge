using OpenCvSharp;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Imaging;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class CameraCalibrationTests
{
    private static readonly CameraCaptureConditions Conditions = new("Synthetic area camera", "Synthetic fixed lens", "Generated views");
    private static readonly BoardDetectionOptions Board = new();
    private static readonly (double Ax, double Ay, double Az, double Tx, double Ty, double Depth)[] Views =
    [
        (.02, .015, -.12, -84, -54, 250), (.19, -.32, .05, -74, 4, 265), (-.23, .17, .18, 17, -72, 265),
        (.35, .23, -.08, -29, -20, 235), (-.22, -.28, .24, -99, -36, 300), (.27, -.13, .05, 18, 26, 305),
        (-.21, .29, -.13, -5, -90, 275), (.29, .34, .17, -90, 11, 270), (-.15, -.4, -.14, 10, -35, 255)
    ];

    [Fact]
    public void NativeCalibrationRecoversKnownPinholeAndRejectsDegenerateViews()
    {
        var reference = Model(960, 720, 740, 760, 477, 361, [.10, -.035, .0013, -.0018, .007]);
        var captures = Views.Select((view, index) => new CalibrationCapture($"synthetic-{index + 1:D2}.png",
            new(Guid.NewGuid(), reference.Width, reference.Height, Board,
                new(Enumerable.Range(0, Board.Columns * Board.Rows)
                    .Select(i => Project(reference, i % Board.Columns * Board.SquareSize, i / Board.Columns * Board.SquareSize, view)).ToArray())))).ToArray();
        var result = CameraCalibrationSolver.Solve(captures, Conditions, [new("excluded.png", false, "Blur outside capture acceptance", null)]);
        Assert.InRange(result.Calibration.ReprojectionRmsPixels!.Value, 0, .001);
        Assert.InRange(Math.Abs(reference.Fx - result.Calibration.Fx), 0, .1);
        Assert.InRange(Math.Abs(reference.Fy - result.Calibration.Fy), 0, .1);
        Assert.InRange(Math.Abs(reference.Cx - result.Calibration.Cx), 0, .1);
        Assert.InRange(Math.Abs(reference.Cy - result.Calibration.Cy), 0, .1);
        for (var i = 0; i < 5; i++) Assert.InRange(Math.Abs(reference.Distortion[i] - result.Calibration.Distortion[i]), 0, .003);
        Assert.True(result.MaximumViewNormalAngle > 15);
        Assert.True(result.Coverage.OccupiedCells >= 4);
        Assert.Equal(captures.Length + 1, result.Calibration.Reviews.Count);
        Assert.False(result.Calibration.Reviews[^1].Included);
        Assert.Throws<ArgumentException>(() => CameraCalibrationSolver.Solve(Enumerable.Repeat(captures[0], 5).ToArray(), Conditions));
        var incompatible = captures.ToArray();
        incompatible[0] = incompatible[0] with { Observation = incompatible[0].Observation with { Width = 500 } };
        Assert.Throws<ArgumentException>(() => CameraCalibrationSolver.Solve(incompatible, Conditions));
    }

    [Fact]
    public void DetectCornersInGeneratedImageAndRejectBayerWithoutConversion()
    {
        using var pixels = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(190));
        for (var y = 0; y <= Board.Rows; y++)
        for (var x = 0; x <= Board.Columns; x++)
            Cv2.Rectangle(pixels, new Rect(120 + 36 * x, 94 + 36 * y, 36, 36), Scalar.All((x + y) % 2 == 0 ? 20 : 240), -1);
        using var image = FrameFactory.CopyFromMat(pixels, PixelFormat.Mono8);
        var observed = CameraCalibrationSolver.Detect(image, Board);
        Assert.True(observed.Found);
        Assert.Equal(image.FrameId, observed.FrameId);
        Assert.Equal(54, observed.Corners.Points.Count);
        Assert.Contains(observed.Corners.Points, point => Math.Abs(point.X - 155.5) < .2 && Math.Abs(point.Y - 129.5) < .2);
        using var bayer = FrameFactory.CopyFromMat(pixels, PixelFormat.BayerRG8);
        Assert.Throws<ArgumentException>(() => CameraCalibrationSolver.Detect(bayer, Board));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PointAndImageUseTheSameOutputIntrinsicsAndCrop(bool crop)
    {
        var model = Model(320, 240, 275, 281, 163, 116, [.21, -.10, .002, -.0015, .018]);
        var normalized = new Point2D(.38, -.24);
        var distorted = Distort(model, normalized.X, normalized.Y);
        using var pixels = new Mat(240, 320, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Circle(pixels, new Point((int)Math.Round(distorted.X), (int)Math.Round(distorted.Y)), 4, Scalar.All(245), -1);
        using var frame = FrameFactory.CopyFromMat(pixels, PixelFormat.Mono8);
        using var cache = new CameraUndistortionMapCache();
        var correction = cache.Apply(frame, model, new() { Alpha = 1, CropValidRegion = crop });
        using var image = correction.Image;
        var g = correction.Geometry;
        var points = CameraUndistortion.Points(new([distorted]), g);
        Assert.Equal(image.CoordinateSpace.Id, points.CoordinateSpaceId);
        Assert.Equal(frame.FrameId, image.FrameId);
        Assert.NotEqual(frame.CoordinateSpace.Id, image.CoordinateSpace.Id);
        var point = Assert.Single(points.Points);
        Assert.InRange(Math.Abs(point.X - (g.OutputFx * normalized.X + g.OutputCx)), 0, .001);
        Assert.InRange(Math.Abs(point.Y - (g.OutputFy * normalized.Y + g.OutputCy)), 0, .001);
        using var corrected = new OpenCvImageLease(image);
        Assert.InRange(corrected.Mat.At<byte>((int)Math.Round(point.Y), (int)Math.Round(point.X)), 220, 245);
        using var repeated = cache.Apply(frame, model, new() { Alpha = 1, CropValidRegion = crop }).Image;
        Assert.Equal(image.CoordinateSpace.Id, repeated.CoordinateSpace.Id);
        Assert.Equal(8L * image.Width * image.Height, cache.RetainedBytes);
        cache.Dispose();
        Assert.Equal(0, cache.RetainedBytes);
        Assert.Throws<ArgumentException>(() => CameraUndistortion.Points(new([distorted], "other"), g));
        Assert.Throws<ArgumentException>(() => cache.Apply(frame, Model(321, 240, 275, 281, 163, 116, new double[5]), new()));
    }

    [Fact]
    public void BandedRemapMatchesOneMapAndDoesNotRetainLargeMap()
    {
        var model = Model(640, 480, 570, 560, 318, 241, [.07, -.02, .001, .002, 0]);
        using var pixels = new Mat(480, 640, MatType.CV_8UC3, new Scalar(31, 52, 147));
        Cv2.Rectangle(pixels, new Rect(87, 53, 295, 201), new Scalar(198, 156, 52), -1);
        using var image = FrameFactory.CopyFromMat(pixels, PixelFormat.BGR8);
        using var banded = new CameraUndistortionMapCache(1_048_576);
        using var full = new CameraUndistortionMapCache();
        using var a = banded.Apply(image, model, new()).Image;
        using var b = full.Apply(image, model, new()).Image;
        using var am = new OpenCvImageLease(a);
        using var bm = new OpenCvImageLease(b);
        Assert.Equal(0, Cv2.Norm(am.Mat, bm.Mat, NormTypes.INF));
        Assert.Equal(0, banded.RetainedBytes);
        Assert.Equal(640L * 480 * 8, full.RetainedBytes);
        Assert.Throws<OperationCanceledException>(() =>
            banded.Apply(image, model, new(), new CancellationToken(canceled: true)));
    }

    [Fact]
    public void SavedResourceCanBeReopenedAndPinned()
    {
        var temp = Path.GetTempFileName();
        try
        {
            var model = Model(32, 24, 25, 27, 16, 12, [.01, -.02, .001, .002, 0]);
            CameraCalibrationStore.Save(temp, model);
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(temp)));
            var loaded = CameraCalibrationStore.Load(temp, expectedSha256: sha.ToLowerInvariant());
            Assert.Equal(model.GeometryId, loaded.GeometryId);
            Assert.Equal(model.Distortion, loaded.Distortion);
            Assert.Equal(model.Conditions, loaded.Conditions);
            Assert.Throws<InvalidDataException>(() => CameraCalibrationStore.Load(temp, expectedSha256: new string('0', 64)));
        }
        finally { File.Delete(temp); }
    }

    [Fact]
    public void LargeUndistortionReleasesInputLeaseAndOwnedOutput()
    {
        const int width = 8192, height = 10000;
        using var builder = new ImageFrameBuilder(width, height, PixelFormat.Mono8);
        builder.GetRowSpan(7500)[5000] = 178;
        using var input = builder.Build();
        using var cache = new CameraUndistortionMapCache();
        var model = Model(width, height, 9000, 9000, 4096, 5000, new double[5]);
        var correction = cache.Apply(input, model, new());
        try
        {
            using var corrected = new OpenCvImageLease(correction.Image);
            Assert.Equal(178, corrected.Mat.At<byte>(7500, 5000));
            Assert.Equal(0, cache.RetainedBytes);
            Assert.NotSame(input.BufferHandle, correction.Image.BufferHandle);
        }
        finally { correction.Image.Dispose(); }
        Assert.Throws<ObjectDisposedException>(() => correction.Image.Lease());
        using var original = new OpenCvImageLease(input);
        Assert.Equal(178, original.Mat.At<byte>(7500, 5000));
    }

    private static CameraCalibrationResource Model(int w, int h, double fx, double fy, double cx, double cy, double[] coeffs) =>
        new(1, CameraCalibrationResource.PinholeModel, w, h, fx, fy, cx, cy, coeffs, Conditions);

    private static Point2D Project(CameraCalibrationResource model, double x, double y,
        (double Ax, double Ay, double Az, double Tx, double Ty, double Depth) view)
    {
        // Independent Euler projection, then the five OpenCV distortion terms.
        var x1 = x; var y1 = Math.Cos(view.Ax) * y; var z1 = Math.Sin(view.Ax) * y;
        var x2 = Math.Cos(view.Ay) * x1 + Math.Sin(view.Ay) * z1;
        var depth = -Math.Sin(view.Ay) * x1 + Math.Cos(view.Ay) * z1 + view.Depth;
        return Distort(model, (Math.Cos(view.Az) * x2 - Math.Sin(view.Az) * y1 + view.Tx) / depth,
            (Math.Sin(view.Az) * x2 + Math.Cos(view.Az) * y1 + view.Ty) / depth);
    }

    private static Point2D Distort(CameraCalibrationResource model, double x, double y)
    {
        var d = model.Distortion;
        var r2 = x * x + y * y;
        var radial = 1 + d[0] * r2 + d[1] * r2 * r2 + d[4] * r2 * r2 * r2;
        return new(model.Fx * (x * radial + 2 * d[2] * x * y + d[3] * (r2 + 2 * x * x)) + model.Cx,
            model.Fy * (y * radial + d[2] * (r2 + 2 * y * y) + 2 * d[3] * x * y) + model.Cy);
    }
}

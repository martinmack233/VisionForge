using System.ComponentModel;
using OpenCvSharp;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Imaging;

namespace VisionPlatform.Algorithms.CameraCalibration;

public enum CalibrationBoardKind { Chessboard, SymmetricCircles, AsymmetricCircles }
public enum BoardOrientation { Detected, HalfTurn, QuarterTurn, ThreeQuarterTurn }

public sealed record BoardDetectionOptions
{
    [DisplayName("标定板类型")] public CalibrationBoardKind Kind { get; init; }
    [DisplayName("特征点列数（3..30）")] public int Columns { get; init; } = 9;
    [DisplayName("特征点行数（3..30）")] public int Rows { get; init; } = 6;
    [DisplayName("格长或点距（毫米）")] public double SquareSize { get; init; } = 10;
    [DisplayName("尺寸来源")] public string PitchSource { get; init; } = "measured";

    public void Validate()
    {
        if (!Enum.IsDefined(Kind) || Columns is < 3 or > 30 || Rows is < 3 or > 30 || Columns * Rows > 400)
            throw new ArgumentException("检查板型和特征点行列。行列各需 3..30，总数不超过 400。");
        if (!double.IsFinite(SquareSize) || SquareSize is < 0.001 or > 100_000)
            throw new ArgumentException("格长或点距以毫米输入，范围为 0.001..100000。");
        if (PitchSource is not ("measured" or "nominal"))
            throw new ArgumentException("尺寸来源须为实测或标称。");
    }

    public Point3f[] ObjectPoints(double unitsPerMillimetre = 1)
    {
        Validate();
        var pitch = SquareSize * unitsPerMillimetre;
        return Enumerable.Range(0, Columns * Rows).Select(i =>
        {
            var x = i % Columns;
            var y = i / Columns;
            return new Point3f((float)(pitch * (Kind == CalibrationBoardKind.AsymmetricCircles ? 2 * x + y % 2 : x)), (float)(pitch * y), 0);
        }).ToArray();
    }

    public BoardOrientation[] Orientations() => Kind == CalibrationBoardKind.AsymmetricCircles
        ? Rows % 2 == 0 ? [BoardOrientation.Detected, BoardOrientation.HalfTurn] : [BoardOrientation.Detected]
        : Columns == Rows ? [BoardOrientation.Detected, BoardOrientation.QuarterTurn, BoardOrientation.HalfTurn, BoardOrientation.ThreeQuarterTurn]
        : [BoardOrientation.Detected, BoardOrientation.HalfTurn];

    public int DetectionIndex(int id, BoardOrientation orientation)
    {
        if (!Orientations().Contains(orientation) || id < 0 || id >= Columns * Rows)
            throw new ArgumentException("标定板方向或点编号无效。");
        var x = id % Columns;
        var y = id / Columns;
        return orientation switch
        {
            BoardOrientation.HalfTurn => Columns * Rows - 1 - id,
            BoardOrientation.QuarterTurn => x * Columns + Columns - 1 - y,
            BoardOrientation.ThreeQuarterTurn => (Rows - 1 - x) * Columns + y,
            _ => id
        };
    }
}

public sealed record BoardObservation(Guid FrameId, int Width, int Height, BoardDetectionOptions Board, EdgePointSet Corners)
{
    public bool Found => Corners.Points.Count == Board.Columns * Board.Rows;
    public string Diagnostic { get; init; } = "";
    public IReadOnlyList<int> PointIds => Found ? Enumerable.Range(0, Corners.Points.Count).ToArray() : [];
    public IReadOnlyList<Point3f> BoardPointsMillimetres => Found ? Board.ObjectPoints() : [];
    public IReadOnlyList<Point2D> OrderedPoints(BoardOrientation orientation) => OrderedPoints(orientation, Corners.Points);

    /// <summary>Both original and corrected detections are in detector order before applying the chosen board axes.</summary>
    public IReadOnlyList<Point2D> OrderedPoints(BoardOrientation orientation, IReadOnlyList<Point2D> detections)
    {
        if (detections.Count != Corners.Points.Count) throw new ArgumentException("标定预览点数与原始角点不一致。");
        return PointIds.Select(id => detections[Board.DetectionIndex(id, orientation)]).ToArray();
    }
}

public sealed record CalibrationCapture(string Sample, BoardObservation Observation);
public sealed record CalibrationCoverage(int SampleCount, int OccupiedCells, double HorizontalFraction, double VerticalFraction)
{
    /// <summary>Occupied thirds of the original image, row-major from top left. This measures position, not tilt.</summary>
    public int OccupiedCellMask { get; init; }
}

/// <summary>Ranges of fitted board normals projected onto each optical plane. Acquisition advice only.</summary>
public sealed record CalibrationTiltSpan(double LeftRightDegrees, double ForwardBackDegrees);
public sealed record CalibrationPixelError(int Id, Point2D Observed, Point2D Projected)
{
    public double Magnitude => Math.Sqrt(Math.Pow(Observed.X - Projected.X, 2) + Math.Pow(Observed.Y - Projected.Y, 2));
}
public sealed record CameraCalibrationResult(CameraCalibrationResource Calibration, CalibrationCoverage Coverage, double MaximumViewNormalAngle)
{
    public bool HasInsufficientPoseCoverage => MaximumViewNormalAngle < CameraCalibrationResource.MinimumViewNormalAngle;
    public CalibrationTiltSpan? TiltSpan { get; init; }

    public IReadOnlyDictionary<string, IReadOnlyList<CalibrationPixelError>> PixelErrors { get; init; } =
        new Dictionary<string, IReadOnlyList<CalibrationPixelError>>();
}

public static class CameraCalibrationSolver
{
    public static BoardObservation Detect(ImageFrame image, BoardDetectionOptions options, CancellationToken ct = default)
        => Detect(image, options, recoverLargeChessboards: false, ct);

    public static BoardObservation Detect(ImageFrame image, BoardDetectionOptions options, bool recoverLargeChessboards, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        options.Validate();
        CameraCalibrationResource.ValidateSize(image.Width, image.Height);
        if (image.CoordinateSpace.OriginX != 0 || image.CoordinateSpace.OriginY != 0)
            throw new ArgumentException("标定板检测需要完整未裁剪图像，原点须为 (0,0)。");
        if ((long)image.Width * image.Height > 24_000_000)
            throw new ArgumentException("标定板检测像素预算为 2400 万，请使用与内参一致的完整图像。");
        RequireImageFormat(image.PixelFormat);
        ct.ThrowIfCancellationRequested();
        using var input = new OpenCvImageLease(image);
        using var grayscale = new Mat();
        if (image.PixelFormat != PixelFormat.Mono8)
            Cv2.CvtColor(input.Mat, grayscale, image.PixelFormat == PixelFormat.BGR8
                ? ColorConversionCodes.BGR2GRAY : ColorConversionCodes.RGB2GRAY);
        var mono = grayscale.Empty() ? input.Mat : grayscale;
        var size = new Size(options.Columns, options.Rows);
        Point2f[] points;
        bool found;
        var recovered = false;
        if (options.Kind == CalibrationBoardKind.Chessboard)
        {
            found = Cv2.FindChessboardCorners(mono, size, out points, ChessboardFlags.AdaptiveThresh | ChessboardFlags.NormalizeImage);
            if (!found && recoverLargeChessboards && (long)image.Width * image.Height >= 4_000_000)
            {
                recovered = TryLocateLargeChessboard(mono, size, ct, out points);
                found = recovered;
            }
        }
        else
        {
            var flags = options.Kind == CalibrationBoardKind.SymmetricCircles
                ? FindCirclesGridFlags.SymmetricGrid : FindCirclesGridFlags.AsymmetricGrid;
            found = Cv2.FindCirclesGrid(mono, size, out points, flags | FindCirclesGridFlags.Clustering);
            if (!found) found = Cv2.FindCirclesGrid(mono, size, out points, flags);
        }
        ct.ThrowIfCancellationRequested();
        if (found && options.Kind == CalibrationBoardKind.Chessboard)
        {
            var coarse = recovered ? points.ToArray() : null;
            points = Cv2.CornerSubPix(mono, points, recovered ? new Size(9, 9) : new Size(5, 5), new Size(-1, -1),
                new TermCriteria(CriteriaTypes.Count | CriteriaTypes.Eps, 40, 0.001));
            if (coarse is not null)
                found = points.Zip(coarse).All(pair =>
                    Math.Abs(pair.First.X - pair.Second.X) <= 9 && Math.Abs(pair.First.Y - pair.Second.Y) <= 9);
        }
        var ordered = found ? NormalizePointOrder(points, options) : null;
        var corners = ordered?.Select(point => new Point2D(point.X, point.Y)).ToArray() ?? [];
        ct.ThrowIfCancellationRequested();
        return new(image.FrameId, image.Width, image.Height, options, new(Array.AsReadOnly(corners), image.CoordinateSpace.Id) { SourceFrameId = image.FrameId })
            { Diagnostic = ordered is not null ? recovered ? "通过缩小图定位，在原图精修角点。" : "" :
                found ? "检出了点，但排列与所选板的物理几何不一致。" : "未检出完整点阵。请检查行列数、板型、极性和图像边缘。" };
    }

    private static bool TryLocateLargeChessboard(Mat original, Size pattern, CancellationToken ct, out Point2f[] points)
    {
        using var smaller = new Mat();
        foreach (var divisor in new[] { 2, 3 })
        {
            ct.ThrowIfCancellationRequested();
            Cv2.Resize(original, smaller, new Size(original.Width / divisor, original.Height / divisor), interpolation: InterpolationFlags.Area);
            var found = Cv2.FindChessboardCorners(smaller, pattern, out var corners, ChessboardFlags.AdaptiveThresh | ChessboardFlags.NormalizeImage);
            ct.ThrowIfCancellationRequested();
            if (!found && divisor == 2) found = Cv2.FindChessboardCornersSB(smaller, pattern, out corners, ChessboardFlags.NormalizeImage);
            if (!found || corners.Length != pattern.Width * pattern.Height) continue;
            var scaleX = (double)original.Width / smaller.Width;
            var scaleY = (double)original.Height / smaller.Height;
            points = corners.Select(point => new Point2f((float)((point.X + .5) * scaleX - .5),
                (float)((point.Y + .5) * scaleY - .5))).ToArray();
            if (points.All(point => point.X >= 9 && point.X < original.Width - 9 && point.Y >= 9 && point.Y < original.Height - 9))
                return true;
        }
        points = [];
        return false;
    }

    private static Point2f[]? NormalizePointOrder(Point2f[] points, BoardDetectionOptions board)
    {
        if (points.Length != board.Columns * board.Rows) return null;
        double Winding(Point2f[] a)
        {
            var x = a[1] - a[0]; var y = a[board.Columns] - a[0];
            return x.X * y.Y - x.Y * y.X;
        }
        Point2f[] Permute(bool rows, bool cols, bool swapPairs) => Enumerable.Range(0, points.Length).Select(i =>
        {
            var y = i / board.Columns; var x = i % board.Columns;
            if (rows) y = board.Rows - 1 - y;
            if (cols) x = board.Columns - 1 - x;
            if (swapPairs && (y ^ 1) < board.Rows) y ^= 1;
            return points[y * board.Columns + x];
        }).ToArray();
        if (board.Kind != CalibrationBoardKind.AsymmetricCircles)
            return Winding(points) >= 0 ? points : Permute(false, true, false);

        // OpenCV's non-clustering detector can return the alternating lattices exchanged.
        // Compare the possible traversals against the actual staggered model, before user orientation review.
        var model = board.ObjectPoints().Select(p => new Point2f(p.X, p.Y)).ToArray();
        using var modelMat = Mat.FromArray(model);
        var bestError = double.PositiveInfinity;
        Point2f[]? best = null;
        foreach (var swap in new[] { false, true })
        foreach (var rows in new[] { false, true })
        foreach (var cols in new[] { false, true })
        {
            var candidate = Permute(rows, cols, swap);
            if (Winding(candidate) <= 0) continue;
            using var imageMat = Mat.FromArray(candidate);
            using var map = Cv2.FindHomography(modelMat, imageMat);
            if (map.Empty()) continue;
            using var mapped = new Mat();
            Cv2.PerspectiveTransform(modelMat, mapped, map);
            var distances = candidate.Select((p, i) =>
            {
                var q = mapped.At<Vec2f>(i, 0);
                return Math.Sqrt(Math.Pow(p.X - q.Item0, 2) + Math.Pow(p.Y - q.Item1, 2));
            }).ToArray();
            var separation = candidate[board.Columns] - candidate[0];
            var error = distances.Average() / Math.Max(1, Math.Sqrt(separation.X * separation.X + separation.Y * separation.Y));
            if (error >= bestError || error > .35) continue;
            best = candidate;
            bestError = error;
        }
        return best;
    }

    public static CalibrationCoverage Coverage(IEnumerable<BoardObservation> observations)
    {
        var samples = observations.Where(view => view.Found).ToArray();
        var occupied = new HashSet<(int X, int Y)>();
        var minX = 1.0; var minY = 1.0; var maxX = 0.0; var maxY = 0.0;
        foreach (var view in samples)
        foreach (var corner in view.Corners.Points)
        {
            var x = corner.X / (view.Width - 1); var y = corner.Y / (view.Height - 1);
            minX = Math.Min(minX, x); minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
            occupied.Add((Math.Clamp((int)(3 * x), 0, 2), Math.Clamp((int)(3 * y), 0, 2)));
        }
        return new(samples.Length, occupied.Count, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY))
            { OccupiedCellMask = occupied.Sum(cell => 1 << (3 * cell.Y + cell.X)) };
    }

    /// <summary>
    /// Samples with identical feature layouts are not independent views, even after renaming or re-decoding.
    /// The half-pixel RMS test tolerates subpixel detection jitter and alternative valid board orientations.
    /// </summary>
    public static IReadOnlyList<int> RepeatedViews(IReadOnlyList<BoardObservation> views)
    {
        if (views.Count == 0) return [];
        var board = views[0].Board;
        board.Validate();
        var count = board.Columns * board.Rows;
        var orders = board.Orientations().Select(o => Enumerable.Range(0, count)
            .Select(i => board.DetectionIndex(i, o)).ToArray()).ToArray();
        var unique = new List<BoardObservation>();
        var repeated = new List<int>();
        for (var i = 0; i < views.Count; i++)
        {
            var sample = views[i];
            if (!sample.Found || sample.Board != board) continue;
            if (unique.Any(other => other.FrameId == sample.FrameId ||
                orders.Any(order => SameLayout(other.Corners.Points, sample.Corners.Points, order))))
                repeated.Add(i);
            else unique.Add(sample);
        }
        return repeated;

        static bool SameLayout(IReadOnlyList<Point2D> a, IReadOnlyList<Point2D> b, int[] order)
        {
            double sum = 0;
            for (var i = 0; i < order.Length; i++)
            {
                var dx = a[i].X - b[order[i]].X;
                var dy = a[i].Y - b[order[i]].Y;
                sum += dx * dx + dy * dy;
                if (sum > .25 * order.Length) return false;
            }
            return true;
        }
    }

    public static CameraCalibrationResult Solve(IReadOnlyList<CalibrationCapture> included, CameraCaptureConditions conditions,
        IReadOnlyList<CalibrationReview>? excluded = null, CancellationToken ct = default)
    {
        if (included.Count is < 5 or > 120)
            throw new ArgumentException("标定需要 5..120 张通过角点检查的不同视角图像。");
        ct.ThrowIfCancellationRequested();
        var views = included.Select(capture => capture.Observation).ToArray();
        var first = views[0];
        first.Board.Validate();
        CameraCalibrationResource.ValidateSize(first.Width, first.Height);
        if (views.Any(view => !view.Found || view.Width != first.Width || view.Height != first.Height || view.Board != first.Board ||
            view.Corners.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                p.X < 0 || p.Y < 0 || p.X >= view.Width || p.Y >= view.Height)))
            throw new ArgumentException("所有参与求解的样本须为同分辨率、同标定板参数，且检测到完整有效点阵。");
        var repeated = RepeatedViews(views);
        if (repeated.Count != 0)
            throw new ArgumentException($"共 {views.Length} 张照片，只有 {views.Length - repeated.Count} 个不同视角。请排除重复画面（如 {included[repeated[0]].Sample}），保留至少 5 个不同视角。");

        var objectPoints = first.Board.ObjectPoints();
        var imagePoints = views.Select(view => view.Corners.Points.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray()).ToArray();
        var cameraMatrix = new double[3, 3];
        var distortion = new double[5];
        var rms = Cv2.CalibrateCamera(views.Select(_ => objectPoints), imagePoints, new Size(first.Width, first.Height),
            cameraMatrix, distortion, out Vec3d[] rotations, out Vec3d[] translations, CalibrationFlags.None,
            new TermCriteria(CriteriaTypes.Count | CriteriaTypes.Eps, 75, 1e-9));
        ct.ThrowIfCancellationRequested();
        var dimension = Math.Max(first.Width, first.Height);
        const string unstableFit = "内参解不稳定，请增加有倾角和边缘覆盖的样本。";
        if (!double.IsFinite(rms) || cameraMatrix[0, 0] > 100 * dimension || cameraMatrix[1, 1] > 100 * dimension ||
            translations.Any(translation => !double.IsFinite(translation[2]) || translation[2] <= 0))
            throw new InvalidOperationException(unstableFit);
        var (normalAngle, tiltSpan) = NormalCoverage(rotations);
        if (!double.IsFinite(normalAngle))
            throw new InvalidOperationException(unstableFit);
        var validation = new List<CalibrationReview>();
        var pixelErrors = new Dictionary<string, IReadOnlyList<CalibrationPixelError>>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < views.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            Cv2.ProjectPoints(objectPoints, Components(rotations[index]), Components(translations[index]), cameraMatrix,
                distortion, out var projected, out _);
            var errors = Errors(views[index].Corners.Points, projected);
            pixelErrors.Add(included[index].Sample, errors);
            validation.Add(new(included[index].Sample, true, "", Rms(errors)));
        }
        validation.AddRange(excluded ?? []);
        var resource = new CameraCalibrationResource(1, CameraCalibrationResource.PinholeModel, first.Width, first.Height,
            cameraMatrix[0, 0], cameraMatrix[1, 1], cameraMatrix[0, 2], cameraMatrix[1, 2], distortion, conditions, rms, validation, first.Board)
            { MaximumViewNormalAngle = normalAngle };
        return new(resource, Coverage(views), normalAngle) { PixelErrors = pixelErrors, TiltSpan = tiltSpan };
    }

    internal static CalibrationPixelError[] Errors(IReadOnlyList<Point2D> observed, Point2f[] projected) =>
        projected.Select((p, i) => new CalibrationPixelError(i, observed[i], new(p.X, p.Y))).ToArray();

    internal static double Rms(IReadOnlyList<CalibrationPixelError> errors) =>
        Math.Sqrt(errors.Average(error => error.Magnitude * error.Magnitude));

    internal static void RequireImageFormat(PixelFormat format)
    {
        if (format is not (PixelFormat.Mono8 or PixelFormat.RGB8 or PixelFormat.BGR8))
            throw new ArgumentException("面阵标定支持 Mono8、BGR8、RGB8。原始 Bayer 图像须先显式转换。");
    }

    private static double[] Components(Vec3d value) => [value[0], value[1], value[2]];
    private static (double MaximumAngle, CalibrationTiltSpan Tilt) NormalCoverage(IEnumerable<Vec3d> rotations)
    {
        var normals = rotations.Select(vector =>
        {
            using var rotation = Mat.FromArray(Components(vector));
            using var matrix = new Mat();
            Cv2.Rodrigues(rotation, matrix);
            return new[] { matrix.At<double>(0, 2), matrix.At<double>(1, 2), matrix.At<double>(2, 2) };
        }).ToArray();
        var minimumDot = 1d;
        foreach (var a in normals)
        foreach (var b in normals)
            minimumDot = Math.Min(minimumDot, a[0] * b[0] + a[1] * b[1] + a[2] * b[2]);
        double Span(int axis)
        {
            // Canonicalize opposite normal directions before the projection to avoid a 180° discontinuity.
            var angles = normals.Select(n => Math.Atan2(n[2] < 0 ? -n[axis] : n[axis], Math.Abs(n[2]))).ToArray();
            return (angles.Max() - angles.Min()) * 180 / Math.PI;
        }
        return (Math.Acos(Math.Clamp(minimumDot, -1, 1)) * 180 / Math.PI, new(Span(0), Span(1)));
    }
}

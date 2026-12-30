using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Algorithms.CameraCalibration;

public sealed record PlaneCorrespondence(string Id, Point2D Pixel, Point2D BaseXY, CalibrationGroup Group);
public sealed record PlaneCheck(string Id, Point2D Expected, Point2D Calculated, double ErrorMm, bool Inside)
{
    // Older v1 maps carry only the normalized boundary, not the observed pixels.
    public Point2D? SourcePixel { get; init; }
}
public sealed record PlaneValidation(IReadOnlyList<PlaneCheck> Checks, double RmsMm, double MaxMm);
public sealed record PlaneProjection(double Xmm, double Ymm, double Zmm);
public sealed record PlaneHeadingProjection(PlaneProjection Position, double AngleDegrees);
public sealed record PlaneFit(PlanarCalibration Map, PlaneValidation Fit, PlaneValidation Validation, bool Passed);

/// <summary>Maps original distorted image pixels to XY on one fixed robot-base plane, in millimetres.</summary>
public sealed class PlanarCalibration
{
    public const string ResourceType = "visionforge.planar-calibration";
    public const string FullImageGeometry = "full-original-zero-origin";
    private readonly PlaneFile _file;
    private readonly Point2D[] _baseRegion;

    private PlanarCalibration(PlaneFile file)
    {
        if (file.Version != 1 || file.Type != ResourceType || file.Unit != "mm" ||
            !RobotPoseConvention.ValidFrame(file.BaseFrame) || !double.IsFinite(file.PlaneZmm) ||
            file.CaptureGeometry != FullImageGeometry || file.Camera is null ||
            file.IntrinsicsFingerprint != file.Camera.GeometryId || file.Matrix is not { Length: 9 } ||
            file.Matrix.Any(v => !double.IsFinite(v)) || file.Region is not { Length: >= 3 and <= 120 } ||
            !ValidLimit(file.ToleranceMm))
            throw new InvalidDataException("平面标定资源类型、坐标约定或内参指纹无效。");
        var hull = Hull(file.Region);
        if (hull.Length != file.Region.Length || !hull.SequenceEqual(file.Region))
            throw new InvalidDataException("平面标定资源的有效区域无效。");
        var h = file.Matrix;
        var det = h[0] * (h[4] * h[8] - h[5] * h[7]) - h[1] * (h[3] * h[8] - h[5] * h[6]) +
                  h[2] * (h[3] * h[7] - h[4] * h[6]);
        var w = hull.Select(q => h[6] * q.X + h[7] * q.Y + h[8]).ToArray();
        if (!double.IsFinite(det) || det == 0 || w.Any(v => !double.IsFinite(v) || Math.Abs(v) < 1e-12) ||
            (w.Min() < 0 && w.Max() > 0))
            throw new InvalidDataException("平面映射退化或有效区域穿过投影奇点。请在工作区四周补点。");
        _file = file;
        _baseRegion = Hull(file.Region.Select(Transform));
        if (_baseRegion.Length < 3) throw new InvalidDataException("平面映射的基座覆盖范围退化。");
    }

    public string Type => _file.Type;
    public string BaseFrame => _file.BaseFrame;
    public double PlaneZmm => _file.PlaneZmm;
    public string CaptureGeometry => _file.CaptureGeometry;
    public string IntrinsicsFingerprint => _file.IntrinsicsFingerprint;
    public double? IntrinsicsMaximumViewNormalAngle => _file.Camera.MaximumViewNormalAngle;
    public int Width => _file.Camera.Width;
    public int Height => _file.Camera.Height;
    public double ToleranceMm => _file.ToleranceMm;
    public bool Verified => _file.Verified;
    public PlanarCalibration WithOutputZ(double zmm) => zmm == PlaneZmm ? this : new(_file with { PlaneZmm = zmm });
    public IReadOnlyList<Point2D> RegionInNormalizedCameraCoordinates => Array.AsReadOnly(_file.Region);
    public PlaneValidation Fit => _file.Fit;
    public PlaneValidation Validation => _file.Validation;

    public static PlaneFit Solve(CameraCalibrationResource camera, string baseFrame, double planeZmm,
        IReadOnlyList<PlaneCorrespondence> points, double toleranceMm, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (!RobotPoseConvention.ValidFrame(baseFrame) || !double.IsFinite(planeZmm) || !ValidLimit(toleranceMm))
            throw new ArgumentException("请填写基座坐标系、工作平面 Z（mm）和大于零的误差限值（mm）。");
        if (points.Count is < 4 or > 120 || points.Any(p => p is null || string.IsNullOrWhiteSpace(p.Id) ||
            p.Id.Length > 160 || !Enum.IsDefined(p.Group) || !Finite(p.BaseXY)))
            throw new ArgumentException("请输入 4 至 120 个有效对应点，并为每个点指定拟合或独立验证。");
        if (points.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != points.Count)
            throw new ArgumentException("对应点编号必须唯一。");
        for (var i = 0; i < points.Count; i++)
        for (var j = i + 1; j < points.Count; j++)
            if (DistanceSquared(points[i].Pixel, points[j].Pixel) < .25 ||
                DistanceSquared(points[i].BaseXY, points[j].BaseXY) < .0001)
                throw new ArgumentException($"对应点 {points[i].Id} 和 {points[j].Id} 重复或过近，验证点必须独立。");

        var rays = CameraUndistortion.NormalizeOriginalPixels(camera, points.Select(p => p.Pixel).ToArray(), ct);
        var fit = Enumerable.Range(0, points.Count).Where(i => points[i].Group == CalibrationGroup.Fit).ToArray();
        if (fit.Length < 4) throw new ArgumentException("至少需要 4 个拟合点。请在工作区四周补点，另留独立验证点。");
        var hull = Hull(fit.Select(i => rays[i]));
        var imageHull = Hull(fit.Select(i => points[i].Pixel));
        var baseHull = Hull(fit.Select(i => points[i].BaseXY));
        EnsureCoverage(imageHull, 8);
        EnsureCoverage(baseHull, .1);
        if (fit.Length == 4 && (!FourPointsInGeneralPosition(fit.Select(i => rays[i]).ToArray()) ||
            !FourPointsInGeneralPosition(fit.Select(i => points[i].BaseXY).ToArray())))
            throw new ArgumentException("4 个拟合点中存在共线的三点。请在工作区另一侧补点。");
        ct.ThrowIfCancellationRequested();
        using var homography = Cv2.FindHomography(fit.Select(i => new Point2d(rays[i].X, rays[i].Y)),
            fit.Select(i => new Point2d(points[i].BaseXY.X, points[i].BaseXY.Y)), HomographyMethods.None);
        if (homography.Empty()) throw new InvalidOperationException("对应点无法确定平面映射。请检查点顺序，在工作区另一侧补点。");
        var matrix = Enumerable.Range(0, 9).Select(i => homography.At<double>(i / 3, i % 3)).ToArray();
        var map = new PlanarCalibration(new(1, ResourceType, FullImageGeometry, "mm", baseFrame, planeZmm, camera.GeometryId,
            camera, matrix, hull, toleranceMm, false, EmptyValidation, EmptyValidation));
        var results = points.Select((p, i) =>
        {
            ct.ThrowIfCancellationRequested();
            var calculated = map.Transform(rays[i]);
            return new PlaneCheck(p.Id, p.BaseXY, calculated, Math.Sqrt(DistanceSquared(p.BaseXY, calculated)), Contains(hull, rays[i]))
                { SourcePixel = p.Pixel };
        }).ToArray();
        var fitReport = Summarize(fit.Select(i => results[i]));
        var validation = Summarize(Enumerable.Range(0, points.Count)
            .Where(i => points[i].Group == CalibrationGroup.Validation).Select(i => results[i]));
        var passed = Acceptable(fitReport, 4, toleranceMm) && Acceptable(validation, 1, toleranceMm);
        return new(new(map._file with { Fit = fitReport, Validation = validation, Verified = passed }), fitReport, validation, passed);
    }

    public void RequireOriginalImage(ImageFrame image)
    {
        if (image.Width != Width || image.Height != Height || image.CoordinateSpace != new ImageCoordinateSpace())
            throw new ArgumentException($"请输入标定时完整未裁剪、未缩放、未去畸变的原图 ({Width}×{Height}, image, 原点 0,0)。");
    }

    public bool TryProject(Point2D sourcePixel, out PlaneProjection result, CancellationToken ct = default)
    {
        var ray = CameraUndistortion.NormalizeOriginalPixels(_file.Camera, [sourcePixel], ct)[0];
        if (!Contains(_file.Region, ray)) { result = default!; return false; }
        var xy = Transform(ray);
        result = new(xy.X, xy.Y, PlaneZmm);
        return true;
    }

    public bool TryProjectHeading(Point2D centerPixel, Point2D headingPixel, out PlaneHeadingProjection result,
        CancellationToken ct = default)
    {
        result = default!;
        bool InImage(Point2D point) => point.X >= 0 && point.Y >= 0 && point.X < Width && point.Y < Height;
        if (!InImage(centerPixel) || !InImage(headingPixel) || DistanceSquared(centerPixel, headingPixel) < 4)
            return false;
        if (!TryProject(centerPixel, out var center, ct) || !TryProject(headingPixel, out var heading, ct)) return false;
        var dx = heading.Xmm - center.Xmm;
        var dy = heading.Ymm - center.Ymm;
        if (!double.IsFinite(dx) || !double.IsFinite(dy) || double.Hypot(dx, dy) < 1e-9) return false;
        var angle = Math.Atan2(dy, dx) * 180 / Math.PI;
        result = new(center, angle);
        return true;
    }

    public void Save(string path, CancellationToken ct = default)
    {
        if (!Verified) throw new InvalidOperationException("平面映射须通过独立验证才能保存或导入方案。");
        EyeToHandCalibration.WriteJson(path, _file, ct);
    }

    /// <summary>The offset is the vector from the rotation axis to the product center at R=0 in base mm.</summary>
    public bool TryLocateTool(PlaneHeadingProjection product, double angleOffset, double referenceAngle,
        Point2D axisToCenter, out PlaneHeadingProjection result)
    {
        result = default!;
        if (!Verified || !Finite(axisToCenter) || product.Position.Zmm != PlaneZmm) return false;
        var r = ScaraPlaneCalibration.Wrap(product.AngleDegrees + angleOffset, referenceAngle);
        var (sin, cos) = Math.SinCos((r % 360) * Math.PI / 180);
        var axis = new Point2D(product.Position.Xmm - (cos * axisToCenter.X - sin * axisToCenter.Y),
            product.Position.Ymm - (sin * axisToCenter.X + cos * axisToCenter.Y));
        if (!Finite(axis) || !Contains(_baseRegion, axis)) return false;
        result = new(new(axis.X, axis.Y, PlaneZmm), r);
        return true;
    }

    public static PlanarCalibration Load(string path, CancellationToken ct = default, string? expectedSha256 = null)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > CameraCalibrationStore.MaximumResourceBytes)
            throw new InvalidDataException("平面标定资源大小必须在 1..1048576 字节内。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        ct.ThrowIfCancellationRequested();
        if (expectedSha256 is { Length: > 0 } && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("平面标定资源 SHA-256 与工程记录不一致。");
        var file = JsonSerializer.Deserialize<PlaneFile>(bytes, JsonDefaults.Options) ?? throw new InvalidDataException("平面标定资源为空。");
        var resource = new PlanarCalibration(file);
        if (!resource.Verified || !Acceptable(file.Fit, 4, file.ToleranceMm) || !Acceptable(file.Validation, 1, file.ToleranceMm) ||
            file.Fit.Checks.Select(p => p.Id).Intersect(file.Validation.Checks.Select(p => p.Id), StringComparer.Ordinal).Any())
            throw new InvalidDataException("平面标定资源缺少合格且独立的验证记录。");
        resource.CheckRecordedMapping(ct);
        return resource;
    }

    private void CheckRecordedMapping(CancellationToken ct)
    {
        var checks = Fit.Checks.Concat(Validation.Checks).ToArray();
        const string mismatch = "平面映射、覆盖区域与标定记录不一致。请恢复原始标定文件或重新标定。";
        if (checks.Length > 120) throw new InvalidDataException(mismatch);
        for (var i = 0; i < checks.Length; i++)
        for (var j = 0; j < i; j++)
            if (DistanceSquared(checks[i].Expected, checks[j].Expected) < .0001 ||
                (checks[i].SourcePixel is { } a && checks[j].SourcePixel is { } b && DistanceSquared(a, b) < .25))
                throw new InvalidDataException("平面标定文件中有重复点，验证点必须独立。");
        if (checks.All(p => p.SourcePixel is null))
        {
            // Legacy maps can still be cross-checked at every recorded hull vertex.
            foreach (var ray in _file.Region)
            {
                var xy = Transform(ray);
                if (!Fit.Checks.Any(p => DistanceSquared(p.Calculated, xy) <= 1e-14))
                    throw new InvalidDataException(mismatch);
            }
            return;
        }
        if (checks.Any(p => p.SourcePixel is not { } q || !Finite(q) ||
                            q.X < 0 || q.Y < 0 || q.X >= Width || q.Y >= Height))
            throw new InvalidDataException(mismatch);
        var rays = CameraUndistortion.NormalizeOriginalPixels(_file.Camera,
            checks.Select(p => p.SourcePixel!.Value).ToArray(), ct);
        var hull = Hull(rays.Take(Fit.Checks.Count));
        if (hull.Length != _file.Region.Length || hull.Where((p, i) => DistanceSquared(p, _file.Region[i]) > 1e-20).Any())
            throw new InvalidDataException(mismatch);
        for (var i = 0; i < checks.Length; i++)
            if (!Contains(_file.Region, rays[i]) || DistanceSquared(Transform(rays[i]), checks[i].Calculated) > 1e-14)
                throw new InvalidDataException(mismatch);
    }

    private Point2D Transform(Point2D p)
    {
        var h = _file.Matrix;
        var w = h[6] * p.X + h[7] * p.Y + h[8];
        var result = new Point2D((h[0] * p.X + h[1] * p.Y + h[2]) / w, (h[3] * p.X + h[4] * p.Y + h[5]) / w);
        if (Math.Abs(w) < 1e-12 || !Finite(result)) throw new InvalidOperationException("该点的平面投影无有限解。");
        return result;
    }

    private static bool ValidLimit(double v) => double.IsFinite(v) && v > 0;
    private static readonly PlaneValidation EmptyValidation = new([], 0, 0);
    private static PlaneValidation Summarize(IEnumerable<PlaneCheck> points)
    {
        var list = points.ToArray();
        return list.Length == 0 ? EmptyValidation : new(Array.AsReadOnly(list),
            Math.Sqrt(list.Average(p => p.ErrorMm * p.ErrorMm)), list.Max(p => p.ErrorMm));
    }
    private static bool Acceptable(PlaneValidation? metrics, int minimum, double limit) =>
        metrics?.Checks is { Count: <= 120 } points && points.Count >= minimum &&
        points.All(p => p is not null && !string.IsNullOrWhiteSpace(p.Id) && p.Inside &&
            Finite(p.Expected) && Finite(p.Calculated) && double.IsFinite(p.ErrorMm) && p.ErrorMm >= 0 && p.ErrorMm <= limit &&
            Math.Abs(p.ErrorMm - Math.Sqrt(DistanceSquared(p.Expected, p.Calculated))) <= 1e-8) &&
        points.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() == points.Count &&
        metrics.RmsMm == Summarize(points).RmsMm && metrics.MaxMm == points.Max(p => p.ErrorMm);

    private static bool Finite(Point2D p) => double.IsFinite(p.X) && double.IsFinite(p.Y);
    private static double DistanceSquared(Point2D p, Point2D q) => Math.Pow(p.X - q.X, 2) + Math.Pow(p.Y - q.Y, 2);
    private static double Cross(Point2D p, Point2D q, Point2D r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
    private static bool FourPointsInGeneralPosition(Point2D[] points)
    {
        var spanSquared = points.Max(p => points.Max(q => DistanceSquared(p, q)));
        for (var omit = 0; omit < 4; omit++)
        {
            var triangle = points.Where((_, i) => i != omit).ToArray();
            if (Math.Abs(Cross(triangle[0], triangle[1], triangle[2])) <= 1e-6 * spanSquared) return false;
        }
        return true;
    }
    private static bool Contains(Point2D[] hull, Point2D p) => Enumerable.Range(0, hull.Length)
        .All(i => Cross(hull[i], hull[(i + 1) % hull.Length], p) >= -1e-12);

    private static Point2D[] Hull(IEnumerable<Point2D> points)
    {
        var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (sorted.Any(p => !Finite(p))) return [];
        if (sorted.Length < 3) return sorted;
        static List<Point2D> Chain(IEnumerable<Point2D> points)
        {
            var chain = new List<Point2D>();
            foreach (var p in points)
            {
                while (chain.Count >= 2 && Cross(chain[^2], chain[^1], p) <= 0) chain.RemoveAt(chain.Count - 1);
                chain.Add(p);
            }
            return chain;
        }
        return [.. Chain(sorted).SkipLast(1), .. Chain(sorted.Reverse()).SkipLast(1)];
    }

    private static void EnsureCoverage(Point2D[] hull, double requiredSpan)
    {
        if (hull.Length < 3)
            throw new ArgumentException("对应点集中在一条线上。请在工作区另一侧和四角补点。");
        var width = hull.Max(p => p.X) - hull.Min(p => p.X);
        var height = hull.Max(p => p.Y) - hull.Min(p => p.Y);
        var area = Enumerable.Range(1, hull.Length - 2).Sum(i => Cross(hull[0], hull[i], hull[i + 1])) / 2;
        if (!double.IsFinite(area) || Math.Min(width, height) < requiredSpan ||
            area < .0075 * Math.Pow(Math.Max(width, height), 2))
            throw new ArgumentException("对应点集中在一条线或很窄的区域。请在工作区另一侧和四角补点。");
    }

    private sealed record PlaneFile(int Version, string Type, string CaptureGeometry, string Unit, string BaseFrame, double PlaneZmm,
        string IntrinsicsFingerprint, CameraCalibrationResource Camera, double[] Matrix, Point2D[] Region, double ToleranceMm,
        bool Verified, PlaneValidation Fit, PlaneValidation Validation);
}

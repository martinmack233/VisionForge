using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Measurement;

namespace VisionPlatform.Algorithms.Measurement;

public sealed record LineIntersectionOptions
{
    [DisplayName("平行角度容差 °"), Range(0d, 5d)]
    public double ParallelToleranceDegrees { get; init; } = .1;
}

public sealed record PointLineProjectionOptions
{
    [DisplayName("点索引（从 0 开始）"), Range(0, 99999)]
    public int Index { get; init; }

    [DisplayName("单点坐标空间")]
    public string CoordinateSpaceId { get; init; } = "image";
}

public sealed record PointSetSelectOptions
{
    [DisplayName("点索引（从 0 开始）"), Range(0, 99999)]
    public int Index { get; init; }
}

public sealed record PointSetCombineOptions
{
    [DisplayName("单点坐标空间")]
    public string CoordinateSpaceId { get; init; } = "image";
}

/// <summary>A measured point travels as a one-element set. An empty set preserves missing measurements across graph edges.</summary>
public sealed record NativeGeometryResult(EdgePointSet Points, MeasurementResult Result);

public static class NativeGeometry
{
    public const int MaxPoints = 100_000;
    private const string InvalidPoint = "点坐标必须有限且在 ±1e9 以内。";
    private const string SpaceMismatch = "几何输入必须位于同一坐标空间。";
    private const string InvalidCount = "每组输入和合并结果均需包含 1 至 100000 个点。";

    public static IReadOnlyList<string> Validate(LineIntersectionOptions p) =>
        p.ParallelToleranceDegrees is >= 0 and <= 5 ? [] : ["平行角度容差应在 0 到 5 度之间。"];

    public static IReadOnlyList<string> ValidateIndex(int index) =>
        index is >= 0 and < MaxPoints ? [] : ["点索引应在 0 到 99999 之间。"];

    public static IReadOnlyList<string> ValidateSpace(string space) =>
        string.IsNullOrWhiteSpace(space) ? ["请指定单点坐标空间。"] : [];

    public static NativeGeometryResult Missing(string kind, string space, string reason, double? angle = null)
    {
        var values = new Dictionary<string, double>();
        if (angle is { } a) values["Angle"] = a;
        return new(new([], space), MeasurementGeometry.Result(false, kind, space, Unit(kind, space), values, [], reason));
    }

    public static MeasurementResult MissingLineMeasurement(string kind, string space, string reason) =>
        MeasurementGeometry.Result(false, kind, space, kind == "AngleMeasure" ? "deg" : "px", new(), [], reason);

    public static NativeGeometryResult Intersect(LineGeometry a, LineGeometry b, LineIntersectionOptions options,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Check(Validate(options));
        const string kind = "LineIntersection";
        string space = a.CoordinateSpaceId;
        if (space != b.CoordinateSpaceId) return Missing(kind, space, SpaceMismatch);
        if (!MeasurementGeometry.ValidLine(a, space, out var error) || !MeasurementGeometry.ValidLine(b, space, out error))
            return Missing(kind, space, error!);

        var angle = MeasurementGeometry.Angle(a.Direction, b.Direction, true);
        var u = Normalize(a.Direction);
        var v = Normalize(b.Direction);
        var cross = u.X * v.Y - u.Y * v.X;
        // Avoid division by numerical zero even when the configured angular tolerance is zero.
        if (angle <= options.ParallelToleranceDegrees + 1e-12 || Math.Abs(cross) <= 1e-12)
            return Missing(kind, space, "两直线平行或接近平行，没有可靠交点。", angle);

        double t = ((b.Origin.X - a.Origin.X) * v.Y - (b.Origin.Y - a.Origin.Y) * v.X) / cross;
        var point = new Point2D(a.Origin.X + t * u.X, a.Origin.Y + t * u.Y);
        if (!MeasurementGeometry.Finite(point)) return Missing(kind, space, InvalidPoint, angle);
        return Single(kind, space, point, new() { ["Angle"] = angle });
    }

    public static NativeGeometryResult Select(EdgePointSet points, int index, CancellationToken ct = default)
    {
        const string kind = "PointSetSelect";
        var error = ReadPoint(points, index, ct, out var point);
        var result = error is null
            ? Single(kind, points.CoordinateSpaceId, point, new())
            : Missing(kind, points.CoordinateSpaceId, error);
        return result with { Points = result.Points with { SourceFrameId = points.SourceFrameId } };
    }

    private static string? ReadPoint(EdgePointSet points, int index, CancellationToken ct, out Point2D point)
    {
        ct.ThrowIfCancellationRequested();
        Check(ValidateIndex(index));
        point = default;
        if (string.IsNullOrWhiteSpace(points.CoordinateSpaceId)) return SpaceMismatch;
        if (points.Points is { Count: 0 }) return "本帧没有检出目标点。请先检查上游 Found、标定板内角点行列数和检测区域，再按索引取点。";
        if (points.Points is not { Count: >= 1 and <= MaxPoints }) return InvalidCount;
        if (index >= points.Points.Count) return $"点索引超出当前点集范围。共 {points.Points.Count} 个点，请选择 0 至 {points.Points.Count - 1}。";
        point = points.Points[index];
        return MeasurementGeometry.Finite(point) ? null : InvalidPoint;
    }

    public static NativeGeometryResult Project(EdgePointSet points, int index, LineGeometry line,
        CancellationToken ct = default)
    {
        var space = points.CoordinateSpaceId;
        const string kind = "PointLineProjection";
        var error = ReadPoint(points, index, ct, out var p);
        if (error != null) return Missing(kind, space, error);
        if (line.CoordinateSpaceId != space) return Missing(kind, space, SpaceMismatch);
        if (!MeasurementGeometry.ValidLine(line, space, out error)) return Missing(kind, space, error!);

        var u = Normalize(line.Direction);
        // The normal (-uy, ux) points clockwise in image coordinates (positive y down).
        double offset = u.X * (p.Y - line.Origin.Y) - u.Y * (p.X - line.Origin.X);
        var foot = new Point2D(p.X + offset * u.Y, p.Y - offset * u.X);
        if (!MeasurementGeometry.Finite(foot)) return Missing(kind, space, InvalidPoint);
        return Single(kind, space, foot, new() { ["Distance"] = Math.Abs(offset), ["SignedOffset"] = offset },
            new(MeasurementOverlayKind.Line, $"{Math.Abs(offset):F3} {Unit(kind, space)}", Array.AsReadOnly(new[] { p, foot }), space));
    }

    public static NativeGeometryResult Combine(IReadOnlyList<EdgePointSet> sets, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        const string kind = "PointSetCombine";
        if (sets.Count == 0) throw new ArgumentException("请至少连接一个点或点集。");
        var space = sets[0].CoordinateSpaceId;
        int count = 0;
        foreach (var set in sets)
        {
            if (string.IsNullOrWhiteSpace(space) || set.CoordinateSpaceId != space)
                return Missing(kind, space, SpaceMismatch);
            if (set.Points is not { Count: > 0 } || set.Points.Count > MaxPoints - count)
                return Missing(kind, space, InvalidCount);
            count += set.Points.Count;
        }

        var combined = new Point2D[count];
        int at = 0;
        foreach (var set in sets)
        {
            foreach (var point in set.Points)
            {
                if ((at & 255) == 0) ct.ThrowIfCancellationRequested();
                if (!MeasurementGeometry.Finite(point)) return Missing(kind, space, InvalidPoint);
                combined[at++] = point;
            }
        }
        var points = new EdgePointSet(Array.AsReadOnly(combined), space);
        return new(points, MeasurementGeometry.Result(true, kind, space, Unit(kind, space), new() { ["PointCount"] = count },
            [new(MeasurementOverlayKind.Points, "", points.Points, space)]));
    }

    private static NativeGeometryResult Single(string kind, string space, Point2D point,
        Dictionary<string, double> values, MeasurementOverlay? segment = null)
    {
        // The intersection measurement is an angle. Don't mix coordinates and degrees in a tolerance check.
        if (kind != "LineIntersection")
        {
            values["X"] = point.X;
            values["Y"] = point.Y;
        }
        var points = new EdgePointSet(Array.AsReadOnly(new[] { point }), space);
        var label = values.TryGetValue("Angle", out var angle) ? $"{angle:F3}°" : "";
        var mark = new MeasurementOverlay(MeasurementOverlayKind.Points, label, points.Points, space);
        return new(points, MeasurementGeometry.Result(true, kind, space, Unit(kind, space), values,
            segment == null ? [mark] : [segment, mark]));
    }

    private static string Unit(string kind, string space) => kind switch
    {
        "LineIntersection" => "deg",
        "PointSetCombine" => "count",
        _ => space?.StartsWith("mm:", StringComparison.Ordinal) == true ? "mm" : "px"
    };

    private static Point2D Normalize(Point2D direction)
    {
        double norm = MeasurementGeometry.Length(direction.X, direction.Y);
        return new(direction.X / norm, direction.Y / norm);
    }

    private static void Check(IReadOnlyList<string> errors)
    {
        if (errors.Count != 0) throw new ArgumentException(errors[0]);
    }
}

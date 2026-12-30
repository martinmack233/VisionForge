using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;

namespace VisionPlatform.Algorithms.Measurement;

/// <summary>A null reason means the supplied measurement can be used, not that the part is in tolerance.</summary>
public static class MeasurementDecisionChecks
{
    public static string? InvalidReason(MeasurementResult result)
    {
        if (!result.Valid) return string.IsNullOrWhiteSpace(result.ErrorReason) ? "测量无效。" : result.ErrorReason;
        if (string.IsNullOrWhiteSpace(result.CoordinateSpaceId)) return "缺少测量坐标系。";
        if (result.Values is null || result.Values.Values.Any(v => !double.IsFinite(v))) return "测量值无效。";
        return null;
    }

    public static string? InvalidReason(LineFitOutput fit)
    {
        if (InvalidReason(fit.Result) is { } error) return error;
        return MeasurementGeometry.ValidLine(fit.Line, fit.Result.CoordinateSpaceId, out var reason) ? null : reason;
    }

    public static string? InvalidReason(CircleFitOutput fit)
    {
        if (InvalidReason(fit.Result) is { } error) return error;
        return fit.Circle is { Radius: > 0 } circle && double.IsFinite(circle.Radius)
            && MeasurementGeometry.Finite(circle.Center) && circle.CoordinateSpaceId == fit.Result.CoordinateSpaceId
            ? null : "圆拟合几何无效。";
    }

    public static string? InvalidReason(TemplateMatchResult match)
    {
        if (!match.Success) return string.IsNullOrWhiteSpace(match.FailureReason) ? "定位失败。" : match.FailureReason;
        return double.IsFinite(match.Score) && MeasurementGeometry.Finite(new(match.CenterX, match.CenterY))
            && double.IsFinite(match.AngleDegrees) && double.IsFinite(match.Scale) && match.Scale > 0
            ? null : "定位结果无效。";
    }

    public static string? InvalidReason(EdgePointSet points, int minimum, CancellationToken token)
    {
        if (points.Points is null || points.Points.Count < minimum) return "有效点数不足。";
        if (string.IsNullOrWhiteSpace(points.CoordinateSpaceId)) return "缺少测量坐标系。";
        for (int i = 0; i < points.Points.Count; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            if (!MeasurementGeometry.Finite(points.Points[i])) return "点集坐标无效。";
        }
        return null;
    }
}

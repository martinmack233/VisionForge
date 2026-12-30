using System.Globalization;

namespace VisionPlatform.Contracts.Measurement;

/// <summary>One acquisition quality check. Passing it does not certify metric accuracy.</summary>
public static class CalibrationPoseCoverage
{
    public const double MinimumAngle = 5;

    // Avoid displaying a contradictory "5.00° < 5°" when an unrounded measurement is just below the limit.
    public static string DisplayAngle(double angle) =>
        angle.ToString(angle < MinimumAngle && angle >= MinimumAngle - .005 ? "R" : "F2", CultureInfo.InvariantCulture);

    public static string? Warning(double? maximumNormalAngle)
    {
        if (maximumNormalAngle is not double angle)
            return "内参姿态覆盖未知。上机前核对采集倾角并用独立实测点复验。 / Unknown board tilt. Review capture angles and verify independent measurements before use.";
        if (!double.IsFinite(angle) || angle is < 0 or > 180)
            throw new ArgumentException("标定板法线最大夹角必须在 0 到 180 度之间。");
        if (angle >= MinimumAngle) return null;
        var degrees = DisplayAngle(angle);
        return $"内参待复验（法线最大夹角 {degrees}° < {MinimumAngle}°）。仅供离线试算，补拍左右、前后倾斜视角后重新标定并用独立实测点复验。 / Limited board tilt. Offline only. Recalibrate with tilted views and verify independent measurements.";
    }
}

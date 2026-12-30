using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Algorithms.CameraCalibration;

public sealed record CameraCaptureConditions(string Camera, string Lens, string CaptureNotes);
public sealed record CalibrationReview(string Sample, bool Included, string Reason, double? ReprojectionRmsPixels);

/// <summary>Versioned five-coefficient OpenCV pinhole calibration; reported errors are fit errors.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CameraCalibrationResource
{
    public const string PinholeModel = "opencv-pinhole-k1-k2-p1-p2-k3";
    public const int MaximumDimension = 32766;
    public const long MaximumPixels = 100_000_000;
    public int SchemaVersion { get; }
    public string Model { get; }
    public int Width { get; }
    public int Height { get; }
    public double Fx { get; }
    public double Fy { get; }
    public double Cx { get; }
    public double Cy { get; }
    /// <summary>In this order: k1, k2, p1, p2, k3.</summary>
    public IReadOnlyList<double> Distortion { get; }
    public CameraCaptureConditions Conditions { get; }
    public double? ReprojectionRmsPixels { get; }
    public IReadOnlyList<CalibrationReview> Reviews { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BoardDetectionOptions? Board { get; }
    // Legacy files have no pose coverage information. Do not infer it from RMS or default to a pass.
    public const double MinimumViewNormalAngle = CalibrationPoseCoverage.MinimumAngle;
    private readonly double? _maximumViewNormalAngle;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MaximumViewNormalAngle
    {
        get => _maximumViewNormalAngle;
        init
        {
            if (value is double angle && (!double.IsFinite(angle) || angle is < 0 or > 180))
                throw new ArgumentException("标定板法线最大夹角必须在 0 到 180 度之间。");
            _maximumViewNormalAngle = value;
        }
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasInsufficientPoseCoverage => MaximumViewNormalAngle is double angle ? angle < MinimumViewNormalAngle : null;
    [JsonIgnore] public string GeometryId { get; }

    public CameraCalibrationResource(int schemaVersion, string model, int width, int height, double fx, double fy,
        double cx, double cy, IReadOnlyList<double> distortion, CameraCaptureConditions conditions,
        double? reprojectionRmsPixels = null, IReadOnlyList<CalibrationReview>? reviews = null)
        : this(schemaVersion, model, width, height, fx, fy, cx, cy, distortion, conditions, reprojectionRmsPixels, reviews, null) { }

    [JsonConstructor]
    public CameraCalibrationResource(int schemaVersion, string model, int width, int height, double fx, double fy,
        double cx, double cy, IReadOnlyList<double> distortion, CameraCaptureConditions conditions,
        double? reprojectionRmsPixels, IReadOnlyList<CalibrationReview>? reviews, BoardDetectionOptions? board)
    {
        if (schemaVersion != 1 || model != PinholeModel) throw new ArgumentException("不支持的面阵标定资源版本或相机模型。");
        ValidateSize(width, height);
        if (!double.IsFinite(fx) || !double.IsFinite(fy) || fx <= 0 || fy <= 0 ||
            !double.IsFinite(cx) || !double.IsFinite(cy))
            throw new ArgumentException("相机内参无效：焦距必须为有限正数，主点必须为有限像素坐标。");
        if (distortion is null || distortion.Count != 5 || distortion.Any(value => !double.IsFinite(value)))
            throw new ArgumentException("针孔畸变系数必须是五个有限数，依次为 k1、k2、p1、p2、k3。");
        if (conditions is null || !ValidText(conditions.Camera) || !ValidText(conditions.Lens) || !ValidText(conditions.CaptureNotes))
            throw new ArgumentException("必须记录相机、镜头与采集条件，字段最多 1024 字符。");
        if (!ValidError(reprojectionRmsPixels) || reviews is { Count: > 120 } || reviews?.Any(review =>
            review is null || !ValidText(review.Sample) || !ValidText(review.Reason) ||
            !ValidError(review.ReprojectionRmsPixels)) == true)
            throw new ArgumentException("标定样本检查记录或重投影误差无效。");
        SchemaVersion = schemaVersion; Model = model; Width = width; Height = height;
        Fx = fx; Fy = fy; Cx = cx; Cy = cy;
        Distortion = Array.AsReadOnly(distortion.ToArray()); Conditions = conditions;
        ReprojectionRmsPixels = reprojectionRmsPixels;
        Reviews = Array.AsReadOnly(reviews?.ToArray() ?? []);
        board?.Validate();
        Board = board;
        GeometryId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{SchemaVersion}:{Model}:{Width}:{Height}:") +
            string.Join(':', new[] { Fx, Fy, Cx, Cy }.Concat(Distortion).Select(value => value.ToString("R", CultureInfo.InvariantCulture))))));
    }

    public static void ValidateSize(int width, int height)
    {
        if (width is < 2 or > MaximumDimension || height is < 2 or > MaximumDimension ||
            (long)width * height > MaximumPixels)
            throw new ArgumentOutOfRangeException(nameof(width), "相机分辨率需在 2..32766 像素/轴，总像素不超过一亿。");
    }

    private static bool ValidText(string? value) => value is { Length: <= 1024 };
    private static bool ValidError(double? value) => value is not { } number || double.IsFinite(number) && number >= 0;
    internal double[,] Matrix() => new double[,] { { Fx, 0, Cx }, { 0, Fy, Cy }, { 0, 0, 1 } };
}

public static class CameraCalibrationStore
{
    public const int MaximumResourceBytes = 1024 * 1024;

    public static CameraCalibrationResource Load(string path, CancellationToken ct = default, string? expectedSha256 = null)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > MaximumResourceBytes)
            throw new InvalidDataException("相机标定资源大小必须在 1..1048576 字节内。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("读取期间相机标定资源长度发生变化。");
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(expectedSha256) &&
            !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("相机标定资源 SHA256 与工程记录不一致。");
        return JsonSerializer.Deserialize<CameraCalibrationResource>(bytes, JsonDefaults.Options)
            ?? throw new InvalidDataException("相机标定资源为空。");
    }

    public static void Save(string path, CameraCalibrationResource resource, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var fullPath = Path.GetFullPath(path);
        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        ct.ThrowIfCancellationRequested();
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(resource, JsonDefaults.Options);
            if (bytes.Length > MaximumResourceBytes) throw new InvalidDataException("相机标定资源超出 1 MiB。");
            File.WriteAllBytes(temp, bytes);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, fullPath, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

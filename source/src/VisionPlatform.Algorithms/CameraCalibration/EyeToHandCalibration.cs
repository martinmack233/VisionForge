using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Algorithms.CameraCalibration;

public sealed record HandEyeEvidence(RobotPoseConvention PoseConvention, BoardDetectionOptions Board, string IntrinsicsFingerprint,
    CameraCaptureConditions Conditions, string CaptureConfirmation, HandEyeLimits Limits, HandEyeGroupMetrics Fit,
    HandEyeGroupMetrics Validation, HandEyeView[] Views, double[][]? EndFromBoard, CalibrationReview[] Exclusions,
    double[][]? BaseFromBoard = null)
{
    // A passed hand-eye validation does not attest to the source intrinsics' pose coverage.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? IntrinsicsMaximumViewNormalAngle { get; init; }
}

/// <summary>Actual robot feedback associated by the caller with the specified acquisition frame.</summary>
public sealed record FrameRobotPose(Guid FrameId, string BaseFrame, string EndFrame, RobotEndKind EndKind,
    RigidCalibrationPose BaseFromEnd);

/// <summary>Validated camera extrinsics. Reads legacy stationary camera calibration files.</summary>
public sealed class EyeToHandCalibration
{
    public const string OpticalFrame = "camera_optical";
    private readonly CalibrationFile _file;
    private readonly RigidCalibrationPose _cameraTransform;
    private readonly CameraCalibrationResource _intrinsics;

    private EyeToHandCalibration(CalibrationFile file)
    {
        if (file.SchemaVersion is not (1 or 2) || !file.ValidationPassed || file.TranslationUnit != "m" ||
            !RobotPoseConvention.ValidFrame(file.ParentFrame) || !RobotPoseConvention.ValidFrame(file.ChildFrame) ||
            file.ParentFrame == file.ChildFrame)
            throw new InvalidDataException("只接受已验收的米制外参资源。");
        if (file.SchemaVersion == 1 && (file.Mount is not null || file.Direction is not null || file.EndFromCamera is not null) ||
            file.SchemaVersion == 2 && (file.Mount is not (CameraMount.EyeToHand or CameraMount.EyeInHand) ||
                file.Direction != DirectionFor(file.Mount.Value) || file.Evidence is null ||
                file.ChildFrame != OpticalFrame || (file.Matrix is null) == (file.EndFromCamera is null) ||
                (file.EndFromCamera is not null) != (file.Mount == CameraMount.EyeInHand)))
            throw new InvalidDataException("外参资源的相机安装位置、矩阵方向或验证状态不一致。");
        _cameraTransform = RigidCalibrationPose.Read(file.EndFromCamera ?? file.Matrix);
        var k = file.CameraMatrix;
        if (k is null || k.Length != 3 || k.Any(row => row is null || row.Length != 3 || row.Any(x => !double.IsFinite(x))) ||
            k[0][1] != 0 || k[1][0] != 0 || k[2][0] != 0 || k[2][1] != 0 || k[2][2] != 1)
            throw new InvalidDataException("外参资源的针孔内参矩阵无效。");
        _intrinsics = new(1, CameraCalibrationResource.PinholeModel, file.ImageWidth, file.ImageHeight,
            k[0][0], k[1][1], k[0][2], k[1][2], file.Distortion, file.Evidence?.Conditions ?? new("", "", ""))
            { MaximumViewNormalAngle = file.Evidence?.IntrinsicsMaximumViewNormalAngle };
        if (file.Evidence is { } evidence)
        {
            evidence.PoseConvention.Validate();
            evidence.Board.Validate();
            evidence.Limits.Validate();
            _ = RigidCalibrationPose.Read(file.Mount == CameraMount.EyeInHand ? evidence.BaseFromBoard : evidence.EndFromBoard);
            if (evidence.Views is null || evidence.Views.Length > 120 || evidence.Validation.Count is < 3 or > 5 || evidence.Fit.Count < 5 ||
                (file.Mount == CameraMount.EyeInHand ? evidence.PoseConvention.EndFrame : evidence.PoseConvention.BaseFrame) != file.ParentFrame ||
                file.ChildFrame != OpticalFrame ||
                evidence.IntrinsicsFingerprint != _intrinsics.GeometryId ||
                evidence.Views.Any(view => !double.IsFinite(view.TranslationErrorMm) || !double.IsFinite(view.RotationErrorDegrees) ||
                    !double.IsFinite(view.ReprojectionRmsPixels) || view.TranslationErrorMm < 0 || view.RotationErrorDegrees < 0 || view.ReprojectionRmsPixels < 0 ||
                    view.TranslationErrorMm > evidence.Limits.TranslationMillimetres || view.RotationErrorDegrees > evidence.Limits.RotationDegrees ||
                    view.ReprojectionRmsPixels > evidence.Limits.ReprojectionPixels))
                throw new InvalidDataException("外参资源的内参指纹、坐标系或验证摘要不一致。");
        }
        _file = file;
    }

    public CameraMount Mount => _file.Mount ?? CameraMount.EyeToHand;
    public string MatrixDirection => DirectionFor(Mount);
    public string BaseFrame => _file.Evidence?.PoseConvention.BaseFrame ?? _file.ParentFrame;
    public string ParentFrame => _file.ParentFrame;
    public string CameraFrame => _file.ChildFrame;
    public HandEyeEvidence? Evidence => _file.Evidence;
    public double[][]? BaseFromCamera => Mount == CameraMount.EyeToHand ? _cameraTransform.Rows() : null;
    public double[][]? EndFromCamera => Mount == CameraMount.EyeInHand ? _cameraTransform.Rows() : null;
    public string IntrinsicsFingerprint => _intrinsics.GeometryId;
    public double? IntrinsicsMaximumViewNormalAngle => _intrinsics.MaximumViewNormalAngle;
    public string TranslationUnit => _file.TranslationUnit;
    private static string DirectionFor(CameraMount mode) => mode == CameraMount.EyeInHand ? "end_T_camera" : "base_T_camera";

    public static EyeToHandCalibration Load(string path, CancellationToken ct = default, string? expectedSha256 = null)
    {
        ct.ThrowIfCancellationRequested();
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > CameraCalibrationStore.MaximumResourceBytes)
            throw new InvalidDataException("外参资源大小必须在 1..1048576 字节内。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException("读取期间外参资源长度发生变化。");
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(expectedSha256) && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("外参资源 SHA-256 与工程记录不一致。");
        return new(JsonSerializer.Deserialize<CalibrationFile>(bytes, JsonDefaults.Options) ?? throw new InvalidDataException("外参资源为空。"));
    }

    public static void Save(string path, HandEyeResult solution, CameraCalibrationResource intrinsics,
        RobotPoseConvention convention, BoardDetectionOptions board, string confirmation, IReadOnlyList<CalibrationReview> exclusions,
        CancellationToken ct = default)
    {
        if (!solution.Passed || solution.DiagnosticOnly) throw new InvalidOperationException("只有通过独立验证且位姿来源已核实的结果才能保存为外参资源。");
        var movingCamera = solution.Mount == CameraMount.EyeInHand;
        var evidence = new HandEyeEvidence(convention, board, intrinsics.GeometryId, intrinsics.Conditions, confirmation,
            solution.Limits, solution.Fit, solution.Validation, solution.Views.ToArray(),
            movingCamera ? null : solution.FixedBoard.Rows(), exclusions.ToArray(), movingCamera ? solution.FixedBoard.Rows() : null)
            { IntrinsicsMaximumViewNormalAngle = intrinsics.MaximumViewNormalAngle };
        double[][] k = [[intrinsics.Fx, 0, intrinsics.Cx], [0, intrinsics.Fy, intrinsics.Cy], [0, 0, 1]];
        var file = new CalibrationFile(2, movingCamera ? convention.EndFrame : convention.BaseFrame, OpticalFrame, "m", true,
            movingCamera ? null : solution.CameraTransform.Rows(), intrinsics.Width, intrinsics.Height, k,
            intrinsics.Distortion.ToArray(), evidence, solution.Mount, DirectionFor(solution.Mount), movingCamera ? solution.CameraTransform.Rows() : null);
        _ = new EyeToHandCalibration(file);
        WriteJson(path, file, ct);
    }

    public static void WriteDiagnostics(string path, HandEyeResult solution, CancellationToken ct = default) =>
        WriteJson(path, new { ValidationPassed = solution.Passed, solution.DiagnosticOnly, solution.Mount, solution.Fit, solution.Validation, solution.Limits, solution.Views }, ct);

    public void RequireMatchingIntrinsics(CameraCalibrationResource intrinsics)
    {
        if (_intrinsics.GeometryId != intrinsics.GeometryId)
            throw new InvalidDataException("当前相机分辨率、内参或畸变参数与求解外参时使用的参数不一致。");
    }

    public (double X, double Y, double Z) CameraToBaseMetres(double x, double y, double z) =>
        CameraToBaseMetres(x, y, z, null, null);

    public (double X, double Y, double Z) CameraToBaseMetres(double x, double y, double z, Guid? frameId, FrameRobotPose? pose)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) || z <= 0)
            throw new ArgumentException("相机光学坐标必须是有限 XYZ，Z 须大于零。");
        if (Mount == CameraMount.EyeToHand) return _cameraTransform.Map(x, y, z);
        var convention = Evidence!.PoseConvention;
        if (pose?.BaseFromEnd is null || frameId is null || frameId == Guid.Empty || pose.FrameId != frameId ||
            pose.BaseFrame != convention.BaseFrame || pose.EndFrame != convention.EndFrame || pose.EndKind != convention.EndKind)
            throw new ArgumentException("眼在手上需要与当前图像帧 ID、基座、法兰或固定 TCP 一致的实际 base_T_end 位姿。");
        return pose.BaseFromEnd.Compose(_cameraTransform).Map(x, y, z);
    }

    public (double X, double Y, double Z) IntersectBasePlaneMetres(Point2D originalPixel, double planeZ)
    {
        if (Mount != CameraMount.EyeToHand) throw new InvalidOperationException("固定平面像素投影节点只接受眼在手外标定资源。");
        if (!double.IsFinite(planeZ) || !double.IsFinite(originalPixel.X) || !double.IsFinite(originalPixel.Y) ||
            originalPixel.X < 0 || originalPixel.Y < 0 || originalPixel.X >= _intrinsics.Width || originalPixel.Y >= _intrinsics.Height)
            throw new ArgumentException("工作平面或原图像素无效。");
        using var input = Mat.FromArray(new[] { new Point2f((float)originalPixel.X, (float)originalPixel.Y) });
        using var output = new Mat();
        using var k = Mat.FromArray(_intrinsics.Matrix());
        using var d = Mat.FromArray(_intrinsics.Distortion.ToArray());
        Cv2.UndistortPoints(input, output, k, d);
        var ray = output.At<Vec2f>(0, 0);
        return IntersectRay(ray.Item0, ray.Item1, planeZ);
    }

    // Corrected pixels already use the new K (including any valid-region crop).
    public (double X, double Y, double Z) IntersectCorrectedPlaneMetres(CameraUndistortionGeometry geometry,
        Point2D pixel, double planeZ)
    {
        RequireMatchingIntrinsics(geometry.Calibration);
        if (Mount != CameraMount.EyeToHand || !double.IsFinite(planeZ) ||
            !(pixel.X >= 0 && pixel.X < geometry.Width && pixel.Y >= 0 && pixel.Y < geometry.Height))
            throw new ArgumentException("需要固定相机、有效工作面和去畸变图像内的点。");
        return IntersectRay((pixel.X - geometry.OutputCx) / geometry.OutputFx,
            (pixel.Y - geometry.OutputCy) / geometry.OutputFy, planeZ);
    }

    private (double X, double Y, double Z) IntersectRay(double rx, double ry, double planeZ)
    {
        var (x, y, z) = _cameraTransform.Map(0, 0, 0);
        var (u, v, w) = _cameraTransform.Map(rx, ry, 1);
        if (Math.Abs(w - z) < 1e-9) throw new InvalidOperationException("相机射线与工作平面近平行。");
        var t = (planeZ - z) / (w - z);
        if (!double.IsFinite(t) || t <= 0) throw new InvalidOperationException("工作平面交点位于相机后方或与相机重合。");
        return (x + t * (u - x), y + t * (v - y), planeZ);
    }

    internal static void WriteJson<T>(string path, T value, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, JsonDefaults.Options);
        if (data.Length > CameraCalibrationStore.MaximumResourceBytes) throw new InvalidDataException("标定资源超出 1 MiB。");
        var full = Path.GetFullPath(path);
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ct.ThrowIfCancellationRequested();
            File.WriteAllBytes(temp, data);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, full, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private sealed record CalibrationFile(
        [property: JsonPropertyName("schema_version")] int SchemaVersion,
        [property: JsonPropertyName("parent_frame")] string ParentFrame,
        [property: JsonPropertyName("child_frame")] string ChildFrame,
        [property: JsonPropertyName("translation_unit")] string TranslationUnit,
        [property: JsonPropertyName("validation_passed")] bool ValidationPassed,
        [property: JsonPropertyName("base_T_camera"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[][]? Matrix,
        [property: JsonPropertyName("image_width")] int ImageWidth,
        [property: JsonPropertyName("image_height")] int ImageHeight,
        [property: JsonPropertyName("camera_matrix")] double[][] CameraMatrix,
        [property: JsonPropertyName("distortion")] double[] Distortion,
        [property: JsonPropertyName("evidence")] HandEyeEvidence? Evidence = null,
        [property: JsonPropertyName("mount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CameraMount? Mount = null,
        [property: JsonPropertyName("matrix_direction"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Direction = null,
        [property: JsonPropertyName("end_T_camera"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[][]? EndFromCamera = null);
}

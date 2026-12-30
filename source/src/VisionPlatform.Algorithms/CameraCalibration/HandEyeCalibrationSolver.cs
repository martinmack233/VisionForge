using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Algorithms.CameraCalibration;

public enum RobotMatrixDirection { BaseFromEnd, EndFromBase }
public enum CalibrationLengthUnit { Metres, Millimetres }
public enum RobotEndKind { Flange, FixedTcp }
public enum CalibrationGroup { Fit, Validation }
public enum CameraMount { EyeToHand, EyeInHand, FourAxisPlane }
public enum RobotPoseProvenance { Unknown, ActualFeedback, Target, Synthetic, Unverified }

public sealed record RobotPoseConvention(RobotMatrixDirection Direction, CalibrationLengthUnit Unit, string BaseFrame, RobotEndKind EndKind, string EndFrame)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Direction) || !Enum.IsDefined(Unit) || !Enum.IsDefined(EndKind) ||
            !ValidFrame(BaseFrame) || !ValidFrame(EndFrame) || BaseFrame == EndFrame ||
            BaseFrame == EyeToHandCalibration.OpticalFrame || EndFrame == EyeToHandCalibration.OpticalFrame)
            throw new ArgumentException("请选择矩阵方向和单位，并为基座及末端指定不同的坐标系名称。");
    }

    internal static bool ValidFrame(string? name) => name is { Length: > 0 and <= 120 } && !name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
}

public sealed record RobotPoseEntry(string Image, RigidCalibrationPose? BaseFromEnd, string? Error,
    DateTimeOffset? Time = null, string? Source = null, RobotPoseProvenance Provenance = RobotPoseProvenance.Unknown,
    string? ToolId = null, bool ToolConflict = false);
public sealed record RobotPoseMetadata(RobotPoseConvention? Convention, int Count, RobotPoseProvenance Provenance = RobotPoseProvenance.Unknown,
    IReadOnlyList<string>? MissingFields = null, string? ToolId = null)
{
    public bool IsLegacy => Convention is null;
}

public static class RobotPoseFile
{
    public static RobotPoseMetadata Inspect(string path, CancellationToken ct = default)
    {
        using var json = ReadFile(path, ct);
        return Metadata(json.RootElement);
    }

    public static RobotPoseMetadata Inspect(string path, RobotPoseConvention fallback, CancellationToken ct = default)
    {
        using var json = ReadFile(path, ct);
        return Metadata(json.RootElement, fallback);
    }

    public static string[] Differences(RobotPoseConvention file, RobotPoseConvention current)
    {
        var diffs = new List<string>();
        void Add<T>(string field, T actual, T selected)
        { if (!EqualityComparer<T>.Default.Equals(actual, selected)) diffs.Add($"{field}: {actual} / {selected}"); }
        Add("matrix_direction", file.Direction, current.Direction);
        Add("translation_unit", file.Unit, current.Unit);
        Add("base_frame", file.BaseFrame, current.BaseFrame);
        Add("end_kind", file.EndKind, current.EndKind);
        Add("end_frame", file.EndFrame, current.EndFrame);
        return diffs.ToArray();
    }

    public static void SaveTemplate(string path, RobotPoseConvention convention, CancellationToken ct = default)
    {
        convention.Validate();
        var sample = RigidCalibrationPose.Read([[.866025403784, -.5, 0, .410], [.5, .866025403784, 0, -.120], [0, 0, 1, .530], [0,0,0,1]]);
        if (convention.Direction == RobotMatrixDirection.EndFromBase) sample = sample.Inverse();
        var matrix = sample.Rows();
        if (convention.Unit == CalibrationLengthUnit.Millimetres)
            for (var i = 0; i < 3; i++) matrix[i][3] *= 1000;
        EyeToHandCalibration.WriteJson(path, new
        {
            format_version = 1, matrix_direction = convention.Direction == RobotMatrixDirection.BaseFromEnd ? "base_T_end" : "end_T_base",
            translation_unit = convention.Unit == CalibrationLengthUnit.Metres ? "m" : "mm",
            base_frame = convention.BaseFrame, end_kind = convention.EndKind == RobotEndKind.Flange ? "flange" : "fixed_tcp", end_frame = convention.EndFrame,
            matrix_layout = "row-major 4x4; translation in last column; last row [0,0,0,1]",
            samples = new[] { new { image = "photo-01.png", matrix } }
        }, ct);
    }

    public static IReadOnlyDictionary<string, RobotPoseEntry> Load(string path, RobotPoseConvention convention, CancellationToken ct = default)
    {
        convention.Validate();
        using var json = ReadFile(path, ct);
        var metadata = Metadata(json.RootElement, convention);
        if (metadata.Convention is { } specified && specified != convention)
            throw new InvalidDataException("位姿文件与当前约定不一致（文件 / 当前）： " + string.Join(" · ", Differences(specified, convention)));
        var samples = json.RootElement.GetProperty("samples");
        var tools = samples.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object)
            .Select(ReadToolId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var expectedTool = metadata.ToolId ?? (tools.Length == 1 ? tools[0] : null);
        var result = new Dictionary<string, RobotPoseEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in samples.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("image", out var field) ||
                field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: > 0 and <= 255 } image ||
                image != Path.GetFileName(image) || image.Contains('/') || image.Contains('\\'))
                throw new InvalidDataException("每条位姿须给出照片文件名 image，包括扩展名，不带目录。");
            if (result.ContainsKey(image))
            {
                result[image] = new(image, null, "重复的位姿文件名");
                continue;
            }
            try
            {
                var fields = row.EnumerateObject().Select(item => item.Name).ToArray();
                if (fields.Distinct(StringComparer.Ordinal).Count() != fields.Length ||
                    fields.Any(key => key is not ("image" or "matrix" or "timestamp" or "source" or "tool_id" or "end_frame")) ||
                    !row.TryGetProperty("matrix", out var matrix))
                    throw new ArgumentException("每条位姿需要 image 和 matrix，可附 timestamp 和 source。");
                var raw = matrix.Deserialize<double[][]>(JsonDefaults.Options);
                var pose = RigidCalibrationPose.Read(raw, convention.Unit == CalibrationLengthUnit.Millimetres ? 0.001 : 1);
                DateTimeOffset? time = null;
                if (row.TryGetProperty("timestamp", out var stamp))
                {
                    var text = stamp.GetString();
                    if (text is null || !stamp.TryGetDateTimeOffset(out var parsed) ||
                        !(text.EndsWith('Z') || text.Length >= 6 && text[^6] is '+' or '-'))
                        throw new ArgumentException("位姿时间须使用带时区的 ISO 8601。");
                    time = parsed;
                }
                var source = row.TryGetProperty("source", out var provenance) ? provenance.GetString() : null;
                var tool = ReadToolId(row);
                var endFrame = row.TryGetProperty("end_frame", out var rowFrame) ? rowFrame.GetString() : convention.EndFrame;
                var toolConflict = endFrame != convention.EndFrame || convention.EndKind == RobotEndKind.FixedTcp &&
                    (expectedTool is null && tools.Length > 1 || tool is not null && tool != expectedTool);
                result.Add(image, new(image, convention.Direction == RobotMatrixDirection.BaseFromEnd ? pose : pose.Inverse(),
                    null, time, source, ClassifySource(source, metadata.Provenance), tool ?? expectedTool, toolConflict));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException)
            {
                result.Add(image, new(image, null, ex.Message));
            }
        }
        return result;
    }

    private static JsonDocument ReadFile(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        if (input.Length is < 1 or > CameraCalibrationStore.MaximumResourceBytes)
            throw new InvalidDataException("位姿 JSON 须在 1 MiB 内。");
        return JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 10 });
    }

    private static RobotPoseMetadata Metadata(JsonElement root, RobotPoseConvention? fallback = null)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("samples", out var samples) || samples.ValueKind != JsonValueKind.Array ||
            samples.GetArrayLength() is < 1 or > 120)
            throw new InvalidDataException("位姿 JSON 须包含 samples 数组，含 1..120 条记录。");
        var names = root.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Length == 1) return new(null, samples.GetArrayLength());
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            !root.TryGetProperty("format_version", out var version) || !version.TryGetInt32(out var v) || v != 1)
            throw new InvalidDataException("位姿模板版本缺失、重复或不受支持。");
        var missing = new List<string>();
        string Field(string key, string? defaultValue = null)
        {
            if (root.TryGetProperty(key, out var item))
                return item.ValueKind == JsonValueKind.String && item.GetString() is { } text ? text :
                    throw new InvalidDataException($"位姿模板的 {key} 格式无效。");
            if (defaultValue is null) throw new InvalidDataException($"位姿模板缺少 {key}。");
            missing.Add(key);
            return defaultValue;
        }
        const string layout = "row-major 4x4; translation in last column; last row [0,0,0,1]";
        if (Field("matrix_layout", fallback is null ? null : layout) != layout)
            throw new InvalidDataException("只支持按行排列的 4×4，平移在末列。");
        var convention = new RobotPoseConvention(Field("matrix_direction", fallback?.Direction switch
        {
            RobotMatrixDirection.BaseFromEnd => "base_T_end", RobotMatrixDirection.EndFromBase => "end_T_base", _ => null
        }) switch
        {
            "base_T_end" => RobotMatrixDirection.BaseFromEnd, "end_T_base" => RobotMatrixDirection.EndFromBase,
            _ => throw new InvalidDataException("matrix_direction 无效。")
        }, Field("translation_unit", fallback?.Unit switch
        {
            CalibrationLengthUnit.Metres => "m", CalibrationLengthUnit.Millimetres => "mm", _ => null
        }) switch
        {
            "m" => CalibrationLengthUnit.Metres, "mm" => CalibrationLengthUnit.Millimetres,
            _ => throw new InvalidDataException("translation_unit 无效。")
        }, Field("base_frame", fallback?.BaseFrame), Field("end_kind", fallback?.EndKind switch
        {
            RobotEndKind.Flange => "flange", RobotEndKind.FixedTcp => "fixed_tcp", _ => null
        }) switch
        {
            "flange" => RobotEndKind.Flange, "fixed_tcp" => RobotEndKind.FixedTcp,
            _ => throw new InvalidDataException("end_kind 无效。")
        }, Field("end_frame", fallback?.EndFrame));
        convention.Validate();
        var declared = root.TryGetProperty("pose_kind", out _) ? Field("pose_kind") switch
        {
            "actual_feedback" => RobotPoseProvenance.ActualFeedback,
            "target" => RobotPoseProvenance.Target,
            "unverified" => RobotPoseProvenance.Unverified,
            _ => throw new InvalidDataException("pose_kind 须为 actual_feedback、target 或 unverified。")
        } : RobotPoseProvenance.Unknown;
        return new(convention, samples.GetArrayLength(), ClassifySource(
            root.TryGetProperty("source", out _) ? Field("source") : null, declared), missing.ToArray(), ReadToolId(root));
    }

    private static string? ReadToolId(JsonElement row)
    {
        if (!row.TryGetProperty("tool_id", out var tool)) return null;
        if (tool.ValueKind == JsonValueKind.String && RobotPoseConvention.ValidFrame(tool.GetString())) return tool.GetString();
        if (tool.ValueKind == JsonValueKind.Number && tool.TryGetInt64(out _)) return tool.GetRawText();
        throw new InvalidDataException("tool_id 须为工具编号或不含空格的工具名称。");
    }

    private static RobotPoseProvenance ClassifySource(string? source, RobotPoseProvenance declared)
    {
        if (declared == RobotPoseProvenance.Target || source is not null &&
            new[] { "目标位姿", "示教位姿", "target", "setpoint", "commanded", "teach pendant target" }
                .Any(term => source.Contains(term, StringComparison.OrdinalIgnoreCase)))
            return RobotPoseProvenance.Target;
        if (source is not null && new[] { "未核验", "未经核对", "unverified", "not verified" }
            .Any(term => source.Contains(term, StringComparison.OrdinalIgnoreCase)))
            return RobotPoseProvenance.Unverified;
        return declared;
    }
}

public sealed record HandEyeLimits(double ReprojectionPixels = 1.5, double TranslationMillimetres = 5, double RotationDegrees = 2)
{
    public void Validate()
    {
        if (!double.IsFinite(ReprojectionPixels) || ReprojectionPixels is <= 0 or > 100 ||
            !double.IsFinite(TranslationMillimetres) || TranslationMillimetres is <= 0 or > 1000 ||
            !double.IsFinite(RotationDegrees) || RotationDegrees is <= 0 or > 90)
            throw new ArgumentException("验收限值须为正数，上限分别为 100 px、1000 mm、90°。");
    }
}

public sealed record HandEyeSample(string Image, BoardObservation Observation, BoardOrientation Orientation, RigidCalibrationPose BaseFromEnd,
    CalibrationGroup Group, bool OrientationConfirmed);
public sealed record BoardPoseResult(RigidCalibrationPose CameraFromBoard, double ReprojectionRmsPixels, IReadOnlyList<CalibrationPixelError> PixelErrors);
public sealed record HandEyeView(string Image, CalibrationGroup Group, BoardOrientation Orientation, double ReprojectionRmsPixels,
    double TranslationErrorMm, double RotationErrorDegrees);
public sealed record HandEyeGroupMetrics(int Count, double TranslationRmsMm, double MaximumTranslationMm,
    double RotationRmsDegrees, double MaximumRotationDegrees);
public sealed record HandEyeResult(RigidCalibrationPose CameraTransform, RigidCalibrationPose FixedBoard, bool Passed,
    IReadOnlyList<HandEyeView> Views, HandEyeGroupMetrics Fit, HandEyeGroupMetrics Validation, HandEyeLimits Limits,
    IReadOnlyDictionary<string, BoardPoseResult> BoardPoses)
{
    public CameraMount Mount { get; init; }
    public bool DiagnosticOnly { get; init; }
    public RigidCalibrationPose BaseFromCamera => Mount == CameraMount.EyeToHand ? CameraTransform :
        throw new InvalidOperationException("眼在手上的结果为 end_T_camera。");
    public RigidCalibrationPose EndFromBoard => Mount == CameraMount.EyeToHand ? FixedBoard :
        throw new InvalidOperationException("眼在手上的固定标定板位姿为 base_T_board。");
}

public static class HandEyeCalibrationSolver
{
    public static BoardPoseResult EstimateBoardPose(BoardObservation observation, BoardOrientation orientation,
        CameraCalibrationResource intrinsics, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!observation.Found || observation.Width != intrinsics.Width || observation.Height != intrinsics.Height)
            throw new ArgumentException("标定板点阵不完整，或原图尺寸与加载的相机内参不符。");
        var model = observation.Board.ObjectPoints(.001);
        var points = observation.OrderedPoints(orientation);
        if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X < 0 || p.Y < 0 ||
                            p.X >= intrinsics.Width || p.Y >= intrinsics.Height))
            throw new ArgumentException("标定板图像点超出原图范围。");
        var image = points.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
        using var modelMat = Mat.FromArray(model);
        using var imageMat = Mat.FromArray(image);
        using var matrix = Mat.FromArray(intrinsics.Matrix());
        using var dist = Mat.FromArray(intrinsics.Distortion.ToArray());
        using var rotation = new Mat();
        using var translation = new Mat();
        Cv2.SolvePnP(modelMat, imageMat, matrix, dist, rotation, translation, false, SolvePnPMethod.Iterative);
        using var rotationMatrix = new Mat();
        Cv2.Rodrigues(rotation, rotationMatrix);
        var cameraFromBoard = RigidCalibrationPose.FromOpenCv(rotationMatrix, translation);
        if (model.Any(p => cameraFromBoard.Map(p.X, p.Y, p.Z).Z <= 0))
            throw new InvalidOperationException("位姿估计把板点放到了相机后方。请复查标定板方向和采图条件。");
        var t = cameraFromBoard.Translation;
        Cv2.ProjectPoints(model, cameraFromBoard.RotationVector(), new[] { t.Item0, t.Item1, t.Item2 }, intrinsics.Matrix(),
            intrinsics.Distortion.ToArray(), out Point2f[] projected, out _);
        ct.ThrowIfCancellationRequested();
        var errors = CameraCalibrationSolver.Errors(points, projected);
        var rms = CameraCalibrationSolver.Rms(errors);
        if (!double.IsFinite(rms)) throw new InvalidOperationException("标定板位姿不稳定。");
        return new(cameraFromBoard, rms, errors);
    }

    public static HandEyeResult Solve(IReadOnlyList<HandEyeSample> samples, CameraCalibrationResource intrinsics, HandEyeLimits limits,
        CancellationToken ct = default) => Solve(samples, intrinsics, limits, CameraMount.EyeToHand, ct);

    public static HandEyeResult Solve(IReadOnlyList<HandEyeSample> samples, CameraCalibrationResource intrinsics, HandEyeLimits limits,
        CameraMount mount, CancellationToken ct = default)
    {
        limits.Validate();
        if (mount is not (CameraMount.EyeToHand or CameraMount.EyeInHand))
            throw new ArgumentException("三维手眼求解器只接受眼在手外或眼在手上。四轴平面定位使用对应点求解。");
        var fit = samples.Where(s => s.Group == CalibrationGroup.Fit).ToArray();
        var held = samples.Where(s => s.Group == CalibrationGroup.Validation).ToArray();
        if (samples.Count > 120 || fit.Length < 5 || held.Length is < 3 or > 5 || fit.Length + held.Length != samples.Count)
            throw new ArgumentException("需要至少 5 组拟合样本及 3–5 组独立验证样本，总数不超过 120。");
        if (samples.Select(s => s.Image).Distinct(StringComparer.OrdinalIgnoreCase).Count() != samples.Count ||
            samples.Select(s => s.Observation.FrameId).Distinct().Count() != samples.Count ||
            samples.Any(s => s.Observation.Board != samples[0].Observation.Board || !s.OrientationConfirmed))
            throw new ArgumentException("请核对每张图的板坐标方向。整批使用同一实体板，照片不能重复。");
        var duplicate = samples.SelectMany((a, i) => samples.Skip(i + 1).Where(b =>
            a.BaseFromEnd.TranslationDistanceMillimetres(b.BaseFromEnd) < .2 && a.BaseFromEnd.RotationDistanceDegrees(b.BaseFromEnd) < .2)
            .Select(b => (a.Image, Other: b.Image))).FirstOrDefault();
        if (duplicate != default)
            throw new ArgumentException($"位姿近乎重复：{duplicate.Image} / {duplicate.Other}。请采集不同姿态或排除其中一张。");
        if (!HasDiverseRotation(fit.Select(s => s.BaseFromEnd).ToArray()))
            throw new ArgumentException("拟合姿态缺少两个非平行旋转轴。请围绕不同轴转动至少约 5°，并增加工作区的位置覆盖。");
        var poses = samples.ToDictionary(s => s.Image, s => EstimateBoardPose(s.Observation, s.Orientation, intrinsics, ct), StringComparer.OrdinalIgnoreCase);
        ct.ThrowIfCancellationRequested();

        // OpenCV estimates the camera pose in the moving reference. Inverting the robot
        // transform exchanges the fixed and moving roles for a stationary camera.
        var robot = fit.Select(s => mount == CameraMount.EyeInHand ? s.BaseFromEnd : s.BaseFromEnd.Inverse()).ToArray();
        var cameraFromBoard = fit.Select(s => poses[s.Image].CameraFromBoard).ToArray();
        var native = new List<Mat>();
        Mat[] Keep(IEnumerable<Mat> mats) => mats.Select(mat => { native.Add(mat); return mat; }).ToArray();
        RigidCalibrationPose cameraTransform;
        try
        {
            using var rotation = new Mat();
            using var translation = new Mat();
            Cv2.CalibrateHandEye(Keep(robot.Select(p => p.RotationMat())), Keep(robot.Select(p => p.TranslationMat())),
                Keep(cameraFromBoard.Select(p => p.RotationMat())), Keep(cameraFromBoard.Select(p => p.TranslationMat())),
                rotation, translation, HandEyeCalibrationMethod.PARK);
            cameraTransform = RigidCalibrationPose.FromOpenCv(rotation, translation);
        }
        finally { foreach (var mat in native) mat.Dispose(); }
        ct.ThrowIfCancellationRequested();
        RigidCalibrationPose BoardInFixedFrame(HandEyeSample s) =>
            (mount == CameraMount.EyeInHand ? s.BaseFromEnd : s.BaseFromEnd.Inverse())
                .Compose(cameraTransform).Compose(poses[s.Image].CameraFromBoard);
        var fixedBoard = Mean(fit.Select(BoardInFixedFrame).ToArray());
        var rows = samples.Select(s =>
        {
            var observed = BoardInFixedFrame(s);
            return new HandEyeView(s.Image, s.Group, s.Orientation, poses[s.Image].ReprojectionRmsPixels,
                observed.TranslationDistanceMillimetres(fixedBoard), observed.RotationDistanceDegrees(fixedBoard));
        }).ToArray();
        var passed = rows.All(row => row.ReprojectionRmsPixels <= limits.ReprojectionPixels &&
            row.TranslationErrorMm <= limits.TranslationMillimetres && row.RotationErrorDegrees <= limits.RotationDegrees);
        return new(cameraTransform, fixedBoard, passed, rows, Metrics(rows, CalibrationGroup.Fit), Metrics(rows, CalibrationGroup.Validation), limits, poses)
            { Mount = mount };
    }

    private static HandEyeGroupMetrics Metrics(HandEyeView[] values, CalibrationGroup group)
    {
        var rows = values.Where(row => row.Group == group).ToArray();
        return new(rows.Length, Math.Sqrt(rows.Average(r => r.TranslationErrorMm * r.TranslationErrorMm)), rows.Max(r => r.TranslationErrorMm),
            Math.Sqrt(rows.Average(r => r.RotationErrorDegrees * r.RotationErrorDegrees)), rows.Max(r => r.RotationErrorDegrees));
    }

    public static bool HasDiverseRotation(IReadOnlyList<RigidCalibrationPose> fit)
    {
        if (fit.Count < 3) return false;
        var first = fit[0].Inverse();
        var vectors = fit.Skip(1).Select(s => first.Compose(s).RotationVector())
            .Select(v => (V: v, Length: Math.Sqrt(v.Sum(x => x * x)))).Where(v => v.Length >= 5 * Math.PI / 180).ToArray();
        return vectors.Any(a => vectors.Any(b => Math.Abs(a.V.Zip(b.V, (x, y) => x * y).Sum()) <= .94 * a.Length * b.Length));
    }

    private static RigidCalibrationPose Mean(RigidCalibrationPose[] values)
    {
        var first = values[0];
        var inverse = first.Inverse();
        var residuals = values.Select(value => inverse.Compose(value)).ToArray();
        var rotations = residuals.Select(r => r.RotationVector()).ToArray();
        var meanRotation = Enumerable.Range(0, 3).Select(i => rotations.Average(v => v[i])).ToArray();
        double[] meanTranslation = [residuals.Average(r => r.Translation.Item0), residuals.Average(r => r.Translation.Item1), residuals.Average(r => r.Translation.Item2)];
        return first.Compose(RigidCalibrationPose.FromRodrigues(meanRotation, meanTranslation));
    }
}

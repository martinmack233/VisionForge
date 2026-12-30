using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

internal static class CalibrationOutput
{
    internal const string StrictLabel = "要求内参姿态覆盖达标";
    internal const string StrictHint = "勾选后，姿态记录缺失或法线最大夹角小于 5° 时停止加载。仍需用独立实测点复验精度。";

    internal static ValueTask<NodeOutput> Create(Dictionary<string, object> values, double? angle, bool strict = false)
    {
        if (CalibrationPoseCoverage.Warning(angle) is { } warning)
        {
            if (strict) throw new InvalidDataException(warning);
            values["CalibrationWarning"] = warning;
        }
        return ValueTask.FromResult(new NodeOutput(values));
    }
}

public sealed record CameraCalibrationResourceOptions
{
    [DisplayName("相机标定资源 JSON 路径")] public string Path { get; init; } = "";
    [DisplayName("资源 SHA-256（可留空）")] public string ExpectedSha256 { get; init; } = "";
    [DisplayName(CalibrationOutput.StrictLabel), Description(CalibrationOutput.StrictHint)]
    public bool RequirePoseCoverage { get; init; }
}

public sealed record CameraPointUndistortionOptions
{
    [DisplayName("单次校正最大点数")]
    [Description("控制点集校正预算，上限为 100 万点。")]
    [Range(1, CameraUndistortion.MaximumPointCount)]
    public int MaximumPoints { get; init; } = CameraUndistortion.MaximumPointCount;
}

[SubflowSafe]
public sealed class DetectCalibrationBoardNode : NodeBase<BoardDetectionOptions>
{
    public override NodeDescriptor Descriptor => Describe("DetectCalibrationBoard", [new("Image", typeof(ImageFrame))],
        [new("Observation", typeof(BoardObservation)), new("Corners", typeof(EdgePointSet)), new("Found", typeof(bool))]);
    protected override IReadOnlyList<string> Validate(BoardDetectionOptions options) { options.Validate(); return []; }

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var result = CameraCalibrationSolver.Detect(context.Input<ImageFrame>("Image"),
            context.Parameters<BoardDetectionOptions>(), cancellationToken);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
            { ["Observation"] = result, ["Corners"] = result.Corners, ["Found"] = result.Found }));
    }
}

[SubflowSafe]
public sealed class LoadCameraCalibrationNode : NodeBase<CameraCalibrationResourceOptions>
{
    public override NodeDescriptor Descriptor => Describe("LoadCameraCalibration", [],
        [new("Calibration", typeof(CameraCalibrationResource)), new("CalibrationWarning", typeof(string), false)]);
    protected override IReadOnlyList<string> Validate(CameraCalibrationResourceOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Path)) return ["请选择相机标定资源路径。"];
        if (!string.IsNullOrEmpty(options.ExpectedSha256) &&
            (options.ExpectedSha256.Length != 64 || !options.ExpectedSha256.All(Uri.IsHexDigit)))
            return ["SHA-256 须为 64 位十六进制字符。"];
        return [];
    }
    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var options = context.Parameters<CameraCalibrationResourceOptions>();
        var calibration = CameraCalibrationStore.Load(ProjectStore.ResolveResourcePath(context.ResourceRoot, options.Path),
            cancellationToken, options.ExpectedSha256);
        return CalibrationOutput.Create(new() { ["Calibration"] = calibration },
            calibration.MaximumViewNormalAngle, options.RequirePoseCoverage);
    }
}

[SubflowSafe]
public sealed class UndistortImageNode : NodeBase<CameraUndistortionOptions>
{
    private const string CacheKey = "VisionPlatform.CameraCalibration.Undistort.v1";
    public override NodeDescriptor Descriptor => Describe("UndistortImage",
        [new("Image", typeof(ImageFrame)), new("Calibration", typeof(CameraCalibrationResource))],
        [new("CorrectedImage", typeof(ImageFrame)), new("Geometry", typeof(CameraUndistortionGeometry))]);
    protected override IReadOnlyList<string> Validate(CameraUndistortionOptions options) { options.Validate(); return []; }

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        using var transient = context.Services is null ? new CameraUndistortionMapCache() : null;
        var cache = transient ?? context.Services!.GetOrCreate(CacheKey, () => new CameraUndistortionMapCache());
        var result = cache.Apply(context.Input<ImageFrame>("Image"), context.Input<CameraCalibrationResource>("Calibration"),
            context.Parameters<CameraUndistortionOptions>(), cancellationToken);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
            { ["CorrectedImage"] = result.Image, ["Geometry"] = result.Geometry }, [result.Image]));
    }
}

[SubflowSafe]
public sealed class UndistortPointsNode : NodeBase<CameraPointUndistortionOptions>
{
    public override NodeDescriptor Descriptor => Describe("UndistortPoints",
        [new("Points", typeof(EdgePointSet)), new("Geometry", typeof(CameraUndistortionGeometry))],
        [new("Points", typeof(EdgePointSet))]);
    protected override IReadOnlyList<string> Validate(CameraPointUndistortionOptions options) =>
        options.MaximumPoints is < 1 or > CameraUndistortion.MaximumPointCount
            ? ["单次校正最大点数须在 1 到 1,000,000 之间。"] : [];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var points = context.Input<EdgePointSet>("Points");
        if (points.Points.Count > context.Parameters<CameraPointUndistortionOptions>().MaximumPoints)
            throw new ArgumentException("点集超过本节点的单次校正预算。");
        var output = CameraUndistortion.Points(points, context.Input<CameraUndistortionGeometry>("Geometry"), cancellationToken);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["Points"] = output }));
    }
}

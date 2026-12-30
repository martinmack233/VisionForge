using System.ComponentModel;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

public sealed record EyeToHandResourceOptions
{
    [DisplayName("相机外参 JSON 路径")] public string Path { get; init; } = "";
    [DisplayName("资源 SHA-256（可留空）")] public string ExpectedSha256 { get; init; } = "";
    [DisplayName(CalibrationOutput.StrictLabel), Description(CalibrationOutput.StrictHint)]
    public bool RequirePoseCoverage { get; init; }
}

public enum CameraPointUnit { Metres, Millimetres }

public sealed record CameraPointToBaseOptions
{
    [DisplayName("相机光学 XYZ 输入单位")]
    [Description("相机光学坐标向右、向下、向前为正。输出毫米。眼在手上须同时连接原图与该帧的实际基座到末端位姿。")]
    public CameraPointUnit InputUnit { get; init; }
}

public sealed record PixelToBasePlaneOptions
{
    [DisplayName("工作平面在机器人基座中的 Z（mm）")]
    [Description("填写实测高度。目标点必须位于平行于机器人基座 XY 的平面。")]
    public double? PlaneZMm { get; init; }
}

public sealed record FrameRobotPoseOptions
{
    [DisplayName("拍照时实际反馈 JSON")]
    [Description("按 ImageInput.Source 的原始文件名查找记录。文件须声明 pose_kind=actual_feedback，目标或未核实位姿不可用。")]
    public string Path { get; init; } = "";
}

[SubflowSafe]
public sealed class LoadFrameRobotPoseNode : NodeBase<FrameRobotPoseOptions>
{
    public override NodeDescriptor Descriptor => Describe("LoadFrameRobotPose",
        [new("Source", typeof(ImageSourceInfo))], [new("BaseFromEnd", typeof(FrameRobotPose))]);

    protected override IReadOnlyList<string> Validate(FrameRobotPoseOptions options) =>
        string.IsNullOrWhiteSpace(options.Path) ? ["请选择与照片配套的实际位姿 JSON。"] : [];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var source = context.Input<ImageSourceInfo>("Source");
        var photo = Path.GetFileName(source.Path);
        if (source.Kind != "File" || string.IsNullOrWhiteSpace(photo) || source.FrameId == Guid.Empty)
            throw new InvalidOperationException("按照片查找位姿需要 ImageInput.Source 的实际文件来源及帧 ID。");
        var path = ProjectStore.ResolveResourcePath(context.ResourceRoot, context.Parameters<FrameRobotPoseOptions>().Path);
        var metadata = RobotPoseFile.Inspect(path, cancellationToken);
        if (metadata.Convention is not { } convention)
            throw new InvalidDataException("位姿文件必须显式给出矩阵方向、单位和末端坐标约定。");
        var rows = RobotPoseFile.Load(path, convention, cancellationToken);
        if (!rows.TryGetValue(photo, out var entry) || entry.BaseFromEnd is null || entry.ToolConflict || entry.Provenance != RobotPoseProvenance.ActualFeedback)
            throw new InvalidDataException($"照片 {photo} 缺少有效且标明来源的实际停稳位姿。");
        var pose = new FrameRobotPose(source.FrameId, convention.BaseFrame, convention.EndFrame, convention.EndKind, entry.BaseFromEnd);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["BaseFromEnd"] = pose }));
    }
}

[SubflowSafe]
public sealed class LoadEyeToHandCalibrationNode : NodeBase<EyeToHandResourceOptions>
{
    public override NodeDescriptor Descriptor => Describe("LoadEyeToHandCalibration", [],
        [new("Extrinsics", typeof(EyeToHandCalibration)), new("CalibrationWarning", typeof(string), false)]);
    protected override IReadOnlyList<string> Validate(EyeToHandResourceOptions options) =>
        string.IsNullOrWhiteSpace(options.Path) ? ["请选择相机外参 JSON。"] :
        !string.IsNullOrEmpty(options.ExpectedSha256) && (options.ExpectedSha256.Length != 64 || !options.ExpectedSha256.All(Uri.IsHexDigit))
        ? ["SHA-256 须为 64 位十六进制字符。"] : [];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var options = context.Parameters<EyeToHandResourceOptions>();
        var resource = EyeToHandCalibration.Load(ProjectStore.ResolveResourcePath(context.ResourceRoot, options.Path), cancellationToken, options.ExpectedSha256);
        return CalibrationOutput.Create(new() { ["Extrinsics"] = resource },
            resource.IntrinsicsMaximumViewNormalAngle, options.RequirePoseCoverage);
    }
}

[SubflowSafe]
public sealed class CameraPointToBaseNode : NodeBase<CameraPointToBaseOptions>
{
    public override NodeDescriptor Descriptor => Describe("CameraPointToBase",
        [new("Extrinsics", typeof(EyeToHandCalibration)), new("CameraX", typeof(double)), new("CameraY", typeof(double)), new("CameraZ", typeof(double)),
            new("Image", typeof(ImageFrame), false), new("BaseFromEnd", typeof(FrameRobotPose), false)],
        [new("BaseXmm", typeof(double)), new("BaseYmm", typeof(double)), new("BaseZmm", typeof(double)),
         new("CalibrationWarning", typeof(string), false)]);

    protected override IReadOnlyList<string> Validate(CameraPointToBaseOptions options) =>
        Enum.IsDefined(options.InputUnit) ? [] : ["请选择米或毫米。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scale = context.Parameters<CameraPointToBaseOptions>().InputUnit == CameraPointUnit.Millimetres ? .001 : 1;
        context.TryInput<ImageFrame>("Image", out var image);
        context.TryInput<FrameRobotPose>("BaseFromEnd", out var pose);
        var extrinsics = context.Input<EyeToHandCalibration>("Extrinsics");
        var (x, y, z) = extrinsics.CameraToBaseMetres(
            scale * context.Input<double>("CameraX"), scale * context.Input<double>("CameraY"), scale * context.Input<double>("CameraZ"), image?.FrameId, pose);
        return CalibrationOutput.Create(new() { ["BaseXmm"] = 1000 * x, ["BaseYmm"] = 1000 * y, ["BaseZmm"] = 1000 * z },
            extrinsics.IntrinsicsMaximumViewNormalAngle);
    }
}

[SubflowSafe]
public sealed class PixelToBasePlaneNode : NodeBase<PixelToBasePlaneOptions>
{
    public override NodeDescriptor Descriptor => Describe("PixelToBasePlane",
        [new("Image", typeof(ImageFrame)), new("Calibration", typeof(CameraCalibrationResource)), new("Extrinsics", typeof(EyeToHandCalibration)),
        new("TargetRoi", typeof(RotatedRectRoi), false), new("PixelU", typeof(double), false), new("PixelV", typeof(double), false),
        new("TargetPoints", typeof(EdgePointSet), false)],
        [new("Found", typeof(bool)), new("BaseXmm", typeof(double), false), new("BaseYmm", typeof(double), false), new("BaseZmm", typeof(double), false),
         new("CalibrationWarning", typeof(string), false)]);

    protected override IReadOnlyList<string> Validate(PixelToBasePlaneOptions options) =>
        options.PlaneZMm is double z && double.IsFinite(z) ? [] : ["请填写工作平面实测高度（mm）。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.Input<ImageFrame>("Image");
        var intrinsics = context.Input<CameraCalibrationResource>("Calibration");
        var extrinsics = context.Input<EyeToHandCalibration>("Extrinsics");
        if (source.Width != intrinsics.Width || source.Height != intrinsics.Height ||
            source.CoordinateSpace.OriginX != 0 || source.CoordinateSpace.OriginY != 0 || source.CoordinateSpace.Id != "image")
            throw new ArgumentException("像素投影需要与标定对应的完整原始图像坐标。");
        extrinsics.RequireMatchingIntrinsics(intrinsics);
        if (ProjectionTarget.Read(context, source) is not { } point)
            return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["Found"] = false }));
        var (x, y, z) = extrinsics.IntersectBasePlaneMetres(point, context.Parameters<PixelToBasePlaneOptions>().PlaneZMm!.Value * .001);
        // Matching geometry fingerprints permit different capture records. Retain the weakest known evidence.
        var angle = extrinsics.IntrinsicsMaximumViewNormalAngle is double embedded && intrinsics.MaximumViewNormalAngle is double current
            ? Math.Min(embedded, current) : extrinsics.IntrinsicsMaximumViewNormalAngle ?? intrinsics.MaximumViewNormalAngle;
        return CalibrationOutput.Create(new()
            { ["Found"] = true, ["BaseXmm"] = 1000 * x, ["BaseYmm"] = 1000 * y, ["BaseZmm"] = 1000 * z }, angle);
    }
}

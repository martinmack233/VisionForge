using System.ComponentModel;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

public sealed record PlanarCalibrationResourceOptions
{
    [DisplayName("四轴平面标定 JSON 路径")] public string Path { get; init; } = "";
    [DisplayName("资源 SHA-256（可留空）")] public string ExpectedSha256 { get; init; } = "";
    [DisplayName(CalibrationOutput.StrictLabel), Description(CalibrationOutput.StrictHint)]
    public bool RequirePoseCoverage { get; init; }
}

[SubflowSafe]
public sealed class LoadPlanarCalibrationNode : NodeBase<PlanarCalibrationResourceOptions>
{
    public override NodeDescriptor Descriptor => Describe("LoadPlanarCalibration", [],
        [new("PlaneCalibration", typeof(PlanarCalibration)), new("CalibrationWarning", typeof(string), false)]);
    protected override IReadOnlyList<string> Validate(PlanarCalibrationResourceOptions options) =>
        string.IsNullOrWhiteSpace(options.Path) ? ["请选择四轴平面标定 JSON。"] :
        !string.IsNullOrEmpty(options.ExpectedSha256) && (options.ExpectedSha256.Length != 64 || !options.ExpectedSha256.All(Uri.IsHexDigit))
        ? ["SHA-256 须为 64 位十六进制字符。"] : [];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var options = context.Parameters<PlanarCalibrationResourceOptions>();
        var map = PlanarCalibration.Load(ProjectStore.ResolveResourcePath(context.ResourceRoot, options.Path), cancellationToken, options.ExpectedSha256);
        return CalibrationOutput.Create(new() { ["PlaneCalibration"] = map },
            map.IntrinsicsMaximumViewNormalAngle, options.RequirePoseCoverage);
    }
}

public sealed record PlanarProjectionOptions
{
    [DisplayName("预期基座坐标系（可留空）")]
    [Description("填写后，资源记录的基座坐标系必须与此值一致。输出单位始终为毫米。")]
    public string ExpectedBaseFrame { get; init; } = "";
    [DisplayName("模板中心到产品中心 X（px）")] public double ProductCenterOffsetX { get; init; }
    [DisplayName("模板中心到产品中心 Y（px）")] public double ProductCenterOffsetY { get; init; }
    [DisplayName("模板中心到产品头部 X（px）")] public double ProductHeadingOffsetX { get; init; }
    [DisplayName("模板中心到产品头部 Y（px）")] public double ProductHeadingOffsetY { get; init; }
    [DisplayName("机械臂 R 零位修正（°）")] public double RobotAngleOffsetDegrees { get; init; }
    [DisplayName("四轴定位最低匹配分")]
    [Description("仅对 MatchResult 生效。与上游匹配阈值同时检查。调整后须用独立产品、空场和干扰图复验 XY 与 R。")]
    public double MinimumProductScore { get; init; } = ScaraPlaneCalibration.RecommendedProductScore;
    [DisplayName("输出 R 参考角（°）")]
    [Description("选取离该角最近的等效 R，范围为参考角减 180°（含）到加 180°（不含）。不代表机械行程。")]
    public double RobotAngleReferenceDegrees { get; init; }
    [DisplayName("R=0 时转轴到产品中心 X（mm）")]
    [Description("实测夹具偏心，沿基座 X 有符号分量。若控制器已补偿 TCP 或同轴则填 0。")]
    public double AxisToCenterXmm { get; init; }
    [DisplayName("R=0 时转轴到产品中心 Y（mm）")]
    [Description("实测夹具偏心，沿基座 Y 有符号分量。若控制器已补偿 TCP 或同轴则填 0。")]
    public double AxisToCenterYmm { get; init; }
}

[SubflowSafe]
public sealed class PixelToCalibratedPlaneNode : NodeBase<PlanarProjectionOptions>
{
    public override NodeDescriptor Descriptor => Describe("PixelToCalibratedPlane",
        [new("Image", typeof(ImageFrame)), new("PlaneCalibration", typeof(PlanarCalibration)),
         new("TargetRoi", typeof(RotatedRectRoi), false), new("PixelU", typeof(double), false), new("PixelV", typeof(double), false),
         new("MatchResult", typeof(TemplateMatchResult), false), new("TargetPoints", typeof(EdgePointSet), false)],
        [new("Found", typeof(bool)), new("BaseXmm", typeof(double), false), new("BaseYmm", typeof(double), false),
         new("BaseZmm", typeof(double), false), new("Reason", typeof(string), false), new("BaseRDegrees", typeof(double), false),
         new("CalibrationWarning", typeof(string), false)]);

    protected override IReadOnlyList<string> Validate(PlanarProjectionOptions options) =>
        !(options.MinimumProductScore > 0 && options.MinimumProductScore <= 1) ? ["四轴定位最低匹配分须大于 0 且不超过 1。"] :
        new[] { options.ProductCenterOffsetX, options.ProductCenterOffsetY, options.ProductHeadingOffsetX,
            options.ProductHeadingOffsetY, options.RobotAngleOffsetDegrees, options.RobotAngleReferenceDegrees,
            options.AxisToCenterXmm, options.AxisToCenterYmm }.All(double.IsFinite) ? [] : ["产品偏移、夹具偏心及 R 角须为有限数值。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var map = context.Input<PlanarCalibration>("PlaneCalibration");
        var options = context.Parameters<PlanarProjectionOptions>();
        var expectedBase = options.ExpectedBaseFrame?.Trim();
        if (!string.IsNullOrEmpty(expectedBase) && !string.Equals(map.BaseFrame, expectedBase, StringComparison.Ordinal))
            throw new ArgumentException($"平面资源的基座坐标系为 {map.BaseFrame}，当前节点要求 {expectedBase}。");
        var image = context.Input<ImageFrame>("Image");
        map.RequireOriginalImage(image);
        if (!map.Verified) throw new InvalidOperationException("平面映射尚未通过独立验证。");
        if (context.TryInput<TemplateMatchResult>("MatchResult", out var match))
        {
            if (context.Inputs.Keys.Any(port => port is "TargetRoi" or "TargetPoints" or "PixelU" or "PixelV"))
                throw new ArgumentException("产品匹配结果、ROI、单点点集和像素坐标只能选择一种输入。");
            if (!(options.MinimumProductScore > 0 && options.MinimumProductScore <= 1))
                throw new ArgumentException("四轴定位最低匹配分须大于 0 且不超过 1。");
            if (match!.Score > 0 && match.Score < options.MinimumProductScore)
                return ValueTask.FromResult(Missing($"匹配分 {match.Score:G5} 低于四轴定位门槛 {options.MinimumProductScore:G5}。" +
                    "请核对原图和头部特征。旧方案的匹配阈值可能更低，请用独立产品、空场和干扰图复验 XY 与 R 后再调整。"));
            if (!match.Success) return ValueTask.FromResult(Missing(match.FailureReason ?? "当前原图未匹配到产品。"));
            if (match.FrameId != image.FrameId || match.MatchedRegion?.CoordinateSpaceId != image.CoordinateSpace.Id ||
                match.MatchedRegion.SourceFrameId is { } measured && measured != image.FrameId)
                throw new ArgumentException("产品匹配结果与标定原图的帧或坐标系不一致。");
            if (!double.IsFinite(match.Score) || match.Score <= 0 || !double.IsFinite(match.AngleDegrees) ||
                !double.IsFinite(match.Scale) || match.Scale <= 0 || !(match.CenterX >= 0 && match.CenterX < image.Width &&
                match.CenterY >= 0 && match.CenterY < image.Height))
                return ValueTask.FromResult(Missing("模板匹配位置、角度或比例无效，请检查匹配结果。"));
            if (double.Hypot(options.ProductHeadingOffsetX - options.ProductCenterOffsetX,
                options.ProductHeadingOffsetY - options.ProductCenterOffsetY) < 2)
                return ValueTask.FromResult(Missing("请重新示教产品头部和中心，两个点必须相距至少 2 像素。"));
            var pose = match.Pose!;
            var center = pose.MapOffset(new(options.ProductCenterOffsetX, options.ProductCenterOffsetY));
            var heading = pose.MapOffset(new(options.ProductHeadingOffsetX, options.ProductHeadingOffsetY));
            if (!map.TryProjectHeading(center, heading, out var product, cancellationToken))
                return ValueTask.FromResult(Missing("产品中心或头部超出标定覆盖范围，或朝向点未设置。"));
            if (!map.TryLocateTool(product, options.RobotAngleOffsetDegrees, options.RobotAngleReferenceDegrees,
                new(options.AxisToCenterXmm, options.AxisToCenterYmm), out var located))
                return ValueTask.FromResult(Missing("补偿后的转轴位置超出定位板有效区域。请核对夹具偏心、R 零位和标定范围。"));
            return CalibrationOutput.Create(new()
            {
                ["Found"] = true, ["BaseXmm"] = located.Position.Xmm, ["BaseYmm"] = located.Position.Ymm,
                ["BaseZmm"] = located.Position.Zmm,
                ["BaseRDegrees"] = located.AngleDegrees
            }, map.IntrinsicsMaximumViewNormalAngle);
        }
        if (options.AxisToCenterXmm != 0 || options.AxisToCenterYmm != 0)
            return ValueTask.FromResult(Missing("补偿夹具偏心需要产品朝向，请连接同一帧的 MatchResult。"));
        if (ProjectionTarget.Read(context, image) is not { } pixel)
            return ValueTask.FromResult(Missing("没有可映射的检测点。"));
        if (pixel.X < 0 || pixel.Y < 0 || pixel.X >= map.Width || pixel.Y >= map.Height)
            return ValueTask.FromResult(Missing("目标点位于原图范围外。"));
        if (!map.TryProject(pixel, out var projected, cancellationToken))
            return ValueTask.FromResult(Missing("目标点位于已验证的平面区域外。请补点或检查目标位置。"));
        return CalibrationOutput.Create(new()
            { ["Found"] = true, ["BaseXmm"] = projected.Xmm, ["BaseYmm"] = projected.Ymm, ["BaseZmm"] = projected.Zmm },
            map.IntrinsicsMaximumViewNormalAngle);
    }

    private static NodeOutput Missing(string reason) => new(new Dictionary<string, object> { ["Found"] = false, ["Reason"] = reason });

}

internal static class ProjectionTarget
{
    // Prefer a single point set, retaining its coordinate space and empty-result semantics.
    // The runtime also checks the frame and the source of legacy scalar connections.
    internal static Point2D? Read(NodeExecutionContext context, ImageFrame image)
    {
        var hasRoi = context.TryInput<RotatedRectRoi>("TargetRoi", out var roi);
        var hasPoints = context.TryInput<EdgePointSet>("TargetPoints", out var points);
        var hasU = context.TryInput<double>("PixelU", out var u);
        var hasV = context.TryInput<double>("PixelV", out var v);
        if (hasU != hasV || hasRoi && hasPoints || hasU && (hasRoi || hasPoints))
            throw new ArgumentException("请选择目标 ROI、单点点集，或完整连接 PixelU 和 PixelV。");
        if (hasPoints)
        {
            if (points.SourceFrameId is { } measured && measured != image.FrameId)
                throw new ArgumentException("目标点集与标定图像不是同一帧。请使用同一张原图检测和投影。");
            if (points.CoordinateSpaceId != image.CoordinateSpace.Id)
                throw new ArgumentException("目标点集与标定原图坐标系不一致。请先映回原图。");
            if (points.Points.Count == 0) return null;
            if (points.Points.Count != 1)
                throw new ArgumentException("投影只接受一个点。请先用「点集取点」选择目标，再连接 Points → TargetPoints。");
            (u, v) = points.Points[0];
        }
        else if (hasRoi)
        {
            roi.Validate();
            if (roi.SourceFrameId is { } measured && measured != image.FrameId)
                throw new ArgumentException("目标 ROI 与标定图像不是同一帧。请使用同一张原图检测和投影。");
            if (roi.CoordinateSpaceId != image.CoordinateSpace.Id)
                throw new ArgumentException("目标 ROI 坐标系与标定原图不一致。");
            (u, v) = (roi.CenterX, roi.CenterY);
        }
        else if (!hasU) return null;
        if (!double.IsFinite(u) || !double.IsFinite(v))
            throw new ArgumentException("请输入有限的原图像素坐标。");
        return new Point2D(u, v);
    }
}

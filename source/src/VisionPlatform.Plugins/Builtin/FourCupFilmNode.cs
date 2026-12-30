using System.ComponentModel;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

public sealed record FourCupFilmOptions
{
    [DisplayName("内框去畸变与平面四边拟合")]
    [Description("开启后使用 InnerMask 自动判向和拟合，不读取 TargetRoi。绿色为拟合边，红十字为中心。")]
    public bool FitPlaneEdges { get; init; }
    [DisplayName("膜面基座 Z（mm）")] public double? PlaneZMm { get; init; }
    [DisplayName("夹具 R 修正（°）")]
    [Description("在排线方向加 180° 后应用。请用实机对齐示教核实。")]
    public double? RobotROffsetDegrees { get; init; }
    [DisplayName("预期基座坐标系")] public string ExpectedBaseFrame { get; init; } = "";
}

[SubflowSafe]
public sealed class FourCupFilmNode : NodeBase<FourCupFilmOptions>
{
    public override NodeDescriptor Descriptor => Describe("FourCupFilm",
        [new("Image", typeof(ImageFrame)), new("Calibration", typeof(CameraCalibrationResource)),
         new("Extrinsics", typeof(EyeToHandCalibration)), new("TargetRoi", typeof(RotatedRectRoi), false),
         new("InnerMask", typeof(ImageFrame), false)],
        [new("Found", typeof(bool)), new("Reason", typeof(string), false), new("BaseXmm", typeof(double), false),
         new("BaseYmm", typeof(double), false), new("BaseRDegrees", typeof(double), false),
         new("LengthMm", typeof(double), false), new("WidthMm", typeof(double), false),
         new("MaxEdgeRmsMm", typeof(double), false), new("Preview", typeof(ImageFrame), false)]);

    protected override IReadOnlyList<string> Validate(FourCupFilmOptions options) =>
        options.PlaneZMm is double z && double.IsFinite(z) && options.RobotROffsetDegrees is double r && double.IsFinite(r) &&
        !string.IsNullOrWhiteSpace(options.ExpectedBaseFrame) ? [] : ["请填写膜面 Z、夹具 R 修正和基座坐标系。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = context.Parameters<FourCupFilmOptions>();
        var extrinsics = context.Input<EyeToHandCalibration>("Extrinsics");
        if (extrinsics.BaseFrame != options.ExpectedBaseFrame || extrinsics.BaseFrame == "demo_base")
            throw new ArgumentException("请使用与工位基座一致的现场外参。");
        if (options.FitPlaneEdges)
        {
            if (!context.TryInput<ImageFrame>("InnerMask", out var mask)) return Missing("请连接内框掩膜 InnerMask");
            var fit = FilmPlaneEdges.Fit(context.Input<ImageFrame>("Image"), mask,
                context.Input<CameraCalibrationResource>("Calibration"), extrinsics, options.PlaneZMm!.Value,
                options.RobotROffsetDegrees!.Value, cancellationToken, out var reason);
            if (fit == null)
            {
                var raw = context.Input<ImageFrame>("Image").Share();
                return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
                    { ["Found"] = false, ["Reason"] = reason, ["Preview"] = raw }, [raw]));
            }
            return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
            {
                ["Found"] = true, ["BaseXmm"] = fit.Pose.Position.Xmm, ["BaseYmm"] = fit.Pose.Position.Ymm,
                ["BaseRDegrees"] = fit.Pose.AngleDegrees, ["LengthMm"] = fit.LengthMm, ["WidthMm"] = fit.WidthMm,
                ["MaxEdgeRmsMm"] = fit.MaxEdgeRmsMm, ["Preview"] = fit.Preview
            }, [fit.Preview]));
        }
        if (!context.TryInput<RotatedRectRoi>("TargetRoi", out var roi)) return Missing("not_found");
        if (roi.SourceFrameId is { } measured && measured != context.Input<ImageFrame>("Image").FrameId)
            throw new ArgumentException("目标 ROI 与标定图像不是同一帧。请使用同一张原图检测和投影。");
        var pose = FourCupFilm.Locate(context.Input<ImageFrame>("Image"), roi,
            context.Input<CameraCalibrationResource>("Calibration"), extrinsics,
            options.PlaneZMm!.Value, options.RobotROffsetDegrees!.Value, cancellationToken);
        if (pose is null) return Missing("direction_unknown");
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
        {
            ["Found"] = true, ["BaseXmm"] = pose.Position.Xmm, ["BaseYmm"] = pose.Position.Ymm,
            ["BaseRDegrees"] = pose.AngleDegrees
        }));
    }

    private static ValueTask<NodeOutput> Missing(string reason) => ValueTask.FromResult(
        new NodeOutput(new Dictionary<string, object> { ["Found"] = false, ["Reason"] = reason }));
}

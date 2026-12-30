using System.ComponentModel;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

public sealed record PlaneReferenceOptions
{
    [DisplayName("工作面基座 Z（mm）")] public double? PlaneZMm { get; init; }
    [DisplayName("俯视图每毫米像素数")] public double PixelsPerMm { get; init; } = 10;
    [DisplayName("预期基座坐标系")] public string ExpectedBaseFrame { get; init; } = "";
}

[SubflowSafe]
public sealed class PlaneReferencesNode : NodeBase<PlaneReferenceOptions>
{
    public override NodeDescriptor Descriptor => Describe("PlaneReferences",
        [new("Geometry", typeof(CameraUndistortionGeometry)), new("Extrinsics", typeof(EyeToHandCalibration))],
        [new("Corrected", typeof(EdgePointSet)), new("TopView", typeof(EdgePointSet)), new("BaseMm", typeof(EdgePointSet))]);

    protected override IReadOnlyList<string> Validate(PlaneReferenceOptions p) =>
        p.PlaneZMm is double z && double.IsFinite(z) && p.PixelsPerMm is > 0 and <= 10000 &&
        !string.IsNullOrWhiteSpace(p.ExpectedBaseFrame) ? [] : ["请填写工作面高度、像素比例和基座名称。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = c.Parameters<PlaneReferenceOptions>();
        var g = c.Input<CameraUndistortionGeometry>("Geometry");
        var e = c.Input<EyeToHandCalibration>("Extrinsics");
        if (e.BaseFrame != p.ExpectedBaseFrame || e.BaseFrame == "demo_base" || g.Width < 2 || g.Height < 2)
            throw new ArgumentException("请核对现场基座名称和图像尺寸。");
        Point2D Project(Point2D pixel)
        {
            var hit = e.IntersectCorrectedPlaneMetres(g, pixel, p.PlaneZMm!.Value / 1000);
            return new(hit.X * 1000, hit.Y * 1000);
        }
        double w = g.Width - 1, h = g.Height - 1;
        Point2D[] source = [new(0,0), new(w,0), new(w,h), new(0,h)];
        var mm = source.Select(Project).ToArray();
        // Preserve image handedness and align the view with the middle image row.
        var origin = Project(new(w/2, h/2));
        var right = Project(new(w, h/2));
        var down = Project(new(w/2, h));
        var angle = Math.Atan2(right.Y - origin.Y, right.X - origin.X);
        var (s, co) = Math.SinCos(angle);
        int sign = Math.Sign(co * (down.Y - origin.Y) - s * (down.X - origin.X));
        if (sign == 0) throw new ArgumentException("工作平面投影退化。");
        Point2D ToView(Point2D b)
        {
            double x = b.X - origin.X, y = b.Y - origin.Y;
            return new(w/2 + p.PixelsPerMm * (co*x + s*y), h/2 + p.PixelsPerMm * sign * (co*y - s*x));
        }
        var space = $"plane:{g.FrameId:N}:{c.Spec.NodeId}";
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
        {
            ["Corrected"] = new EdgePointSet(source, g.OutputCoordinateSpaceId),
            ["TopView"] = new EdgePointSet(mm.Select(ToView).ToArray(), space),
            ["BaseMm"] = new EdgePointSet(mm, "mm:" + e.BaseFrame)
        }));
    }
}

using System.ComponentModel;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

public sealed record FilmCablePoseOptions
{
    [DisplayName("夹具 R 修正（°）")] public double? RobotROffsetDegrees { get; init; }
    [DisplayName("预期基座坐标系")] public string ExpectedBaseFrame { get; init; } = "";
}

[SubflowSafe]
public sealed class FilmCablePoseNode : NodeBase<FilmCablePoseOptions>
{
    public override NodeDescriptor Descriptor => Describe("FilmCablePose",
        [new("Image", typeof(ImageFrame)), new("Corners", typeof(EdgePointSet)), new("BaseCorners", typeof(EdgePointSet))],
        [new("Found", typeof(bool)), new("Reason", typeof(string), false), new("BaseXmm", typeof(double), false),
         new("BaseYmm", typeof(double), false), new("BaseRDegrees", typeof(double), false),
         new("LengthMm", typeof(double), false), new("WidthMm", typeof(double), false), new("CableArrow", typeof(EdgePointSet))]);

    protected override IReadOnlyList<string> Validate(FilmCablePoseOptions p) =>
        p.RobotROffsetDegrees is double r && double.IsFinite(r) && !string.IsNullOrWhiteSpace(p.ExpectedBaseFrame)
            ? [] : ["请填写基座名称和夹具 R 修正。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        var p = c.Parameters<FilmCablePoseOptions>();
        var points = c.Input<EdgePointSet>("BaseCorners");
        if (points.CoordinateSpaceId != "mm:" + p.ExpectedBaseFrame || p.ExpectedBaseFrame == "demo_base")
            throw new ArgumentException("请连接对应现场基座的毫米坐标。");
        var q = points.Points;
        var pixels = c.Input<EdgePointSet>("Corners");
        ValueTask<NodeOutput> Missing(string reason) => ValueTask.FromResult(
            new NodeOutput(new Dictionary<string, object> { ["Found"] = false, ["Reason"] = reason,
                ["CableArrow"] = new EdgePointSet([], pixels.CoordinateSpaceId) }));
        if (q.Count != 4 || pixels.Points.Count != 4)
            return Missing("未获得完整内框，请查看四边拟合和分割结果。");
        var roi = RectangleFromLinesNode.ToRoi(pixels.Points, pixels.CoordinateSpaceId);
        if (roi.Width < roi.Height) return Missing("四角顺序错误，请先连接长边。");
        var side = FourCupFilm.CableSide(c.Input<ImageFrame>("Image"), roi, ct);
        if (side == null) return Missing("膜尺寸不符或排线方向不明确。");
        // Corners are ordered in the local rectangle frame: TL, TR, BR, BL.
        var dx = (q[1].X + q[2].X - q[0].X - q[3].X)/2;
        var dy = (q[1].Y + q[2].Y - q[0].Y - q[3].Y)/2;
        var wx = (q[2].X + q[3].X - q[0].X - q[1].X)/2;
        var wy = (q[2].Y + q[3].Y - q[0].Y - q[1].Y)/2;
        var length = Math.Sqrt(dx*dx + dy*dy);
        var width = Math.Sqrt(wx*wx + wy*wy);
        if (!(width > 0 && length/width is > 1.8 and < 2.5 && Math.Abs(dx*wx + dy*wy) < .04*length*width &&
            Math.Abs((length/roi.Width)/(width/roi.Height) - 1) < .02))
            return Missing("基座四角与俯视矩形比例不一致。");
        // Use the detected cable side in the top-view image, independent of the tool offset.
        var (sin, cos) = Math.SinCos(roi.AngleDegrees * Math.PI / 180);
        Point2D Along(double fraction) => new(roi.CenterX + side.Value * fraction * roi.Width * cos,
            roi.CenterY + side.Value * fraction * roi.Width * sin);
        var arrow = new EdgePointSet([Along(.04), Along(.68)], pixels.CoordinateSpaceId);
        var r = FourCupFilm.ToolAngle(dx*side.Value, dy*side.Value, p.RobotROffsetDegrees!.Value);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
        {
            ["Found"] = true, ["CableArrow"] = arrow, ["BaseXmm"] = q.Average(t => t.X), ["BaseYmm"] = q.Average(t => t.Y),
            ["BaseRDegrees"] = r, ["LengthMm"] = length, ["WidthMm"] = width
        }));
    }
}

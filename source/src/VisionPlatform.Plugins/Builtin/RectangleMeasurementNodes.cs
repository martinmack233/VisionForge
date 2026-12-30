using VisionPlatform.Algorithms.Measurement;
using System.ComponentModel;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

public sealed record RectangleSideOptions
{
    [DisplayName("每端跳过比例（避开圆角）")] public double EndTrim { get; init; } = .11;
    [DisplayName("搜索带宽占对边间距比例")] public double BandFraction { get; init; } = .06;
}

[SubflowSafe]
public sealed class RectangleSidesNode : NodeBase<RectangleSideOptions>
{
    public override NodeDescriptor Descriptor => Describe("RectangleSides",
        [new("Collection", typeof(VisionCollection)), new("Image", typeof(ImageFrame))],
        [new("Top", typeof(EdgePointSet)), new("Right", typeof(EdgePointSet)), new("Bottom", typeof(EdgePointSet)),
         new("Left", typeof(EdgePointSet)), new("Found", typeof(bool)), new("Reason", typeof(string), false)]);

    protected override IReadOnlyList<string> Validate(RectangleSideOptions p) =>
        p.EndTrim is > 0 and < .45 && p.BandFraction > 0 && p.BandFraction <= p.EndTrim
            ? [] : ["端部跳过比例须在 0 到 0.45 之间，搜索带宽比例须为正且不超过跳过比例。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        var p = c.Parameters<RectangleSideOptions>();
        var items = c.Input<VisionCollection>("Collection");
        var image = c.Input<ImageFrame>("Image");
        var space = image.CoordinateSpace;
        var result = new Dictionary<string, object> { ["Found"] = false };
        string[] names = ["Top", "Right", "Bottom", "Left"];
        foreach (var name in names) result[name] = new EdgePointSet([], space.Id);
        ValueTask<NodeOutput> Fail(string reason)
        {
            result["Reason"] = reason;
            return ValueTask.FromResult(new NodeOutput(result));
        }
        if (items.Count != 1 || items.Items[0] is not ContourItem { Closed: true, Region: { } roi } contour)
            return Fail("需要一个完整轮廓，请先连接轮廓形状分析并检查分割。");
        if (roi.CoordinateSpaceId != space.Id || contour.Origin.CoordinateSpaceId != space.Id)
            throw new ArgumentException("轮廓与图像坐标系不一致。");
        var (s, co) = Math.SinCos(roi.AngleDegrees * Math.PI / 180);
        List<Point2D>[] bins = [[], [], [], []];
        var min = Enumerable.Repeat(double.PositiveInfinity, 4).ToArray();
        var max = Enumerable.Repeat(double.NegativeInfinity, 4).ToArray();
        var limit = .5 - p.EndTrim;
        foreach (var point in contour.Points)
        {
            ct.ThrowIfCancellationRequested();
            if (point.X <= space.OriginX || point.X >= space.OriginX + image.Width - 1 ||
                point.Y <= space.OriginY || point.Y >= space.OriginY + image.Height - 1)
                return Fail("轮廓贴边，无法确认四边完整。");
            var x = point.X - roi.CenterX;
            var y = point.Y - roi.CenterY;
            var u = (co*x + s*y)/roi.Width;
            var v = (co*y - s*x)/roi.Height;
            int index;
            double along;
            if (Math.Abs(u) < limit && Math.Abs(Math.Abs(v) - .5) <= p.BandFraction)
                (index, along) = (v < 0 ? 0 : 2, u);
            else if (Math.Abs(v) < limit && Math.Abs(Math.Abs(u) - .5) <= p.BandFraction)
                (index, along) = (u < 0 ? 3 : 1, v);
            else continue;
            bins[index].Add(point);
            min[index] = Math.Min(min[index], along);
            max[index] = Math.Max(max[index], along);
        }
        for (int i = 0; i < 4; i++)
            if (min[i] > -.75*limit || max[i] < .75*limit) return Fail("边缘覆盖不足，请检查分割或搜索带宽。");
        for (int i = 0; i < 4; i++) result[names[i]] = new EdgePointSet(bins[i].AsReadOnly(), space.Id);
        result["Found"] = true;
        return ValueTask.FromResult(new NodeOutput(result));
    }
}

public sealed record RectangleLinesOptions
{
    [DisplayName("最大拟合 RMS（px）")] public double MaxRms { get; init; } = 2.75;
    [DisplayName("最小内点比例")] public double MinInlierRatio { get; init; } = .75;
    [DisplayName("平行和直角允许偏差（°）")] public double MaxDeviationDegrees { get; init; } = 1.5;
}

[SubflowSafe]
public sealed class RectangleFromLinesNode : NodeBase<RectangleLinesOptions>
{
    private static readonly string[] Sides = ["Top", "Right", "Bottom", "Left"];
    public override NodeDescriptor Descriptor => Describe("RectangleFromLines",
        Sides.Select(name => new PortDefinition(name, typeof(LineFitOutput))).ToArray(),
        [new("Corners", typeof(EdgePointSet)), new("ROI", typeof(RotatedRectRoi), false),
         new("Found", typeof(bool)), new("Reason", typeof(string), false), new("MaxRmsPx", typeof(double), false)]);

    protected override IReadOnlyList<string> Validate(RectangleLinesOptions p) =>
        p.MaxRms is > 0 and <= 10000 && p.MinInlierRatio is > 0 and <= 1 && p.MaxDeviationDegrees is > 0 and < 30
            ? [] : ["请检查拟合容差、内点比例和夹角容差。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = c.Parameters<RectangleLinesOptions>();
        var space = c.Input<LineFitOutput>("Top").Result.CoordinateSpaceId;
        ValueTask<NodeOutput> Fail(string reason) => ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
            { ["Found"] = false, ["Corners"] = new EdgePointSet([], space), ["Reason"] = reason }));
        var lines = new LineGeometry[4];
        double rms = 0;
        for (int i = 0; i < 4; i++)
        {
            var fit = c.Input<LineFitOutput>(Sides[i]);
            var m = fit.Result;
            if (!m.Valid || m.Kind != "LineFit" || fit.Line is not { } line)
                return Fail("四边拟合不完整，请检查点数和内框。");
            if (m.CoordinateSpaceId != space || line.CoordinateSpaceId != space)
                throw new ArgumentException("四条边必须位于同一坐标系。");
            rms = Math.Max(rms, m.Values["RmsError"]);
            if (!(rms <= p.MaxRms && m.Values["PointCount"] >= p.MinInlierRatio * m.Values["InputPointCount"]))
                return Fail("拟合残差过大或内点比例过低。");
            lines[i] = line;
        }
        static double Cross(Point2D a, Point2D b) => a.X*b.Y - a.Y*b.X;
        var tolerance = Math.Sin(p.MaxDeviationDegrees * Math.PI / 180);
        var corners = new Point2D[4];
        for (int i = 0; i < 4; i++)
        {
            var a = lines[(i + 3) % 4];
            var b = lines[i];
            var u = a.Direction;
            var v = b.Direction;
            if (Math.Abs(Cross(v, lines[(i + 2) % 4].Direction)) > tolerance ||
                Math.Abs(u.X*v.X + u.Y*v.Y) > tolerance || Math.Abs(Cross(u,v)) < .8)
                return Fail("对边不平行或相邻边不垂直。");
            var t = Cross(new(b.Origin.X - a.Origin.X, b.Origin.Y - a.Origin.Y), v) / Cross(u, v);
            corners[i] = new(a.Origin.X + t*u.X, a.Origin.Y + t*u.Y);
        }
        var edges = Edges(corners);
        for (int i = 0; i < 4; i++)
            if (!(Cross(edges[i], edges[(i+1)%4]) > 0)) return Fail("四边顺序或交点无效。");
        var roi = ToRoi(corners, space);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
            { ["Found"] = true, ["Corners"] = new EdgePointSet(corners, space), ["ROI"] = roi, ["MaxRmsPx"] = rms }));
    }

    private static Point2D[] Edges(IReadOnlyList<Point2D> corners) =>
        corners.Select((q,i) => new Point2D(corners[(i+1)%4].X-q.X, corners[(i+1)%4].Y-q.Y)).ToArray();

    internal static RotatedRectRoi ToRoi(IReadOnlyList<Point2D> corners, string space)
    {
        var edges = Edges(corners);
        double Length(int i) => Math.Sqrt(edges[i].X*edges[i].X + edges[i].Y*edges[i].Y);
        var angle = Math.Atan2(edges[0].Y-edges[2].Y, edges[0].X-edges[2].X) * 180 / Math.PI;
        var roi = new RotatedRectRoi(corners.Average(q => q.X), corners.Average(q => q.Y),
            (Length(0)+Length(2))/2, (Length(1)+Length(3))/2, angle, space);
        roi.Validate();
        return roi;
    }
}

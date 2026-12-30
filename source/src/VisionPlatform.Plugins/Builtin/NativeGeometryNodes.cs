using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

[SubflowSafe]
public sealed class LineIntersectionNode : NodeBase<LineIntersectionOptions>
{
    public override NodeDescriptor Descriptor => Describe("LineIntersection", GeometryInputs.TwoLines(),
        [.. GeometryOutputs.Single(), new("Angle", typeof(double), false)]);

    protected override IReadOnlyList<string> Validate(LineIntersectionOptions p) => NativeGeometry.Validate(p);

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var a = GeometryInputs.Line(c, "A");
        var b = GeometryInputs.Line(c, "B");
        if (!a.Connected || !b.Connected) throw new ArgumentException("请为 A、B 各连接一条直线或拟合结果。");
        var result = (a.Error ?? b.Error) is { } error
            ? NativeGeometry.Missing("LineIntersection", a.Space, error)
            : NativeGeometry.Intersect(a.Line!, b.Line!, c.Parameters<LineIntersectionOptions>(), ct);
        return GeometryOutputs.Publish(result);
    }
}

[SubflowSafe]
public sealed class PointLineProjectionNode : NodeBase<PointLineProjectionOptions>
{
    public override NodeDescriptor Descriptor => Describe("PointLineProjection",
        [new("Point", typeof(Point2D), false), new("Points", typeof(EdgePointSet), false),
         new("Line", typeof(LineGeometry), false), new("Fit", typeof(LineFitOutput), false)],
        [.. GeometryOutputs.Single(), new("Distance", typeof(double), false), new("SignedOffset", typeof(double), false)]);

    protected override IReadOnlyList<string> Validate(PointLineProjectionOptions p) =>
        [.. NativeGeometry.ValidateIndex(p.Index), .. NativeGeometry.ValidateSpace(p.CoordinateSpaceId)];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = c.Parameters<PointLineProjectionOptions>();
        var line = GeometryInputs.Line(c, "");
        var points = GeometryInputs.Points(c, "", p.CoordinateSpaceId);
        if (!line.Connected || points is null) throw new ArgumentException("请连接待投影点和目标直线。");
        var result = line.Error is { } error
            ? NativeGeometry.Missing("PointLineProjection", points.CoordinateSpaceId, error)
            : NativeGeometry.Project(points, c.Inputs.ContainsKey("Point") ? 0 : p.Index, line.Line!, ct);
        return GeometryOutputs.Publish(result);
    }
}

[SubflowSafe]
public sealed class PointSetSelectNode : NodeBase<PointSetSelectOptions>
{
    public override NodeDescriptor Descriptor => Describe("PointSetSelect",
        [new("Points", typeof(EdgePointSet))], GeometryOutputs.Single());

    protected override IReadOnlyList<string> Validate(PointSetSelectOptions p) => NativeGeometry.ValidateIndex(p.Index);

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct) =>
        GeometryOutputs.Publish(NativeGeometry.Select(c.Input<EdgePointSet>("Points"), c.Parameters<PointSetSelectOptions>().Index, ct));
}

[SubflowSafe]
public sealed class PointSetCombineNode : NodeBase<PointSetCombineOptions>
{
    private static readonly string[] Slots = ["A", "B", "C", "D"];
    public override NodeDescriptor Descriptor => Describe("PointSetCombine",
        Slots.SelectMany(slot => new PortDefinition[] {
            new("Point" + slot, typeof(Point2D), false), new("Points" + slot, typeof(EdgePointSet), false)
        }).ToArray(),
        [.. GeometryOutputs.Common(), new("PointCount", typeof(int))]);

    protected override IReadOnlyList<string> Validate(PointSetCombineOptions p) =>
        NativeGeometry.ValidateSpace(p.CoordinateSpaceId);

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var space = c.Parameters<PointSetCombineOptions>().CoordinateSpaceId;
        var sets = new List<EdgePointSet>(Slots.Length);
        foreach (var slot in Slots)
            if (GeometryInputs.Points(c, slot, space) is { } points) sets.Add(points);
        return GeometryOutputs.Publish(NativeGeometry.Combine(sets, ct), combined: true);
    }
}

internal static class GeometryInputs
{
    internal static PortDefinition[] TwoLines() =>
        [new("LineA", typeof(LineGeometry), false), new("LineB", typeof(LineGeometry), false),
         new("FitA", typeof(LineFitOutput), false), new("FitB", typeof(LineFitOutput), false)];

    // An unavailable fit must remain distinct from a disconnected port with a configured fallback.
    internal readonly record struct LineInput(LineGeometry? Line, string Space, string? Error = null)
    {
        public bool Connected => Line != null || Error != null;
    }

    internal static LineInput Line(NodeExecutionContext c, string suffix)
    {
        c.TryInput<LineGeometry>("Line" + suffix, out var line);
        if (!c.TryInput<LineFitOutput>("Fit" + suffix, out var fit))
            return new(line, line?.CoordinateSpaceId ?? "");
        if (line != null) throw new ArgumentException("同一组直线和拟合结果只能连接一个。");
        var space = fit.Result.CoordinateSpaceId;
        if (fit.Result is not { Valid: true, Kind: "LineFit" } || fit.Line is null)
            return new(null, space, string.IsNullOrWhiteSpace(fit.Result.ErrorReason) ? "未得到有效的直线拟合结果。" : fit.Result.ErrorReason);
        if (fit.Line.CoordinateSpaceId != space)
            return new(null, space, "直线与拟合结果的坐标空间不一致。");
        return new(fit.Line, space);
    }

    internal static EdgePointSet? Points(NodeExecutionContext c, string suffix, string space)
    {
        c.TryInput<EdgePointSet>("Points" + suffix, out var points);
        if (!c.TryInput<Point2D>("Point" + suffix, out var point)) return points;
        if (points != null) throw new ArgumentException("同一组单点和点集只能连接一个。");
        return new([point], space);
    }
}

internal static class GeometryOutputs
{
    internal static PortDefinition[] Common() =>
        [new("Points", typeof(EdgePointSet)), new("Result", typeof(MeasurementResult)),
         new("Valid", typeof(bool)), new("ErrorReason", typeof(string))];

    internal static PortDefinition[] Single() =>
        [.. Common(), new("Point", typeof(Point2D), false), new("X", typeof(double), false), new("Y", typeof(double), false)];

    internal static ValueTask<NodeOutput> Publish(NativeGeometryResult output, bool combined = false)
    {
        var result = output.Result;
        var values = new Dictionary<string, object>
        {
            ["Points"] = output.Points, ["Result"] = result, ["Valid"] = result.Valid,
            ["ErrorReason"] = result.ErrorReason ?? ""
        };
        if (combined) values["PointCount"] = output.Points.Points.Count;
        else
        {
            if (result.Valid)
            {
                var point = output.Points.Points[0];
                values["Point"] = point;
                values["X"] = point.X;
                values["Y"] = point.Y;
            }
            if (result.Values.TryGetValue("Angle", out var angle)) values["Angle"] = angle;
            if (result.Values.TryGetValue("Distance", out var distance))
            {
                values["Distance"] = distance;
                values["SignedOffset"] = result.Values["SignedOffset"];
            }
        }
        return ValueTask.FromResult(new NodeOutput(values));
    }
}

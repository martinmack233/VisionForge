using System.Text.Json;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

[VisionPlatform.Contracts.Collections.SubflowSafe]
public sealed class DistanceMeasureNode : NodeBase<DistanceMeasureOptions>, IInputBindingValidator
{
    public override NodeDescriptor Descriptor => Describe("DistanceMeasure",
        [new("PointA", typeof(Point2D), false), new("PointB", typeof(Point2D), false), .. GeometryInputs.TwoLines(),
         new("CircleFitA", typeof(CircleFitOutput), false), new("CircleFitB", typeof(CircleFitOutput), false)],
        [new("Result", typeof(MeasurementResult)), new("Valid", typeof(bool)), new("Distance", typeof(double)), new("ErrorReason", typeof(string))]);
    protected override IReadOnlyList<string> Validate(DistanceMeasureOptions p) => DistanceMeasureProcessor.Validate(p);
    public IReadOnlyList<string> ValidateBindings(JsonElement parameters, IReadOnlySet<string> connectedPorts)
        => CheckSources(parameters.Deserialize<DistanceMeasureOptions>(JsonDefaults.Options)
            ?? throw new ArgumentException("缺少距离参数。"), connectedPorts.Contains);

    private static List<string> CheckSources(DistanceMeasureOptions p, Func<string, bool> has)
    {
        var errors = new List<string>();
        Check("点 A", "PointA", "CircleFitA", p.Mode != DistanceMeasureMode.ParallelLines, p.UseFixedPointA);
        Check("点 B", "PointB", "CircleFitB", p.Mode == DistanceMeasureMode.PointToPoint, p.UseFixedPointB);
        Check("直线 A", "LineA", "FitA", p.Mode != DistanceMeasureMode.PointToPoint, p.UseFixedLineA);
        Check("直线 B", "LineB", "FitB", p.Mode == DistanceMeasureMode.ParallelLines, p.UseFixedLineB);
        return errors;

        void Check(string name, string raw, string fit, bool used, bool fixedSource)
        {
            bool wired = has(raw) || has(fit);
            if (!used)
            {
                if (wired) errors.Add($"所选距离类型不使用 {raw} 或 {fit}，请检查模式和连线。");
                return;
            }
            if (fixedSource && wired)
                errors.Add($"已选择固定{name}，请关闭固定值或断开 {raw} / {fit}。");
            else if (!fixedSource && !wired)
                errors.Add($"缺少{name}。请连接 {fit} 或 {raw}。如需常量，请在距离参数中勾选「使用固定{name}」。");
            else if (has(raw) && has(fit))
                errors.Add($"{raw} 与 {fit} 只能连接一个。");
        }
    }
    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = c.Parameters<DistanceMeasureOptions>();
        var errors = CheckSources(p, c.Inputs.ContainsKey);
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
        var first = GeometryInputs.Line(c, "A");
        var second = GeometryInputs.Line(c, "B");
        var a = Point("A");
        var b = Point("B");
        var result = (a.Error ?? b.Error ?? first.Error ?? second.Error) is { } error
            ? NativeGeometry.MissingLineMeasurement("DistanceMeasure", p.CoordinateSpaceId, error)
            : DistanceMeasureProcessor.Process(p, a.Value, b.Value, first.Line, second.Line, ct);

        // A wired but invalid fit must never fall back to the configured point.
        (Point2D? Value, string? Error) Point(string suffix)
        {
            var connected = c.TryInput<Point2D>("Point" + suffix, out var point);
            var port = "CircleFit" + suffix;
            if (!c.TryInput<CircleFitOutput>(port, out var fit)) return (connected ? point : null, null);
            if (connected) throw new ArgumentException($"Point{suffix} 与 {port} 只能连接一个。");
            if (MeasurementDecisionChecks.InvalidReason(fit) is { } reason) return (null, $"{port}: {reason}");
            if (fit.Result.Kind != "CircleFit" || fit.Result.CoordinateSpaceId != p.CoordinateSpaceId)
                return (null, $"{port}: 圆拟合类型或坐标系不一致。");
            return (fit.Circle!.Center, null);
        }

        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["Result"] = result, ["Valid"] = result.Valid, ["Distance"] = result.Values.GetValueOrDefault("Distance"), ["ErrorReason"] = result.ErrorReason ?? "" }));
    }
}
[VisionPlatform.Contracts.Collections.SubflowSafe]
public sealed class AngleMeasureNode : NodeBase<AngleMeasureOptions>
{
    public override NodeDescriptor Descriptor => Describe("AngleMeasure", GeometryInputs.TwoLines(),
        [new("Result", typeof(MeasurementResult)), new("Valid", typeof(bool)), new("Angle", typeof(double)), new("ErrorReason", typeof(string))]);
    protected override IReadOnlyList<string> Validate(AngleMeasureOptions p) => AngleMeasureProcessor.Validate(p);
    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = c.Parameters<AngleMeasureOptions>();
        var first = GeometryInputs.Line(c, "A");
        var second = GeometryInputs.Line(c, "B");
        var result = (first.Error ?? second.Error) is { } error
            ? NativeGeometry.MissingLineMeasurement("AngleMeasure", p.CoordinateSpaceId, error)
            : AngleMeasureProcessor.Process(p, first.Line, second.Line, ct);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["Result"] = result, ["Valid"] = result.Valid, ["Angle"] = result.Values.GetValueOrDefault("Angle"), ["ErrorReason"] = result.ErrorReason ?? "" }));
    }
}

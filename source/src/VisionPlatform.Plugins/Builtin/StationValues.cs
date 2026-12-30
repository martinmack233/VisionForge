using System.Text.Json;
using VisionForge.SDK;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

/// <summary>Only business decisions belong here. An empty result means there was no decision.</summary>
public sealed record InspectionVerdict(IReadOnlyDictionary<string, bool?> Sources)
{
    public bool NotExecuted { get; init; }
    public bool HasDecision => Sources.Count != 0;
    public bool Conflict => Sources.Values.Contains(true) && Sources.Values.Contains(false);
    public bool? IsOk => HasDecision && !Conflict && !Sources.Values.Contains(null) ? Sources.Values.First() : null;
}

public static class StationValues
{
    public static InspectionVerdict Resolve(ProjectDocument project, RunResult run, StationOptions? options = null) =>
        Resolve(project, run.Nodes.Values.Where(n => n.Status == NodeExecutionStatus.Success)
            .ToDictionary(n => n.NodeId, n => n.Outputs), options);

    public static InspectionVerdict Resolve(ProjectDocument project,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object>> outputs, StationOptions? options = null)
    {
        var results = new Dictionary<string, bool?>(StringComparer.Ordinal);
        var candidates = StationPolicy.DecisionNodes(project, options?.InputId).ToArray();
        if (options != null)
        {
            if (options.DecisionId is { } id)
            {
                if (!candidates.Any(n => n.NodeId == id) || !outputs.TryGetValue(id, out var values) || values.Count == 0)
                {
                    results[id] = null;
                    return new(results) { NotExecuted = true };
                }
                results[id] = ApplyRequirements(Decision(values).IsOk, options, outputs);
            }
            return new(results);
        }

        // Ignore inactive alternatives when an exclusive branch ran. A display must not
        // suppress an independent judgment. An unreachable verdict differs from data-only.
        foreach (var node in candidates)
            if (outputs.TryGetValue(node.NodeId, out var values) && values.Count != 0)
                results[node.NodeId] = Decision(values).IsOk;
        if (results.Count == 0 && candidates.Length > 0)
        {
            foreach (var node in candidates) results[node.NodeId] = null;
            return new(results) { NotExecuted = true };
        }
        return new(results);
    }

    public static (bool? IsOk, string? Reason) Decision(IReadOnlyDictionary<string, object> outputs)
    {
        if (outputs.GetValueOrDefault("Decision") is InspectionDecision decision)
            return (decision.IsIndeterminate ? null : decision.IsOk, decision.Reason);
        if (outputs.GetValueOrDefault("Result") is InspectionReport report)
            return (report.IndeterminateReason == null ? report.IsOk : null, report.IndeterminateReason);
        return (null, "Selected decision is unavailable.");
    }

    public static bool? ApplyRequirements(bool? verdict, StationOptions options,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object>> outputs)
    {
        if (verdict != true || options.Outputs == null) return verdict;
        var missing = MissingRequired(options.Outputs, field =>
            outputs.TryGetValue(field.NodeId, out var values) ? Read(values, field) : Invalid(field, "Missing output."));
        return missing == null ? verdict : null;
    }

    private static string? MissingRequired(StationOutput[] fields, Func<StationOutput, StationValue> get)
    {
        foreach (var field in fields)
        {
            if (!field.Required) continue;
            var value = get(field);
            if (!value.Valid) return $"{field.Name}: {value.Reason}";
        }
        return null;
    }

    public static InspectionResult Attach(InspectionResult result, RunResult run, StationOptions options)
    {
        if (options.Outputs == null) return result;
        var values = new Dictionary<string, StationValue>(StringComparer.Ordinal);
        foreach (var field in options.Outputs)
        {
            var item = result.Success && run.Nodes.TryGetValue(field.NodeId, out var node)
                ? Read(node, field)
                : Invalid(field, result.Error ?? "节点未执行 / Node did not run.");
            values.Add(field.Name, item);
        }
        var missing = MissingRequired(options.Outputs, field => values[field.Name]);
        // Do not turn a missing measurement into a pass, or erase an existing rejection.
        if (result.Success && missing != null && result.IsOk != false)
        {
            if (result.IsOk == true)
            {
                foreach (var field in options.Outputs)
                    if (field.NodeId == options.DecisionId && field.Port == "IsOk")
                        values[field.Name] = Invalid(field, missing);
            }
            result = result with { IsOk = null, Reason = result.IsOk == true ? missing : result.Reason ?? missing };
        }
        return result with { Outputs = values, ReleaseId = options.ReleaseId };
    }

    private static StationValue Invalid(StationOutput field, string reason) =>
        new(field.Type, false, null, field.Unit, Reason: reason.Length > 512 ? reason[..512] : reason);

    private static StationValue Read(NodeExecutionResult node, StationOutput field)
    {
        if (node.Status != NodeExecutionStatus.Success)
            return Invalid(field, node.ErrorMessage ?? $"节点未执行 / Node {node.Status}");
        return Read(node.Outputs, field);
    }

    private static StationValue Read(IReadOnlyDictionary<string, object> outputs, StationOutput field)
    {
        var result = outputs.GetValueOrDefault("Result");
        if (field.Port == "IsOk")
        {
            if (outputs.GetValueOrDefault("Decision") is InspectionDecision { IsIndeterminate: true } decision)
                return Invalid(field, decision.Reason ?? "判定不确定 / Unknown decision.");
            if (result is InspectionReport { IndeterminateReason: { } error })
                return Invalid(field, error);
        }
        var measurement = result as MeasurementResult;
        if (measurement is { Valid: false } && field.Port is not ("Valid" or "ErrorReason"))
            return Invalid(field, measurement.ErrorReason ?? "测量无效 / Invalid measurement.");
        if (result is CodeReadResult { Success: false } code && field.Port is "Text" or "Format")
            return Invalid(field, code.FailureReason ?? "未读到码 / No code read.");
        if (!outputs.TryGetValue(field.Port, out var raw) || raw == null || StationPorts.Kind(raw.GetType()) != field.Type)
            return Invalid(field, "本帧无有效输出 / Output unavailable in this frame.");
        if (raw is string { Length: > 4096 })
            return Invalid(field, "文本超过 4096 字符 / Output text exceeds 4096 characters.");
        if (raw is double d && !double.IsFinite(d) || raw is float f && !float.IsFinite(f) ||
            raw is Point2D p && (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) ||
            raw is RectRoi r && (!double.IsFinite(r.X) || !double.IsFinite(r.Y) || !Positive(r.Width) || !Positive(r.Height)) ||
            raw is RotatedRectRoi box && (!double.IsFinite(box.CenterX) || !double.IsFinite(box.CenterY) ||
                !double.IsFinite(box.AngleDegrees) || !Positive(box.Width) || !Positive(box.Height)))
            return Invalid(field, "数值或几何无效 / Invalid number or geometry.");
        string? space = (raw as RotatedRectRoi)?.CoordinateSpaceId ?? measurement?.CoordinateSpaceId;
        return new(field.Type, true, JsonSerializer.SerializeToElement(raw, raw.GetType()), field.Unit, space);
    }

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;
}

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Results;

namespace VisionPlatform.Plugins.Builtin;

public sealed record MeasurementValidityOptions
{
    [DisplayName("最少有效点数"), Range(1, int.MaxValue)]
    [Description("仅用于点集输入。其他已连接的结果也必须全部有效。")]
    public int MinimumPoints { get; init; } = 1;
}

[SubflowSafe]
public sealed class MeasurementValidityNode : NodeBase<MeasurementValidityOptions>
{
    public override NodeDescriptor Descriptor => Describe("MeasurementValidity",
        [new("Measurement", typeof(MeasurementResult), false), new("LineFit", typeof(LineFitOutput), false),
         new("CircleFit", typeof(CircleFitOutput), false), new("MatchResult", typeof(TemplateMatchResult), false),
         new("MatchSuccess", typeof(bool), false), new("Points", typeof(EdgePointSet), false)],
        [new("Valid", typeof(bool)), new("Reason", typeof(string))]);

    protected override IReadOnlyList<string> Validate(MeasurementValidityOptions p) =>
        p.MinimumPoints < 1 ? ["最少有效点数必须大于零。"] : [];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var minimum = c.Parameters<MeasurementValidityOptions>().MinimumPoints;
        var errors = new List<string>();
        var checkedInput = false;
        void Check(string port, string? error)
        {
            checkedInput = true;
            if (error != null) errors.Add($"{port} · {error}");
        }
        if (c.TryInput<MeasurementResult>("Measurement", out var m)) Check("Measurement", MeasurementDecisionChecks.InvalidReason(m));
        if (c.TryInput<LineFitOutput>("LineFit", out var line)) Check("LineFit", MeasurementDecisionChecks.InvalidReason(line));
        if (c.TryInput<CircleFitOutput>("CircleFit", out var circle)) Check("CircleFit", MeasurementDecisionChecks.InvalidReason(circle));
        if (c.TryInput<TemplateMatchResult>("MatchResult", out var match)) Check("MatchResult", MeasurementDecisionChecks.InvalidReason(match));
        if (c.TryInput<bool>("MatchSuccess", out var found)) Check("MatchSuccess", found ? null : "定位失败。");
        if (c.TryInput<EdgePointSet>("Points", out var points)) Check("Points", MeasurementDecisionChecks.InvalidReason(points, minimum, ct));
        if (!checkedInput) errors.Add("没有接入待检查的数据。");
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
            { ["Valid"] = errors.Count == 0, ["Reason"] = string.Join(" / ", errors) }));
    }
}

public sealed record MeasurementTolerance
{
    [DisplayName("测量字段")]
    [Description("使用上游测量结果中的字段原名，如 Distance、Angle 或 Diameter。")]
    public string Key { get; init; } = "";
    [DisplayName("下限（含）")] public double? Minimum { get; init; }
    [DisplayName("上限（含）")] public double? Maximum { get; init; }
    [DisplayName("预期单位（可留空）")]
    [Description("核对测量结果声明的单位，不做换算。")]
    public string Unit { get; init; } = "";
}

public sealed record MultiConditionDecisionOptions
{
    [DisplayName("任一条件合格即可")]
    [Description("默认所有条件都要合格。测量缺失、无效或有效性输入为假时始终禁止放行。")]
    public bool MatchAny { get; init; }
    [DisplayName("测量 A 公差")] public MeasurementTolerance? MeasurementA { get; init; }
    [DisplayName("测量 B 公差")] public MeasurementTolerance? MeasurementB { get; init; }
    [DisplayName("测量 C 公差")] public MeasurementTolerance? MeasurementC { get; init; }

    internal IEnumerable<(string Port, MeasurementTolerance? Rule)> Limits()
    {
        yield return (nameof(MeasurementA), MeasurementA);
        yield return (nameof(MeasurementB), MeasurementB);
        yield return (nameof(MeasurementC), MeasurementC);
    }
}

[SubflowSafe]
public sealed class MultiConditionDecisionNode : NodeBase<MultiConditionDecisionOptions>
{
    public override NodeDescriptor Descriptor => Describe("MultiConditionDecision",
        [new("Valid", typeof(bool), false),
         new("ConditionA", typeof(bool), false), new("ConditionB", typeof(bool), false), new("ConditionC", typeof(bool), false),
         new("MeasurementA", typeof(MeasurementResult), false), new("MeasurementB", typeof(MeasurementResult), false),
         new("MeasurementC", typeof(MeasurementResult), false)],
        [new("Decision", typeof(InspectionDecision)), new("IsOk", typeof(bool)), new("Valid", typeof(bool)),
         new("Reason", typeof(string))]);

    protected override IReadOnlyList<string> Validate(MultiConditionDecisionOptions p)
    {
        var errors = new List<string>();
        foreach (var (port, rule) in p.Limits())
        {
            if (rule is null) continue;
            if (string.IsNullOrWhiteSpace(rule.Key)) errors.Add($"{port} · 请填写测量字段。");
            if (rule.Minimum is null && rule.Maximum is null) errors.Add($"{port} · 请至少设置一个公差界限。");
            if (rule.Minimum is double min && !double.IsFinite(min) || rule.Maximum is double max && !double.IsFinite(max)
                || rule.Minimum > rule.Maximum)
                errors.Add($"{port} · 公差界限必须是有限数值，且下限不能大于上限。");
        }
        return errors;
    }

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = c.Parameters<MultiConditionDecisionOptions>();
        var errors = new List<string>();
        var checks = new List<(bool Passed, string Detail)>();
        // Valid is a prerequisite, never another vote in an OR expression.
        if (c.TryInput<bool>("Valid", out var valid) && !valid) errors.Add("有效性检查未通过。");
        foreach (var port in new[] { "ConditionA", "ConditionB", "ConditionC" })
            if (c.TryInput<bool>(port, out var state)) checks.Add((state, port));

        foreach (var (port, rule) in p.Limits())
        {
            if (!c.TryInput<MeasurementResult>(port, out var m))
            {
                if (rule != null) errors.Add($"{port} · 缺少测量输入。");
                continue;
            }
            if (rule is null) { errors.Add($"{port} · 未配置公差。"); continue; }
            if (MeasurementDecisionChecks.InvalidReason(m) is { } reason)
            {
                errors.Add($"{port} · {reason}");
                continue;
            }
            if (!string.IsNullOrWhiteSpace(rule.Unit) && !string.Equals(rule.Unit, m.Unit, StringComparison.Ordinal))
            {
                errors.Add($"{port} · 单位不符（{m.Unit} ≠ {rule.Unit}）。");
                continue;
            }
            if (!m.Values.TryGetValue(rule.Key, out var value))
            {
                errors.Add($"{port} · 找不到字段 {rule.Key}。");
                continue;
            }
            bool within = (rule.Minimum is null || value >= rule.Minimum) && (rule.Maximum is null || value <= rule.Maximum);
            static string Number(double v) => v.ToString("G", CultureInfo.InvariantCulture);
            var lower = rule.Minimum is double min ? Number(min) : "−∞";
            var upper = rule.Maximum is double max ? Number(max) : "+∞";
            checks.Add((within, $"{port}.{rule.Key}={Number(value)} [{lower}, {upper}]"));
        }
        if (checks.Count == 0 && errors.Count == 0) errors.Add("请至少连接一个判定条件。");
        var complete = errors.Count == 0;
        var ok = complete && (p.MatchAny ? checks.Any(item => item.Passed) : checks.All(item => item.Passed));
        var detail = string.Join(" / ", errors.Concat(checks.Select(item => $"{item.Detail} {(item.Passed ? "✓" : "×")}")));
        var decision = new InspectionDecision(ok, detail) { IsIndeterminate = !complete };
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
            { ["Decision"] = decision, ["IsOk"] = ok, ["Valid"] = complete, ["Reason"] = detail }));
    }
}

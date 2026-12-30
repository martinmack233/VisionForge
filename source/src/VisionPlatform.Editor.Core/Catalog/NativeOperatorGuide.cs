using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Build;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Parameters;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Core.Catalog;

/// <summary>Export the installed descriptors and editor metadata. No camera, inference or project execution.</summary>
public sealed class NativeOperatorGuide(NodeRegistry registry)
{
    private readonly NodeAuthoringCatalog _catalog = new(registry);
    private static readonly JsonSerializerOptions ReadOptions = new(JsonDefaults.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly JsonSerializerOptions OutputOptions = new(JsonDefaults.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static object Port(PortDefinition p) => new
    {
        p.Name, Type = p.DataType.Name, p.Required,
        Kind = p.Kind == PortKind.Data ? null : p.Kind.ToString(),
        Constraint = p.Constraint == PortValueConstraint.None ? null : p.Constraint.ToString()
    };

    public string Export(string? keyword = null)
    {
        var operators = new List<object>();
        foreach (var id in registry.RegisteredTypeIds.Order(StringComparer.Ordinal))
        {
            var d = registry.FindDescriptor(id)!;
            var entry = _catalog.Get(id);
            var metadata = ParameterMetadataService.Describe(entry);
            var fields = metadata.Fields;
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                bool Match(string? text) => text?.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase) == true;
                if (!Match(id) && !Match(entry.DisplayName) && !Match(entry.EnglishDisplayName) && !Match(entry.Category)
                    && !entry.SearchAliases.Any(Match) && !entry.SearchOperations.Any(op => Match(op.Value) || op.Aliases.Any(Match))
                    && !d.InputPorts.Concat(d.OutputPorts).Any(p => Match(p.Name) || Match(p.DataType.Name))
                    && !fields.Any(f => Match(f.Path) || Match(f.Label) || f.Choices.Any(Match))) continue;
            }
            var node = registry.Create(id);
            operators.Add(new
            {
                NodeTypeId = id, PluginVersion = d.Version, entry.DisplayName, entry.Category,
                Aliases = entry.SearchAliases.Count == 0 ? null : entry.SearchAliases,
                Inputs = d.InputPorts.Select(Port), Outputs = d.OutputPorts.Select(Port),
                ConditionalInputs = node is IParameterDependentInputs,
                SubflowSafe = Attribute.IsDefined(node.GetType(), typeof(SubflowSafeAttribute)),
                entry.DefaultParameters,
                Sections = metadata.Sections.Count == 0 ? null : metadata.Sections,
                Panel = fields.Select(f => new
                {
                    f.Path, f.Label, f.Kind, f.Nullable, f.Minimum, f.Maximum,
                    Description = f.Description == f.Path ? null : f.Description,
                    Choices = f.Choices.Count == 0 ? null : f.Choices,
                    Conditions = f.Conditions.Count == 0 ? null : f.Conditions
                }),
                Operations = entry.SearchOperations.Count == 0 ? null : entry.SearchOperations
            });
        }
        return JsonSerializer.Serialize(new
        {
            ProductBuild.Version, ProductBuild.Commit, ProductBuild.SourceHash, ProductBuild.SourceState,
            SchemaVersion = ProjectDocument.CurrentSchemaVersion,
            Rules = new[]
            {
                "先组合内置节点。使用 NodeTypeId 和端口原名，参数默认值可能仍需配置。",
                "输入 Required 表示必接，参数还可能要求额外接线。输出 Required=false 时可能缺失，已连线下游可能跳过。",
                "两圆心距用 CircleFit.Fit 接 DistanceMeasure.CircleFitA、CircleFitB，保留缺圆状态。每侧点与拟合只接一个。",
                "距离测量默认要求接线。如需固定几何量，显式设置对应 UseFixedPointA/B 或 UseFixedLineA/B 为 true，并断开该输入。",
                "LineFit.Fit、CircleFit.Fit 保留无效状态。ImageDisplay 标注中心时只接 Corners 或 ROI，空角点不绘制。",
                "两线求交用 LineIntersection。拆分和组合用 PointSetSelect、PointSetCombine。投影用 PointLineProjection。优先传 Points 保留空间和空集。",
                "MeasurementValidity.Valid 接 MultiConditionDecision.Valid。公差按测量字段和单位配置。综合判定的 Decision 接 ResultDisplay.Decision，保留 UNKNOWN。",
                "GeometryOverlay 可绘制点、线、圆和尺寸。需要屏蔽无效标注时连接 Valid。",
                "通用控制端口 $done → $exec。子流程另受 Runtime 校验。内置不等于允许在工位或现场执行。"
            },
            Count = operators.Count, Operators = operators
        }, OutputOptions);
    }

    public sealed record GraphCheck(List<string> Errors, List<string> Warnings)
    {
        public bool Passed => Errors.Count == 0;
        public string Scope => "Static graph only. Resources and execution not checked.";
        public string ToJson() => JsonSerializer.Serialize(this, OutputOptions);
    }

    // Do not call ProjectStore.LoadAsync here: it also resolves and hashes referenced files.
    public GraphCheck Check(string json)
    {
        var report = new GraphCheck([], []);
        try
        {
            var project = JsonSerializer.Deserialize<ProjectDocument>(json, ReadOptions);
            if (project is not { Nodes: not null, Connections: not null })
                throw new JsonException("Missing project graph.");
            if (project.SchemaVersion is < 1 or > ProjectDocument.CurrentSchemaVersion)
                report.Errors.Add($"Unsupported schema version {project.SchemaVersion}.");
            var graph = project.ToGraph();
            report.Errors.AddRange(new GraphValidator(registry).Validate(graph));
            if (report.Passed) Review(graph, "", report);
            else SuggestConnections(graph, report);
        }
        catch (JsonException ex) { report.Errors.Add(ex.Message); }
        return report;
    }

    private void SuggestConnections(NodeGraph graph, GraphCheck report)
    {
        var types = new Dictionary<string, NodeDescriptor>();
        foreach (var spec in graph.Nodes)
            if (spec?.NodeId != null && spec.NodeTypeId != null && registry.FindDescriptor(spec.NodeTypeId) is { } d)
                types.TryAdd(spec.NodeId, d);
        foreach (var edge in graph.Connections)
        {
            if (edge?.SourceNodeId == null || edge.TargetNodeId == null ||
                !types.TryGetValue(edge.SourceNodeId, out var source) || !types.TryGetValue(edge.TargetNodeId, out var target))
                continue;
            var input = target.InputPorts.FirstOrDefault(p => p.Name == edge.TargetPort);
            if (input == null) continue;
            var compatible = source.OutputPorts.Where(p => NodePorts.Compatible(p, input)).Select(p => p.Name).ToArray();
            if (compatible.Length == 0 || compatible.Contains(edge.SourcePort)) continue;
            report.Warnings.Add($"{edge.TargetNodeId}.{input.Name} 可接的同源端口（需核对含义）：" +
                string.Join(", ", compatible.Select(p => $"{edge.SourceNodeId}.{p}")));
        }
    }

    private void Review(NodeGraph graph, string prefix, GraphCheck report)
    {
        if (VisionPlatform.Editor.Core.Session.EditorSession.DecisionBranchHint(graph) is { } branch)
            report.Warnings.Add(prefix + branch);
        var sources = graph.Connections.ToLookup(edge => edge.SourceNodeId);
        var targets = graph.Connections.ToLookup(edge => edge.TargetNodeId);
        foreach (var spec in graph.Nodes.Where(n => n.IsEnabled))
        {
            var label = prefix + spec.NodeId;
            var definition = _catalog.Get(spec.NodeTypeId);
            object? parameters;
            try
            {
                // A misspelled option would otherwise be silently replaced by its default.
                parameters = spec.Parameters.Deserialize(definition.ParameterType, ReadOptions);
            }
            catch (JsonException ex) { report.Errors.Add($"{label}: {ex.Message}"); continue; }
            var inputs = targets[spec.NodeId].Where(c => c.TargetPort != "$exec").ToArray();
            var ports = inputs.Select(c => c.TargetPort).ToHashSet();
            void Pair(string a, string b, bool required)
            {
                if (ports.Contains(a) && ports.Contains(b) || required && !ports.Contains(a) && !ports.Contains(b))
                    report.Errors.Add($"{label}: {a} 与 {b} {(required ? "必须选接一个" : "不能同时连接")}。");
            }
            if (spec.NodeTypeId is "LineIntersection" or "DistanceMeasure" or "AngleMeasure")
            {
                Pair("LineA", "FitA", spec.NodeTypeId == "LineIntersection");
                Pair("LineB", "FitB", spec.NodeTypeId == "LineIntersection");
                if (spec.NodeTypeId == "DistanceMeasure")
                {
                    Pair("PointA", "CircleFitA", false);
                    Pair("PointB", "CircleFitB", false);
                }
                if (parameters is DistanceMeasureOptions distance &&
                    (ports.Contains("FitA") && distance.Mode == DistanceMeasureMode.PointToPoint ||
                     ports.Contains("FitB") && distance.Mode != DistanceMeasureMode.ParallelLines ||
                     ports.Contains("CircleFitA") && distance.Mode == DistanceMeasureMode.ParallelLines ||
                     ports.Contains("CircleFitB") && distance.Mode != DistanceMeasureMode.PointToPoint))
                    report.Errors.Add($"{label}: 距离类型 {distance.Mode} 不使用该拟合输入。");
            }
            if (spec.NodeTypeId == "PointLineProjection")
            {
                Pair("Point", "Points", true);
                Pair("Line", "Fit", true);
            }
            if (spec.NodeTypeId == "PointSetCombine")
            {
                foreach (var slot in "ABCD") Pair("Point" + slot, "Points" + slot, false);
                if (ports.Count == 0) report.Errors.Add($"{label}: 请接入至少一个点或点集。");
            }
            if (spec.NodeTypeId == "MeasurementValidity" && ports.Count == 0)
                report.Warnings.Add($"{label}: 未连接待检查的数据，结果恒为无效。");
            if (parameters is MultiConditionDecisionOptions decision)
            {
                if (ports.All(p => p == "Valid"))
                    report.Warnings.Add($"{label}: 缺少判定条件，结果为 UNKNOWN。");
                foreach (var (port, rule) in new[] { ("MeasurementA", decision.MeasurementA),
                             ("MeasurementB", decision.MeasurementB), ("MeasurementC", decision.MeasurementC) })
                    if (ports.Contains(port) != (rule != null))
                        report.Errors.Add($"{label}.{port} 的接线与公差配置必须配套。");
                if (inputs.Any(e => e.SourcePort == "Valid" && e.TargetPort.StartsWith("Condition", StringComparison.Ordinal)))
                    report.Warnings.Add($"{label}: 有效性应接至 Valid，作为必需条件，避免误放行。");
            }
            if (parameters is ResultDisplayParameters && !ports.Contains("Decision"))
            {
                if (ports.Contains("Measurement") && !ports.Contains("IsOk"))
                    report.Warnings.Add($"{label}: 仅显示测量值，不参与终判。需要显示合格状态时，请连接综合判定的 Decision。");
                if (inputs.Any(e => e.TargetPort == "IsOk" && e.SourcePort is "Valid" or "Success" or "Complete" or "Completed"))
                    report.Warnings.Add($"{label}: 处理状态不能代替产品合格判定。");
                if (inputs.Any(e => e.TargetPort == "IsOk" && graph.Nodes.Any(n => n.NodeId == e.SourceNodeId &&
                        n.NodeTypeId == "MultiConditionDecision")))
                    report.Warnings.Add($"{label}: 请连接综合判定的 Decision 以保留 UNKNOWN。");
            }
            if (parameters is ImageDisplayParameters display)
            {
                if (ports.Contains("Corners") && !display.MarkRoiCenter)
                    report.Warnings.Add($"{label}.Corners 未启用 MarkRoiCenter，角点不会绘制。");
                if (display.MarkRoiCenter && ports.Contains("ROI") && ports.Contains("Corners"))
                    report.Errors.Add($"{label}: 标注中心时，角点和 ROI 只能连接一个。");
            }
            if (spec.NodeTypeId == "LineFit" && sources[spec.NodeId].Any(e => e.SourcePort == "Line"))
                report.Warnings.Add($"{label}.Line 缺线时不输出，已接线下游会跳过。需要处理无效状态时，选用接收 LineFitOutput 的端口连接 Fit。");
            if (spec.NodeTypeId == "CircleFit" && sources[spec.NodeId].Any(e => e.SourcePort is "Circle" or "Center"))
                report.Warnings.Add($"{label}: 缺圆时 Circle、Center 可能缺失。需要无效状态时请连接 Fit。");
            if (registry.Create(spec.NodeTypeId) is ISubflowContainer container)
            {
                var body = container.GetSubflow(spec);
                Review(new(body.Nodes, body.Connections), label + "/", report);
            }
        }
    }
}

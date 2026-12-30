using System.Text.Json;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Graph;

namespace VisionPlatform.Editor.Core.Session;

public sealed partial class EditorSession
{
    private sealed record GuardedCondition(NodeConnection Value, NodeConnection Gate, NodeConnection Condition);

    // Only suggest an automatic edit when we can prove that the unused path has a
    // false boolean value. Inverted gates, alternate verdicts and explicit merges stay manual.
    private static IEnumerable<GuardedCondition> GuardedConditions(NodeGraph graph)
    {
        var nodes = graph.Nodes.ToDictionary(n => n.NodeId);
        var targets = graph.Connections.ToLookup(c => c.TargetNodeId);
        foreach (var judge in graph.Nodes.Where(n => n.IsEnabled && n.NodeTypeId is "ResultDecision" or "MultiConditionDecision"))
        {
            if (targets[judge.NodeId].Any(e => e.TargetPort == NodePorts.Execute)) continue;
            foreach (var value in targets[judge.NodeId].Where(e => e.TargetPort is "MatchSuccess" or "ConditionA" or "ConditionB" or "ConditionC"))
            {
                var gate = targets[value.SourceNodeId].FirstOrDefault(e => e.TargetPort == NodePorts.Execute);
                if (gate?.SourcePort != "True" || nodes[gate.SourceNodeId].NodeTypeId != "IfElse" ||
                    nodes[gate.SourceNodeId].Parameters.Deserialize<IfElseParameters>(JsonDefaults.Options)!.InvertCondition) continue;
                var condition = targets[gate.SourceNodeId].FirstOrDefault(e => e.TargetPort == "Condition");
                if (condition != null) yield return new(value, gate, condition);
            }
        }
    }

    internal static string? DecisionBranchHint(NodeGraph graph)
    {
        var first = GuardedConditions(graph).FirstOrDefault();
        return first == null ? null : $"{first.Value.TargetNodeId}.{first.Value.TargetPort} 只在真分支有值，假分支会跳过判定。可用「编辑 → 补齐判定分支」插入 Merge，假分支取 false。";
    }

    public void CompleteDecisionBranch()
    {
        CheckEditable();
        var current = SnapshotProject().ToGraph();
        var options = GuardedConditions(current).ToArray();
        if (options.Length > 1)
            options = options.Where(o => o.Value.TargetNodeId == SelectedNode?.NodeId || o.Value.SourceNodeId == SelectedNode?.NodeId).ToArray();
        if (options.Length != 1)
            throw new InvalidOperationException("请选择一个使用真分支布尔结果的判定节点或其来源。已合并、反转或多重分支请手动配置 Merge。");
        var (value, gate, condition) = options[0];
        var wire = Connections.Single(e => e.ToContract() == value);
        var judge = wire.Target.Node;
        var id = "merge-" + Guid.NewGuid().ToString("N")[..8];
        var descriptor = Registry.Create("Merge").Descriptor;
        var spec = new NodeSpecification(id, "Merge", "补齐判定分支", Catalog.Get("Merge").DefaultParameters, descriptor.Version);
        var position = GraphLayout.FindSlot(Nodes, descriptor, judge.X, judge.Y + GraphLayout.GapY);
        var merge = new EditorNode(spec, descriptor, position.X, position.Y);
        var source = Nodes.Single(n => n.NodeId == gate.SourceNodeId);
        EditorPort Input(string port) => merge.Inputs.Single(p => p.Name == port);
        EditorConnection[] additions = [
            new(source.Outputs.Single(p => p.Name == "True"), Input("TrueControl")),
            new(source.Outputs.Single(p => p.Name == "False"), Input("FalseControl")),
            new(wire.Source, Input("TrueValue")),
            new(Connections.Single(e => e.ToContract() == condition).Source, Input("FalseValue")),
            new(merge.Outputs.Single(p => p.Name == "Boolean"), wire.Target)
        ];
        var proposed = new NodeGraph(current.Nodes.Append(spec),
            current.Connections.Where(e => e != value).Concat(additions.Select(e => e.ToContract())));
        var errors = new GraphValidator(Registry).ValidateStructure(proposed);
        if (errors.Count > 0) throw new GraphValidationException(errors);
        using var edit = BeginEdit("补齐判定分支");
        Connections.Remove(wire);
        Nodes.Add(merge);
        foreach (var edge in additions) Connections.Add(edge);
        SelectedNode = merge;
        Invalidate($"已补齐「{judge.Name}」的 {value.TargetPort}。假分支传入 false，真分支保留原值。请分别试跑两条分支，Ctrl+Z 可撤销。");
    }
}

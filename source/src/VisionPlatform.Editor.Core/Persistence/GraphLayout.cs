using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;

namespace VisionPlatform.Editor.Core.Persistence;

/// <summary>Editor-only canvas geometry. Runtime connections and coordinates are unaffected.</summary>
public static class GraphLayout
{
    public const double CardWidth = 320;
    public const double PortHeight = 20;
    public const double HeaderHeight = 30;
    public const double SummaryHeight = 106;
    public const double ErrorHeight = 32;
    private const double GapX = 64;
    private const double GapY = 28;
    private const int Columns = 5;

    // Includes the status line, Nodify's header/footer padding, and selection border.
    private static double ReservedHeight(EditorNode node) => 56 + HeaderHeight + SummaryHeight + ErrorHeight +
        PortHeight * Math.Max(node.AllInputs.Count, node.AllOutputs.Count);

    public static bool HasOverlap(IEnumerable<EditorNode> nodes)
    {
        var ordered = nodes.OrderBy(node => node.Y).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var current = ordered[i];
            var bottom = current.Y + ReservedHeight(current);
            for (var j = i + 1; j < ordered.Length && ordered[j].Y < bottom; j++)
                if (Math.Abs(ordered[j].X - current.X) < CardWidth) return true;
        }
        return false;
    }

    public static IReadOnlyList<EditorNodeLayout> Arrange(IReadOnlyList<EditorNode> nodes, IEnumerable<NodeConnection> edges)
    {
        var levels = nodes.ToDictionary(node => node.NodeId, _ => 0, StringComparer.Ordinal);
        var incoming = nodes.ToDictionary(node => node.NodeId, _ => 0, StringComparer.Ordinal);
        var outgoing = edges.ToLookup(edge => edge.SourceNodeId, edge => edge.TargetNodeId, StringComparer.Ordinal);
        foreach (var targets in outgoing)
            foreach (var target in targets) incoming[target]++;

        var pending = new Queue<string>(nodes.Select(node => node.NodeId).Where(id => incoming[id] == 0));
        while (pending.TryDequeue(out var source))
        {
            foreach (var target in outgoing[source])
            {
                levels[target] = Math.Max(levels[target], levels[source] + 1);
                if (--incoming[target] == 0) pending.Enqueue(target);
            }
        }

        var positions = new List<EditorNodeLayout>(nodes.Count);
        var top = 32d;
        var layers = nodes.GroupBy(node => levels[node.NodeId]).OrderBy(layer => layer.Key);
        foreach (var band in layers.Chunk(Columns))
        {
            var bottom = top;
            for (var column = 0; column < band.Length; column++)
            {
                var y = top;
                foreach (var node in band[column])
                {
                    positions.Add(new(node.NodeId, 32 + column * (CardWidth + GapX), y));
                    y += ReservedHeight(node) + GapY;
                }
                bottom = Math.Max(bottom, y);
            }
            top = bottom;
        }
        return positions;
    }
}

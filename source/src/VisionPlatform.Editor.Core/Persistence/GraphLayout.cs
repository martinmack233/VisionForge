using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;

namespace VisionPlatform.Editor.Core.Persistence;

/// <summary>Editor-only canvas geometry. Runtime connections and coordinates are unaffected.</summary>
public static class GraphLayout
{
    public const double CardWidth = 320;
    public const double PortHeight = 20;
    public const double HeaderHeight = 30;
    public const double SummaryHeight = 106;
    public const double ErrorHeight = 32;
    public const double GapX = 128;
    public const double GapY = 80;
    private const int Columns = 5;

    // Includes the status line, Nodify's header/footer padding, and selection border.
    // The editor also shows an execution port on both sides of every operator.
    private static double ReservedHeight(NodeDescriptor descriptor) => 80 + HeaderHeight + SummaryHeight + ErrorHeight +
        PortHeight * (1 + Math.Max(descriptor.InputPorts.Count, descriptor.OutputPorts.Count));

    public static void AddSpacedNode(this IEditorSession session, string typeId, double x, double y)
    {
        var descriptor = session.Registry.FindDescriptor(typeId) ?? throw new KeyNotFoundException(typeId);
        var slot = FindSlot(session.Nodes, descriptor, x, y);
        session.AddNode(typeId, slot.X, slot.Y);
    }

    // Place only the new card. The first usable column at the preferred height wins.
    internal static (double X, double Y) FindSlot(IEnumerable<EditorNode> occupied, NodeDescriptor descriptor, double x, double y)
    {
        var ordered = occupied.OrderBy(n => n.Y).ToArray();
        var height = ReservedHeight(descriptor);
        var best = (X: x, Y: double.PositiveInfinity);
        for (var column = 0; column < Columns; column++)
        {
            var left = x + column * (CardWidth + GapX);
            var top = y;
            foreach (var other in ordered)
            {
                if (other.Y >= top + height + GapY) break;
                if (Math.Abs(other.X - left) < CardWidth + GapX)
                    top = Math.Max(top, other.Y + ReservedHeight(other.Descriptor) + GapY);
            }
            if (top < best.Y) best = (left, top);
            if (top == y) break;
        }
        return best;
    }

    public static bool HasOverlap(IEnumerable<EditorNode> nodes) => HasOverlap(nodes, 0, 0);
    internal static bool NeedsSpacing(IEnumerable<EditorNode> nodes) => HasOverlap(nodes, GapX, GapY);

    private static bool HasOverlap(IEnumerable<EditorNode> nodes, double horizontal, double vertical)
    {
        var ordered = nodes.OrderBy(node => node.Y).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var current = ordered[i];
            var bottom = current.Y + ReservedHeight(current.Descriptor) + vertical;
            for (var j = i + 1; j < ordered.Length && ordered[j].Y < bottom; j++)
                if (Math.Abs(ordered[j].X - current.X) < CardWidth + horizontal) return true;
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
                    y += ReservedHeight(node.Descriptor) + GapY;
                }
                bottom = Math.Max(bottom, y);
            }
            top = bottom;
        }
        return positions;
    }
}

using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

public sealed record StationPort(string NodeId, string Port, string Type, string? Unit);

/// <summary>Shared allowlist for authoring, export and station load. Never expose handles or plugin objects.</summary>
public static class StationPorts
{
    public static string? Kind(Type type)
    {
        if (type == typeof(string)) return "Text";
        if (type == typeof(bool)) return "Boolean";
        if (type == typeof(int) || type == typeof(long)) return "Integer";
        if (type == typeof(double) || type == typeof(float)) return "Number";
        if (type == typeof(Point2D)) return "Point";
        if (type == typeof(RectRoi)) return "Rectangle";
        if (type == typeof(RotatedRectRoi)) return "RotatedRectangle";
        return null;
    }

    public static IEnumerable<StationPort> Available(ProjectDocument project, NodeRegistry registry, string input)
    {
        var reached = StationPolicy.Reachable(project, input);
        foreach (var node in project.Nodes)
        {
            if (!node.IsEnabled || !reached.Contains(node.NodeId) ||
                registry.FindDescriptor(node.NodeTypeId) is not { } descriptor) continue;
            foreach (var port in descriptor.OutputPorts)
            {
                if (port.Kind == PortKind.Control || Kind(port.DataType) is not { } kind) continue;
                var unit = (node.NodeTypeId, port.Name) switch
                {
                    ("DistanceMeasure", "Distance") or ("CircleFit", "Center" or "Diameter" or "Radius")
                        or ("ImageInput", "Width" or "Height") => "px",
                    ("AngleMeasure", "Angle") => "deg",
                    _ => null
                };
                yield return new(node.NodeId, port.Name, kind, unit);
            }
        }
    }

    public static void Validate(ProjectDocument project, NodeRegistry registry, string input,
        IEnumerable<(string NodeId, string Port, string Type, string? Unit)> fields)
    {
        var available = Available(project, registry, input).ToDictionary(p => (p.NodeId, p.Port));
        foreach (var field in fields)
        {
            if (!available.TryGetValue((field.NodeId, field.Port), out var port) || port.Type != field.Type)
                throw new InvalidDataException($"无效的上位机输出 / Invalid station output: {field.NodeId}.{field.Port}");
            if (port.Unit != null && field.Unit != port.Unit)
                throw new InvalidDataException($"请保留算子单位 / Expected {port.Unit}: {field.NodeId}.{field.Port}");
        }
    }
}

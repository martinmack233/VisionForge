using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Persistence;

namespace VisionPlatform.Editor.Core.Session;

/// <summary>Restrict suggestions to data with a defined role. A scalar of the same CLR type is insufficient.</summary>
public static class GuidedWiring
{
    public static IReadOnlyList<EditorConnection> Choices(IEditorSession session, EditorNode? target)
    {
        if (target is not { IsEnabled: true } || !session.Nodes.Contains(target)) return [];
        var occupied = session.Connections.Where(c => c.Target.Node == target).Select(c => c.Target.Name).ToHashSet();
        if (occupied.Contains(NodePorts.Execute)) return [];
        var ports = target.Inputs.Where(p => !occupied.Contains(p.Name) &&
            (p is { Name: "Image", Required: true } && p.DataType == typeof(ImageFrame) &&
                target.TypeId is "ImageDisplay" or "PixelFormatConvert" or "GaussianBlur" or "MedianBlur" or "Threshold"
                    or "BlobDetection" or "CircleEdgePoints" or "Caliper" or "CropImage" or "RotatedCrop" or "OCR"
                    or "BarcodeReader" or "QRCodeReader" or "YoloInference" or "TemplateMatching" or "Morphology"
                || p.Name == "Points" && target.TypeId is "LineFit" or "CircleFit"
                || p.Name == "BlobResults" && target.TypeId == "BlobFilter"
                || p.Name == "Decision" && target.TypeId == "ResultDisplay" && !occupied.Contains("IsOk"))).ToArray();
        if (ports.Length != 1) return [];
        var input = ports[0];
        var successors = session.Connections.ToLookup(e => e.Source.Node, e => e.Target.Node);
        var blocked = new HashSet<EditorNode>();
        var pending = new Stack<EditorNode>();
        pending.Push(target);
        // No cycles, and no silent dependency on conditionally executed values.
        foreach (var edge in session.Connections.Where(e => e.Target.IsControl)) pending.Push(edge.Target.Node);
        while (pending.TryPop(out var n))
            if (blocked.Add(n)) foreach (var next in successors[n]) pending.Push(next);
        return session.Nodes.Where(n => n.IsEnabled && !blocked.Contains(n))
            .SelectMany(n => n.Outputs)
            .Where(p => NodePorts.Compatible(p.Definition, input.Definition) && (input.Name switch
            {
                "Points" => p.Name == "Points" && p.Node.TypeId == (target.TypeId == "CircleFit" ? "CircleEdgePoints" : "Caliper"),
                "Decision" => p.Name == "Decision" && p.Node.TypeId is "MultiConditionDecision" or "ResultDecision",
                "BlobResults" => p.Name == input.Name,
                _ => p.Name is "Image" or "ProcessedImage" or "ConvertedImage" or "CroppedImage" &&
                    p.Node.TypeId is "ImageInput" or "VirtualCamera" or "CameraInput" or "ImageDisplay" or "PixelFormatConvert"
                        or "GaussianBlur" or "MedianBlur" or "Threshold" or "CropImage" or "RotatedCrop" or "Morphology"
            })).Select(p => new EditorConnection(p, input)).ToArray();
    }

    public static void AddFromToolbox(this IEditorSession session, string typeId, double x, double y,
        bool spaced, bool autoConnect)
    {
        var previous = session.SelectedNode;
        using var edit = session.BeginEdit("添加算法");
        if (spaced) session.AddSpacedNode(typeId, x, y);
        else session.AddNode(typeId, x, y);
        if (!autoConnect || previous == null || session.SelectedNode is not { } target || target == previous) return;
        var choices = Choices(session, target).Where(e => e.Source.Node == previous).ToArray();
        if (choices.Length != 1)
        {
            session.SetStatus("已添加，未自动连线。可用「新手助手」选择上游，判定条件、坐标和设备端口需手动确认。");
            return;
        }
        var choice = choices[0];
        session.SetStatus(session.TryConnect(choice.Source, choice.Target, out var error)
            ? $"已自动连接 {choice.Label} · Ctrl+Z 撤销添加和连线" : error ?? "未建立连接。");
    }

    public static void ConnectChoice(IEditorSession session, EditorConnection choice)
    {
        if (session.SelectedNode != choice.Target.Node || !Choices(session, choice.Target.Node).Contains(choice))
            throw new InvalidOperationException("节点或端口已改变，请刷新建议后重选。");
        if (!session.TryConnect(choice.Source, choice.Target, out var reason)) throw new InvalidOperationException(reason);
        session.SetStatus($"已连接 {choice.Label} · Ctrl+Z 可撤销");
    }
}

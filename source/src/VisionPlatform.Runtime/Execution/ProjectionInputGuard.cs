using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Runtime.Graph;

namespace VisionPlatform.Runtime.Execution;

/// <summary>
/// Follow the producing edges, not equal double values or the common space name "image".
/// A geometric mapping changes coordinates, never the identity of the camera exposure.
/// </summary>
public static class ProjectionInputGuard
{
    public static bool AppliesTo(string type) => type is "PixelToCalibratedPlane" or "PixelToBasePlane" or "FourCupFilm";

    public static IReadOnlyList<string> ValidateConnections(NodeSpecification target, IReadOnlyList<NodeConnection> inputs,
        IReadOnlyDictionary<string, NodeSpecification> specs, IReadOnlyDictionary<string, List<NodeConnection>> incoming)
    {
        if (!AppliesTo(target.NodeTypeId)) return [];
        var error = Validate(target, inputs, specs, incoming, null, null);
        return error is null ? [] : [error];
    }

    internal static string? ValidateFrame(GraphValidator.ExecutionPlan plan, string id, RunResult run, ImageFrame image) =>
        Validate(plan.Specifications[id], plan.Incoming[id], plan.Specifications, plan.Incoming, run, image);

    private static string? Validate(NodeSpecification target, IReadOnlyList<NodeConnection> inputs,
        IReadOnlyDictionary<string, NodeSpecification> specs, IReadOnlyDictionary<string, List<NodeConnection>> incoming,
        RunResult? run, ImageFrame? image)
    {
        var where = $"标定节点「{target.Name}」({target.NodeId})";
        var imageEdge = inputs.FirstOrDefault(e => e.TargetPort == "Image");
        if (imageEdge is null) return null; // The required-port validator reports incomplete graphs.
        var u = inputs.FirstOrDefault(e => e.TargetPort == "PixelU");
        var v = inputs.FirstOrDefault(e => e.TargetPort == "PixelV");
        var alternatives = inputs.Count(e => e.TargetPort is "TargetRoi" or "TargetPoints" or "MatchResult" or "PixelU");
        if ((u is null) != (v is null) || alternatives > 1)
            return $"{where}请只连接一种目标，使用像素坐标时必须成对连接同一点的 X → PixelU、Y → PixelV。";
        if (u is not null && v is not null)
        {
            var x = ResolveMerge(u);
            var y = ResolveMerge(v);
            if (x is not null && y is not null &&
                (x.SourcePort is "X" or "Y" || y.SourcePort is "X" or "Y") &&
                (x.SourceNodeId != y.SourceNodeId || x.SourcePort != "X" || y.SourcePort != "Y"))
                return $"{where}的 PixelU、PixelV 来自不同点或轴向接反。请连接同一取点节点的 X、Y，或直接连接单点点集。";
        }

        // At compile time reject only known graph origins. At run time follow just the
        // selected merge arm and verify the actual frame, including injected inputs.
        var origin = run is null ? ImageRoot(imageEdge) : null;
        var pending = new Stack<(NodeConnection Edge, bool Mapped)>();
        foreach (var input in inputs)
            if (input.TargetPort is "PixelU" or "PixelV" or "TargetRoi" or "TargetPoints")
                pending.Push((input, false));
        var seen = new HashSet<(string Id, string Port, bool Mapped)>();
        while (pending.TryPop(out var step))
        {
            var edge = ResolveMerge(step.Edge);
            if (edge is null || !seen.Add((edge.SourceNodeId, edge.SourcePort, step.Mapped)) ||
                !specs.TryGetValue(edge.SourceNodeId, out var source) || !incoming.TryGetValue(source.NodeId, out var parents)) continue;
            var type = source.NodeTypeId;
            if (type == "RoiCollection") continue; // User-drawn, reusable reference geometry.
            var mismatch = $"{where}的目标来自「{source.Name}」，与标定原图不是同一帧。请从同一张原图分支检测并投影。";
            var unmapped = $"{where}的目标仍在「{source.Name}」的局部或校正坐标系。请先映回原图再取点。裁切或缩放可将 CoordinateTransform 接到构造图像变换矩阵，再用映射点集与四边形；去畸变图请改用原图取点。";
            if (run is null)
            {
                if (origin is not null && IsImageRoot(source, parents) && source.NodeId != origin) return mismatch;
                if (!step.Mapped && type is "CropImage" or "RotatedCrop" or "ResizeImage" or "RotateImage" or
                    "FlipImage" or "UndistortImage" or "UndistortPoints" or "WarpImage") return unmapped;
            }
            else if (image is not null && run.Nodes.TryGetValue(source.NodeId, out var result))
            {
                var value = result.Outputs.GetValueOrDefault(edge.SourcePort);
                if (value is ImageFrame frame)
                {
                    if (frame.FrameId != image.FrameId) return mismatch;
                    if (!step.Mapped && frame.CoordinateSpace.Id != image.CoordinateSpace.Id) return unmapped;
                    continue;
                }
                if (value is YoloInferenceResult detected && detected.FrameId != Guid.Empty && detected.FrameId != image.FrameId)
                    return mismatch;
                if (value is VisionItem item && item is not RoiItem { OriginalItem: null } &&
                    item.Origin.FrameId is { } frameId && frameId != Guid.Empty && frameId != image.FrameId)
                    return mismatch;
                // Numeric X/Y omit the coordinate space. The same output snapshot retains the point set.
                var points = value as EdgePointSet ?? result.Outputs.GetValueOrDefault("Points") as EdgePointSet;
                if (points?.SourceFrameId is { } measured && measured != image.FrameId) return mismatch;
                if (!step.Mapped && points is not null && points.CoordinateSpaceId != image.CoordinateSpace.Id)
                    return unmapped;
            }

            var mapped = step.Mapped || type == "MapGeometry" ||
                type is "ItemToRoi" or "CollectionToRois" or "YoloDetectionRoi" &&
                parents.Any(e => e.TargetPort is "Transform" or "CoordinateTransform");
            foreach (var parent in parents)
            {
                if (parent.TargetPort is NodePorts.Execute or "CoordinateTransform" or "Transform" or "Calibration" or
                    "Extrinsics" or "Geometry" or "Template" or "ImageB" or "FilePath") continue;
                if (type == "ImageDisplay" && parent.TargetPort != edge.SourcePort) continue;
                if (type == "CollectionDisplay" && parent.TargetPort != "Collection") continue;
                // A static search window does not change the source of a detection.
                if (parent.TargetPort == "ROI" && parents.Any(p => p.TargetPort == "Image") && type != "CollectionAdapter") continue;
                pending.Push((parent, mapped));
            }
        }
        return null;

        NodeConnection? ResolveMerge(NodeConnection edge)
        {
            for (var i = 0; i < specs.Count; i++)
            {
                if (!specs.TryGetValue(edge.SourceNodeId, out var node) || node.NodeTypeId != "Merge") return edge;
                if (run is null || !run.Nodes.TryGetValue(node.NodeId, out var merge) ||
                    merge.Outputs.GetValueOrDefault("ActiveBranch") is not string branch ||
                    incoming[node.NodeId].FirstOrDefault(p => p.TargetPort == branch + "Value") is not { } selected) return null;
                edge = selected;
            }
            return null;
        }

        string? ImageRoot(NodeConnection edge)
        {
            for (var i = 0; i < specs.Count; i++)
            {
                if (!specs.TryGetValue(edge.SourceNodeId, out var node) || !incoming.TryGetValue(node.NodeId, out var parents)) break;
                if (IsImageRoot(node, parents)) return node.NodeId;
                if (parents.FirstOrDefault(p => p.TargetPort is "Image" or "ImageA") is not { } previous) break;
                edge = previous;
            }
            return null;
        }
    }

    private static bool IsImageRoot(NodeSpecification node, List<NodeConnection> parents) =>
        node.NodeTypeId is "CameraInput" or "ImageInput" && !parents.Any(p => p.TargetPort == "Image");
}

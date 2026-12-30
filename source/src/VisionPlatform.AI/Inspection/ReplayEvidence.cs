using System.Text.Json;
using VisionPlatform.Algorithms.Blob;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.AI.Inspection;

internal static class ReplayEvidence
{
    public static ReplayResult Summarize(RunResult run, NodeGraph graph, ReplayRequest request, string hash, string[] excluded)
    {
        var steps = new List<ReplayStep>();
        var remaining = 1024;
        string error = run.Success ? "" : run.ErrorMessage ?? run.Status.ToString();
        var nodes = graph.Nodes.ToDictionary(s => s.NodeId);
        foreach (var node in run.Nodes.Values)
        {
            var spec = nodes[node.NodeId];
            var info = new List<string>();
            var boxes = new List<ReplayBox>();
            bool truncated = false;
            void Box(RectRoi rect, string label, string space)
            {
                if (remaining == 0 || boxes.Count == 64) { truncated = true; return; }
                remaining--;
                boxes.Add(new(rect.X, rect.Y, rect.Width, rect.Height, label, space));
            }
            if (node.Status == NodeExecutionStatus.Skipped) info.Add(node.SkipReason.ToString());
            if (node.ErrorMessage is { Length: > 0 } failure) info.Add(failure);
            var input = request.Inputs.FirstOrDefault(x => x.NodeId == node.NodeId);
            if (input != null) info.Add($"{input.EventId} · SHA256 {input.Hash}");
            if (spec.NodeTypeId == "BlobDetection")
            {
                var p = spec.Parameters.Deserialize<BlobOptions>(JsonDefaults.Options)!;
                info.Add($"T={p.Threshold} · dark={p.DarkForeground} · area [{p.MinArea}, {p.MaxArea}] px");
            }
            if (spec.NodeTypeId == "BlobFilter")
            {
                var p = spec.Parameters.Deserialize<BlobFilterOptions>(JsonDefaults.Options)!;
                var edge = graph.Connections.FirstOrDefault(e => e.TargetNodeId == node.NodeId && e.TargetPort == "BlobResults");
                if (edge != null && run.Nodes.TryGetValue(edge.SourceNodeId, out var upstream) &&
                    upstream.Outputs.GetValueOrDefault(edge.SourcePort) is BlobResults before)
                {
                    info.Add($"in={before.Count}");
                    if (p.Area.Enabled)
                    {
                        var outside = before.Items.Count(b => b.Area < p.Area.Minimum || b.Area > p.Area.Maximum);
                        info.Add($"area [{p.Area.Minimum}, {p.Area.Maximum}] px · outside={outside}");
                    }
                }
                foreach (var (key, range) in new[]{("width",p.Width),("height",p.Height),("X",p.CenterX),("Y",p.CenterY),
                    ("ratio",p.AspectRatio),("circularity",p.Circularity)})
                    if (range.Enabled) info.Add($"{key} [{range.Minimum}, {range.Maximum}]");
                if (p.MaximumCount != int.MaxValue || p.Sort != BlobSortOrder.None) info.Add($"sort={p.Sort} max={p.MaximumCount}");
            }
            if (spec.NodeTypeId == "YoloInference")
            {
                var p = spec.Parameters.Deserialize<YoloInferenceOptions>(JsonDefaults.Options)!;
                var roi = graph.Connections.FirstOrDefault(e => e.TargetNodeId == node.NodeId && e.TargetPort == "ROI");
                info.Add($"size={p.ImageSize} conf={p.Confidence} iou={p.Iou} max={p.MaxDetections} classes=[{p.ClassIds}]");
                info.Add(roi != null ? $"ROI ← {roi.SourceNodeId}.{roi.SourcePort}" : p.UseRoi ?
                    $"ROI {p.RoiX},{p.RoiY} {p.RoiWidth}×{p.RoiHeight}" : "ROI full");
                if (p.Tiled) info.Add($"tiles {p.TileWidth}×{p.TileHeight} overlap={p.Overlap} merge={p.MergeIou}");
            }
            if (spec.NodeTypeId == "ResultDecision")
            {
                var p = spec.Parameters.Deserialize<ResultDecisionParameters>(JsonDefaults.Options)!;
                info.Add($"OK · [{p.MinimumBlobCount}, {p.MaximumBlobCount}]");
            }
            foreach (var (port, value) in node.Outputs)
            {
                switch (value)
                {
                    case BlobResults blobs:
                        info.Add($"{port}={blobs.Count}");
                        foreach (var b in blobs.Items) Box(b.Bounds, $"#{b.Label} · {b.Area} px", blobs.CoordinateSpaceId);
                        break;
                    case YoloInferenceResult y:
                        if (!y.Success) error = y.FailureReason ?? "YOLO failed";
                        info.Add($"{y.Provider} · {y.ModelSha256} · post-NMS={y.Detections.Count} · tiles={y.TileCount}");
                        foreach (var b in y.Detections) Box(b.Bounds, $"{b.Label} {b.Confidence:P1}", y.CoordinateSpaceId);
                        break;
                    case ImageFrame f:
                        info.Add($"{port} {f.Width}×{f.Height} {f.PixelFormat} @ {f.CoordinateSpace.Id} ({f.CoordinateSpace.OriginX},{f.CoordinateSpace.OriginY}) · {f.FrameId}");
                        break;
                    case IterationBatch { AllExecutedSuccessfully: false }: error = "不完整循环 / Incomplete iteration."; break;
                    case RotatedRectRoi r: info.Add($"{port}={r}"); break;
                    case int or double or bool: info.Add($"{port}={value}"); break;
                    case InspectionDecision d: info.Add(d.Reason); break;
                }
            }
            var text = string.Join(" · ", info);
            if (text.Length > 4096) { text = text[..4096]; truncated = true; }
            // Only direct inputs are safe to paint on the original. A crop can retain the same space name.
            FrozenInput? original = null;
            var source = graph.Connections.FirstOrDefault(e => e.TargetNodeId == node.NodeId && e.TargetPort == "Image");
            if (source != null && boxes.Count > 0 && run.Nodes.TryGetValue(source.SourceNodeId, out var upstreamImage) &&
                upstreamImage.Outputs.GetValueOrDefault(source.SourcePort) is ImageFrame image &&
                image.CoordinateSpace is { OriginX: 0, OriginY: 0 } && boxes.All(b => b.Space == image.CoordinateSpace.Id))
                original = request.Inputs.FirstOrDefault(i => i.NodeId == source.SourceNodeId);
            steps.Add(new(node.NodeId, spec.NodeTypeId, node.Status.ToString(), text, boxes.ToArray(), truncated,
                original?.EventId ?? "", original?.Hash ?? ""));
        }
        bool? ok = null;
        if (run.Success && error.Length == 0 && run.Nodes.TryGetValue(request.FinalNode, out var final)
            && final.Status == NodeExecutionStatus.Success
            && !final.Outputs.Values.Any(v => v is InspectionDecision { IsIndeterminate: true }
                or InspectionReport { IndeterminateReason: not null }))
        {
            ok = final.Outputs.GetValueOrDefault(request.FinalPort) switch
            {
                bool v => v,
                InspectionDecision d => d.IsOk,
                InspectionReport r => r.IsOk,
                _ => null
            };
            if (nodes[request.FinalNode].NodeTypeId == "ResultDisplay" && !graph.Connections.Any(e =>
                e.TargetNodeId == request.FinalNode && e.TargetPort is "Decision" or "IsOk" &&
                run.Nodes.TryGetValue(e.SourceNodeId, out var upstream) && upstream.Status == NodeExecutionStatus.Success &&
                upstream.Outputs.ContainsKey(e.SourcePort))) ok = null;
        }
        if (ok == null && error.Length == 0) error = "未执行有效终判 / No executed business decision.";
        return new(run.RunId, hash, ok == null ? Verdict.Unknown : ok.Value ? Verdict.OK : Verdict.NG, steps.ToArray(), excluded, error);
    }
}

using VisionForge.SDK;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;

namespace VisionPlatform.ConsoleApp;

internal static class StationProjection
{
    public static InspectionResult Project(RunResult run, long sequence, ImageFrame image,
        StationOptions options, (string Side, string Zone)[]? zones, bool warm)
    {
        var result = ProjectInspection(run, sequence, image, options, zones, warm);
        return warm ? result : StationValues.Attach(result, run, options);
    }

    private static InspectionResult ProjectInspection(RunResult run, long sequence, ImageFrame image,
        StationOptions options, (string Side, string Zone)[]? zones, bool warm)
    {
        var result = new InspectionResult
        {
            Sequence = sequence, FrameId = image.FrameId, RunId = run.RunId, Width = image.Width, Height = image.Height,
            EngineMs = run.ExecutionTime.TotalMilliseconds,
            NodeMs = run.Nodes.Values.Where(n => n.Status == NodeExecutionStatus.Success)
                .ToDictionary(n => n.NodeId, n => n.ExecutionTime.TotalMilliseconds)
        };
        if (!run.Success)
        {
            var bad = run.Nodes.Values.FirstOrDefault(n => n.Status == NodeExecutionStatus.Failed);
            return result with { Error = bad is null ? run.ErrorMessage ?? "Inspection failed" : $"{bad.NodeId}: {bad.ErrorMessage}" };
        }
        if (run.Nodes[options.InputId].Output<ImageFrame>("Image").FrameId != image.FrameId)
            throw new InvalidDataException("Input and output belong to different frames.");
        if (warm)
        {
            foreach (var n in run.Nodes.Values)
            {
                if (n.Status == NodeExecutionStatus.Skipped && n.SkipReason != NodeSkipReason.Disabled)
                    return result with { Error = $"预热未覆盖节点 / Warm-up missed: {n.NodeId}" };
                if (n.Outputs.Values.Any(v => v is TemplateMatchResult { Success: false } ||
                    v is IterationBatch b && (!b.Complete || b.CompletedCount == 0)))
                    return result with { Error = $"预热样本未覆盖检测步骤 / Check warm-up sample: {n.NodeId}" };
            }
        }

        if (options.DecisionId is { } final)
        {
            var node = run.Nodes[final];
            if (node.Outputs.GetValueOrDefault("IsOk") is not bool)
                return result with { Error = "Selected decision is unavailable." };
            var (ok, reason) = StationValues.Decision(node.Outputs);
            if (ok == null)
                return warm ? result with { Error = reason ?? "Unknown decision." } : result with { Success = true, Reason = reason };
            result = result with { IsOk = ok, Reason = reason };
        }
        if (zones != null)
        {
            var rms = run.Nodes["reg"].Output<double>("Residual");
            var all = run.Nodes["scan"].Output<VisionCollection>("Results");
            int count = run.Nodes["count"].Output<int>("Count");
            bool ok = run.Nodes["decision"].Output<bool>("IsOk");
            if (double.IsFinite(rms)) result = result with { Rms = Math.Round(rms, 3) };
            if (!double.IsFinite(rms) || rms > 5 || !run.Nodes["quality"].Output<bool>("Result") ||
                all.Count != zones.Length || count != run.Nodes["ng"].Output<VisionCollection>("Collection").Count ||
                ok != (count == 0) || result.IsOk is bool selected && selected != ok)
                return result with { IsOk = null, Error = "定位或检测覆盖异常 / Registration or segment coverage failed." };
            var boxes = new Segment[all.Count];
            for (int i = 0; i < boxes.Length; i++)
            {
                if (all.Items[i] is not IterationItem item || item.Index != i ||
                    item.State is not (BusinessState.Ok or BusinessState.Ng) || item.Region is not { } r ||
                    r.CoordinateSpaceId != image.CoordinateSpace.Id)
                    return result with { IsOk = null, Error = $"Segment {i} is incomplete." };
                r.Validate();
                boxes[i] = new(i, zones[i].Side, zones[i].Zone, item.State == BusinessState.Ng,
                    Math.Round(r.CenterX, 3), Math.Round(r.CenterY, 3), Math.Round(r.Width, 3),
                    Math.Round(r.Height, 3), Math.Round(r.AngleDegrees, 4));
            }
            if (boxes.Count(b => b.Alarm) != count)
                return result with { IsOk = null, Error = "Segment count and coordinates disagree." };
            result = result with { IsOk = ok, DefectCount = count, Boxes = options.IncludeGraphics ? boxes : [] };
        }
        if (options.OverlayId is { } overlay)
        {
            if (run.Nodes[overlay].Outputs.GetValueOrDefault("Display") is not CollectionDisplayResult display)
                return result with { IsOk = null, Error = "Selected display was not executed." };
            if (zones is null && display.Collection.Items.All(i => i.State is BusinessState.Ok or BusinessState.Ng))
                result = result with { DefectCount = display.Collection.Items.Count(i => i.State == BusinessState.Ng) };
            if (options.IncludeGraphics)
            {
                var graphics = new List<InspectionGraphic>();
                int remaining = 32000;
                bool truncated = false;
                foreach (var (index, item) in display.VisibleItems)
                {
                    if (item.Origin.CoordinateSpaceId != image.CoordinateSpace.Id ||
                        item.Origin.FrameId is Guid id && id != image.FrameId)
                        return result with { IsOk = null, Error = "Overlay does not refer to this input frame." };
                    IReadOnlyList<Point2D>? points = item switch
                    {
                        ContourItem contour => contour.Points,
                        CodeItem code => code.Points,
                        _ => item.Region?.Corners()
                    };
                    if (points == null || points.Count == 0) continue;
                    if (graphics.Count >= 2000 || points.Count > remaining) { truncated = true; break; }
                    var label = display.Label(item, index);
                    graphics.Add(new(label[..Math.Min(label.Length, 120)], item.State.ToString(),
                        points.Select(p => new GraphicPoint(p.X, p.Y)).ToArray(), item is not ContourItem { Closed: false }));
                    remaining -= points.Count;
                }
                result = result with { Graphics = graphics.ToArray(), GraphicsTruncated = truncated };
            }
        }
        return result with { Success = true };
    }
}

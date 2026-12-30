using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

public sealed record CloseMarkerContourOptions
{
    [DisplayName("参与闭合的标志数量"), Range(3, CloseMarkerContourNode.MaximumMarkers)]
    public int ExpectedMarkers { get; init; } = CloseMarkerContourNode.MaximumMarkers;
}

[SubflowSafe]
public sealed class CloseMarkerContourNode : NodeBase<CloseMarkerContourOptions>
{
    public const int MaximumMarkers = 16;
    private static readonly string[] Markers = Enumerable.Range(1, MaximumMarkers).Select(i => $"标志{i:00}").ToArray();
    private static readonly PortDefinition[] Inputs =
        [new("Image", typeof(ImageFrame)), .. Markers.Select(name => new PortDefinition(name, typeof(TemplateMatchResult), false))];

    public override NodeDescriptor Descriptor => Describe("CloseMarkerContour", Inputs, MarkerContourOutput.Ports);

    protected override IReadOnlyList<string> Validate(CloseMarkerContourOptions options) =>
        options.ExpectedMarkers is >= 3 and <= MaximumMarkers ? [] : [$"标志数量须在 3 至 {MaximumMarkers} 之间。"];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
    {
        var image = context.Input<ImageFrame>("Image");
        var expected = context.Parameters<CloseMarkerContourOptions>().ExpectedMarkers;
        var matches = new List<MarkerRingMatch>(expected);
        foreach (var name in Markers)
        {
            ct.ThrowIfCancellationRequested();
            if (!context.TryInput<TemplateMatchResult>(name, out var match)) continue;
            var pose = match.Pose;
            var found = pose?.CoordinateSpaceId == image.CoordinateSpace.Id;
            var detail = match.Success && !found ? "匹配结果与原图的坐标空间不一致。" : match.FailureReason;
            matches.Add(new(name, found, match.Score, found ? new Point2D(match.CenterX, match.CenterY) : null,
                found ? match.AngleDegrees : null, detail));
        }
        var connectionError = matches.Count == expected ? null : $"已接入 {matches.Count} 个标志，闭合参数要求 {expected} 个。";
        return MarkerContourOutput.Build(context, image, matches, expected, "CloseMarkerContour", connectionError);
    }
}

internal static class MarkerContourOutput
{
    internal static readonly PortDefinition[] Ports =
        [new("Result", typeof(MeasurementResult)), new("Collection", typeof(VisionCollection)),
         new("Centers", typeof(EdgePointSet)), new("Matches", typeof(MarkerRingMatch[])), new("PointCount", typeof(int)), new("Valid", typeof(bool))];

    internal static ValueTask<NodeOutput> Build(NodeExecutionContext context, ImageFrame image,
        IReadOnlyCollection<MarkerRingMatch> matches, int expected, string kind, string? error)
    {
        var allCenters = matches.Where(m => m.Center.HasValue).Select(m => m.Center.GetValueOrDefault()).ToArray();
        var distinctCenters = allCenters.Distinct().ToArray();
        var space = image.CoordinateSpace.Id;
        var missing = matches.Where(m => !m.Found).Select(m => m.Name).ToArray();
        error ??= missing.Length > 0 ? $"未找到标志：{string.Join("、", missing)}。"
            : distinctCenters.Length != expected ? "标志匹配到重复位置。" : null;
        var contourPoints = Array.Empty<Point2D>();
        var overlays = new List<MeasurementOverlay>();
        ContourItem[] contours = [];
        if (error is null)
        {
            var centerX = distinctCenters.Average(p => p.X);
            var centerY = distinctCenters.Average(p => p.Y);
            contourPoints = distinctCenters.OrderBy(p => Math.Atan2(p.Y - centerY, p.X - centerX)).ToArray();
            var twiceArea = 0d;
            for (var i = 0; i < contourPoints.Length; i++)
            {
                var first = contourPoints[i];
                var second = contourPoints[(i + 1) % contourPoints.Length];
                twiceArea += (first.X - centerX) * (second.Y - centerY) - (first.Y - centerY) * (second.X - centerX);
                overlays.Add(new(MeasurementOverlayKind.Line, "", [first, second], space));
            }
            if (!double.IsFinite(twiceArea) || Math.Abs(twiceArea) < 2)
            {
                error = "标志中心无法围成有效区域。";
                overlays.Clear();
            }
            else
            {
                overlays.Add(new(MeasurementOverlayKind.Points, $"{contourPoints.Length} 个标志", contourPoints, space));
                var origin = new ItemOrigin(context.RunId, context.Spec.NodeId, 0, image.FrameId, space,
                    $"{context.RunId:N}/{context.Spec.NodeId}/0");
                contours = [new ContourItem(origin, contourPoints, Closed: true)];
            }
        }
        var valid = error is null;
        var statistics = new Dictionary<string, double>
        {
            ["PointCount"] = allCenters.Length,
            ["ExpectedPointCount"] = expected,
            ["SegmentCount"] = valid ? contourPoints.Length : 0
        };
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
        {
            ["Result"] = new MeasurementResult(valid, kind, space, "px", statistics, overlays.AsReadOnly(), error),
            ["Collection"] = new VisionCollection(VisionItemKind.Contour, contours),
            ["Centers"] = new EdgePointSet(Array.AsReadOnly(valid ? contourPoints : allCenters), space),
            ["Matches"] = matches.ToArray(),
            ["PointCount"] = allCenters.Length,
            ["Valid"] = valid
        }));
    }
}

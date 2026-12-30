using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using VisionPlatform.Algorithms.Matching;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

public sealed record MarkerRingTemplate(string Name, string TemplatePath, Point2D ReferenceCenter);

public sealed record MarkerRingOptions
{
    [Browsable(false)] public List<MarkerRingTemplate> Templates { get; init; } = [];
    [DisplayName("基准标水平搜索半宽 px"), Range(16, 4096)] public int AnchorHalfWidth { get; init; } = 250;
    [DisplayName("基准标垂直搜索半宽 px"), Range(16, 4096)] public int AnchorHalfHeight { get; init; } = 1500;
    [DisplayName("其余标志搜索半宽 px"), Range(16, 1024)] public int MarkerHalfSize { get; init; } = 120;
    [DisplayName("模板最低分数"), Range(0.0, 1.0)] public double MinimumScore { get; init; } = .86;
    [DisplayName("每个模板的旋转搜索 ±°"), Range(0.0, 45.0)] public double RotationRange { get; init; } = 6;
}

public sealed record MarkerRingMatch(string Name, bool Found, double Score, Point2D? Center, double? RotationDegrees, string? Detail);

[SubflowSafe]
public sealed class MarkerRingNode : NodeBase<MarkerRingOptions>
{
    public override NodeDescriptor Descriptor => Describe("MarkerRing", [new("Image", typeof(ImageFrame))],
        MarkerContourOutput.Ports);

    protected override IReadOnlyList<string> Validate(MarkerRingOptions options)
    {
        if (options.Templates is not { Count: >= 3 and <= 64 } ||
            options.Templates.Any(t => t is null || string.IsNullOrWhiteSpace(t.Name) || string.IsNullOrWhiteSpace(t.TemplatePath) ||
                !double.IsFinite(t.ReferenceCenter.X) || !double.IsFinite(t.ReferenceCenter.Y)) ||
            options.Templates.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() != options.Templates.Count)
            return ["需配置 3 至 64 个名称唯一的标志模板及参考中心，首个模板用于定位整组。"];
        if (options.AnchorHalfWidth is < 16 or > 4096 || options.AnchorHalfHeight is < 16 or > 4096 ||
            options.MarkerHalfSize is < 16 or > 1024 || !double.IsFinite(options.MinimumScore) || options.MinimumScore is < 0 or > 1 ||
            !double.IsFinite(options.RotationRange) || options.RotationRange is < 0 or > 45)
            return ["搜索范围、角度或匹配分数无效。"];
        return [];
    }

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
    {
        var image = context.Input<ImageFrame>("Image");
        var options = context.Parameters<MarkerRingOptions>();
        var matcher = new CvInspectTemplateMatcher();
        var matches = new List<MarkerRingMatch>(options.Templates.Count);
        var anchor = options.Templates[0];
        var anchorMatch = Find(anchor, anchor.ReferenceCenter, options.AnchorHalfWidth, options.AnchorHalfHeight);
        matches.Add(anchorMatch);
        if (anchorMatch.Center is { } anchorCenter)
        {
            var dx = anchorCenter.X - anchor.ReferenceCenter.X;
            var dy = anchorCenter.Y - anchor.ReferenceCenter.Y;
            foreach (var mark in options.Templates.Skip(1))
                matches.Add(Find(mark, new(mark.ReferenceCenter.X + dx, mark.ReferenceCenter.Y + dy),
                    options.MarkerHalfSize, options.MarkerHalfSize));
        }

        var anchorError = anchorMatch.Center is null ? $"基准标未找到（{anchor.Name}）。" : null;
        return MarkerContourOutput.Build(context, image, matches, options.Templates.Count, "MarkerRing", anchorError);

        MarkerRingMatch Find(MarkerRingTemplate mark, Point2D expected, int halfWidth, int halfHeight)
        {
            ct.ThrowIfCancellationRequested();
            var left = Math.Max(image.CoordinateSpace.OriginX, Math.Floor(expected.X - halfWidth));
            var top = Math.Max(image.CoordinateSpace.OriginY, Math.Floor(expected.Y - halfHeight));
            var right = Math.Min(image.CoordinateSpace.OriginX + image.Width, Math.Ceiling(expected.X + halfWidth));
            var bottom = Math.Min(image.CoordinateSpace.OriginY + image.Height, Math.Ceiling(expected.Y + halfHeight));
            if (right <= left || bottom <= top)
                return new(mark.Name, false, 0, null, null, "搜索区域超出图像。");
            using var template = TemplateResourceStore.Load(ProjectStore.ResolveResourcePath(context.ResourceRoot, mark.TemplatePath));
            var result = matcher.Match(image, template, new TemplateMatchOptions
            {
                SearchRoi = new(left, top, right - left, bottom - top),
                AngleMinDegrees = -options.RotationRange, AngleMaxDegrees = options.RotationRange,
                AngleStepDegrees = 3, FineAngleStepDegrees = 1, ScaleMin = 1, ScaleMax = 1,
                CoarseScale = 1, MinimumScore = options.MinimumScore
            }, ct);
            return new(mark.Name, result.Success, result.Score,
                result.Success ? new Point2D(result.CenterX, result.CenterY) : null,
                result.Success ? result.AngleDegrees : null, result.FailureReason);
        }
    }
}

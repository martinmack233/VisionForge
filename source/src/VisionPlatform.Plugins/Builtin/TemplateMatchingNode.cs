using System.ComponentModel;
using System.Text.Json;
using VisionPlatform.Algorithms.Matching;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

/// <summary>Additional engines register factories without changing the Runtime or the node.</summary>
public sealed class MatcherCatalog
{
    private readonly Dictionary<string, Func<ITemplateMatcher>> _factories = new(StringComparer.Ordinal);
    public MatcherCatalog() => Register(() => new CvInspectTemplateMatcher());
    public void Register(Func<ITemplateMatcher> factory)
    {
        var instance = factory();
        if (!_factories.TryAdd(instance.AlgorithmId, factory)) throw new ArgumentException("Duplicate matcher: " + instance.AlgorithmId);
    }
    public ITemplateMatcher Create(string algorithmId) => _factories.TryGetValue(algorithmId, out var factory)
        ? factory() : throw new KeyNotFoundException("Template matching algorithm is unavailable: " + algorithmId);
}
public sealed record TemplateMatchingParameters
{
    public string AlgorithmId { get; init; } = "cvinspect.pattern";
    public string TemplatePath { get; init; } = "";
    public TemplateMatchOptions Options { get; init; } = new();
    [DisplayName("搜索区域跟随基准标")]
    public bool FollowSearchAnchor { get; init; }
    [DisplayName("参考基准标 X"), AppliesWhen(nameof(FollowSearchAnchor), "true")]
    public double SearchAnchorX { get; init; }
    [DisplayName("参考基准标 Y"), AppliesWhen(nameof(FollowSearchAnchor), "true")]
    public double SearchAnchorY { get; init; }
}
public sealed class TemplateMatchingNode : NodeBase<TemplateMatchingParameters>, IParameterDependentInputs
{
    private readonly MatcherCatalog _matchers;
    public TemplateMatchingNode() : this(new MatcherCatalog()) { }
    public TemplateMatchingNode(MatcherCatalog matchers) => _matchers = matchers;
    public override NodeDescriptor Descriptor => Describe("TemplateMatching",
        [new("Image", typeof(ImageFrame)), new("Template", typeof(TemplateModel), false),
         new("SearchROI", typeof(RectRoi), false), new("SearchAnchor", typeof(TemplateMatchResult), false)],
        [new("MatchResult", typeof(TemplateMatchResult)), new("Pose2D", typeof(Pose2D), false), new("Success", typeof(bool))]);
    protected override IReadOnlyList<string> Validate(TemplateMatchingParameters p)
    {
        if (p.FollowSearchAnchor && (!double.IsFinite(p.SearchAnchorX) || !double.IsFinite(p.SearchAnchorY)))
            return ["参考基准标坐标必须为有限数值。"];
        try { return _matchers.Create(p.AlgorithmId).ValidateOptions(p.Options); }
        catch (Exception ex) { return [ex.Message]; }
    }
    public IReadOnlyList<string> RequiredInputs(JsonElement parameters) =>
        parameters.Deserialize<TemplateMatchingParameters>(JsonDefaults.Options)?.FollowSearchAnchor == true ? ["SearchAnchor"] : [];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<TemplateMatchingParameters>();
        var image = context.Input<ImageFrame>("Image");
        var options = context.TryInput<RectRoi>("SearchROI", out var roi) ? p.Options with { SearchRoi = roi } : p.Options;
        if (p.FollowSearchAnchor)
        {
            var anchor = context.Input<TemplateMatchResult>("SearchAnchor");
            if (!anchor.Success) return Publish(new(false, 0, 0, 0, 0, 0, null, TimeSpan.Zero, "当前图像的基准标未匹配。"));
            if (anchor.MatchedRegion?.CoordinateSpaceId != image.CoordinateSpace.Id)
                throw new ArgumentException("搜索基准标与目标图像的坐标空间不一致。");
            var reference = options.SearchRoi ?? throw new ArgumentException("请先为跟随搜索配置矩形 ROI。");
            var x = reference.X + anchor.CenterX - p.SearchAnchorX;
            var y = reference.Y + anchor.CenterY - p.SearchAnchorY;
            var left = Math.Max(image.CoordinateSpace.OriginX, Math.Floor(x));
            var top = Math.Max(image.CoordinateSpace.OriginY, Math.Floor(y));
            var right = Math.Min(image.CoordinateSpace.OriginX + image.Width, Math.Ceiling(x + reference.Width));
            var bottom = Math.Min(image.CoordinateSpace.OriginY + image.Height, Math.Ceiling(y + reference.Height));
            if (right <= left || bottom <= top)
                return Publish(new(false, 0, 0, 0, 0, 0, null, TimeSpan.Zero, "跟随后的搜索区域超出图像。"));
            options = options with { SearchRoi = new(left, top, right - left, bottom - top) };
        }
        TemplateModel? owned = null;
        try
        {
            if (!context.TryInput<TemplateModel>("Template", out var template))
            {
                var path = ProjectStore.ResolveResourcePath(context.ResourceRoot, p.TemplatePath);
                template = context.Services?.TryGet<StationResources>(StationResources.Key, out var resources) == true
                    ? resources!.Template(path) : owned = TemplateResourceStore.Load(path);
            }
            return Publish(_matchers.Create(p.AlgorithmId).Match(image, template, options, cancellationToken) with { FrameId = image.FrameId });
        }
        finally { owned?.Dispose(); }
    }

    private static ValueTask<NodeOutput> Publish(TemplateMatchResult match)
    {
        var values = new Dictionary<string, object> { ["MatchResult"] = match, ["Success"] = match.Success };
        if (match.Pose is { } pose) values["Pose2D"] = pose;
        return ValueTask.FromResult(new NodeOutput(values));
    }
}

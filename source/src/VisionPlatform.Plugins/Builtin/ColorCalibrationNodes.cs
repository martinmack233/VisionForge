using System.ComponentModel;
using VisionPlatform.Algorithms.ColorCalibration;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

public sealed record LoadColorCalibrationOptions
{
    [DisplayName("颜色校准资源路径")]
    public string Path { get; init; } = "";

    [DisplayName("预期 SHA-256（留空不固定）")]
    public string? ExpectedSha256 { get; init; }
}

public sealed class LoadColorCalibrationNode : NodeBase<LoadColorCalibrationOptions>
{
    public override NodeDescriptor Descriptor =>
        Describe("LoadColorCalibration", [], [new("Calibration", typeof(ColorCalibrationResource))]);

    protected override IReadOnlyList<string> Validate(LoadColorCalibrationOptions options) =>
        string.IsNullOrWhiteSpace(options.Path) ? ["请输入颜色校准资源路径。"] :
        !string.IsNullOrEmpty(options.ExpectedSha256) &&
        (options.ExpectedSha256.Length != 64 || !options.ExpectedSha256.All(Uri.IsHexDigit))
            ? ["SHA-256 必须包含 64 个十六进制字符。"] : [];

    public override async ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var options = context.Parameters<LoadColorCalibrationOptions>();
        var path = ProjectStore.ResolveResourcePath(context.ResourceRoot, options.Path);
        var resource = await ColorCalibrationFiles.LoadAsync(path, cancellationToken, options.ExpectedSha256).ConfigureAwait(false);
        return new(new Dictionary<string, object> { ["Calibration"] = resource });
    }
}

public sealed record ColorCorrectionOptions
{
    [DisplayName("最大处理像素数")]
    public int MaximumPixels { get; init; } = ColorCorrectionProcessor.MaximumPixels;
}

[SubflowSafe]
public sealed class ColorCorrectionNode : NodeBase<ColorCorrectionOptions>
{
    public override NodeDescriptor Descriptor =>
        Describe("ColorCorrection", [new("Image", typeof(ImageFrame)), new("Calibration", typeof(ColorCalibrationResource)),
            new("ROI", typeof(RotatedRectRoi), false)], [new("CorrectedImage", typeof(ImageFrame))]);

    protected override IReadOnlyList<string> Validate(ColorCorrectionOptions options) =>
        options.MaximumPixels is < 1 or > ColorCorrectionProcessor.MaximumPixels ? ["最大像素数必须介于 1 和 100,000,000。"] : [];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var output = ColorCorrectionProcessor.Apply(context.Input<ImageFrame>("Image"),
            context.Input<ColorCalibrationResource>("Calibration"),
            context.TryInput<RotatedRectRoi>("ROI", out var region) ? region : null,
            context.Parameters<ColorCorrectionOptions>().MaximumPixels, cancellationToken);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["CorrectedImage"] = output }, [output]));
    }
}

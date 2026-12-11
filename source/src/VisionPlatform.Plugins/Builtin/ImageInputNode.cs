using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

public sealed record ImageInputParameters
{
    public string Path { get; init; } = "";
    public PixelFormat? PixelFormat { get; init; }
    [DisplayName("最大解码像素数"), Range(1, ImageFile.DefaultMaximumPixels)]
    public int MaximumPixels { get; init; } = ImageFile.DefaultMaximumPixels;
}
public sealed class ImageInputNode : NodeBase<ImageInputParameters>
{
    public override NodeDescriptor Descriptor => Describe("ImageInput",
        [new("Image", typeof(ImageFrame), false), new("FilePath", typeof(string), false)],
        [new("Image", typeof(ImageFrame)), new("Width", typeof(int)), new("Height", typeof(int)),
         new("PixelFormat", typeof(PixelFormat)), new("Source", typeof(ImageSourceInfo)), new("SourcePath", typeof(string), false)]);
    protected override IReadOnlyList<string> Validate(ImageInputParameters p) =>
        p.PixelFormat is { } f && !Enum.IsDefined(f) ? ["Invalid pixel format."] :
        p.MaximumPixels is < 1 or > ImageFile.DefaultMaximumPixels ? ["最大解码像素数必须为 1 至 100000000。"] : [];
    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var p = context.Parameters<ImageInputParameters>();
        string? path = null;
        ImageFrame image;
        if (context.TryInput<ImageFrame>("Image", out var supplied)) image = supplied.Share();
        else
        {
            var resource = context.TryInput<string>("FilePath", out var selected) ? selected : p.Path;
            if (string.IsNullOrWhiteSpace(resource)) throw new ArgumentException("请连接 Image、FilePath 或选择图像文件。");
            path = ProjectStore.ResolveResourcePath(context.ResourceRoot, resource);
            image = ImageFile.LoadBounded(path, p.PixelFormat, p.MaximumPixels, cancellationToken);
        }
        var data = new Dictionary<string, object>
        {
            ["Image"] = image, ["Width"] = image.Width, ["Height"] = image.Height, ["PixelFormat"] = image.PixelFormat,
            ["Source"] = new ImageSourceInfo(path is null ? "Port" : "File", path, image.FrameId, image.Width, image.Height, image.PixelFormat)
        };
        if (path is not null) data["SourcePath"] = path;
        return ValueTask.FromResult(new NodeOutput(data, [image]));
    }
}

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

public sealed record ImageInputParameters
{
    public string Path { get; init; } = "";
    public PixelFormat? PixelFormat { get; init; }
    [DisplayName("最大解码像素数"), Range(1, ImageFile.DefaultMaximumPixels),
     Description("默认值自动识别超大灰度 PNG；设为较低值时严格按此上限读取。")]
    public int MaximumPixels { get; init; } = ImageFile.DefaultMaximumPixels;

    /// <summary>Replace file paths for this run only. Never replace a live input or an implicit reference image.</summary>
    public static ProjectDocument ReplaceFile(ProjectDocument project, string? file, string? inputId, bool allInputs)
    {
        if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException("请用 --image 指定待测图片。");
        if (allInputs && inputId != null) throw new ArgumentException("--input 与 --all-inputs 只能选一项。");
        var bound = project.Connections.Where(c => c.TargetPort is "Image" or "FilePath")
            .Select(c => c.TargetNodeId).ToHashSet(StringComparer.Ordinal);
        var ids = project.Nodes.Where(n => n.IsEnabled && n.NodeTypeId == "ImageInput" && !bound.Contains(n.NodeId))
            .Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) throw new ArgumentException("找不到可替换文件的图像输入。请检查节点是否已启用并且未连接图像或文件路径。");
        if (!allInputs && (inputId == null ? ids.Count > 1 : !ids.Contains(inputId)))
            throw new ArgumentException($"请用 --input 指定图像输入，可选 {string.Join(", ", ids)}。仅当全部输入共用一张图时才使用 --all-inputs。");
        var path = System.IO.Path.GetFullPath(file);
        return project with
        {
            Nodes = project.Nodes.Select(n =>
            {
                if (!ids.Contains(n.NodeId) || (inputId != null && n.NodeId != inputId)) return n;
                var old = n.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)
                    ?? throw new InvalidDataException(n.NodeId);
                return n with { Parameters = JsonDefaults.Element(old with { Path = path }) };
            }).ToList()
        };
    }
}

public sealed record ImageFileVersion(string Path, long Length, DateTime LastWriteUtc, DateTime CreationUtc)
{
    public static ImageFileVersion Read(string path)
    {
        var file = new FileInfo(path);
        return new(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }
}

/// <summary>An editor run may borrow its already decoded, unchanged file input for this node only.</summary>
public sealed class PreparedImageInput(string nodeId, ImageInputParameters parameters, ImageFileVersion version, ImageFrame image)
    : IDisposable
{
    public const string ServiceKey = "VisionForge.PreparedImageInput";
    private readonly ImageFrame _frame = image.Share();

    public ImageFrame? TryShare(string id, ImageInputParameters options, string absolutePath)
    {
        if (id != nodeId || options.MaximumPixels != parameters.MaximumPixels || options.PixelFormat != parameters.PixelFormat ||
            !string.Equals(absolutePath, version.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return null;
        return ImageFileVersion.Read(absolutePath) == version ? _frame.Share() : null;
    }

    public void Dispose() => _frame.Dispose();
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
        if (context.TryInput<ImageFrame>("Image", out var supplied))
        {
            if (p.PixelFormat is not { } target || target == supplied.PixelFormat)
                image = supplied.Share();
            else
            {
                // Use the same conversion as file input. Keep the frame identity, time and
                // coordinate space. A labeled Mono8 buffer must never be reinterpreted as Bayer.
                try
                {
                    using var converted = PixelFormatConverter.Convert(supplied, target);
                    cancellationToken.ThrowIfCancellationRequested();
                    image = converted.Image.Share();
                }
                catch (NotSupportedException ex)
                {
                    throw new NotSupportedException($"{context.Specification.Name} ({context.Specification.NodeId}) 无法将 {supplied.PixelFormat} 转为 {target}。请核对上位机传入格式和图像输入格式，Bayer 图像需先转为 RGB8 或 BGR8 再转灰度。", ex);
                }
            }
        }
        else
        {
            var resource = context.TryInput<string>("FilePath", out var selected) ? selected : p.Path;
            if (string.IsNullOrWhiteSpace(resource)) throw new ArgumentException("请连接 Image、FilePath 或选择图像文件。");
            path = ProjectStore.ResolveResourcePath(context.ResourceRoot, resource);
            ImageFrame? prepared = null;
            if (context.Services?.TryGet<PreparedImageInput>(PreparedImageInput.ServiceKey, out var input) == true)
                prepared = input!.TryShare(context.Specification.NodeId, p, path);
            image = prepared ?? ImageFile.LoadBounded(path, p.PixelFormat, p.MaximumPixels, cancellationToken);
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

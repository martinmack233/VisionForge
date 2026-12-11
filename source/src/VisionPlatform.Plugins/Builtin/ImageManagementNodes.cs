using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using VisionPlatform.Algorithms.Utilities;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;

namespace VisionPlatform.Plugins.Builtin;

public enum ImageSaveFormat
{
    [Display(Name = "PNG（无损）")] Png,
    [Display(Name = "BMP（无损）")] Bmp,
    [Display(Name = "JPEG（有损）")] Jpeg
}

public sealed record SaveImageOptions
{
    [DisplayName("输出目录"), Description("空值使用工程 outputs；支持本地绝对路径。")]
    public string OutputDirectory { get; init; } = "";
    [DisplayName("文件名（可省略扩展名）")] public string FileName { get; init; } = "image";
    [DisplayName("编码格式")] public ImageSaveFormat Format { get; init; }
    [DisplayName("同名处理")] public FileCollisionPolicy Collision { get; init; }
    [DisplayName("JPEG 质量"), Range(1, 100), AppliesWhen(nameof(Format), nameof(ImageSaveFormat.Jpeg))]
    public int JpegQuality { get; init; } = 95;
}

// This node writes to disk and deliberately does not opt into SubflowSafe.
public sealed class SaveImageNode : NodeBase<SaveImageOptions>
{
    public override NodeDescriptor Descriptor => Describe("SaveImage", [new("Image", typeof(ImageFrame))],
        [new("Path", typeof(string)), new("Saved", typeof(bool))]);

    protected override IReadOnlyList<string> Validate(SaveImageOptions p)
    {
        if (!Enum.IsDefined(p.Format) || !Enum.IsDefined(p.Collision) ||
            p.Format == ImageSaveFormat.Jpeg && p.JpegQuality is < 1 or > 100)
            return ["请选择有效编码、同名策略和 JPEG 质量。"];
        try { _ = Name(p); } catch (ArgumentException ex) { return [ex.Message]; }
        return [];
    }

    private static string Name(SaveImageOptions p) => p.Format switch
    {
        ImageSaveFormat.Png => AtomicOutputFile.FileName(p.FileName, ".png"),
        ImageSaveFormat.Bmp => AtomicOutputFile.FileName(p.FileName, ".bmp"),
        _ => AtomicOutputFile.FileName(p.FileName, ".jpg", ".jpeg")
    };

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        var p = c.Parameters<SaveImageOptions>();
        var name = Name(p);
        var source = c.Input<ImageFrame>("Image");
        if ((long)source.Width * source.Height > ImageFile.DefaultMaximumPixels)
            throw new ArgumentException("保存图像最多支持一亿像素。");
        if (p.Format == ImageSaveFormat.Jpeg && source.PixelFormat.IsBayer())
            throw new ArgumentException("请先转换 Bayer，再用有损 JPEG 保存；也可用 PNG/BMP 保留原始马赛克。");
        var path = AtomicOutputFile.Write(c.ResourceRoot, p.OutputDirectory, name, p.Collision,
            stream => ImageFile.Save(source, stream, Path.GetExtension(name).ToLowerInvariant(),
                p.Format == ImageSaveFormat.Jpeg ? p.JpegQuality : 95, ct), ct);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["Path"] = path, ["Saved"] = true }));
    }
}

public enum GeneratedImagePattern
{
    [Display(Name = "纯色")] Solid,
    [Display(Name = "灰度渐变")] Gradient,
    [Display(Name = "棋盘格")] Checkerboard,
    [Display(Name = "均匀随机噪声")] Noise
}

public enum GeneratedImageFormat { Mono8, RGB8 }
public enum GradientDirection
{
    [Display(Name = "横向（从左到右）")] Horizontal,
    [Display(Name = "纵向（从上到下）")] Vertical
}

public sealed record GenerateImageOptions
{
    [DisplayName("宽度（像素）"), Range(1, 32768)] public int Width { get; init; } = 640;
    [DisplayName("高度（像素）"), Range(1, 32768)] public int Height { get; init; } = 480;
    [DisplayName("像素格式")] public GeneratedImageFormat Format { get; init; }
    [DisplayName("图案")] public GeneratedImagePattern Pattern { get; init; }
    [DisplayName("灰度 A（纯色/首格/起始）"), Range(0, 255), AppliesWhen(nameof(Pattern), "Solid", "Checkerboard", "Gradient")]
    public int GrayA { get; init; } = 32;
    [DisplayName("灰度 B（次格/终点）"), Range(0, 255), AppliesWhen(nameof(Pattern), "Checkerboard", "Gradient")]
    public int GrayB { get; init; } = 224;
    [DisplayName("RGB 颜色 A"), AppliesWhen(nameof(Format), "RGB8"), AppliesWhen(nameof(Pattern), "Solid", "Checkerboard")]
    public string FirstColor { get; init; } = "#203060";
    [DisplayName("RGB 颜色 B"), AppliesWhen(nameof(Format), "RGB8"), AppliesWhen(nameof(Pattern), "Checkerboard")]
    public string SecondColor { get; init; } = "#E0C040";
    [DisplayName("棋盘格边长（像素）"), Range(1, 32768), AppliesWhen(nameof(Pattern), "Checkerboard")]
    public int CellSize { get; init; } = 32;
    [DisplayName("渐变方向"), AppliesWhen(nameof(Pattern), "Gradient")]
    public GradientDirection Direction { get; init; }
    [DisplayName("固定随机种子（可选）"), AppliesWhen(nameof(Pattern), "Noise")]
    public int? Seed { get; init; }
}

[SubflowSafe]
public sealed class GenerateImageNode : NodeBase<GenerateImageOptions>
{
    private const long MaximumBytes = 256L * 1024 * 1024;
    public override NodeDescriptor Descriptor => Describe("GenerateImage", [], [new("Image", typeof(ImageFrame))]);

    protected override IReadOnlyList<string> Validate(GenerateImageOptions p)
    {
        if (!Enum.IsDefined(p.Pattern) || !Enum.IsDefined(p.Format) || !Enum.IsDefined(p.Direction)) return ["无效的生成方式、格式或方向。"];
        if (p.Width is < 1 or > 32768 || p.Height is < 1 or > 32768 ||
            (long)p.Width * p.Height > ImageFile.DefaultMaximumPixels || (long)p.Width * p.Height * Channels(p) > MaximumBytes)
            return ["生成图像尺寸超预算。每维最多 32768，共一亿像素且最多 256 MiB。"];
        if (p.GrayA is < 0 or > 255 || p.GrayB is < 0 or > 255 || p.CellSize is < 1 or > 32768)
            return ["灰度应为 0–255，棋盘格边长应为 1–32768。"];
        if (p.Format == GeneratedImageFormat.RGB8 &&
            (p.Pattern is GeneratedImagePattern.Solid or GeneratedImagePattern.Checkerboard && !TryColor(p.FirstColor, out _) ||
             p.Pattern == GeneratedImagePattern.Checkerboard && !TryColor(p.SecondColor, out _))) return ["RGB 颜色需要 #RRGGBB。"];
        return [];
    }

    private static int Channels(GenerateImageOptions p) => p.Format == GeneratedImageFormat.Mono8 ? 1 : 3;
    private static bool TryColor(string value, out uint color)
    {
        color = 0;
        return value is { Length: 7 } && value[0] == '#' &&
            uint.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out color);
    }

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = c.Parameters<GenerateImageOptions>();
        var channels = Channels(p);
        using var writer = new ImageFrameBuilder(p.Width, p.Height, channels == 1 ? PixelFormat.Mono8 : PixelFormat.RGB8);
        TryColor(p.FirstColor, out var first);
        TryColor(p.SecondColor, out var second);
        var random = p.Pattern == GeneratedImagePattern.Noise
            ? (p.Seed is { } seed ? new Random(seed) : new Random()) : null;
        var extent = p.Direction == GradientDirection.Horizontal ? p.Width : p.Height;
        for (var y = 0; y < p.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = writer.GetRowSpan(y);
            if (random is not null) { random.NextBytes(row); continue; }
            for (var x = 0; x < p.Width; x++)
            {
                var alternate = p.Pattern == GeneratedImagePattern.Checkerboard && ((x / p.CellSize + y / p.CellSize) & 1) != 0;
                var gray = alternate ? p.GrayB : p.GrayA;
                if (p.Pattern == GeneratedImagePattern.Gradient && extent > 1)
                {
                    var step = p.Direction == GradientDirection.Horizontal ? x : y;
                    gray = (p.GrayA * (extent - 1 - step) + p.GrayB * step + (extent - 1) / 2) / (extent - 1);
                }
                if (channels == 1) row[x] = (byte)gray;
                else if (p.Pattern == GeneratedImagePattern.Gradient) row.Slice(x * 3, 3).Fill((byte)gray);
                else
                {
                    var color = alternate ? second : first;
                    row[x * 3] = (byte)(color >> 16);
                    row[x * 3 + 1] = (byte)(color >> 8);
                    row[x * 3 + 2] = (byte)color;
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        var image = writer.Build();
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["Image"] = image }, [image]));
    }
}

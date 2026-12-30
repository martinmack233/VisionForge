using System.Text.Json;
using VisionPlatform.Algorithms.Blob;
using VisionPlatform.Algorithms.ImageProcessing;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Algorithms.ROI;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Plugins.Builtin;

namespace VisionPlatform.Editor.Core.Session;

public sealed record GrayProfile(int Samples, int Low, int High, int Threshold, double DarkPercent, double LowerPercent, double UpperPercent)
{
    public double ClassSeparation { get; init; }
    public bool HasContrast => ClassSeparation >= 8 && DarkPercent is >= .1 and <= 99.9;

    // Bounded, stride-aware grid sample. No second full raster, including for very large inputs.
    public static GrayProfile Measure(ImageFrame frame)
    {
        if (frame.PixelFormat.IsBayer()) throw new ArgumentException("Bayer 图先显式转彩色再取灰度。");
        using var lease = frame.Lease();
        var bins = new int[256];
        var dx = Math.Max(1, (int)Math.Ceiling(frame.Width / 640.0));
        var dy = Math.Max(1, (int)Math.Ceiling(frame.Height / 480.0));
        var samples = 0;
        long sum = 0;
        bool rgb = frame.PixelFormat == PixelFormat.RGB8;
        for (int y = dy / 2; y < frame.Height; y += dy)
        {
            var row = lease.GetRowSpan(y);
            for (int x = dx / 2; x < frame.Width; x += dx)
            {
                int i = x * 3;
                int v = frame.PixelFormat == PixelFormat.Mono8 ? row[x] :
                    (299 * row[i + (rgb ? 0 : 2)] + 587 * row[i + 1] + 114 * row[i + (rgb ? 2 : 0)] + 500) / 1000;
                bins[v]++;
                samples++;
                sum += v;
            }
        }
        var count = 0;
        long weight = 0;
        double best = -1;
        int threshold = 0, low = -1, high = -1;
        for (int i = 0; i < bins.Length; i++)
        {
            count += bins[i];
            weight += bins[i] * i;
            if (low < 0 && count >= samples * .05) low = i;
            if (high < 0 && count >= samples * .95) high = i;
            if (count == 0 || count == samples) continue;
            var delta = (double)weight * samples - (double)sum * count;
            var variance = delta * delta / count / (samples - count);
            if (variance > best) { best = variance; threshold = i; }
        }
        double Dark(int t) => bins.Take(Math.Clamp(t + 1, 0, 256)).Sum() * 100d / samples;
        var darkCount = bins.Take(threshold + 1).Sum();
        var darkSum = bins.Take(threshold + 1).Select((n, i) => (long)n * i).Sum();
        return new(samples, low, high, threshold, Dark(threshold), Dark(Math.Max(0, threshold - 10)), Dark(threshold + 10))
        {
            ClassSeparation = darkCount == 0 || darkCount == samples ? 0 :
                (double)(sum - darkSum) / (samples - darkCount) - (double)darkSum / darkCount
        };
    }
}

public sealed partial class EditorSession
{
    // Never derive a parameter from the image merely displayed in the viewport. It may be another branch.
    public ImageFrame? GuideInput(EditorNode node)
    {
        if (!Nodes.Contains(node) || !node.IsEnabled) return null;
        var source = node.TypeId == "ImageInput" ? node.Outputs.First(p => p.Name == "Image") :
            Connections.FirstOrDefault(c => c.Target.Node == node && c.Target.Name == "Image")?.Source;
        if (source == null || !source.Node.IsEnabled) return null;
        if (_outputs.TryGetValue(source.Node.NodeId, out var ports) && ports.GetValueOrDefault(source.Name) is ImageFrame frame)
            return frame;
        return source.Node.TypeId == "ImageInput" && source.Node.NodeId == _previewInputId &&
            !Connections.Any(c => c.Target.Node == source.Node) ? _sourceImage : null;
    }

    public GrayProfile? ProfileFor(EditorNode node)
    {
        if (node.TypeId is not ("ImageInput" or "Threshold" or "BlobDetection") ||
            node.TypeId == "BlobDetection" && Connections.Any(c => c.Target.Node == node && c.Target.Name == "ROI") ||
            GuideInput(node) is not { } image || image.PixelFormat.IsBayer() ||
            node.TypeId == "Threshold" && image.PixelFormat != PixelFormat.Mono8) return null;
        return GrayProfile.Measure(image);
    }

    public void ApplyThreshold(EditorNode node, GrayProfile preview, bool dark)
    {
        CheckEditable();
        if (SelectedNode != node || !preview.HasContrast || preview != ProfileFor(node))
            throw new InvalidOperationException("输入或采样结果变化，请重新分析。");
        var t = preview.Threshold;
        var parameters = node.TypeId switch
        {
            "Threshold" => JsonDefaults.Element(node.Parameters.Deserialize<ThresholdOptions>(JsonDefaults.Options)! with
                { ThresholdValue = t, ThresholdType = dark ? ThresholdMode.BinaryInv : ThresholdMode.Binary }),
            "BlobDetection" => JsonDefaults.Element(node.Parameters.Deserialize<BlobOptions>(JsonDefaults.Options)! with
                { Threshold = (byte)t, DarkForeground = dark }),
            _ => throw new InvalidOperationException("请选择二值化或斑点检测节点。")
        };
        CommitParameters(node, parameters);
        SetStatus($"已应用阈值 {t} · 请用正反样本复测 · Ctrl+Z 撤销");
    }

    public CircleEdgePointsOptions? SuggestedCircle(EditorNode source)
    {
        var image = GuideInput(source);
        // Drawing a reference box evicts the run. A format-only conversion preserves pixel coordinates.
        if (source.TypeId == "CircleEdgePoints" && image == null &&
            Connections.FirstOrDefault(c => c.Target.Node == source && c.Target.Name == "Image")?.Source.Node
                is { TypeId: "PixelFormatConvert", IsEnabled: true } convert &&
            convert.Parameters.Deserialize<PixelFormatConvertParameters>(JsonDefaults.Options)?.TargetFormat == PixelFormat.Mono8)
            image = GuideInput(convert);
        if (source.TypeId is not ("CircleEdgePoints" or "ImageInput") ||
            image == null || _editedRoi is not { } roi || !HasUnboundRegion ||
            roi.CoordinateSpaceId != image.CoordinateSpace.Id || _previewInputId != source.NodeId && source.TypeId == "ImageInput" ||
            image.PixelFormat.IsBayer() || source.TypeId == "CircleEdgePoints" && GuideInput(source) is { PixelFormat: not PixelFormat.Mono8 } ||
            Nodes.Count(n => n.IsEnabled && n.TypeId is "ImageInput" or "VirtualCamera" or "CameraInput") != 1)
            return null;
        if (roi.Corners().Any(p => p.X < image.CoordinateSpace.OriginX || p.Y < image.CoordinateSpace.OriginY ||
            p.X > image.CoordinateSpace.OriginX + image.Width || p.Y > image.CoordinateSpace.OriginY + image.Height)) return null;
        var radius = Math.Min(roi.Width, roi.Height) / 2;
        if (radius < 6 || Math.Max(roi.Width, roi.Height) > radius * 2.6) return null;
        var current = source.TypeId == "CircleEdgePoints"
            ? source.Parameters.Deserialize<CircleEdgePointsOptions>(JsonDefaults.Options)! : new();
        var value = current with { CenterX = roi.CenterX, CenterY = roi.CenterY, Radius = radius,
            SearchLength = Math.Clamp((int)Math.Round(radius * .6), 6, 4096) };
        return CircleEdgePointsProcessor.Validate(value).Count == 0 ? value : null;
    }

    public bool CanStartExample(EditorNode node) =>
        node.TypeId == "ImageInput" && Nodes.Count == 1 && Connections.Count == 0 &&
        GuideInput(node) is { } image && !image.PixelFormat.IsBayer();

    public void StartMeasurement(EditorNode source, bool dark, bool circle)
    {
        CheckEditable();
        if (!CanStartExample(source)) throw new InvalidOperationException("请在只有一张已加载输入图的新工程中创建练习。");
        var ring = circle ? SuggestedCircle(source) ?? throw new InvalidOperationException("先用近似正方形紧贴圆边画框。") : null;
        var profile = circle ? null : ProfileFor(source);
        if (!circle && profile?.HasContrast != true) throw new InvalidOperationException("请换用前景与背景分明的图片。");
        using var edit = BeginEdit(circle ? "创建找圆流程" : "创建斑点统计流程");
        var last = source;
        void Append(string type, JsonElement? options = null)
        {
            this.AddSpacedNode(type, last.X + GraphLayout.CardWidth + GraphLayout.GapX, last.Y);
            var next = SelectedNode!;
            if (options is { } parameters) CommitParameters(next, parameters);
            var edge = GuidedWiring.Choices(this, next).Single(c => c.Source.Node == last);
            GuidedWiring.ConnectChoice(this, edge);
            last = next;
        }
        if (GuideInput(source)!.PixelFormat != PixelFormat.Mono8)
            Append("PixelFormatConvert", JsonDefaults.Element(new PixelFormatConvertParameters { TargetFormat = PixelFormat.Mono8 }));
        if (ring != null)
        {
            Append("CircleEdgePoints", JsonDefaults.Element(ring));
            Append("CircleFit");
        }
        else
        {
            Append("Threshold", JsonDefaults.Element(new ThresholdOptions { ThresholdValue = profile!.Threshold,
                ThresholdType = dark ? ThresholdMode.BinaryInv : ThresholdMode.Binary }));
            Append("BlobDetection", JsonDefaults.Element(new BlobOptions { Threshold = 127 }));
        }
        SetStatus("已生成离线练习。F5 运行后检查数值和叠图，未配置合格标准。Ctrl+Z 可整体撤销。");
    }
}

using System.ComponentModel;
using OpenCvSharp;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Imaging;

namespace VisionPlatform.Plugins.Builtin;

public sealed record ImageDisplayParameters
{
    [DisplayName("显示结果叠加")]
    public bool ShowOverlays { get; init; } = true;
    [DisplayName("标注四角与中心")]
    [Description("连接四个按轮廓顺序排列的交点或一个 ROI。空点集保留原图，不画标记。")]
    public bool MarkRoiCenter { get; init; }
}

/// <summary>A headless presentation endpoint. UI hosts consume its ordinary image/geometry outputs.</summary>
public sealed class ImageDisplayNode : NodeBase<ImageDisplayParameters>
{
    public override NodeDescriptor Descriptor => Describe("ImageDisplay",
        [new("Image", typeof(ImageFrame)), new("Blobs", typeof(BlobResults), false), new("ROI", typeof(RotatedRectRoi), false),
         new("Corners", typeof(EdgePointSet), false), new("Arrow", typeof(EdgePointSet), false)],
        [new("Image", typeof(ImageFrame)), new("Blobs", typeof(BlobResults), false), new("ROI", typeof(RotatedRectRoi), false)]);

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var image = context.Input<ImageFrame>("Image");
        var options = context.Parameters<ImageDisplayParameters>();
        var showOverlays = options.ShowOverlays;
        var values = new Dictionary<string, object>();
        if (showOverlays && context.TryInput<BlobResults>("Blobs", out var blobs))
        {
            if (blobs.CoordinateSpaceId != image.CoordinateSpace.Id)
                throw new ArgumentException("Display blobs and image must use the same coordinate space. Map cropped results explicitly before displaying on the original image.");
            values["Blobs"] = blobs;
        }
        IReadOnlyList<Point2D>? outline = null;
        if (options.MarkRoiCenter && context.TryInput<EdgePointSet>("Corners", out var corners))
        {
            if (context.Inputs.ContainsKey("ROI"))
                throw new ArgumentException("标注中心时，角点和 ROI 只能连接一个。");
            if (corners.CoordinateSpaceId != image.CoordinateSpace.Id)
                throw new ArgumentException("角点和图像必须使用同一坐标系。");
            if (corners.Points is not { Count: 0 or 4 })
                throw new ArgumentException("角点输入需要四个交点或空点集。");
            if (corners.Points.Count == 4) outline = corners.Points;
        }
        else if ((showOverlays || options.MarkRoiCenter) && context.TryInput<RotatedRectRoi>("ROI", out var roi))
        {
            roi.Validate();
            if (roi.CoordinateSpaceId != image.CoordinateSpace.Id)
                throw new ArgumentException("Display ROI and image must use the same coordinate space.");
            if (showOverlays) values["ROI"] = roi;
            if (options.MarkRoiCenter) outline = roi.Corners();
        }
        IReadOnlyList<Point2D>? arrow = null;
        if (context.TryInput<EdgePointSet>("Arrow", out var direction))
        {
            if (direction.CoordinateSpaceId != image.CoordinateSpace.Id || direction.Points.Count is not (0 or 2))
                throw new ArgumentException("箭头需要同坐标系的起点和终点，或空点集。");
            if (direction.Points.Count == 2) arrow = direction.Points;
        }
        var output = outline is null && arrow is null ? image.Share() :
            DrawMarks(image, outline, arrow, cancellationToken);
        values["Image"] = output;
        return ValueTask.FromResult(new NodeOutput(values, [output]));
    }

    private static ImageFrame DrawMarks(ImageFrame image, IReadOnlyList<Point2D>? corners,
        IReadOnlyList<Point2D>? arrow, CancellationToken ct)
    {
        Point Local(Point2D p)
        {
            var x = Math.Round(p.X - image.CoordinateSpace.OriginX);
            var y = Math.Round(p.Y - image.CoordinateSpace.OriginY);
            if (!(x >= int.MinValue && x <= int.MaxValue && y >= int.MinValue && y <= int.MaxValue))
                throw new ArgumentException("角点坐标无效或超出绘图范围。");
            return new((int)x, (int)y);
        }
        using var color = PixelFormatConverter.Convert(image, PixelFormat.BGR8);
        ct.ThrowIfCancellationRequested();
        using var source = new OpenCvImageLease(color.Image);
        using var builder = new ImageFrameBuilder(image.Width, image.Height, PixelFormat.BGR8, coordinateSpace: image.CoordinateSpace);
        using var dst = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC3, builder.DataPointer, builder.Stride);
        source.Mat.CopyTo(dst);
        var size = Math.Clamp(Math.Min(image.Width, image.Height) / 22, 15, 111);
        if (arrow is not null)
        {
            var start = Local(arrow[0]);
            var end = Local(arrow[1]);
            var stroke = Math.Max(3, size / 6);
            Cv2.ArrowedLine(dst, start, end, new Scalar(18, 28, 36), stroke + 6, LineTypes.AntiAlias, 0, .105);
            Cv2.ArrowedLine(dst, start, end, new Scalar(0, 210, 255), stroke, LineTypes.AntiAlias, 0, .105);
        }
        if (corners is not null)
        {
            var vertices = corners.Select(Local).ToArray();
            var center = Local(new(corners.Average(p => p.X), corners.Average(p => p.Y)));
            var green = new Scalar(70, 245, 120);
            Cv2.Polylines(dst, new[] { vertices }, true, green, Math.Max(1, size / 30), LineTypes.AntiAlias);
            foreach (var vertex in vertices)
                Cv2.Circle(dst, vertex, Math.Max(2, size / 12), green, -1, LineTypes.AntiAlias);
            Cv2.DrawMarker(dst, center, new Scalar(32, 32, 255), MarkerTypes.Cross, size, Math.Max(1, size / 18), LineTypes.AntiAlias);
        }
        ct.ThrowIfCancellationRequested();
        return builder.Build(image.FrameId, image.Timestamp);
    }
}

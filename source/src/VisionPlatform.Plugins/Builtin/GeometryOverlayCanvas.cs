using System.Globalization;
using OpenCvSharp;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Imaging;

namespace VisionPlatform.Plugins.Builtin;

internal sealed class GeometryOverlayCanvas(ImageFrame image, GeometryOverlayOptions settings, CancellationToken ct) : IDisposable
{
    private readonly Scalar _ink = new(Convert.ToByte(settings.Color[5..7], 16),
        Convert.ToByte(settings.Color[3..5], 16), Convert.ToByte(settings.Color[1..3], 16));
    private ImageFrameBuilder? _builder;
    private Mat? _canvas;

    // Allocate on the first mark only. Direct conversion avoids a full-size intermediate for Mono8 and RGB8.
    private Mat Canvas
    {
        get
        {
            if (_canvas != null) return _canvas;
            ct.ThrowIfCancellationRequested();
            _builder = new(image.Width, image.Height, PixelFormat.BGR8, coordinateSpace: image.CoordinateSpace);
            _canvas = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC3, _builder.DataPointer, _builder.Stride);
            // Only the shared converter knows the correct Bayer phase for odd crop offsets.
            using var bayer = image.PixelFormat.IsBayer() ? PixelFormatConverter.Convert(image, PixelFormat.BGR8) : null;
            using var source = new OpenCvImageLease(bayer?.Image ?? image);
            if (image.PixelFormat == PixelFormat.Mono8) Cv2.CvtColor(source.Mat, _canvas, ColorConversionCodes.GRAY2BGR);
            else if (image.PixelFormat == PixelFormat.RGB8) Cv2.CvtColor(source.Mat, _canvas, ColorConversionCodes.RGB2BGR);
            else source.Mat.CopyTo(_canvas);
            ct.ThrowIfCancellationRequested();
            return _canvas;
        }
    }

    public ImageFrame Finish()
    {
        ct.ThrowIfCancellationRequested();
        return _builder?.Build(image.FrameId, image.Timestamp) ?? image.Share();
    }

    public void Dispose()
    {
        _canvas?.Dispose();
        _builder?.Dispose();
    }

    private void CheckSpace(string space)
    {
        if (string.IsNullOrWhiteSpace(space) || space != image.CoordinateSpace.Id)
            throw new ArgumentException("标注数据与图像必须使用同一坐标系。");
    }

    private Point Local(Point2D point)
    {
        var x = point.X - image.CoordinateSpace.OriginX;
        var y = point.Y - image.CoordinateSpace.OriginY;
        if (!(Math.Abs(x) <= 1e9 && Math.Abs(y) <= 1e9))
            throw new ArgumentException("标注坐标无效或超出绘图范围。");
        return new((int)Math.Round(x), (int)Math.Round(y));
    }

    private string Number(double value, string unit)
    {
        if (!double.IsFinite(value)) throw new ArgumentException("标注数值必须是有限数。");
        if (unit is null || unit.Length > 16 || unit.Any(char.IsControl)) throw new ArgumentException("无效的测量标注。");
        return (value.ToString($"F{settings.Decimals}", CultureInfo.InvariantCulture) + " " + unit).Trim();
    }

    public void Mark(Point2D point)
    {
        ct.ThrowIfCancellationRequested();
        var position = Local(point);
        Cv2.DrawMarker(Canvas, position, _ink, MarkerTypes.Cross, 5 + 4 * settings.Thickness,
            settings.Thickness, LineTypes.AntiAlias);
    }

    public void Points(EdgePointSet points)
    {
        CheckSpace(points.CoordinateSpaceId);
        if (points.Points is not { Count: <= 200000 }) throw new ArgumentException("单层标注最多支持 200000 个点。");
        if (settings.ShowDimensions && points.Points.Count == 2)
        {
            var distance = DistanceMeasureProcessor.Process(new() { CoordinateSpaceId = points.CoordinateSpaceId },
                points.Points[0], points.Points[1], cancellationToken: ct);
            if (!distance.Valid) throw new ArgumentException(distance.ErrorReason);
            Measurement(distance);
        }
        foreach (var point in points.Points) Mark(point);
    }

    public void Rectangle(RotatedRectRoi roi)
    {
        roi.Validate();
        CheckSpace(roi.CoordinateSpaceId);
        var vertices = roi.Corners().Select(Local).ToArray();
        Cv2.Polylines(Canvas, [vertices], true, _ink, settings.Thickness, LineTypes.AntiAlias);
    }

    public void InfiniteLine(LineGeometry line)
    {
        CheckSpace(line.CoordinateSpaceId);
        _ = Local(line.Origin);
        var norm = double.Hypot(line.Direction.X, line.Direction.Y);
        if (norm < 1e-12 || !double.IsFinite(norm)) throw new ArgumentException("标注直线方向无效。");
        // Project the viewport center onto the line, so even a distant origin covers the visible segment.
        var dx = line.Direction.X / norm;
        var dy = line.Direction.Y / norm;
        double x = image.CoordinateSpace.OriginX + (image.Width - 1) / 2d;
        double y = image.CoordinateSpace.OriginY + (image.Height - 1) / 2d;
        var normal = (line.Origin.Y - y) * dx - (line.Origin.X - x) * dy;
        var extent = double.Hypot(image.Width, image.Height);
        if (Math.Abs(normal) > extent) return;
        Point End(double t) => Local(new(x - normal * dy + t * dx, y + normal * dx + t * dy));
        Cv2.Line(Canvas, End(-extent), End(extent), _ink, settings.Thickness, LineTypes.AntiAlias);
    }

    public void Circle(CircleGeometry circle)
    {
        CheckSpace(circle.CoordinateSpaceId);
        if (!(circle.Radius > 0 && circle.Radius <= 1_000_000))
            throw new ArgumentException("标注圆半径须大于 0 且不超过 1000000 像素。");
        var center = Local(circle.Center);
        var radius = Math.Max(1, (int)Math.Round(circle.Radius));
        Cv2.Circle(Canvas, center, radius, _ink, settings.Thickness, LineTypes.AntiAlias);
        Mark(circle.Center);
        if (settings.ShowDimensions)
            Dimension(new(center.X - radius, center.Y), new(center.X + radius, center.Y),
                "D " + Number(circle.Radius * 2, "px"));
    }

    private void Dimension(Point a, Point b, string label)
    {
        var distance = double.Hypot((double)b.X - a.X, (double)b.Y - a.Y);
        if (distance > 0)
        {
            var tip = Math.Min(.3, (4d + 2 * settings.Thickness) / distance);
            Cv2.ArrowedLine(Canvas, a, b, _ink, settings.Thickness, LineTypes.AntiAlias, 0, tip);
            Cv2.ArrowedLine(Canvas, b, a, _ink, settings.Thickness, LineTypes.AntiAlias, 0, tip);
        }
        Label(label, new((a.X + b.X) / 2, (a.Y + b.Y) / 2));
    }

    public void Measurement(MeasurementResult result)
    {
        CheckSpace(result.CoordinateSpaceId);
        var hasAngle = result.Kind is "AngleMeasure" or "LineIntersection" && result.Values.ContainsKey("Angle");
        int remaining = 200000;
        foreach (var overlay in result.Overlays)
        {
            ct.ThrowIfCancellationRequested();
            CheckSpace(overlay.CoordinateSpaceId);
            if ((remaining -= overlay.Points.Count) < 0) throw new ArgumentException("单层标注最多支持 200000 个点。");
            var points = overlay.Points;
            switch (overlay.Kind)
            {
                case MeasurementOverlayKind.Points:
                    foreach (var point in points) Mark(point);
                    break;
                case MeasurementOverlayKind.Line when points.Count == 2:
                    var a = Local(points[0]);
                    var b = Local(points[1]);
                    if (settings.ShowDimensions && result.Values.TryGetValue("Distance", out double distance))
                        Dimension(a, b, Number(distance, result.Unit));
                    else Cv2.Line(Canvas, a, b, _ink, settings.Thickness, LineTypes.AntiAlias);
                    break;
                case MeasurementOverlayKind.Circle when points.Count == 1:
                    Circle(new(points[0], overlay.Radius, overlay.CoordinateSpaceId));
                    break;
                case MeasurementOverlayKind.Label when points.Count == 1:
                    Label(overlay.Label, Local(points[0]));
                    break;
                default:
                    throw new ArgumentException("无效的测量标注。");
            }
            if (hasAngle && settings.ShowDimensions && points.Count > 0)
            {
                Label(Number(result.Values["Angle"], "°"), Local(points[0]));
                hasAngle = false;
            }
        }
    }

    private void Label(string label, Point anchor)
    {
        if ((uint)anchor.X >= image.Width || (uint)anchor.Y >= image.Height) return;
        var gap = 4 + settings.Thickness * 2;
        int y = anchor.Y >= settings.FontSize * 2 + gap ? anchor.Y - settings.FontSize * 2 - gap : anchor.Y + gap;
        GeometryOverlayText.Draw(Canvas, label, anchor.X, y, true, settings.FontSize, _ink);
    }

    public void Caption(string text) =>
        GeometryOverlayText.Draw(Canvas, text, settings.TextX, settings.TextY, false, settings.FontSize, _ink);
}

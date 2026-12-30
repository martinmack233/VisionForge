using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using OpenCvSharp;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Data;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

public sealed record FitCsvContourOptions
{
    [DisplayName("最少连续线段数"), Range(2, 4095)]
    public int MinimumSegments { get; init; } = 2;
}

[SubflowSafe]
public sealed class FitCsvContourNode : NodeBase<FitCsvContourOptions>
{
    public override NodeDescriptor Descriptor => Describe("FitCsvContour",
        [new("Csv", typeof(FileReadResult)), new("Image", typeof(ImageFrame), false)],
        [new("Collection", typeof(VisionCollection)), new("InputPointCount", typeof(int)),
         new("FitRmsPx", typeof(double)), new("ChordDeviationPx", typeof(double))]);

    protected override IReadOnlyList<string> Validate(FitCsvContourOptions parameters) =>
        parameters.MinimumSegments is < 2 or > 4095 ? ["最少连续线段数必须在 2 到 4095 之间。"] : [];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
    {
        var table = context.Input<FileReadResult>("Csv").Table
            ?? throw new ArgumentException("请连接带表头的 CSV 文件读取结果。");
        var image = context.TryInput<ImageFrame>("Image", out var frame) ? frame : null;
        if (image is not null && image.CoordinateSpace.Id != "image")
            throw new ArgumentException("CSV 使用原图像素坐标，请连接原图。");
        var points = ReadChain(table, context.Parameters<FitCsvContourOptions>().MinimumSegments, ct);
        if (image is not null && points.Any(point =>
            point.X < image.CoordinateSpace.OriginX || point.Y < image.CoordinateSpace.OriginY ||
            point.X > image.CoordinateSpace.OriginX + image.Width - 1 ||
            point.Y > image.CoordinateSpace.OriginY + image.Height - 1))
            throw new ArgumentException("CSV 坐标超出原图范围，请核对图像与 CSV 的对应关系。");

        var (fitted, rms, deviation) = FitArc(points, ct);
        var origin = new ItemOrigin(context.RunId, context.Spec.NodeId, 0, image?.FrameId,
            "image", $"{context.RunId:N}/{context.Spec.NodeId}/0");
        var contour = new ContourItem(origin, fitted, Closed: true);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
        {
            ["Collection"] = new VisionCollection(VisionItemKind.Contour, [contour]),
            ["InputPointCount"] = points.Length,
            ["FitRmsPx"] = rms,
            ["ChordDeviationPx"] = deviation
        }));
    }

    private static Point2D[] ReadChain(TabularData table, int minimumSegments, CancellationToken ct)
    {
        if (table.Rows.Count < minimumSegments || table.Rows.Count > 4095)
            throw new ArgumentException($"拟合需要 {minimumSegments} 到 4095 个连续线段。");
        var headers = table.Headers.Select(header => header.Trim()).ToArray();
        var columns = new[] { "segment", "x1_px", "y1_px", "x2_px", "y2_px" }.Select(name =>
        {
            var matches = Enumerable.Range(0, headers.Length)
                .Where(index => string.Equals(headers[index], name, StringComparison.OrdinalIgnoreCase)).ToArray();
            return matches.Length == 1 ? matches[0] : throw new FormatException($"CSV 需要且只允许一个 {name} 列。");
        }).ToArray();

        var points = new Point2D[table.Rows.Count + 1];
        for (var row = 0; row < table.Rows.Count; row++)
        {
            ct.ThrowIfCancellationRequested();
            if (!int.TryParse(table.Cell(row, columns[0]), NumberStyles.Integer, CultureInfo.InvariantCulture, out var order) || order != row + 1)
                throw new FormatException($"CSV 第 {row + 1} 个线段的编号不连续。");
            var start = new Point2D(Coordinate(row, columns[1]), Coordinate(row, columns[2]));
            var end = new Point2D(Coordinate(row, columns[3]), Coordinate(row, columns[4]));
            if (row == 0) points[0] = start;
            else if (Math.Abs(start.X - points[row].X) > 1e-6 || Math.Abs(start.Y - points[row].Y) > 1e-6)
                throw new FormatException($"CSV 第 {row + 1} 个线段的起点与上一段终点不一致。");
            points[row + 1] = end;
        }
        return points;

        double Coordinate(int row, int column)
        {
            if (!double.TryParse(table.Cell(row, column), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || !double.IsFinite(value) || Math.Abs(value) > int.MaxValue)
                throw new FormatException($"CSV 第 {row + 1} 个线段含有无效的像素坐标。");
            return value;
        }
    }

    private static (Point2D[] Fitted, double Rms, double Deviation) FitArc(Point2D[] points, CancellationToken ct)
    {
        var first = points[0];
        var last = points[^1];
        var dx = last.X - first.X;
        var dy = last.Y - first.Y;
        var span = Math.Sqrt(dx * dx + dy * dy);
        if (span <= 1e-6) throw new ArgumentException("首尾点距离太小，无法拟合局部弧。");
        var ux = dx / span;
        var uy = dy / span;
        var along = new double[points.Length];
        var normal = new double[points.Length];
        using var design = new Mat(points.Length, 3, MatType.CV_64FC1);
        using var observations = new Mat(points.Length, 1, MatType.CV_64FC1);
        using var coefficients = new Mat();
        for (var index = 0; index < points.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var x = points[index].X - first.X;
            var y = points[index].Y - first.Y;
            along[index] = (x * ux + y * uy) * 2 / span - 1;
            normal[index] = -x * uy + y * ux;
            if (index > 0 && along[index] <= along[index - 1] + 1e-10)
                throw new ArgumentException("点沿首尾方向必须按顺序前进，当前数据不适合局部弧拟合。");
            design.Set(index, 0, 1d);
            design.Set(index, 1, along[index]);
            design.Set(index, 2, along[index] * along[index]);
            observations.Set(index, 0, normal[index]);
        }
        if (!Cv2.Solve(design, observations, coefficients, DecompTypes.SVD))
            throw new InvalidOperationException("局部二次弧拟合失败。");

        var intercept = coefficients.At<double>(0, 0);
        var slope = coefficients.At<double>(1, 0);
        var curvature = coefficients.At<double>(2, 0);
        var deviation = Math.Abs(curvature);
        if (!double.IsFinite(deviation) || deviation <= 1e-6)
            throw new ArgumentException("拟合点近似共线，首尾闭合无法形成有面积的轮廓。");

        var fitted = new Point2D[points.Length];
        var sumSquared = 0d;
        for (var index = 0; index < points.Length; index++)
        {
            var t = along[index];
            var u = (t + 1) * span / 2;
            var v = intercept + slope * t + curvature * t * t;
            var residual = v - normal[index];
            sumSquared += residual * residual;
            fitted[index] = new(first.X + u * ux - v * uy, first.Y + u * uy + v * ux);
        }
        return (fitted, Math.Sqrt(sumSquared / fitted.Length), deviation);
    }
}

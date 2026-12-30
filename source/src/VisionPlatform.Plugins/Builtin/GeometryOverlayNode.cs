using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

public sealed record GeometryOverlayOptions
{
    [DisplayName("标注颜色（#RRGGBB）")] public string Color { get; init; } = "#00DF80";
    [DisplayName("线宽（像素）"), Range(1, 16)] public int Thickness { get; init; } = 2;
    [DisplayName("显示尺寸")] public bool ShowDimensions { get; init; } = true;
    [DisplayName("小数位数"), Range(0, 6)] public int Decimals { get; init; } = 2;
    [DisplayName("标注文字")] public string Text { get; init; } = "";
    [DisplayName("数值单位")] public string Unit { get; init; } = "";
    [DisplayName("文字起点 X"), Range(0, 65535)] public int TextX { get; init; } = 8;
    [DisplayName("文字起点 Y"), Range(0, 65535)] public int TextY { get; init; } = 8;
    [DisplayName("字号（像素）"), Range(8, 128)] public int FontSize { get; init; } = 18;
}

/// <summary>Burn a single layer into a new BGR frame. A disabled or empty layer shares the immutable input.</summary>
[SubflowSafe]
public sealed class GeometryOverlayNode : NodeBase<GeometryOverlayOptions>
{
    public override NodeDescriptor Descriptor => Describe("GeometryOverlay",
        [new("Image", typeof(ImageFrame)), new("Points", typeof(EdgePointSet), false),
         new("Point", typeof(Point2D), false), new("Line", typeof(LineGeometry), false),
         new("Circle", typeof(CircleGeometry), false), new("ROI", typeof(RotatedRectRoi), false),
         new("LineFit", typeof(LineFitOutput), false), new("CircleFit", typeof(CircleFitOutput), false),
         new("Measurement", typeof(MeasurementResult), false), new("Text", typeof(string), false),
         new("Value", typeof(object), false) { Constraint = PortValueConstraint.Numeric }, new("Valid", typeof(bool), false)],
        [new("Image", typeof(ImageFrame))]);

    protected override IReadOnlyList<string> Validate(GeometryOverlayOptions p)
    {
        if (p.Color is not { Length: 7 } || p.Color[0] != '#' ||
            !int.TryParse(p.Color.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
            return ["Colors must use #RRGGBB."];
        if (p.Thickness is < 1 or > 16 || p.FontSize is < 8 or > 128 || p.Decimals is < 0 or > 6 ||
            p.TextX is < 0 or > 65535 || p.TextY is < 0 or > 65535)
            return ["标注线宽、字号、小数位数或文字位置超出范围。"];
        if (!SingleLine(p.Text, 256) || !SingleLine(p.Unit, 16))
            return ["标注文字限单行 256 个字符，单位限 16 个字符。"];
        return [];
    }

    private static bool SingleLine(string? text, int limit) =>
        text != null && text.Length <= limit && !text.Any(char.IsControl);

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = context.Parameters<GeometryOverlayOptions>();
        if (Validate(p) is [var error, ..]) throw new ArgumentException(error);
        var image = context.Input<ImageFrame>("Image");
        using var layer = new GeometryOverlayCanvas(image, p, ct);
        if (!context.TryInput<bool>("Valid", out var valid) || valid)
        {
            if (context.TryInput<RotatedRectRoi>("ROI", out var roi)) layer.Rectangle(roi);
            if (context.TryInput<LineGeometry>("Line", out var line)) layer.InfiniteLine(line);
            if (context.TryInput<CircleGeometry>("Circle", out var circle)) layer.Circle(circle);
            if (context.TryInput<LineFitOutput>("LineFit", out var lineFit) && lineFit.Result.Valid)
            {
                if (lineFit.Line is null || lineFit.Line.CoordinateSpaceId != lineFit.Result.CoordinateSpaceId)
                    throw new ArgumentException("有效拟合结果缺少匹配的几何数据。");
                if (lineFit.Result.Overlays.Count > 0) layer.Measurement(lineFit.Result);
                else layer.InfiniteLine(lineFit.Line);
            }
            if (context.TryInput<CircleFitOutput>("CircleFit", out var circleFit) && circleFit.Result.Valid)
            {
                if (circleFit.Circle is null || circleFit.Circle.CoordinateSpaceId != circleFit.Result.CoordinateSpaceId)
                    throw new ArgumentException("有效拟合结果缺少匹配的几何数据。");
                layer.Circle(circleFit.Circle);
            }
            if (context.TryInput<MeasurementResult>("Measurement", out var measurement) && measurement.Valid)
                layer.Measurement(measurement);
            if (context.TryInput<EdgePointSet>("Points", out var points)) layer.Points(points);
            if (context.TryInput<Point2D>("Point", out var point)) layer.Mark(point);

            var text = context.TryInput<string>("Text", out var connected) ? connected : p.Text;
            if (!SingleLine(text, 256)) throw new ArgumentException("标注文字限单行 256 个字符，单位限 16 个字符。");
            if (context.Inputs.TryGetValue("Value", out var value))
            {
                if (!NodePorts.IsNumeric(value.GetType()) || !double.IsFinite(Convert.ToDouble(value, CultureInfo.InvariantCulture)))
                    throw new ArgumentException("标注数值必须是有限数。");
                var number = ((IFormattable)value).ToString($"F{p.Decimals}", CultureInfo.InvariantCulture);
                text = $"{text} {number} {p.Unit}".Trim();
            }
            if (!string.IsNullOrWhiteSpace(text)) layer.Caption(text);
        }
        var output = layer.Finish();
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { ["Image"] = output }, [output]));
    }
}

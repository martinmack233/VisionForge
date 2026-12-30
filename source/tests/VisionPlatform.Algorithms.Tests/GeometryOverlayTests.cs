using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class GeometryOverlayTests
{
    private static readonly ImageCoordinateSpace Space = new("source", 100, 200);
    private static readonly GeometryOverlayOptions Style = new() { Color = "#FF0000", ShowDimensions = false };
    private static ImageFrame Blank()
    {
        using var builder = new ImageFrameBuilder(320, 180, PixelFormat.Mono8, 328, Space);
        return builder.Build();
    }
    private static NodeSpecification Spec(GeometryOverlayOptions options) =>
        new("overlay", "GeometryOverlay", "overlay", JsonDefaults.Element(options));

    private static async Task<ImageFrame> Paint(ImageFrame image, GeometryOverlayOptions options,
        Dictionary<string, object> inputs, CancellationToken ct = default)
    {
        inputs["Image"] = image;
        var output = await new GeometryOverlayNode().ExecuteAsync(new(Spec(options), inputs, "."), ct);
        var result = Assert.IsType<ImageFrame>(output.Values["Image"]);
        Assert.Same(result, Assert.Single(output.OwnedResources));
        return result;
    }

    private static byte Red(ImageFrame image, int x, int y)
    {
        using var lease = image.Lease();
        return lease.GetRowSpan(y)[3 * x + 2];
    }

    private static int ActivePixels(ImageFrame image, int y0, int y1)
    {
        using var lease = image.Lease();
        int count = 0;
        for (int y = y0; y < y1; y++)
            for (int x = 0; x < image.Width; x++)
                if (lease.GetRowSpan(y)[x * 3 + 2] > 80 && lease.GetRowSpan(y)[x * 3 + 1] < 100) count++;
        return count;
    }

    [Fact]
    public async Task DrawsAllPrimitivesInOriginalCoordinatesWithoutChangingInput()
    {
        using var image = Blank();
        using var output = await Paint(image, Style, new()
        {
            ["Point"] = new Point2D(110, 210),
            ["Points"] = new EdgePointSet([new(185, 235), new(205, 245)], Space.Id),
            ["Line"] = new LineGeometry(new(10000, 320), new(14, 0), Space.Id),
            ["Circle"] = new CircleGeometry(new(300, 260), 25, Space.Id),
            ["ROI"] = new RotatedRectRoi(355, 345, 40, 20, 0, Space.Id)
        });
        Assert.Equal(PixelFormat.BGR8, output.PixelFormat);
        Assert.Equal(image.FrameId, output.FrameId);
        Assert.Equal(image.Timestamp, output.Timestamp);
        Assert.Equal(Space, output.CoordinateSpace);
        Assert.NotSame(image.BufferHandle, output.BufferHandle);
        foreach (var (x, y) in new[] { (10,10), (85,35), (105,45), (2,120), (317,120), (225,60), (235,145) })
            Assert.True(Red(output, x, y) > 200, $"Expected red pixel at {x}, {y}");
        Assert.Equal(0, Red(output, 95, 40));
        using var lease = image.Lease();
        Assert.Equal(0, lease.GetRowSpan(120)[2]);
    }

    [Theory]
    [InlineData(PixelFormat.RGB8, 12, 56)]
    [InlineData(PixelFormat.BGR8, 56, 12)]
    public async Task PaddedColourFramePreservesUnmarkedPixels(PixelFormat format, int r, int b)
    {
        var pixels = new byte[200 * 40];
        pixels[200] = 12;
        pixels[202] = 56;
        using var image = FrameFactory.CopyFrom(pixels, 64, 40, format, 200);
        using var output = await Paint(image, Style with { Color = "#0055ee" }, new() { ["Point"] = new Point2D(35, 23) });
        using var lease = output.Lease();
        Assert.Equal(b, lease.GetRowSpan(1)[0]);
        Assert.Equal(r, lease.GetRowSpan(1)[2]);
        Assert.True(lease.GetRowSpan(23)[35 * 3] > 210);
        Assert.Equal(0, Red(output, 35, 23));
    }

    [Fact]
    public async Task FitInputsUseMeasuredLineExtentAndCircleInsteadOfInventedGeometry()
    {
        using var image = Blank();
        var fit = LineFitProcessor.Process(new([new(130, 220), new(190, 220)], Space.Id), new());
        var circlePoints = Enumerable.Range(0, 24).Select(i => i * Math.PI / 12)
            .Select(t => new Point2D(280 + 25 * Math.Cos(t), 300 + 25 * Math.Sin(t))).ToArray();
        var circle = CircleFitProcessor.Process(new(circlePoints, Space.Id), new());
        using var result = await new RuntimeExecutor(BuiltinRegistration.CreateRegistry()).ExecuteSingleAsync(
            Spec(Style), new Dictionary<string, object> { ["Image"] = image, ["LineFit"] = fit, ["CircleFit"] = circle });
        Assert.True(result.Success, result.ErrorMessage);
        var marked = result.Nodes["overlay"].Output<ImageFrame>("Image");
        Assert.True(Red(marked, 55, 20) > 200);
        Assert.Equal(0, Red(marked, 115, 20));
        Assert.True(Red(marked, 180, 100) > 200);
        Assert.True(Red(marked, 205, 100) > 200);
    }

    [Fact]
    public async Task EmptyInputsAndFailedMeasurementsReturnASharedUnmarkedFrame()
    {
        using var image = Blank();
        var empty = new EdgePointSet([], Space.Id);
        var line = LineFitProcessor.Process(empty, new());
        using var output = await Paint(image, Style, new()
        {
            ["Points"] = empty, ["LineFit"] = line, ["CircleFit"] = CircleFitProcessor.Process(empty, new()),
            ["Measurement"] = line.Result
        });
        Assert.Same(image.BufferHandle, output.BufferHandle);
        using var gated = await Paint(image, Style with { Text = "不应显示" },
            new() { ["Valid"] = false, ["Value"] = 0, ["Point"] = new Point2D(120, 260) });
        Assert.Same(image.BufferHandle, gated.BufferHandle);
    }

    [Fact]
    public async Task MeasurementDrawsTheDimensionAndKeepsChineseTextAndUnits()
    {
        using var image = Blank();
        var measure = DistanceMeasureProcessor.Process(new() { CoordinateSpaceId = Space.Id },
            new(150, 340), new(370, 340));
        var style = Style with { ShowDimensions = true, Text = "错误的默认值", Unit = "毫米", Decimals = 3 };
        using var output = await Paint(image, style, new() { ["Measurement"] = measure, ["Text"] = "宽度", ["Value"] = 14.125 });
        Assert.True(Red(output, 160, 140) > 200);
        Assert.True(ActivePixels(output, 75, 130) > 100);
        Assert.True(ActivePixels(output, 5, 45) > 100);
        using var literal = await Paint(image, style, new() { ["Text"] = "宽度 14.125 毫米" });
        using var fallback = await Paint(image, style, new() { ["Text"] = "?? 14.125 ??" });
        using var a = output.Lease();
        using var b = literal.Lease();
        using var c = fallback.Lease();
        bool different = false;
        for (int i = 0; i < 50; i++)
        {
            Assert.True(a.GetRowSpan(i).SequenceEqual(b.GetRowSpan(i)));
            different |= !a.GetRowSpan(i).SequenceEqual(c.GetRowSpan(i));
        }
        Assert.True(different);
        using var points = await Paint(image, Style with { ShowDimensions = true },
            new() { ["Points"] = new EdgePointSet([new(150, 340), new(370, 340)], Space.Id) });
        Assert.True(ActivePixels(points, 75, 130) > 100);
    }

    [Fact]
    public async Task RejectsInvalidDataAndHonorsCancellation()
    {
        using var image = Blank();
        var before = image.BufferHandle.ReferenceCount;
        foreach (var input in new Dictionary<string, object>[]
        {
            new() { ["Points"] = new EdgePointSet([new(130, 250)], "other") },
            new() { ["Line"] = new LineGeometry(new(), new(), Space.Id) },
            new() { ["Circle"] = new CircleGeometry(new(), double.PositiveInfinity, Space.Id) },
            new() { ["Point"] = new Point2D(double.NaN, 4) },
            new() { ["Text"] = "a\nb" },
            new() { ["Line"] = new LineGeometry(new(200, 300), new(1, 0), Space.Id), ["Value"] = double.NaN }
        }) await Assert.ThrowsAsync<ArgumentException>(() => Paint(image, Style, input));
        foreach (var options in new[] { Style with { Thickness = 0 }, Style with { Color = "#00ZZ00" },
            Style with { FontSize = 500 }, Style with { Decimals = -1 }, Style with { TextX = -1 } })
            Assert.NotEmpty(new GeometryOverlayNode().ValidateParameters(JsonDefaults.Element(options)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Paint(image, Style, new(), new(true)));
        Assert.Equal(before, image.BufferHandle.ReferenceCount);
    }
}

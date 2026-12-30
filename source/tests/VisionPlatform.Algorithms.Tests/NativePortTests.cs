using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class NativePortTests
{
    private static NodeSpecification Node(string id, string type, object options) =>
        new(id, type, id, JsonDefaults.Element(options));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LineFitPreservesLegacyPortsAndReturnsTheSameMeasurement(bool found)
    {
        var registry = BuiltinRegistration.CreateRegistry();
        var ports = registry.FindDescriptor("LineFit")!.OutputPorts;
        Assert.Equal(["Result", "Line", "Angle", "Error", "PointCount", "Valid", "Fit"], ports.Select(p => p.Name));
        Assert.False(ports.Single(p => p.Name == "Line").Required);
        Assert.True(ports.Single(p => p.Name == "Fit").Required);
        var points = new EdgePointSet(found ? [new(3, 8), new(40, 8)] : [], "camera");
        using var run = await new RuntimeExecutor(registry).ExecuteSingleAsync(Node("fit", "LineFit", new { }),
            new Dictionary<string, object> { ["Points"] = points });
        Assert.True(run.Success, run.ErrorMessage);
        var node = run.Nodes["fit"];
        var fit = node.Output<LineFitOutput>("Fit");
        Assert.Same(fit.Result, node.Output<MeasurementResult>("Result"));
        Assert.Equal(found, fit.Result.Valid);
        Assert.Equal(found, node.Output<bool>("Valid"));
        Assert.Equal(points.Points.Count, node.Output<int>("PointCount"));
        Assert.Equal(found, node.Outputs.ContainsKey("Line"));
        if (found) Assert.Same(fit.Line, node.Output<LineGeometry>("Line"));
        else { Assert.Null(fit.Line); Assert.False(string.IsNullOrEmpty(fit.Result.ErrorReason)); }
    }

    [Fact]
    public async Task IntersectionsUseImageOriginAndDoNotReplaceTheInputOrFitARectangle()
    {
        using var image = FrameFactory.CopyFrom(new byte[100 * 90], 100, 90, PixelFormat.Mono8,
            coordinateSpace: new("crop", 150, 300));
        var corners = new EdgePointSet([new(160, 310), new(230, 316), new(212, 370), new(170, 364)], "crop");
        var executor = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        var inputs = new Dictionary<string, object> { ["Image"] = image, ["Corners"] = corners };
        using var run = await executor.ExecuteSingleAsync(Node("show", "ImageDisplay",
            new { MarkRoiCenter = true, ShowOverlays = false }), inputs);
        Assert.True(run.Success, run.ErrorMessage);
        var marked = run.Nodes["show"].Output<ImageFrame>("Image");
        Assert.Equal(PixelFormat.BGR8, marked.PixelFormat);
        Assert.Equal(image.CoordinateSpace, marked.CoordinateSpace);
        Assert.Equal(image.FrameId, marked.FrameId);
        Assert.Equal(image.Timestamp, marked.Timestamp);
        using var lease = marked.Lease();
        foreach (var (x, y) in new[] { (10,10), (80,16), (62,70), (20,64) })
            Assert.True(lease.GetRowSpan(y)[x * 3 + 1] > 200);
        Assert.True(lease.GetRowSpan(40)[43 * 3 + 2] > 200);
        Assert.Equal(0, lease.GetRowSpan(70)[80 * 3 + 1]);
        using var original = image.Lease();
        Assert.Equal(0, original.GetRowSpan(40)[43]);
    }

    [Fact]
    public async Task EmptyCornersAndUnmarkedFramesStayUnchangedAndLegacyRoiStillWorks()
    {
        using var image = FrameFactory.CopyFrom(new byte[64 * 64], 64, 64, PixelFormat.Mono8);
        var runner = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        var marked = Node("view", "ImageDisplay", new { MarkRoiCenter = true });
        var input = new Dictionary<string, object> { ["Image"] = image, ["Corners"] = new EdgePointSet([]) };
        using var blank = await runner.ExecuteSingleAsync(marked, input);
        Assert.Same(image.BufferHandle, blank.Nodes["view"].Output<ImageFrame>("Image").BufferHandle);
        input["Corners"] = new EdgePointSet([new(1, 1)]);
        using var off = await runner.ExecuteSingleAsync(Node("view", "ImageDisplay", new { }), input);
        Assert.Same(image.BufferHandle, off.Nodes["view"].Output<ImageFrame>("Image").BufferHandle);
        input.Remove("Corners");
        input["ROI"] = new RotatedRectRoi(31, 35, 30, 15, 30);
        using var legacy = await runner.ExecuteSingleAsync(marked, input);
        Assert.Same(input["ROI"], legacy.Nodes["view"].Outputs["ROI"]);
        using var lease = legacy.Nodes["view"].Output<ImageFrame>("Image").Lease();
        Assert.True(lease.GetRowSpan(35)[31 * 3 + 2] > 200);
    }

    [Fact]
    public async Task InvalidOrAmbiguousCornerDataNeverDraws()
    {
        using var image = FrameFactory.CopyFrom(new byte[32 * 32], 32, 32, PixelFormat.Mono8);
        var runner = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        foreach (var corners in new[] { new EdgePointSet([],"foreign"), new EdgePointSet([new(2,2)]),
            new EdgePointSet([new(0, 0),new(double.NaN, 3),new(3, 3),new(0, 3)]), new EdgePointSet([]) })
        {
            var inputs = new Dictionary<string,object> { ["Image"] = image, ["Corners"] = corners };
            if (corners is { CoordinateSpaceId: "image", Points.Count: 0 }) inputs["ROI"] = new RotatedRectRoi(10, 10, 8, 8, 0);
            using var run = await runner.ExecuteSingleAsync(Node("show", "ImageDisplay", new { MarkRoiCenter = true }), inputs);
            Assert.False(run.Success);
            Assert.Empty(run.Nodes["show"].Outputs);
        }
    }

    [Fact]
    public async Task NativeGraphContinuesOnMissingSideWithoutShowingThePreviousRectangle()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "VisionPlatform.sln"))) root = root.Parent;
        var folder = Path.Combine(root!.FullName, "docs", "VF-AI", "rectangle");
        var registry = BuiltinRegistration.CreateRegistry();
        var project = await new ProjectStore(registry).LoadAsync(Path.Combine(folder, "project.json"));
        var execute = new RuntimeExecutor(registry).PrepareImagePlan(project.ToGraph(), "input", folder);
        foreach (var found in new[] { true, false })
        {
            using var image = ImageFile.LoadBounded(Path.Combine(folder, found ? "rectangle.png" : "blank.png"));
            using var run = await execute(image, default);
            Assert.True(run.Success, run.ErrorMessage);
            Assert.All(run.Nodes.Values, n => Assert.Equal(NodeExecutionStatus.Success, n.Status));
            Assert.Equal(found, run.Nodes["box"].Output<bool>("Found"));
            Assert.Equal(found, run.Nodes["box"].Outputs.ContainsKey("ROI"));
            Assert.Equal(found ? 4 : 0, run.Nodes["box"].Output<EdgePointSet>("Corners").Points.Count);
            var display = run.Nodes["view"].Output<ImageFrame>("Image");
            Assert.Equal(found ? PixelFormat.BGR8 : PixelFormat.Mono8, display.PixelFormat);
            if (!found) Assert.Same(image.BufferHandle, display.BufferHandle);
        }
    }
}

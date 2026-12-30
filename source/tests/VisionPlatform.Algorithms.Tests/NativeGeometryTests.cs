using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class NativeGeometryTests
{
    private static readonly LineGeometry Horizontal = new(new(7, 4), new(32, 0));
    private static readonly LineGeometry Vertical = new(new(10, -1), new(0, -2));
    private static readonly LineFitOutput Missing = LineFitProcessor.Process(new([]), new());

    private static NodeSpecification Spec(string id, string type, object? options = null) =>
        new(id, type, id, JsonDefaults.Element(options ?? new { }));

    private static Task<RunResult> Run(string type, Dictionary<string, object> inputs, object? parameters = null) =>
        new RuntimeExecutor(BuiltinRegistration.CreateRegistry()).ExecuteSingleAsync(Spec("test", type, parameters), inputs);

    [Fact]
    public async Task CircleFitsPropagateValidityWithoutSubstitutingConfiguredPoints()
    {
        var fit = CircleFitProcessor.Process(new([new(3, 9), new(3, -1), new(-2, 4), new(8, 4)]),
            new() { MinimumInliers = 3, RejectOutliers = false });
        Assert.True(fit.Result.Valid);
        using var distance = await Run("DistanceMeasure", new() { ["PointA"] = new Point2D(0, 0), ["CircleFitB"] = fit });
        Assert.Equal(5, distance.Nodes["test"].Output<double>("Distance"), 7);
        using var toLine = await Run("DistanceMeasure", new() { ["CircleFitA"] = fit },
            new DistanceMeasureOptions { Mode = DistanceMeasureMode.PointToLine, UseFixedLineA = true });
        Assert.Equal(4, toLine.Nodes["test"].Output<double>("Distance"), 7);
        var missing = CircleFitProcessor.Process(new([]), new());
        using var invalid = await Run("DistanceMeasure", new() { ["CircleFitA"] = fit, ["CircleFitB"] = missing });
        Assert.True(invalid.Success);
        var result = invalid.Nodes["test"].Output<MeasurementResult>("Result");
        Assert.False(result.Valid);
        Assert.Empty(result.Values);
        Assert.Contains("CircleFitB", result.ErrorReason);
        using var mismatch = await Run("DistanceMeasure", new() { ["CircleFitA"] = fit },
            new DistanceMeasureOptions { CoordinateSpaceId = "other", UseFixedPointB = true });
        Assert.False(mismatch.Nodes["test"].Output<bool>("Valid"));
        using var ambiguous = await Run("DistanceMeasure", new() { ["PointA"] = new Point2D(1, 2), ["CircleFitA"] = fit });
        Assert.False(ambiguous.Success);
        using var wrongMode = await Run("DistanceMeasure", new() { ["CircleFitB"] = fit },
            new DistanceMeasureOptions { Mode = DistanceMeasureMode.PointToLine });
        Assert.False(wrongMode.Success);
    }

    [Fact]
    public async Task TwoLinesReturnASingleIntersectionAndAnAngleInDegrees()
    {
        var fit = LineFitProcessor.Process(new([new(10, 5), new(10, 9)]), new());
        using var run = await Run("LineIntersection", new() { ["LineA"] = Horizontal, ["FitB"] = fit });
        Assert.True(run.Success, run.ErrorMessage);
        var node = run.Nodes["test"];
        var result = node.Output<MeasurementResult>("Result");
        Assert.True(result.Valid);
        Assert.Equal("deg", result.Unit);
        Assert.Single(result.Values);
        Assert.Equal(90, result.Values["Angle"], 8);
        Assert.Equal(90, node.Output<double>("Angle"), 8);
        Assert.Equal(10, node.Output<double>("X"), 8);
        Assert.Equal(4, node.Output<double>("Y"), 8);
        Assert.Equal(node.Output<Point2D>("Point"), Assert.Single(node.Output<EdgePointSet>("Points").Points));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(.05, .1, false)]
    [InlineData(.11, .1, true)]
    [InlineData(179.98, .1, false)]
    [InlineData(180, 0, false)]
    public void ParallelToleranceIsAcuteAndRejectsNearCoincidentDirections(double degrees, double tolerance, bool valid)
    {
        double radians = degrees * Math.PI / 180;
        var result = NativeGeometry.Intersect(Horizontal, new(new(0, 0), new(Math.Cos(radians), Math.Sin(radians))),
            new() { ParallelToleranceDegrees = tolerance });
        Assert.Equal(valid, result.Result.Valid);
        Assert.Equal(valid ? 1 : 0, result.Points.Points.Count);
        Assert.Equal(Math.Min(degrees, 180 - degrees), result.Result.Values["Angle"], 8);
        if (!valid) Assert.NotEmpty(result.Result.ErrorReason!);
    }

    [Fact]
    public async Task ParallelInputDoesNotProduceFakeZeroCoordinates()
    {
        using var run = await Run("LineIntersection", new() { ["LineA"] = Horizontal, ["LineB"] = Horizontal });
        Assert.True(run.Success, run.ErrorMessage);
        var n = run.Nodes["test"];
        Assert.False(n.Output<bool>("Valid"));
        Assert.Empty(n.Output<EdgePointSet>("Points").Points);
        Assert.Equal(0d, n.Output<double>("Angle"));
        foreach (var name in new[] { "X", "Y", "Point" }) Assert.False(n.Outputs.ContainsKey(name));
    }

    [Fact]
    public async Task ProjectionUsesSelectedPointAndSignedImageNormal()
    {
        var inputs = new Dictionary<string, object>
        {
            ["Points"] = new EdgePointSet([new(0, 0), new(6, 12)]), ["Line"] = Horizontal
        };
        using var run = await Run("PointLineProjection", inputs, new { Index = 1 });
        Assert.True(run.Success, run.ErrorMessage);
        var n = run.Nodes["test"];
        Assert.Equal(new Point2D(6, 4), n.Output<Point2D>("Point"));
        Assert.Equal(8d, n.Output<double>("Distance"));
        Assert.Equal(8d, n.Output<double>("SignedOffset"));
        var result = n.Output<MeasurementResult>("Result");
        Assert.Equal("px", result.Unit);
        Assert.Equal(new Point2D(6, 12), result.Overlays[0].Points.First());
        Assert.Equal(new Point2D(6, 4), result.Overlays[0].Points.Last());

        using var reversed = await Run("PointLineProjection", new()
        {
            ["Point"] = new Point2D(6, 12), ["Line"] = Horizontal with { Direction = new(-8, 0) }
        });
        Assert.Equal(-8d, reversed.Nodes["test"].Output<double>("SignedOffset"));
        Assert.Equal(8d, reversed.Nodes["test"].Output<double>("Distance"));
    }

    [Fact]
    public void DiagonalProjectionPreservesMillimetres()
    {
        var result = NativeGeometry.Project(new([new(0, 6)], "mm:table"), 0,
            new(new(0, 0), new(30, 40), "mm:table"));
        Assert.True(result.Result.Valid);
        Assert.Equal("mm", result.Result.Unit);
        Assert.Equal(2.88, result.Result.Values["X"], 10);
        Assert.Equal(3.84, result.Result.Values["Y"], 10);
        Assert.Equal(3.6, result.Result.Values["Distance"], 10);
    }

    [Fact]
    public async Task CombineCopiesInputsInSlotOrderAndSelectDoesNotClampTheIndex()
    {
        Point2D[] source = [new(20, 10), new(5, 2)];
        using var run = await Run("PointSetCombine", new()
        {
            ["PointD"] = new Point2D(2, 7), ["PointsB"] = new EdgePointSet(source, "roi"),
            ["PointA"] = new Point2D(3, 4)
        }, new { CoordinateSpaceId = "roi" });
        Assert.True(run.Success, run.ErrorMessage);
        source[1] = new(0, 0);
        var combined = run.Nodes["test"].Output<EdgePointSet>("Points");
        Assert.Equal("roi", combined.CoordinateSpaceId);
        Assert.Equal(new Point2D[] { new(3,4), new(20,10), new(5,2), new(2,7) }, combined.Points);
        Assert.Equal(4, run.Nodes["test"].Output<int>("PointCount"));
        var inputs = new Dictionary<string, object> { ["Points"] = combined };
        using var select = await Run("PointSetSelect", inputs, new { Index = 2 });
        Assert.Equal(new Point2D(5, 2), select.Nodes["test"].Output<Point2D>("Point"));
        using var outside = await Run("PointSetSelect", inputs, new { Index = 4 });
        Assert.True(outside.Success);
        Assert.False(outside.Nodes["test"].Output<bool>("Valid"));
        Assert.False(outside.Nodes["test"].Outputs.ContainsKey("Point"));
        Assert.Empty(outside.Nodes["test"].Output<EdgePointSet>("Points").Points);
    }

    [Fact]
    public async Task MissingFitNeverFallsBackToConfiguredLine()
    {
        foreach (var type in new[] { "DistanceMeasure", "AngleMeasure" })
        {
            object options = type == "DistanceMeasure" ? new DistanceMeasureOptions { Mode = DistanceMeasureMode.ParallelLines, UseFixedLineA = true, UseFixedLineB = true } : new AngleMeasureOptions();
            using var disconnected = await Run(type, new(), options);
            Assert.True(disconnected.Nodes["test"].Output<bool>("Valid"));
            foreach (var key in new[] { "FitA", "FitB" })
            {
                var wired = options is DistanceMeasureOptions d
                    ? d with { UseFixedLineA = key != "FitA", UseFixedLineB = key != "FitB" } : options;
                using var run = await Run(type, new() { [key] = Missing }, wired);
                Assert.True(run.Success, run.ErrorMessage);
                var node = run.Nodes["test"];
                Assert.False(node.Output<bool>("Valid"));
                Assert.Equal(Missing.Result.ErrorReason, node.Output<string>("ErrorReason"));
                Assert.Empty(node.Output<MeasurementResult>("Result").Values);
            }
        }
    }

    [Fact]
    public async Task OldAndNewLineInputsCanBeMixedButNotOnTheSameSlot()
    {
        var fit = LineFitProcessor.Process(new([new(3, 4), new(7, 4)]), new());
        using var angle = await Run("AngleMeasure", new() { ["LineA"] = Vertical, ["FitB"] = fit });
        Assert.Equal(90, angle.Nodes["test"].Output<double>("Angle"), 8);
        using var distance = await Run("DistanceMeasure", new() { ["PointA"] = new Point2D(4, 17), ["FitA"] = fit },
            new { Mode = "PointToLine" });
        Assert.Equal(13, distance.Nodes["test"].Output<double>("Distance"), 8);
        using var ambiguous = await Run("AngleMeasure", new() { ["LineA"] = Vertical, ["FitA"] = fit });
        Assert.False(ambiguous.Success);
        using var wrongMode = await Run("DistanceMeasure", new() { ["FitB"] = fit }, new { Mode = "PointToLine" });
        Assert.False(wrongMode.Success);
        using var points = await Run("PointSetCombine", new() { ["PointA"] = new Point2D(), ["PointsA"] = new EdgePointSet([]) });
        Assert.False(points.Success);
    }

    [Fact]
    public void InvalidGeometryNeverPublishesPartialPoints()
    {
        var valid = new EdgePointSet([new(4, 5)]);
        var invalid = new EdgePointSet([new(double.NaN, 0)]);
        foreach (var output in new[]
        {
            NativeGeometry.Intersect(Horizontal, Vertical with { CoordinateSpaceId = "crop" }, new()),
            NativeGeometry.Intersect(Horizontal, Vertical with { Direction = new(0,0) }, new()),
            NativeGeometry.Project(valid, 0, Vertical with { CoordinateSpaceId = "crop" }),
            NativeGeometry.Project(invalid, 0, Horizontal),
            NativeGeometry.Combine([valid, invalid]),
            NativeGeometry.Combine([valid, new([])]),
            NativeGeometry.Combine([valid, valid with { CoordinateSpaceId = "crop" }]),
            NativeGeometry.Combine([valid, new(new Point2D[100000])])
        })
        {
            Assert.False(output.Result.Valid);
            Assert.NotEmpty(output.Result.ErrorReason!);
            Assert.Empty(output.Points.Points);
        }
        Assert.Throws<ArgumentException>(() => NativeGeometry.Select(valid, -1));
        Assert.Throws<ArgumentException>(() => NativeGeometry.Intersect(Horizontal, Vertical, new() { ParallelToleranceDegrees = double.NaN }));
        Assert.Throws<OperationCanceledException>(() => NativeGeometry.Combine([valid], new(true)));
        Assert.Throws<OperationCanceledException>(() => NativeGeometry.Project(valid, 0, Horizontal, new(true)));
        Assert.Throws<OperationCanceledException>(() => NativeGeometry.Intersect(Horizontal, Vertical, new(), new(true)));
    }

    [Fact]
    public async Task NativeImageGraphPropagatesMissingCornersAcrossEveryGeometryStep()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "VisionPlatform.sln"))) root = root.Parent;
        var folder = Path.Combine(root!.FullName, "docs", "VF-AI", "rectangle");
        var registry = BuiltinRegistration.CreateRegistry();
        var project = await new ProjectStore(registry).LoadAsync(Path.Combine(folder, "project.json"));
        project.Nodes.AddRange([Spec("cross", "LineIntersection"), Spec("corner", "PointSetSelect"),
            Spec("foot", "PointLineProjection"), Spec("pair", "PointSetCombine")]);
        project.Connections.AddRange([
            new("fitTop","Fit","cross","FitA"), new("fitLeft","Fit","cross","FitB"),
            new("box","Corners","corner","Points"), new("corner","Points","foot","Points"),
            new("fitRight","Fit","foot","Fit"), new("cross","Points","pair","PointsA"),
            new("foot","Points","pair","PointsB")]);
        var execute = new RuntimeExecutor(registry).PrepareImagePlan(project.ToGraph(), "input", folder);
        foreach (var found in new[] { true, false, true })
        {
            using var image = ImageFile.LoadBounded(Path.Combine(folder, found ? "rectangle.png" : "blank.png"));
            using var result = await execute(image, default);
            Assert.True(result.Success, result.ErrorMessage);
            foreach (var name in new[] { "cross", "corner", "foot", "pair" })
            {
                var node = result.Nodes[name];
                Assert.Equal(NodeExecutionStatus.Success, node.Status);
                Assert.Equal(found, node.Output<bool>("Valid"));
                Assert.Equal(found ? name == "pair" ? 2 : 1 : 0, node.Output<EdgePointSet>("Points").Points.Count);
            }
            if (found)
            {
                Assert.Equal(90, result.Nodes["cross"].Output<double>("Angle"), 6);
                Assert.Equal(220, result.Nodes["foot"].Output<double>("Distance"), 6);
            }
            else
            {
                Assert.False(result.Nodes["foot"].Outputs.ContainsKey("Distance"));
                Assert.False(result.Nodes["cross"].Outputs.ContainsKey("Angle"));
            }
        }
    }
}

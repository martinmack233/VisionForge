using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class MeasurementDecisionTests
{
    private static NodeSpecification Node(string id, string type, object? options = null) =>
        new(id, type, id, JsonDefaults.Element(options ?? new { }));

    private static MeasurementResult Distance(double value) => new(true, "DistanceMeasure", "sample", "px",
        new Dictionary<string, double> { ["Distance"] = value }, []);

    private static async Task<InspectionDecision> Judge(MultiConditionDecisionOptions options, Dictionary<string, object> inputs)
    {
        using var run = await new RuntimeExecutor(BuiltinRegistration.CreateRegistry())
            .ExecuteSingleAsync(Node("judge", "MultiConditionDecision", options), inputs);
        Assert.True(run.Success, run.ErrorMessage);
        var node = run.Nodes["judge"];
        var decision = node.Output<InspectionDecision>("Decision");
        Assert.Equal(decision.IsOk, node.Output<bool>("IsOk"));
        Assert.Equal(!decision.IsIndeterminate, node.Output<bool>("Valid"));
        Assert.Equal(decision.Reason, node.Output<string>("Reason"));
        if (decision.IsIndeterminate) Assert.False(decision.IsOk);
        return decision;
    }

    [Fact]
    public async Task MeasurementDisplayDoesNotVoteOrHideTheJudgment()
    {
        var project = new ProjectDocument
        {
            Nodes = [Node("judge", "MultiConditionDecision"), Node("display", "ResultDisplay"),
                Node("copy", "ResultDisplay")],
            Connections = [new("display", "IsOk", "copy", "IsOk")]
        };
        var executor = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        var options = new MultiConditionDecisionOptions
        {
            MeasurementA = new() { Key = "Distance", Minimum = 158, Maximum = 162, Unit = "px" }
        };
        foreach (var (measurement, expected) in new (MeasurementResult, bool?)[]
        {
            (Distance(160), true), (Distance(168), false), (Distance(153), false),
            (Distance(0) with { Valid = false, ErrorReason = "No edge" }, null)
        })
        {
            var judgment = await Judge(options, new() { ["MeasurementA"] = measurement });
            using var display = await executor.ExecuteSingleAsync(project.Nodes[1],
                new Dictionary<string, object> { ["Measurement"] = measurement });
            var outputs = new Dictionary<string, IReadOnlyDictionary<string, object>>
            {
                ["judge"] = new Dictionary<string, object> { ["Decision"] = judgment },
                ["display"] = display.Nodes["display"].Outputs,
                ["copy"] = new Dictionary<string, object> { ["Result"] = new InspectionReport { IsOk = false } }
            };
            var verdict = StationValues.Resolve(project, outputs);
            Assert.Equal("judge", Assert.Single(verdict.Sources).Key);
            Assert.Equal(expected, verdict.IsOk);
            outputs.Remove("judge");
            Assert.True(StationValues.Resolve(project, outputs).NotExecuted);
            Assert.False(StationValues.Resolve(project with { Nodes = project.Nodes.Skip(1).ToList() }, outputs).HasDecision);
        }
    }

    [Fact]
    public async Task AllConnectedValidityInputsAreRequiredIncludingMatchAndBothFitGeometries()
    {
        var line = LineFitProcessor.Process(new([new(0, 0), new(10, 5)]), new());
        var circle = CircleFitProcessor.Process(new([new(5, 0), new(0, 5), new(-5, 0), new(0, -5)]),
            new() { MinimumInliers = 3, RejectOutliers = false });
        var match = new TemplateMatchResult(true, .98, 1, 2, 3, 1, null, TimeSpan.Zero);
        var inputs = new Dictionary<string, object>
        {
            ["Measurement"] = Distance(10), ["MatchSuccess"] = true, ["MatchResult"] = match,
            ["LineFit"] = line, ["CircleFit"] = circle, ["Points"] = new EdgePointSet([new(0, 1), new(1, 0)])
        };
        var runner = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        var spec = Node("check", "MeasurementValidity", new MeasurementValidityOptions { MinimumPoints = 2 });
        using var valid = await runner.ExecuteSingleAsync(spec, inputs);
        Assert.True(valid.Nodes["check"].Output<bool>("Valid"));
        Assert.Equal("", valid.Nodes["check"].Output<string>("Reason"));

        var badInputs = new Dictionary<string, object>
        {
            ["Measurement"] = Distance(double.NaN), ["MatchSuccess"] = false,
            ["MatchResult"] = match with { Success = false, FailureReason = "target absent" },
            ["LineFit"] = line with { Line = null }, ["CircleFit"] = circle with { Circle = null },
            ["Points"] = new EdgePointSet([new(1, 2)])
        };
        foreach (var (port, bad) in badInputs)
        {
            using var failed = await runner.ExecuteSingleAsync(spec, new Dictionary<string, object>(inputs) { [port] = bad });
            Assert.True(failed.Success, failed.ErrorMessage);
            Assert.False(failed.Nodes["check"].Output<bool>("Valid"));
            Assert.Contains(port, failed.Nodes["check"].Output<string>("Reason"));
        }
        using var empty = await runner.ExecuteSingleAsync(spec, new Dictionary<string, object>());
        Assert.False(empty.Nodes["check"].Output<bool>("Valid"));
    }

    [Theory]
    [InlineData(false, false, "NG")]
    [InlineData(false, true, "OK")]
    [InlineData(true, false, "OK")]
    public async Task InclusiveBoundsAndBooleanVotesCombineWithoutChangingValidity(bool any, bool third, string verdict)
    {
        var options = new MultiConditionDecisionOptions
        {
            MatchAny = any,
            MeasurementA = new() { Key = "Distance", Minimum = 215, Maximum = 225, Unit = "px" },
            MeasurementB = new() { Key = "Angle", Minimum = 90, Unit = "deg" },
            MeasurementC = new() { Key = "Distance", Maximum = 10 }
        };
        var inputs = new Dictionary<string, object>
        {
            ["MeasurementA"] = Distance(215), ["MeasurementB"] = AngleMeasureProcessor.Process(new()),
            ["MeasurementC"] = Distance(10), ["ConditionA"] = true, ["ConditionB"] = true, ["ConditionC"] = third
        };
        var result = await Judge(options, inputs);
        Assert.Equal(verdict, result.Verdict);
        Assert.Contains("MeasurementA.Distance=215", result.Reason);
        Assert.Contains("MeasurementB.Angle=90", result.Reason);
        Assert.Contains("ConditionC", result.Reason);
        inputs["MeasurementA"] = Distance(225.01);
        Assert.Equal(any ? "OK" : "NG", (await Judge(options, inputs)).Verdict);
    }

    [Fact]
    public async Task TrueOrVoteCannotMaskMissingInvalidMisconfiguredOrWrongUnitMeasurement()
    {
        var options = new MultiConditionDecisionOptions
        {
            MatchAny = true, MeasurementA = new() { Key = "Distance", Maximum = 15, Unit = "px" }
        };
        var inputs = new Dictionary<string, object> { ["ConditionA"] = true };
        Assert.Equal("UNKNOWN", (await Judge(options, inputs)).Verdict);
        foreach (var invalid in new[]
        {
            Distance(0) with { Valid = false, ErrorReason = "no edge" }, Distance(5) with { Unit = "mm" },
            Distance(double.PositiveInfinity), AngleMeasureProcessor.Process(new()) with { Unit = "px" }
        })
        {
            inputs["MeasurementA"] = invalid;
            var result = await Judge(options, inputs);
            Assert.Equal("UNKNOWN", result.Verdict);
            Assert.Contains("MeasurementA", result.Reason);
        }
        inputs["MeasurementA"] = Distance(10);
        Assert.Equal("UNKNOWN", (await Judge(options with { MeasurementA = null }, inputs)).Verdict);
        inputs["Valid"] = false;
        Assert.Equal("UNKNOWN", (await Judge(options, inputs)).Verdict);
        Assert.Equal("UNKNOWN", (await Judge(new(), new() { ["Valid"] = true })).Verdict);
        Assert.Equal("UNKNOWN", (await Judge(new(), new())).Verdict);
    }

    [Fact]
    public async Task BlankFrameReachesReportWithUnknownDecisionRatherThanSkippingOrPassing()
    {
        var registry = BuiltinRegistration.CreateRegistry();
        var graph = new NodeGraph(
            [Node("image", "GenerateImage"), Node("sample", "Caliper"),
             Node("line", "LineFit"), Node("circle", "CircleFit"),
             Node("guard", "MeasurementValidity"), Node("good", "DistanceMeasure", new { UseFixedPointA = true, UseFixedPointB = true }),
             Node("judge", "MultiConditionDecision", new { MatchAny = true }), Node("report", "ResultDisplay")],
            [new("image", "Image", "sample", "Image"), new("sample", "Points", "line", "Points"),
             new("sample", "Points", "circle", "Points"), new("line", "Fit", "guard", "LineFit"),
             new("circle", "Fit", "guard", "CircleFit"), new("guard", "Valid", "judge", "Valid"),
             new("good", "Valid", "judge", "ConditionA"), new("judge", "Decision", "report", "Decision")]);
        Assert.Empty(new GraphValidator(registry).Validate(graph));
        using var run = await new RuntimeExecutor(registry).ExecuteAsync(graph);
        Assert.True(run.Success, run.ErrorMessage);
        Assert.All(run.Nodes.Values, node => Assert.Equal(NodeExecutionStatus.Success, node.Status));
        Assert.True(run.Nodes["good"].Output<bool>("Valid"));
        Assert.False(run.Nodes["guard"].Output<bool>("Valid"));
        Assert.Contains("LineFit", run.Nodes["guard"].Output<string>("Reason"));
        Assert.Contains("CircleFit", run.Nodes["guard"].Output<string>("Reason"));
        Assert.Equal("UNKNOWN", run.Nodes["judge"].Output<InspectionDecision>("Decision").Verdict);
        Assert.Equal("UNKNOWN", run.Nodes["report"].Output<InspectionReport>("Result").Verdict);
        Assert.False(run.Nodes["report"].Output<bool>("IsOk"));
    }

    [Fact]
    public async Task InvalidRangesAreRejectedAndCancelledCallsDoNotProduceJudgments()
    {
        var node = new MultiConditionDecisionNode();
        foreach (var rule in new[] { new MeasurementTolerance { Key = "Distance" }, new() { Maximum = 5 },
            new() { Key = "Angle", Minimum = 10, Maximum = 2 } })
            Assert.NotEmpty(node.ValidateParameters(JsonDefaults.Element(new { MeasurementA = rule })));
        var check = new MeasurementValidityNode();
        Assert.NotEmpty(check.ValidateParameters(JsonDefaults.Element(new { MinimumPoints = 0 })));
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.ExecuteAsync(
            new(Node("d", "MultiConditionDecision"), new Dictionary<string, object>(), "."), cancelled).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.ExecuteAsync(
            new(Node("v", "MeasurementValidity"), new Dictionary<string, object>(), "."), cancelled).AsTask());
    }
}

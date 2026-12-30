using System.Text.Json;
using VisionForge.SDK;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class StationResolutionTests
{
    private static NodeSpecification Camera(string id) => new(id, "ImageInput", id,
        JsonDefaults.Element(new ImageInputParameters { Path = id + ".png", PixelFormat = PixelFormat.Mono8, MaximumPixels = 2000 }));

    private static NodeSpecification Judge(string id) => new(id, "ResultDecision", id, JsonDefaults.Element(new ResultDecisionParameters()));

    private static IReadOnlyDictionary<string, object> Verdict(bool value) =>
        new Dictionary<string, object> { ["Decision"] = new InspectionDecision(value, "") };

    [Fact]
    public void SelectedDecisionWinsRegardlessOfOrderButCannotFallBackToAnotherBranch()
    {
        var project = new ProjectDocument
        {
            Nodes = [Camera("camera"), Judge("left"), Judge("right")],
            Connections = [new("camera", "Width", "left", "BlobCount"), new("camera", "Height", "right", "BlobCount")]
        };
        var results = new Dictionary<string, IReadOnlyDictionary<string, object>> { ["left"] = Verdict(true), ["right"] = Verdict(false) };
        var left = new StationOptions { InputId = "camera", DecisionId = "left" };
        var right = left with { DecisionId = "right" };
        for (int i = 0; i < 2; i++)
        {
            project.Nodes.Reverse();
            Assert.True(StationValues.Resolve(project, results, left).IsOk);
            Assert.False(StationValues.Resolve(project, results, right).IsOk);
            Assert.Null(StationValues.Resolve(project, results).IsOk);
            Assert.True(StationValues.Resolve(project, results).Conflict);
        }
        Assert.False(StationValues.Resolve(project, results, left with { DecisionId = null }).HasDecision);
        foreach (var stale in new[] { left with { DecisionId = "missing" }, left with { InputId = "missing" } })
        {
            var unavailable = StationValues.Resolve(project, results, stale);
            Assert.Null(unavailable.IsOk);
            Assert.True(unavailable.NotExecuted);
        }

        results["right"] = new Dictionary<string, object>();
        Assert.True(StationValues.Resolve(project, results).IsOk);
        Assert.True(StationValues.Resolve(project, results, right).NotExecuted);
        results.Remove("left");
        Assert.True(StationValues.Resolve(project, results).NotExecuted);
        project.Nodes[1] = project.Nodes[1] with { IsEnabled = false };
        results["left"] = Verdict(true);
        Assert.True(StationValues.Resolve(project, results, left).NotExecuted);
    }

    [Fact]
    public void FileOverrideLeavesOtherInputsAndDecodeSettingsUntouched()
    {
        var project = new ProjectDocument
        {
            Nodes = [Camera("camera"), Camera("reference"), Camera("disabled") with { IsEnabled = false }, Camera("wired")],
            Connections = [new("camera", "Image", "wired", "Image")]
        };
        var ambiguity = Assert.Throws<ArgumentException>(() => ImageInputParameters.ReplaceFile(project, "next.png", null, false));
        Assert.Contains("camera", ambiguity.Message);
        Assert.Contains("reference", ambiguity.Message);
        foreach (var id in new[] { "missing", "disabled", "wired" })
            Assert.Throws<ArgumentException>(() => ImageInputParameters.ReplaceFile(project, "next.png", id, false));
        Assert.Throws<ArgumentException>(() => ImageInputParameters.ReplaceFile(project, "next.png", "camera", true));
        var one = ImageInputParameters.ReplaceFile(project, "next.png", "camera", false);
        var all = ImageInputParameters.ReplaceFile(project, "next.png", null, true);
        var expected = Path.GetFullPath("next.png");
        for (int i = 0; i < project.Nodes.Count; i++)
        {
            var original = project.Nodes[i].Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)!;
            Assert.Equal(i == 0 ? original with { Path = expected } : original,
                one.Nodes[i].Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options));
            Assert.Equal(i < 2 ? original with { Path = expected } : original,
                all.Nodes[i].Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options));
        }
    }

    [Fact]
    public async Task SuppliedBgrUsesTheSameConversionAsFileWhilePreservingFrameIdentity()
    {
        using var frame = FrameFactory.CopyFrom([255, 0, 0, 0, 0, 255, 99, 99], 2, 1, PixelFormat.BGR8, 8, new("camera", 4, 7));
        var runner = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        using var run = await runner.ExecuteSingleAsync(Camera("camera"), new Dictionary<string, object> { ["Image"] = frame });
        Assert.True(run.Success, run.ErrorMessage);
        var image = run.Nodes["camera"].Output<ImageFrame>("Image");
        Assert.Equal(PixelFormat.Mono8, image.PixelFormat);
        Assert.Equal(frame.FrameId, image.FrameId);
        Assert.Equal(frame.Timestamp, image.Timestamp);
        Assert.Equal(frame.CoordinateSpace, image.CoordinateSpace);
        using var pixels = image.Lease();
        Assert.Equal(new byte[] { 29, 76 }, pixels.GetRowSpan(0).ToArray());

        using var bayer = FrameFactory.CopyFrom(new byte[16], 4, 4, PixelFormat.BayerRG8);
        using var unsupported = await runner.ExecuteSingleAsync(Camera("camera"), new Dictionary<string, object> { ["Image"] = bayer });
        Assert.False(unsupported.Success);
        Assert.Contains("BayerRG8", unsupported.ErrorMessage);
        Assert.Contains("Mono8", unsupported.ErrorMessage);
    }
}

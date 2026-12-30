using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using Xunit;

namespace VisionPlatform.Hosting.Tests;

public sealed class MemoryFrameTests
{
    [Fact]
    public void MissingFitsAreReportedAsMeasurementsAcrossTheHostBoundary()
    {
        var empty = new EdgePointSet([]);
        foreach (var fit in new object[] { LineFitProcessor.Process(empty, new()), CircleFitProcessor.Process(empty, new()) })
        {
            var snapshot = HostResultProjector.ProjectValue(fit);
            var result = snapshot.Value.GetProperty("Result");
            Assert.False(result.GetProperty("Valid").GetBoolean());
            Assert.False(string.IsNullOrEmpty(result.GetProperty("ErrorReason").GetString()));
            Assert.False(snapshot.Truncated);
        }
    }

    private static NodeSpecification Input(string id) =>
        new(id, "ImageInput", id, JsonDefaults.Element(new ImageInputParameters()));

    [Fact]
    public async Task FrameIsScopedToOneRunAndSurvivesSdkBufferReuse()
    {
        var graph = new NodeGraph([Input("input"), Input("next")], [new("input", "Image", "next", "Image")]);
        await using var session = new RuntimeExecutionSession();
        var runtime = new RuntimeExecutor(BuiltinRegistration.CreateRegistry(), null, session);
        byte[] sdk = [11, 12, 13, 255, 21, 22, 23, 255];
        using var frame = FrameFactory.CopyFrom(sdk, 3, 2, PixelFormat.Mono8, 4);
        Array.Clear(sdk);
        using (var result = await runtime.ExecuteWithImageAsync(graph, "input", frame))
        {
            Assert.True(result.Success, result.ErrorMessage);
            var node = result.Nodes["input"];
            Assert.False(node.Outputs.ContainsKey("SourcePath"));
            Assert.Equal("Port", node.Output<ImageSourceInfo>("Source").Kind);
            var output = result.Nodes["next"].Output<ImageFrame>("Image");
            Assert.Same(frame.BufferHandle, output.BufferHandle);
            Assert.Equal(frame.FrameId, output.FrameId);
            Assert.Equal((3, 2, 4), (output.Width, output.Height, output.Stride));
            using var pixels = output.Lease();
            Assert.Equal(new byte[] { 21, 22, 23 }, pixels.GetRowSpan(1).ToArray());
        }
        Assert.Equal(1, frame.BufferHandle.ReferenceCount);
        using var empty = await runtime.ExecuteAsync(graph);
        Assert.False(empty.Success);
        using var other = FrameFactory.CopyFrom([8, 9], 1, 2, PixelFormat.Mono8);
        using var second = await runtime.ExecuteWithImageAsync(graph, "input", other);
        Assert.True(second.Success, second.ErrorMessage);
        Assert.Equal(1, second.Nodes["input"].Output<int>("Width"));
        Assert.Equal(other.FrameId, second.Nodes["next"].Output<ImageFrame>("Image").FrameId);
    }

    [Fact]
    public async Task RejectsAmbiguousOrDisabledInputsAndReleasesOnCancellation()
    {
        var runtime = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        using var frame = FrameFactory.CopyFrom([1], 1, 1, PixelFormat.Mono8);
        var graph = new NodeGraph([Input("input"), Input("next"), Input("off") with { IsEnabled = false }],
            [new("input", "Image", "next", "Image")]);
        foreach (var id in new[] { "next", "missing", "off" })
            await Assert.ThrowsAsync<ArgumentException>(() => runtime.ExecuteWithImageAsync(graph, id, frame));
        using var cancelled = await runtime.ExecuteWithImageAsync(graph, "input", frame, cancellationToken: new(true));
        Assert.Equal(NodeExecutionStatus.Cancelled, cancelled.Status);
        Assert.Equal(1, frame.BufferHandle.ReferenceCount);
    }
}

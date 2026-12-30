using System.IO;
using System.Text.Json;
using VisionForge.SDK;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class StationSdkTests
{
    private static NodeSpecification Node(string id, string type, object options) =>
        new(id, type, id, JsonDefaults.Element(options));
    private static readonly ProjectDocument Graph = new()
    {
        Nodes = [Node("input", "ImageInput", new { Path = "must-not-read.png" }),
            Node("end", "ResultDecision", new { MinimumBlobCount = 4, MaximumBlobCount = 4 })],
        Connections = [new("input", "Width", "end", "BlobCount")]
    };

    [Theory]
    [InlineData("SaveImage")]
    [InlineData("CameraInput")]
    [InlineData("TcpSend")]
    [InlineData("ModbusCommunication")]
    [InlineData("GenerateExcel")]
    [InlineData("FutureDevice")]
    [InlineData("YoloInference")]
    public void RejectsExternalActionsBeforeRunningOrWarming(string type)
    {
        var action = Node("action", type, new { });
        var loop = Node("loop", "ForEach", new ForEachOptions { Body = new() { Nodes = [action] } });
        foreach (var extra in new[] { action, loop })
            Assert.Throws<InvalidDataException>(() => StationPolicy.Validate(
                Graph with { Nodes = [.. Graph.Nodes, extra] }, "input", "end", null));
    }

    [Fact]
    public void DecisionMustDependOnTheSelectedImage()
    {
        StationPolicy.Validate(Graph, "input", "end", null);
        Assert.Throws<InvalidDataException>(() =>
            StationPolicy.Validate(Graph with { Connections = [] }, "input", "end", null));
        Assert.Throws<InvalidDataException>(() => StationPolicy.Validate(Graph, "end", "input", null));
        Assert.Throws<InvalidDataException>(() => StationPolicy.Validate(Graph, "input", "end", "end"));
    }

    [Fact]
    public void StatusFlagsAndLossyVerdictsCannotBeUsedAsStationDecisions()
    {
        var project = new ProjectDocument
        {
            Nodes = [Graph.Nodes[0], Node("points","Caliper", new { }), Node("valid","MeasurementValidity", new { }),
                Node("judge","MultiConditionDecision", new { }), Node("report","ResultDisplay", new { })],
            Connections = [new("input","Image","points","Image"), new("points","Points","valid","Points"),
                new("valid","Valid","judge","Valid"), new("judge","Decision","report","Decision")]
        };
        StationPolicy.Validate(project, "input", "report", null);
        project.Connections[3] = new("judge","IsOk","report","IsOk");
        Assert.Throws<InvalidDataException>(() => StationPolicy.Validate(project, "input", "report", null));
        project.Connections[3] = new("valid","Valid","report","IsOk");
        Assert.Throws<InvalidDataException>(() => StationPolicy.Validate(project, "input", "report", null));
        project.Connections[2] = new("valid","Valid","judge","ConditionA");
        Assert.Throws<InvalidDataException>(() => StationPolicy.Validate(project, "input", "judge", null));
    }

    [Theory]
    [InlineData("decision")]
    [InlineData("report")]
    public async Task PackagedStationSeparatesMissingGeometryFromOutOfTolerance(string final)
    {
        if (Environment.GetEnvironmentVariable("VF_STATION_RELEASE") is not { } release) return;
        static CameraFrame Rectangle(int x)
        {
            var data = new byte[320 * 240];
            if (x > 0)
                for (var y = 40; y <= 200; y++) Array.Fill(data, (byte)230, 320 * y + x, 321 - 2 * x);
            return new(data, 320, 240, 320);
        }
        await using var client = new StationClient();
        await client.LoadProjectAsync(Path.Combine(release, "VisionPlatform.Console.exe"),
            Path.Combine(release, "docs", "VF-AI", "measurement", "project.json"),
            new StationOptions { DecisionId = final, WarmUpCount = 3 });
        await client.WarmUpAsync(Rectangle(50));
        Assert.True((await client.InspectAsync(1, Rectangle(50))).IsOk);
        Assert.False((await client.InspectAsync(2, Rectangle(70))).IsOk);
        var missing = await client.InspectAsync(3, Rectangle(0));
        Assert.True(missing.Success, missing.Error);
        Assert.Null(missing.IsOk);
        Assert.False(string.IsNullOrWhiteSpace(missing.Reason));
        Assert.True((await client.InspectAsync(4, Rectangle(50))).IsOk);
    }

    [Fact]
    public async Task GuardedStationRejectsStaleImagesAndAllowsRecovery()
    {
        if (Environment.GetEnvironmentVariable("VF_STATION_RELEASE") is not { } release) return;
        var pixels = new byte[320 * 240];
        for (int y = 40; y <= 200; y++) Array.Fill(pixels, (byte)230, 320 * y + 50, 221);
        var input = new CameraFrame(pixels, 320, 240, 320);
        await using var client = new StationClient();
        await client.InitializeAsync(Path.Combine(release, "VisionPlatform.Console.exe"),
            Path.Combine(release, "docs", "VF-AI", "measurement", "project.json"),
            new StationOptions { DecisionId = "decision", WarmUpCount = 3, GuardFrames = true }, input);
        Assert.True((await client.InspectAsync(42, input)).IsOk);
        foreach (var number in new long[] { 42, 41, -1 })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => client.InspectAsync(number, input));
            Assert.Null(client.GetResult());
        }
        await Assert.ThrowsAsync<ArgumentException>(() => client.InspectAsync(43, input with { Width = 319 }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.InspectAsync(43, input with { Format = FrameFormat.BayerRG8 }));
        Assert.True((await client.TestAsync(1, input)).Success);
        Assert.Equal(43, (await client.InspectAsync(43, input)).Sequence);
    }

    [Fact]
    public void BoundedFrameDescriptorAndStartupSettings()
    {
        Assert.Equal(819200000, StationProtocol.FrameBytes(16384, 50000, 16384, FrameFormat.Mono8));
        Assert.Equal(1 << 30, StationProtocol.FrameBytes(16384, 65536, 16384, FrameFormat.Mono8));
        Assert.Throws<ArgumentException>(() => StationProtocol.FrameBytes(16384, 65536, 16385, FrameFormat.Mono8));
        Assert.Throws<ArgumentException>(() => StationProtocol.FrameBytes(3, 2, 8, FrameFormat.RGB8));
        Assert.Throws<ArgumentException>(() => StationProtocol.FrameBytes(3, 2, 9, (FrameFormat)99));
        Assert.Throws<ArgumentException>(() => StationProtocol.Validate(new() { WarmUpCount = 0 }));
        Assert.Throws<ArgumentException>(() => StationProtocol.Validate(new() { TargetMs = double.NaN }));
    }

    [Fact]
    public async Task CurrentWorkerRequiresWarmUpAndSeparatesFramesAndProjects()
    {
        var root = Directory.CreateTempSubdirectory("vf-station-");
        try
        {
            var input = new CameraFrame(new byte[12], 4, 2, 6);
            var settings = new StationOptions { DecisionId = "end", WarmUpCount = 3, TargetMs = 0.000001 };
            await using var client = new StationClient();
            Assert.Throws<InvalidOperationException>(() => { _ = client.InspectAsync(88, input); });
            if (Environment.GetEnvironmentVariable("VF_STATION_RELEASE") is not { } release) return;
            var exe = Path.Combine(release, "VisionPlatform.Console.exe");
            var path = Path.Combine(root.FullName, "project.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(Graph, JsonDefaults.Options));
            await client.LoadProjectAsync(exe, path, settings);
            Assert.Equal(StationState.WarmingUp, client.State);
            Assert.Throws<InvalidOperationException>(() => { _ = client.InspectAsync(88, input); });
            var warm = await client.WarmUpAsync(input);
            Assert.True(warm.Stable);
            Assert.InRange(warm.TimesMs.Length, 3, 6);
            Assert.Null(client.GetResult());
            var ok = await client.InspectAsync(9000000000L, input);
            Assert.True(ok.IsOk);
            Assert.Equal(9000000000L, ok.Sequence);
            var ng = await client.InspectAsync(9000000001L, input with { Width = 5 });
            Assert.False(ng.IsOk);
            Assert.NotEqual(ok.FrameId, ng.FrameId);
            Assert.Equal(ng, client.GetResult());
            var stats = await client.BenchmarkAsync(input, 4);
            Assert.Equal(4, stats.OverTarget);
            Assert.Equal(stats.MaxMs, stats.P99Ms);
            Assert.Null(client.GetResult());
            await client.LoadProjectAsync(exe, path, settings);
            Assert.Equal(StationState.WarmingUp, client.State);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.WarmUpAsync(input, new CancellationToken(true)));
            Assert.Equal(StationState.Faulted, client.State);
            Assert.Null(client.GetResult());
            await client.InitializeAsync(exe, path, settings, input);
            Assert.Equal(StationState.Ready, client.State);
            Assert.Single(root.GetFiles());
        }
        finally { root.Delete(true); }
    }
}

using System.IO.Compression;
using System.Text.Json;
using VisionPlatform.AI.Inspection;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Runtime.Projects;
using VisionPlatform.Editor.Core.Session;
using Xunit;

namespace VisionPlatform.AI.Tests;

public sealed class InspectionFlowTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("VF-Flow-Test-");
    public void Dispose() => dir.Delete(true);

    [Theory]
    [InlineData("rectangle", Verdict.OK)]
    [InlineData("narrow", Verdict.NG)]
    [InlineData("blank", Verdict.Unknown)]
    public async Task NativeMeasurementReplayKeepsThreeStates(string input, Verdict expected)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "VisionPlatform.sln"))) root = root.Parent;
        var folder = Path.Combine(root!.FullName, "docs", "VF-AI", "measurement");
        var graph = JsonSerializer.Deserialize<ProjectDocument>(
            await File.ReadAllTextAsync(Path.Combine(folder, "project.json")), JsonDefaults.Options)!;
        var image = Path.Combine(folder, input + ".png");
        var frame = new FrozenInput("input", image, InspectionImport.Hash(image), input);
        foreach (var (id, port) in new[] { ("decision", "Decision"), ("report", "Result"), ("decision", "IsOk") })
        {
            var run = await OfflineReplay.ExecuteAsync(new(graph, folder, id, port, [frame]), default);
            Assert.Equal(expected, run.Decision);
            Assert.Equal(graph.Nodes.Count, run.Steps.Length);
        }
    }

    [Theory]
    [InlineData(69, Verdict.NG)]
    [InlineData(70, Verdict.NG)]
    [InlineData(71, Verdict.OK)]
    public async Task ThresholdIsInclusiveAndIndirectBoxesAreNotDrawnAsSource(int minimum, Verdict expected)
    {
        var batch = InspectionImport.Read(InspectionDemo.Create(dir.FullName));
        var graph = InspectionDemo.Graph(minimum);
        var summary = InspectionAggregation.Analyze(batch.Frames);
        var row = summary.Images.Single(o => o.Frame.EventId == "P02-B");
        var frozen = OfflineReplay.Bind(batch, summary, row, graph, default);
        var request = new ReplayRequest(graph, dir.FullName, "judge", "Decision", frozen);
        var first = await OfflineReplay.ExecuteAsync(request, default);
        Assert.Equal(expected, first.Decision);
        Assert.Equal("P02-B", first.Steps.Single(s => s.NodeId == "detect").OriginalEvent);
        graph.Nodes.Add(new("intermediate", "ImageInput", "copy", JsonDefaults.Element(new { })));
        graph.Connections[0] = new("input", "Image", "intermediate", "Image");
        graph.Connections.Add(new("intermediate", "Image", "detect", "Image"));
        var second = await OfflineReplay.ExecuteAsync(request, default);
        Assert.Equal(expected, second.Decision);
        Assert.NotEqual(first.RunId, second.RunId);
        Assert.Empty(second.Steps.Single(s => s.NodeId == "detect").OriginalEvent);
    }

    [Fact]
    public async Task TwoCamerasAreBoundBySourceWithinOneCycleAndDoNotCreateFrameVerdicts()
    {
        var batch = InspectionImport.Read(InspectionDemo.Create(dir.FullName));
        batch = batch with { Frames = batch.Frames.Select(f => f with { SourceNode = f.View == "A" ? "input" : "side" }).ToArray() };
        var graph = InspectionDemo.Graph();
        graph.Nodes.Add(new("side", "VirtualCamera", "camera B", JsonDefaults.Element(new { })));
        graph.Nodes.Add(graph.Nodes[1] with { NodeId = "side-detect" });
        graph.Nodes.Add(graph.Nodes[3] with { NodeId = "side-judge" });
        graph.Nodes.Add(new("both", "LogicAnd", "both", JsonDefaults.Element(new { })));
        graph.Connections.RemoveAt(3);
        graph.Connections.AddRange([new("side","Image","side-detect","Image"),
            new("side-detect","BlobCount","side-judge","BlobCount"),
            new("side-judge","IsOk","both","ValueB"),new("judge","IsOk","both","ValueA"),
            new("both","Result","report","IsOk")]);
        var summary = InspectionAggregation.Analyze(batch.Frames);
        var row = summary.Images.Single(o => o.Frame.EventId == "P02-B");
        var frozen = OfflineReplay.Bind(batch, summary, row, graph, default);
        Assert.Equal(["P02-A", "P02-B"], frozen.Select(i => i.EventId));
        var request = new ReplayRequest(graph, dir.FullName, "report", "Result", frozen);
        var result = await OfflineReplay.ExecuteAsync(request, default);
        Assert.Equal(Verdict.NG, result.Decision);
        var review = new InspectionReview(batch, summary);
        review.Record(new(row, true, "report", "Result", result));
        Assert.Equal(Verdict.NG, review.Replayed(review.Part(row)!));
        Assert.Equal(8, review.ReplayImageScores.Unknown);
        Assert.Equal(4, review.ReplayPartScores.Unknown);
        var incomplete = summary.Images.Single(o => o.Frame.EventId == "P03-A");
        Assert.Throws<InvalidDataException>(() => OfflineReplay.Bind(batch, summary, incomplete, graph, default));
    }

    [Fact]
    public async Task SubflowSideEffectsAndValidityPortsAreRefusedBeforeExecution()
    {
        var g = InspectionDemo.Graph();
        g.Nodes.Add(new NodeSpecification("hidden", "ForEach", "inactive", JsonDefaults.Element(new ForEachOptions
        {
            Body = new() { Nodes = [new("send", "TcpSend", "network", JsonDefaults.Element(new { }))] }
        }))
        { IsEnabled = false });
        var req = new ReplayRequest(g, dir.FullName, "report", "IsOk", []);
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => OfflineReplay.ExecuteAsync(req, default));
        Assert.Contains("Unsafe subflow", e.Message);
        g.Nodes.RemoveAt(5);
        g.Connections[3] = new("detect", "Success", "report", "IsOk");
        e = await Assert.ThrowsAsync<InvalidDataException>(() => OfflineReplay.ExecuteAsync(req, default));
        Assert.Contains("Execution status", e.Message);
        g.Connections[3] = new("detect", "BlobCount", "report", "BlobCount");
        e = await Assert.ThrowsAsync<InvalidDataException>(() => OfflineReplay.ExecuteAsync(req, default));
        Assert.Contains("Missing business decision", e.Message);
    }

    [Fact]
    public async Task GeneratedAndPartialLayoutsProvideClearanceAndRespectSavedPlacements()
    {
        InspectionDemo.Create(dir.FullName);
        var path = Path.Combine(dir.FullName, "demo.json");
        var project = JsonSerializer.Deserialize<VisionPlatform.Runtime.Projects.ProjectDocument>(
            await File.ReadAllTextAsync(path), JsonDefaults.Options)!;
        using var session = new EditorSession();
        await session.OpenConfigurationAsync(path);
        Assert.Equal(5, session.Nodes.Count);
        Assert.All(session.Nodes.Zip(session.Nodes.Skip(1)), pair => Assert.True(pair.Second.X - pair.First.X >= 448));
        var dense = project.Nodes.Select((n, i) => new EditorNodeLayout(n.NodeId, 32 + 330 * i, 32)).ToArray();
        await EditorLayoutStore.SaveAsync(path, new(1, project.ProjectId, dense));
        await session.OpenConfigurationAsync(path);
        Assert.All(session.Nodes.Zip(session.Nodes.Skip(1)), pair => Assert.True(pair.Second.X - pair.First.X >= 448));
        // Keep both explicitly placed cards. New operators in the project have no saved positions.
        await EditorLayoutStore.SaveAsync(path, new EditorLayout(1, project.ProjectId, dense[..2]) { PreservePlacement = true });
        await session.OpenConfigurationAsync(path);
        Assert.Equal(32,session.Nodes[0].X);
        Assert.Equal(362,session.Nodes[1].X);
        Assert.False(GraphLayout.HasOverlap(session.Nodes));
        var positions = session.Nodes.Select(n => (n.X, n.Y)).ToArray();
        await session.SaveAsync(path);
        await session.OpenConfigurationAsync(path);
        Assert.Equal(positions,session.Nodes.Select(n => (n.X, n.Y)));
    }

    [Fact]
    public async Task GeneratedSubflowsWithoutCoordinatesAlsoUseTheSharedLayout()
    {
        using var session = new EditorSession();
        var subflow = VisionPlatform.Plugins.Samples.CollectionSubflows.Measure() with { NodeLocations = new() };
        await session.LoadSubflowForEditingAsync(subflow,dir.FullName);
        Assert.True(session.Nodes.Count > 1);
        Assert.False(GraphLayout.HasOverlap(session.Nodes));
        Assert.Empty(session.Results);
    }

    [Fact]
    public void ReportsReopenWithoutSourcePathsOrExecutableSpreadsheetCells()
    {
        var batch = InspectionImport.Read(InspectionDemo.Create(dir.FullName));
        batch = batch with { Frames = batch.Frames.Select(f => f with { Note = "=SUM(1,2)" }).ToArray() };
        var review = new InspectionReview(batch, InspectionAggregation.Analyze(batch.Frames));
        var output = Path.Combine(dir.FullName, "review");
        review.Export(output, default);
        using var workbook = ZipFile.OpenRead(Path.Combine(output, "review.xlsx"));
        Assert.Equal(4, workbook.Entries.Count(e => e.FullName.StartsWith("xl/worksheets/sheet")));
        using var sheet = new StreamReader(workbook.GetEntry("xl/worksheets/sheet3.xml")!.Open());
        var rows = sheet.ReadToEnd();
        Assert.Contains("SUM(1,2)", rows);
        Assert.DoesNotContain("<f>", rows);
        var text = File.ReadAllText(Path.Combine(output, "evidence.json"));
        Assert.DoesNotContain(dir.Name, text);
        using var json = JsonDocument.Parse(text);
        Assert.Equal(5, json.RootElement.GetProperty("parts").GetArrayLength());
        Assert.Throws<IOException>(() => review.Export(output, default));
    }
}

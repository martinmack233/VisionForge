using System.Text.Json;
using VisionPlatform.AI.Inspection;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.AI.Tests;

public sealed class InspectionReviewTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("VF-Review-Test-").FullName;
    public void Dispose() => Directory.Delete(root, true);
    private HistoryBatch Demo() => InspectionImport.Read(InspectionDemo.Create(root));
    private HistoryBatch Read(string name, string text)
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, text);
        return InspectionImport.Read(path);
    }
    private ReplayRequest Request(HistoryBatch batch, string id, ProjectDocument project)
    {
        var summary = InspectionAggregation.Analyze(batch.Frames);
        var image = summary.Images.Single(o => o.Frame.EventId == id);
        return new(project, root, "report", "IsOk", OfflineReplay.Bind(batch, summary, image, project, default));
    }

    [Fact]
    public async Task AllFiveExamplesRunThroughRealNodesWithoutChangingHistory()
    {
        var batch = Demo();
        var summary = InspectionAggregation.Analyze(batch.Frames);
        Assert.Equal(new Accuracy(8, 4, 4, 2, 1), summary.ImageScores);
        Assert.Equal(new Accuracy(5, 1, 3, 1, 1), summary.PartScores);
        Assert.Equal(new Accuracy(3, 1, 2, 1, 1), summary.CompleteScores);
        Assert.Equal(2, summary.Parts.Count(p => p.Missing.Contains("B")));
        Assert.Equal(ErrorKind.Correct, summary.Parts.Single(p => p.Key.Part == "P01").Error);
        var graph = JsonSerializer.Deserialize<ProjectDocument>(File.ReadAllText(Path.Combine(root, "demo.json")), JsonDefaults.Options)!;
        foreach (var frame in batch.Frames)
        {
            var result = await OfflineReplay.ExecuteAsync(Request(batch, frame.EventId, graph), default);
            Assert.True(result.Error == "", result.Error);
            Assert.Equal(frame.Decision, result.Decision);
            Assert.Equal(5, result.Steps.Length);
            if (frame.Note == "scratch")
            {
                Assert.Contains("70 px", Assert.Single(result.Steps.Single(s => s.NodeId == "detect").Boxes).Label);
                Assert.Empty(result.Steps.Single(s => s.NodeId == "filter").Boxes);
            }
        }
        var modified = await OfflineReplay.ExecuteAsync(Request(batch, "P02-B", InspectionDemo.Graph(70)), default);
        Assert.Equal(Verdict.NG, modified.Decision);
        Assert.Equal(Verdict.OK, batch.Frames.Single(f => f.EventId == "P02-B").Decision);
    }

    [Fact]
    public void CannotInventPartsTruthOrDecisions()
    {
        var batch = Read("a.csv", "图片,真值,判定,工件,状态,truncated\n1.png,NG,OK,P1,完成,1\n1.png,,NG,P2,完成,0\n2.png,OK,OK,P3,失败,0");
        var a = InspectionAggregation.Analyze(batch.Frames);
        Assert.Equal(3, a.Unlinked);
        Assert.Empty(a.Parts);
        Assert.True(a.Images[0].Frame.Truncated);
        Assert.Null(a.ImageScores.OverkillRate);
        Assert.Equal(2, a.ImageScores.Unknown);
        Assert.Equal(1, a.ImageScores.MissRate);
    }

    [Fact]
    public void EmptyRosterRowsAreNotGoodPartsAndOptionalViewsCannotVeto()
    {
        var batch = Read("a.json", """
            {"schema_version":1,"required_views":["A"],"optional_views":["B"],"batch":"b","cycle":"1",
             "expected":[{"part":"1","part_truth":"NG","part_decision":"NG"},{"part":"2","part_truth":"OK"}],
             "frames":[{"part":"1","view":"A","decision":"OK"},{"part":"1","view":"B","decision":"NG"}]}
            """);
        var a = InspectionAggregation.Analyze(batch.Frames);
        Assert.True(batch.HasRoster);
        Assert.Equal(2, a.Parts.Length);
        Assert.Equal(Verdict.Unknown, a.Parts.Single(p => p.Key.Part == "2").Calculated);
        Assert.True(a.Parts.Single(p => p.Key.Part == "1").Disagrees);
        Assert.Equal(1, a.PartScores.Misses);
        Assert.Equal(0, a.RecordedScores.Misses);
        Assert.Null(a.ImageScores.MissRate);
    }

    [Fact]
    public void ManifestDefaultsCannotSupplyFrameVerdictsAndPartTruthIsIndependent()
    {
        var batch = Read("a.json", """
            {"schema_version":1,"required_views":["A"],"batch":"b","cycle":"1","truth":"NG","decision":"OK",
             "expected":[{"part":"1","part_truth":"NG"}],
             "frames":[{"part":"1","view":"A","file":"a.png","node_decision":"NG","model_decision":"OK"}]}
            """);
        var s = InspectionAggregation.Analyze(batch.Frames);
        Assert.Equal(Verdict.Unknown, s.Images[0].Frame.Truth);
        Assert.Equal(Verdict.Unknown, s.Images[0].Decision);
        Assert.Equal(Verdict.NG, s.Images[0].Frame.NodeDecision);
        Assert.Equal(Verdict.OK, s.Images[0].Frame.ModelDecision);
        Assert.Equal(Verdict.NG, s.Parts[0].Truth);
        Assert.Equal(Verdict.Unknown, s.Parts[0].Calculated);
    }

    [Fact]
    public void SyntheticDataAndInconsistentEndpointsCannotLeakIntoAProductionBatch()
    {
        Assert.All(Demo().Frames, f => Assert.True(f.Synthetic));
        Assert.Throws<InvalidDataException>(() => Read("a.csv", "file,synthetic\na.png,true\nb.png,false"));
        Assert.Throws<InvalidDataException>(() => Read("b.csv", "file,final_node_id\na.png,one\nb.png,two"));
        Assert.Throws<InvalidDataException>(() => Read("c.csv", "file,project_sha256\na.png,bad"));
    }

    [Fact]
    public void DuplicateRetryConflictsAndReworkAreDistinct()
    {
        var f = Read("a.jsonl", """{"event_id":"a","batch":"b","part":"x","cycle":"1","required_views":["A"],"view":"A","truth":"NG","decision":"OK"}""").Frames.Single();
        var next = f with { EventId = "b", RetryOf = "a", Attempt = 2, Decision = Verdict.NG };
        var a = InspectionAggregation.Analyze([f, next, f, f with { Cycle = "2", EventId = "c" }]);
        Assert.Equal(1, a.Repeated);
        Assert.Equal(2, a.Parts.Length);
        Assert.Equal(2, a.Conflicts);
        Assert.Equal(Verdict.Unknown, a.Parts[0].Calculated);
        Assert.True(InspectionAggregation.Analyze([f, f with { File = "other.png" }]).Parts.Single().Conflict);
        Assert.True(InspectionAggregation.Analyze([next]).Parts.Single().Conflict);
        var b = InspectionAggregation.Analyze([f, next with { Selected = true }]);
        Assert.Equal(EvidenceState.Superseded, b.Images[0].State);
        Assert.Equal(Verdict.NG, b.Parts[0].Calculated);
        Assert.False(InspectionAggregation.Analyze([f with { State = EvidenceState.Failed }, next]).Parts[0].Conflict);
    }

    [Theory]
    [InlineData("file,truth\n../s.png,OK")]
    [InlineData("file,truth\npic.png,YES")]
    [InlineData("file,File\npic.png,x")]
    [InlineData("file,captured_at\npic.png,2026-01-01")]
    public void RejectsBadHistory(string csv) => Assert.Throws<InvalidDataException>(() => Read("a.csv", csv));

    [Fact]
    public async Task FrozenCameraAndOutputSuppressionUseNoOriginalProviders()
    {
        var batch = Demo();
        var graph = InspectionDemo.Graph();
        graph.Nodes[0] = graph.Nodes[0] with { NodeTypeId = "CameraInput" };
        graph.Nodes.Add(new("out", "SaveImage", "save", JsonDefaults.Element(new { Path = "never.png" })));
        graph.Connections.Add(new("input", "Image", "out", "Image"));
        var req = Request(batch, "P04-A", graph);
        var result = await OfflineReplay.ExecuteAsync(req, default);
        Assert.Equal(Verdict.NG, result.Decision);
        Assert.Single(result.Excluded);
        Assert.False(File.Exists(Path.Combine(root, "never.png")));
        graph.Connections.Add(new("out", "Success", "judge", "MatchSuccess"));
        await Assert.ThrowsAsync<InvalidDataException>(() => OfflineReplay.ExecuteAsync(req, default));
    }

    [Fact]
    public async Task GraphImageIdentityAndAllBranchesAreChecked()
    {
        var batch = Demo();
        var g = InspectionDemo.Graph();
        var req = Request(batch, "P04-A", g);
        await Assert.ThrowsAsync<OperationCanceledException>(() => OfflineReplay.ExecuteAsync(req, new(true)));
        await Assert.ThrowsAsync<InvalidDataException>(() => OfflineReplay.ExecuteAsync(req with { ExpectedGraphHash = "bad" }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => OfflineReplay.ExecuteAsync(req with { FinalNode = "detect" }, default));
        g.Nodes.Add(new NodeSpecification("plugin", "Device", "inactive", JsonDefaults.Element(new { })) { IsEnabled = false });
        await Assert.ThrowsAsync<InvalidDataException>(() => OfflineReplay.ExecuteAsync(req, default));
        g.Nodes.RemoveAt(g.Nodes.Count - 1);
        File.WriteAllText(req.Inputs[0].Path, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => OfflineReplay.ExecuteAsync(req, default));
    }
}

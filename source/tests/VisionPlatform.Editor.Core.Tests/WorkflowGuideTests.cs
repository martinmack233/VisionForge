using System.Text.Json;
using VisionPlatform.Algorithms.ImageProcessing;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Imaging;
using VisionPlatform.Runtime.Projects;
using VisionPlatform.Plugins.Builtin;
using Xunit;

namespace VisionPlatform.Editor.Core.Tests;

public sealed class WorkflowGuideTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vf-guide-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Sample(PixelFormat format = PixelFormat.Mono8, bool flat = false)
    {
        using var b = new ImageFrameBuilder(160, 160, format, 160 * format.BytesPerPixel() + 8);
        for (int y = 0; y < b.Height; y++)
        {
            var row = b.GetRowSpan(y);
            for (int x = 0; x < b.Width; x++)
                row.Slice(x * format.BytesPerPixel(), format.BytesPerPixel()).Fill(
                    !flat && (x - 80) * (x - 80) + (y - 80) * (y - 80) <= 1600 ? (byte)30 : (byte)200);
        }
        var file = Path.Combine(_dir, Guid.NewGuid() + ".png");
        using var frame = b.Build();
        ImageFile.Save(frame, file);
        return file;
    }

    [Theory]
    [InlineData(PixelFormat.Mono8)]
    [InlineData(PixelFormat.BGR8)]
    public async Task CountFromPhotoCanBeUndoneAsOneAction(PixelFormat format)
    {
        using var s = new EditorSession();
        await s.ImportImageAsync(Sample(format));
        var source = s.SelectedNode!;
        var profile = s.ProfileFor(source)!;
        Assert.Equal(30, profile.Threshold);
        Assert.InRange(profile.DarkPercent, 19, 20);
        s.StartMeasurement(source, dark: true, circle: false);
        var last = s.SelectedNode!;
        Assert.Equal("BlobDetection", last.TypeId);
        Assert.Equal(s.Nodes.Count - 1, s.Connections.Count);
        await s.RunAsync();
        Assert.Equal(1, s.CurrentOutputs[last.NodeId]["BlobCount"]);
        Assert.Contains(WorkflowCheck.Inspect(s), issue => issue.Detail.Contains("没有产品判定"));
        s.Undo();
        Assert.Single(s.Nodes);
        Assert.Empty(s.Connections);
        Assert.Empty(s.CurrentOutputs);
        s.Redo();
        await s.RunAsync();
        Assert.Equal(1, s.CurrentOutputs[last.NodeId]["BlobCount"]);
    }

    [Fact]
    public async Task DrawnSquareGeneratesCalipersAndFitWithoutInventingDecision()
    {
        using var s = new EditorSession();
        await s.ImportImageAsync(Sample());
        var source = s.SelectedNode!;
        s.UpdateRoi(new RotatedRectRoi(80, 80, 100, 30, 0, s.DisplayImage!.CoordinateSpace.Id));
        Assert.Null(s.SuggestedCircle(source));
        s.UpdateRoi(new RotatedRectRoi(80, 80, 80, 80, 0, s.DisplayImage!.CoordinateSpace.Id));
        Assert.Equal(40, s.SuggestedCircle(source)!.Radius);
        s.StartMeasurement(source, dark: false, circle: true);
        await s.RunAsync();
        var result = Assert.IsType<MeasurementResult>(s.CurrentOutputs[s.Nodes.Last().NodeId]["Result"]);
        Assert.True(result.Valid, result.ErrorReason);
        Assert.InRange(result.Values["Radius"], 39, 41);
        await s.ImportImageAsync(Sample(flat: true));
        await s.RunAsync();
        Assert.Contains(WorkflowCheck.Inspect(s), x => x.Node?.TypeId == "CircleEdgePoints" && x.Action.Contains("搜索环"));
    }

    [Fact]
    public async Task CancelledAndInterruptedSavesPreserveLastCompleteSnapshot()
    {
        var store = new ProjectStore(BuiltinRegistration.CreateRegistry());
        var path = Path.Combine(_dir, "工程.json");
        var doc = new ProjectDocument { Nodes = [new("a", "LogicNot", "逻辑", JsonDefaults.Element(new { }))] };
        await store.SaveAsync(path, doc);
        for (int i = 0; i < 50; ++i)
        {
            var prior = File.ReadAllBytes(path);
            var next = doc with { ProjectName = "版本-" + i };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveAsync(path, next, new CancellationToken(true)));
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync(path, next));
            Assert.Equal(prior, File.ReadAllBytes(path));
            Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp"));
            await store.SaveAsync(path, next);
            Assert.Equal(next.ProjectName, (await store.LoadAsync(path)).ProjectName);
        }
    }

    [Fact]
    public async Task PreviewRejectsFlatOrStaleInputAndKeepsUnrelatedOptions()
    {
        using var s = new EditorSession();
        await s.ImportImageAsync(Sample());
        s.AddFromToolbox("Threshold", 0, 0, true, true);
        var t = s.SelectedNode!;
        s.CommitParameters(t, JsonDefaults.Element(new ThresholdOptions { MaxValue = 221 }));
        var p = s.ProfileFor(t)!;
        s.ApplyThreshold(t, p, true);
        var applied = t.Parameters.Deserialize<ThresholdOptions>(JsonDefaults.Options)!;
        Assert.Equal(221, applied.MaxValue);
        Assert.Equal(ThresholdMode.BinaryInv, applied.ThresholdType);
        await s.ImportImageAsync(Sample(flat: true));
        s.SelectedNode = t;
        Assert.False(s.ProfileFor(t)!.HasContrast);
        Assert.Throws<InvalidOperationException>(() => s.ApplyThreshold(t, p, false));
        Assert.Equal(applied, t.Parameters.Deserialize<ThresholdOptions>(JsonDefaults.Options));
    }

    [Fact]
    public void ToolboxUsesOnlySelectedSourceAndNeverGuessesDecisionOrOverwrites()
    {
        using var s = new EditorSession();
        s.AddNode("ImageInput");
        var first = s.SelectedNode!;
        s.AddNode("ImageInput");
        var second = s.SelectedNode!;
        s.AddFromToolbox("Threshold", 0, 0, false, true);
        var threshold = s.SelectedNode!;
        Assert.Same(second, Assert.Single(s.Connections).Source.Node);
        Assert.Empty(GuidedWiring.Choices(s, threshold));
        s.Undo();
        Assert.Equal(2, s.Nodes.Count);
        s.AddFromToolbox("Threshold", 0, 0, true, false);
        var choices = GuidedWiring.Choices(s, s.SelectedNode);
        Assert.Equal(2, choices.Count);
        GuidedWiring.ConnectChoice(s, choices[0]);
        Assert.Throws<InvalidOperationException>(() => GuidedWiring.ConnectChoice(s, choices[1]));
        s.AddFromToolbox("MultiConditionDecision", 0, 0, true, true);
        Assert.Single(s.Connections);
        s.AddFromToolbox("ResultDisplay", 0, 0, true, true);
        Assert.Equal("Decision", s.Connections.Last().Source.Name);
        Assert.DoesNotContain(s.Connections, e => e.Source.Node == first);
    }

    [Fact]
    public void SuggestionsSkipCyclesDisabledSourcesAndWrongPointRoles()
    {
        using var s = new EditorSession();
        s.AddNode("Threshold");
        var t = s.SelectedNode!;
        s.AddFromToolbox("MedianBlur", 0, 0, false, true);
        s.AddNode("ImageInput");
        s.SetNodeEnabled(s.SelectedNode!, false);
        Assert.Empty(GuidedWiring.Choices(s, t));
        s.AddNode("Caliper");
        s.AddFromToolbox("CircleFit", 0, 0, false, true);
        Assert.Empty(GuidedWiring.Choices(s, s.SelectedNode));
        Assert.Contains(WorkflowCheck.Inspect(s), i => i.Node == t && i.Detail.Contains("Image"));
    }
}

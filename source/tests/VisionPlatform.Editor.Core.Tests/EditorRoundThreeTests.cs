using System.Text.Json;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Core.Tests;

public sealed class EditorRoundThreeTests : IDisposable
{
    private readonly DirectoryInfo _temporary = Directory.CreateTempSubdirectory("vf-round3-core-");

    [Fact]
    public async Task OpeningDemoAgainLeavesTheFirstSavedCopyIntact()
    {
        using var session = new EditorSession();
        await session.CreateDemoAsync(_temporary.FullName);
        var first = session.ProjectPath!;
        session.RenameNode(session.Nodes.Single(n => n.NodeId == "blur"), "Saved demo blur");
        await session.SaveAsync();
        var files = Directory.EnumerateFiles(Path.GetDirectoryName(first)!).ToDictionary(path => path, File.ReadAllBytes);
        await session.CreateDemoAsync(_temporary.FullName);
        Assert.NotEqual(first, session.ProjectPath);
        Assert.NotEqual(Path.GetDirectoryName(first), session.ResourceRoot);
        Assert.Equal("DemoInspection-B", session.ProjectName);
        Assert.Equal("GaussianBlur", session.Nodes.Single(n => n.NodeId == "blur").Name);
        foreach (var (path, bytes) in files)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        await session.OpenAsync(first);
        Assert.Equal("Saved demo blur", session.Nodes.Single(n => n.NodeId == "blur").Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LayoutDirectoryCollisionDoesNotCommitSaveAs(bool targetExists)
    {
        using var session = new EditorSession();
        session.AddNode("LogicNot", 30, 45);
        var a = Path.Combine(_temporary.FullName, "a", "A.json");
        var b = Path.Combine(_temporary.FullName, "b", "B.json");
        await session.SaveAsync(a);
        session.RenameNode(session.Nodes.Single(), "Unsaved in A");
        Directory.CreateDirectory(Path.GetDirectoryName(b)!);
        byte[]? previous = null;
        if (targetExists)
        {
            using var other = new EditorSession();
            other.AddNode("LogicOr");
            await other.SaveAsync(b);
            previous = await File.ReadAllBytesAsync(b);
            File.Delete(EditorLayoutStore.SidecarPath(b)); // Replace a fixture file with the collision used to reproduce the defect.
        }
        var blocked = EditorLayoutStore.SidecarPath(b);
        Directory.CreateDirectory(blocked);
        var sentinel = Path.Combine(blocked, "keep.txt");
        await File.WriteAllTextAsync(sentinel, "existing directory");
        await Assert.ThrowsAnyAsync<IOException>(() => session.SaveAsync(b));
        Assert.Equal(a, session.ProjectPath);
        Assert.Equal(Path.GetDirectoryName(a), session.ResourceRoot);
        Assert.True(session.HasChanges);
        if (previous is null) Assert.False(File.Exists(b));
        else Assert.Equal(previous, await File.ReadAllBytesAsync(b));
        Assert.Equal("existing directory", await File.ReadAllTextAsync(sentinel));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(b)!, "*.tmp"));
        await session.SaveAsync();
        Assert.Equal("Unsaved in A", (await new ProjectStore(session.Registry).LoadAsync(a)).Nodes.Single().Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LogicPasteLeavesTargetProjectRoisUntouched(bool targetHasRoi)
    {
        using var source = new EditorSession();
        source.AddNode("LogicNot");
        source.UpdateRoi(new(44, 42, 14, 16, 20, "source:unrelated"));
        using var target = new EditorSession();
        if (targetHasRoi) target.UpdateRoi(new(12, 14, 6, 8, 10, "target:reference"));
        var original = target.SnapshotProject().ROI.ToArray();
        var copied = Assert.Single(target.PasteNodes(source.CopyNodes(source.Nodes)));
        Assert.Equal("LogicNot", copied.TypeId);
        Assert.Equal<RotatedRectRoi>(original, target.SnapshotProject().ROI);
    }

    [Fact]
    public async Task DirtyFlagTracksSavedParametersLayoutAndDivergingHistory()
    {
        using var session = new EditorSession();
        session.AddNode("LogicNot", 30, 45);
        var path = Path.Combine(_temporary.FullName, "project.json");
        await session.SaveAsync(path);
        Assert.False(session.HasChanges);
        session.AddNode("LogicOr");
        Assert.True(session.HasChanges);
        session.Undo();
        Assert.False(session.HasChanges);
        session.Redo();
        Assert.True(session.HasChanges);
        session.Undo();

        var logic = session.Nodes.Single();
        session.MoveNode(logic, 130, 145);
        Assert.False(session.CanRedo);
        Assert.True(session.HasChanges);
        session.Undo();
        Assert.Equal(30, session.Nodes.Single().X);
        Assert.False(session.HasChanges);
        session.CommitParameters(session.Nodes.Single(), JsonDefaults.Element(new { Value = true }));
        Assert.False(session.CanRedo);
        Assert.True(session.HasChanges);
        session.Undo();
        Assert.False(session.HasChanges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectCommitFailureRestoresOrRemovesDestinationLayout(bool targetHasLayout)
    {
        using var session = new EditorSession();
        session.AddNode("LogicNot", 30, 45);
        var a = Path.Combine(_temporary.FullName, "a", "A.json");
        var b = Path.Combine(_temporary.FullName, "b", "B.json");
        await session.SaveAsync(a);
        using var other = new EditorSession();
        other.AddNode("LogicOr", 420, 20);
        await other.SaveAsync(b);
        var layoutPath = EditorLayoutStore.SidecarPath(b);
        if (!targetHasLayout) File.Delete(layoutPath);
        var layout = targetHasLayout ? await File.ReadAllBytesAsync(layoutPath) : null;
        var project = await File.ReadAllBytesAsync(b);
        session.RenameNode(session.Nodes.Single(), "Pending A");

        using (File.Open(b, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => session.SaveAsync(b));

        Assert.Equal(a, session.ProjectPath);
        Assert.Equal(Path.GetDirectoryName(a), session.ResourceRoot);
        Assert.True(session.HasChanges);
        Assert.Equal(project, await File.ReadAllBytesAsync(b));
        if (layout is null) Assert.False(File.Exists(layoutPath));
        else Assert.Equal(layout, await File.ReadAllBytesAsync(layoutPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(b)!, "*.tmp*"));
        session.Undo(); // A failed commit must not establish Pending A as the saved version.
        Assert.False(session.HasChanges);
    }

    [Fact]
    public async Task LockedExistingLayoutLeavesBothDestinationFilesAsTheyWere()
    {
        using var session = new EditorSession();
        session.AddNode("LogicNot");
        var a = Path.Combine(_temporary.FullName, "A.json");
        var b = Path.Combine(_temporary.FullName, "B.json");
        await session.SaveAsync(a);
        using var other = new EditorSession();
        other.AddNode("LogicOr", 330, 90);
        await other.SaveAsync(b);
        var layoutPath = EditorLayoutStore.SidecarPath(b);
        var project = await File.ReadAllBytesAsync(b);
        var layout = await File.ReadAllBytesAsync(layoutPath);

        using (File.Open(layoutPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => session.SaveAsync(b));

        Assert.Equal(a, session.ProjectPath);
        Assert.False(session.HasChanges);
        Assert.Equal(project, await File.ReadAllBytesAsync(b));
        Assert.Equal(layout, await File.ReadAllBytesAsync(layoutPath));
        Assert.Empty(Directory.GetFiles(_temporary.FullName, "*.tmp*"));
    }

    [Fact]
    public void NodeOwnedRoiRemainsInConfigWithoutAddingAProjectRoi()
    {
        using var source = new EditorSession();
        source.AddNode("ROITransform");
        var node = source.SelectedNode!;
        var roi = new RotatedRectRoi(120, 80, 20, 12, 10, "source:test");
        source.UpdateRoi(roi);

        using var target = new EditorSession();
        var copy = Assert.Single(target.PasteNodes(source.CopyNodes([node])));
        Assert.Equal(roi, copy.Parameters.GetProperty("ReferenceROI").Deserialize<RotatedRectRoi>(JsonDefaults.Options));
        Assert.Empty(target.SnapshotProject().ROI);
    }

    public void Dispose() => _temporary.Delete(recursive: true);
}


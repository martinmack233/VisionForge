using System.Text.Json.Nodes;
using System.Text.Json;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Editor.Core.Examples;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Core.Tests;

public sealed class Phase4AWorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "VisionStudio-Workspace-" + Guid.NewGuid().ToString("N"));
    private WorkspaceSettings Settings => new() { DefaultProjectDirectory = Path.Combine(_root, "projects"), ExamplesDirectory = Path.Combine(_root, "examples"), LogDirectory = Path.Combine(_root, "logs"), LogEnabled = false };
    private async Task Configure(WorkspaceViewModel workspace)
    {
        await workspace.InitializeAsync(); workspace.DefaultProjectDirectory = Settings.DefaultProjectDirectory; workspace.ExamplesDirectory = Settings.ExamplesDirectory;
        workspace.LogDirectory = Settings.LogDirectory; workspace.LogEnabled = false; await workspace.SaveSettingsAsync();
    }

    [Fact]
    public async Task VersionedWorkspaceSettingsAndRecentListRoundTripWithoutTouchingUnrelatedJson()
    {
        Directory.CreateDirectory(_root); var unrelated = Path.Combine(_root, "user.json"); await File.WriteAllTextAsync(unrelated, "user-data");
        var store = new WorkspaceStateStore(_root);
        var projects = Enumerable.Range(0, 30).Select(i => new RecentProjectEntry(Path.Combine(_root, i + ".json"), "P" + i, DateTimeOffset.UtcNow)).ToArray();
        await store.SaveAsync(new(1, Settings with { ResultImageBudgetMiB = 1024 }, projects));
        var loaded = await store.LoadAsync(); Assert.Equal(1, loaded.SchemaVersion); Assert.Equal(1024, loaded.Settings.ResultImageBudgetMiB);
        Assert.Equal(20, loaded.RecentProjects.Count); Assert.Equal("user-data", await File.ReadAllTextAsync(unrelated));
        var original = await File.ReadAllBytesAsync(store.FilePath);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(new(1, Settings with { ResultImageBudgetMiB = 0 }, [])));
        Assert.Equal(original, await File.ReadAllBytesAsync(store.FilePath));
    }

    [Fact]
    public async Task UnsupportedWorkspaceVersionFailsWithoutReplacingUserState()
    {
        Directory.CreateDirectory(_root); var store = new WorkspaceStateStore(_root);
        await File.WriteAllTextAsync(store.FilePath, JsonSerializer.Serialize(new WorkspaceState(99, Settings, [])));
        var before = await File.ReadAllTextAsync(store.FilePath);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync());
        Assert.Equal(before, await File.ReadAllTextAsync(store.FilePath));
    }

    [Fact]
    public async Task NavigationKeepsTheSameLiveImageNodeAndRevision()
    {
        Directory.CreateDirectory(_root); var path = Path.Combine(_root, "input.png");
        using (var builder = new ImageFrameBuilder(16, 12, PixelFormat.Mono8))
        { builder.GetRowSpan(5).Fill(123); using var image = builder.Build(); ImageFile.Save(image, path); }
        using var session = new EditorSession(); await session.ImportImageAsync(path);
        using var workspace = new WorkspaceViewModel(session, Path.Combine(_root, "state")); await Configure(workspace);
        var imageRef = session.DisplayImage; var node = session.SelectedNode; var revision = session.Revision;
        foreach (var page in Enum.GetValues<WorkspacePage>()) workspace.CurrentPage = page;
        workspace.NavigationExpanded = false; Assert.Equal(64, workspace.NavigationWidth);
        Assert.Same(imageRef, session.DisplayImage); Assert.Same(node, session.SelectedNode); Assert.Equal(revision, session.Revision);
        Assert.False(imageRef!.IsDisposed); using var lease = imageRef.Lease(); Assert.Equal(123, lease.GetRowSpan(5)[4]);
    }

    [Fact]
    public async Task ProjectCopyAndRenameKeepValidResourcesAndPreserveSource()
    {
        Directory.CreateDirectory(_root); var imagePath = Path.Combine(_root, "source.png");
        using (var builder = new ImageFrameBuilder(8, 8, PixelFormat.Mono8)) { using var image = builder.Build(); ImageFile.Save(image, imagePath); }
        var path = Path.Combine(_root, "source.json"); var store = new ProjectStore(BuiltinRegistration.CreateRegistry());
        var original = new ProjectDocument { ProjectName = "原工程", Nodes = [new("input", "ImageInput", "输入", JsonDefaults.Element(new ImageInputParameters { Path = "source.png" }))] };
        await store.SaveAsync(path, original); await EditorLayoutStore.SaveAsync(path, new(1, original.ProjectId, [new("input", 7.5, 12.5)])); var bytes = await File.ReadAllBytesAsync(path);
        using var session = new EditorSession(); using var workspace = new WorkspaceViewModel(session, Path.Combine(_root, "state")); await Configure(workspace);
        await workspace.RememberProjectAsync(path, original.ProjectName); workspace.SelectedProject = Assert.Single(workspace.RecentProjects); workspace.CopyName = "独立副本";
        await workspace.CopySelectedProjectAsync(); var target = workspace.SelectedProject!.Path;
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(target)!, "AGENTS.md")));
        Assert.NotEqual(path, target); var copied = await store.LoadAsync(target); Assert.NotEqual(original.ProjectId, copied.ProjectId);
        var copiedLayout = await EditorLayoutStore.LoadAsync(target, copied.ProjectId); Assert.NotNull(copiedLayout); Assert.Equal(7.5, Assert.Single(copiedLayout!.Nodes).X);
        var input = copied.Nodes.Single().Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)!; Assert.Equal(imagePath, input.Path);
        workspace.RenameText = "副本重命名"; await workspace.RenameSelectedProjectAsync();
        Assert.Equal("副本重命名", (await store.LoadAsync(target)).ProjectName); Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        await workspace.OpenProjectAsync(target); await session.RunAsync(); Assert.All(session.Results, r => Assert.Equal("Success", r.Status));
        workspace.ProjectSearch = "副本重命名"; Assert.Single(workspace.FilteredProjects);
        workspace.ProjectSearch = "不存在"; Assert.Empty(workspace.FilteredProjects);
        Assert.Collection(workspace.RecentProjects, entry => Assert.Equal("副本重命名", entry.Name), entry => Assert.Equal("原工程", entry.Name));
    }

    [Fact]
    public async Task ProjectCopySavesAndRunsWithRelativeCameraImageAndTemplateResources()
    {
        Directory.CreateDirectory(_root);
        using var session = new EditorSession();
        using var workspace = new WorkspaceViewModel(session, Path.Combine(_root, "state"));
        await Configure(workspace);
        var store = new ProjectStore(session.Registry, new Dictionary<string, string> { ["cvinspect.pattern"] = "0.34.0+0eddfbaa" });
        var examples = new ExampleCatalog(WorkspaceSettings.FindExamples(), store);
        var templateExample = (await examples.LoadAsync()).Single(item => item.Manifest.Id == "template-follow");
        var path = await examples.CopyAsync(templateExample, Path.Combine(_root, "source"));
        var sourceRoot = Path.GetDirectoryName(path)!;
        var sourceImage = Path.Combine(sourceRoot, "images", "sample.png");
        var frames = Path.Combine(sourceRoot, "images", "frames");
        Directory.CreateDirectory(frames);
        var framePath = Path.Combine(frames, "frame.png");
        File.Copy(sourceImage, framePath);
        var original = await store.LoadAsync(path);
        original.Nodes.Add(new("camera", "VirtualCamera", "Virtual camera", JsonDefaults.Element(new VirtualCameraParameters { FolderPath = "images/frames" })));
        await store.SaveAsync(path, original);
        var originalBytes = await File.ReadAllBytesAsync(path);
        await workspace.RememberProjectAsync(path, original.ProjectName);
        workspace.SelectedProject = workspace.RecentProjects.Single();
        await workspace.CopySelectedProjectAsync();
        var copy = workspace.SelectedProject!.Path;
        var target = Path.GetDirectoryName(copy)!;
        Assert.NotEqual(sourceRoot, target);
        await workspace.OpenProjectAsync(copy);
        await session.SaveAsync();
        await session.OpenAsync(copy);
        await workspace.FlushAsync();
        await session.RunAsync();
        Assert.All(session.Results, row => Assert.Equal("Success", row.Status));
        var frame = Assert.IsType<CameraFrameInfo>(session.CurrentOutputs["camera"]["FrameInfo"]);
        Assert.Equal(Path.GetFileName(framePath), frame.SourceName);
        var saved = await store.LoadAsync(copy);
        var camera = saved.Nodes.Single(n => n.NodeId == "camera").Parameters.Deserialize<VirtualCameraParameters>(JsonDefaults.Options)!;
        var image = saved.Nodes.Single(n => n.NodeTypeId == "ImageInput").Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)!;
        var matcher = saved.Nodes.Single(n => n.NodeTypeId == "TemplateMatching").Parameters.Deserialize<TemplateMatchingParameters>(JsonDefaults.Options)!;
        Assert.Equal(sourceImage, ProjectStore.ResolveResourcePath(target, image.Path));
        Assert.Equal(frames, ProjectStore.ResolveResourcePath(target, camera.FolderPath));
        Assert.Equal(ProjectStore.ResolveResourcePath(sourceRoot, original.TemplateResources.Single().Path), ProjectStore.ResolveResourcePath(target, matcher.TemplatePath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public void RebaseKeepsModelAndCalibrationInputsAndLeavesGeneratedOutputRelative()
    {
        var before = Path.Combine(_root, "source");
        var after = Path.Combine(_root, "target", "copy");
        var document = new ProjectDocument { Nodes = [
            new("model", "YoloInference", "Model", JsonDefaults.Element(new { ModelPath = "models/model.onnx", PythonExecutable = "machine/python.exe" })),
            new("color", "LoadColorCalibration", "Color calibration", JsonDefaults.Element(new { Path = "calibration/color.json", ExpectedSha256 = "preserved" })),
            new("camera", "LoadCameraCalibration", "Camera calibration", JsonDefaults.Element(new { Path = "calibration/camera.json" })),
            new("write", "SaveImage", "Write", JsonDefaults.Element(new { OutputDirectory = "output", FileName = "inspection" }))
        ] };
        var rebased = ProjectResourcePaths.Rebase(document, before, after);
        foreach (var (id, field) in new[] { ("model", "ModelPath"), ("color", "Path"), ("camera", "Path") })
        {
            var original = document.Nodes.Single(node => node.NodeId == id).Parameters.GetProperty(field).GetString()!;
            var transferred = rebased.Nodes.Single(node => node.NodeId == id).Parameters.GetProperty(field).GetString()!;
            Assert.Equal(ProjectStore.ResolveResourcePath(before, original), ProjectStore.ResolveResourcePath(after, transferred));
        }
        Assert.Equal("machine/python.exe", rebased.Nodes[0].Parameters.GetProperty("PythonExecutable").GetString());
        Assert.Equal("preserved", rebased.Nodes[1].Parameters.GetProperty("ExpectedSha256").GetString());
        Assert.True(JsonElement.DeepEquals(document.Nodes[3].Parameters, rebased.Nodes[3].Parameters));
    }

    [Fact]
    public async Task BundledTemplatesCannotBeRenamedOrOpenedThroughAnUnprotectedFallback()
    {
        Directory.CreateDirectory(Settings.ExamplesDirectory); var path = Path.Combine(Settings.ExamplesDirectory, "project.json");
        await new ProjectStore(BuiltinRegistration.CreateRegistry()).SaveAsync(path, new() { Nodes = [new("logic", "LogicNot", "逻辑", JsonDefaults.Element(new { }))] }); var before = await File.ReadAllBytesAsync(path);
        using var session = new EditorSession(); using var workspace = new WorkspaceViewModel(session, Path.Combine(_root, "state")); await Configure(workspace);
        await workspace.RememberProjectAsync(path, "模板"); workspace.SelectedProject = workspace.RecentProjects.Single(); workspace.RenameText = "禁止写回";
        await Assert.ThrowsAsync<InvalidOperationException>(workspace.RenameSelectedProjectAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.OpenProjectAsync(path));
        Assert.Equal(before, await File.ReadAllBytesAsync(path)); Assert.Null(session.ProjectPath);
    }

    [Fact]
    public async Task AmbiguousImageImportDoesNotReplaceTheFirstSource()
    {
        using var session = new EditorSession();
        session.AddNode("ImageInput");
        var first = session.SelectedNode!;
        session.AddNode("ImageInput");
        var second = session.SelectedNode!;
        session.AddNode("ImageDisplay");
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ImportImageAsync("unused.png"));
        var original = first.Parameters.GetRawText();
        session.SelectedNode = second;
        await session.ImportImageAsync(Directory.EnumerateFiles(WorkspaceSettings.FindExamples(), "sample.png", SearchOption.AllDirectories).First());
        Assert.Equal(original, first.Parameters.GetRawText());
        Assert.Contains("sample.png", second.Parameters.GetRawText());
    }

    [Fact]
    public async Task PartialPassIsNotAPublishedProductDecision()
    {
        using var session = new EditorSession();
        session.AddNode("LogicNot");
        var source = session.SelectedNode!;
        session.AddNode("ResultDisplay");
        Assert.True(session.TryConnect(source.Outputs.Single(p => p.Name == "Result"),
            session.SelectedNode!.Inputs.Single(p => p.Name == "IsOk"), out _));
        using var workspace = new WorkspaceViewModel(session, Path.Combine(_root, "state"));
        foreach (var mode in new[] { EditorRunMode.Single, EditorRunMode.ToSelected })
        {
            await session.RunAsync(mode);
            Assert.True(session.IsPartialRun);
            Assert.Equal("UNKNOWN", workspace.CurrentDecision);
            Assert.Equal("UNKNOWN", workspace.RunHistory.First().Decision);
            Assert.Contains("F5", session.StatusMessage);
        }
        await session.RunAsync();
        Assert.False(session.IsPartialRun);
        Assert.Equal("OK", workspace.CurrentDecision);
        Assert.Equal("OK", workspace.RunHistory.First().Decision);
    }

    [Fact]
    public async Task MonitorReadsTheCurrentRuntimeOutputsAndRecordsRealRuns()
    {
        using var session = new EditorSession(); session.AddNode("LogicNot"); var logic = session.SelectedNode!; session.AddNode("ResultDisplay"); var report = session.SelectedNode!;
        Assert.True(session.TryConnect(logic.Outputs.Single(p => p.Name == "Result"), report.Inputs.Single(p => p.Name == "IsOk"), out _));
        using var workspace = new WorkspaceViewModel(session, Path.Combine(_root, "state")); await Configure(workspace);
        session.SelectedNode = logic; await session.RunAsync();
        Assert.Equal("OK", workspace.CurrentDecision); var run = Assert.Single(workspace.RunHistory);
        Assert.Equal("Success", run.Status); Assert.Equal(2, run.NodeCount); Assert.True(run.Milliseconds >= 0); Assert.Single(workspace.Logs);
        await session.NewAsync(); Assert.Equal("尚无判定输出", workspace.CurrentDecision); Assert.Single(workspace.RunHistory);
    }

    [Fact]
    public async Task RenameOnlyChangesPersistedNameAndKeepsLiveEdits()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "project.json");
        using var session = new EditorSession();
        using var workspace = new WorkspaceViewModel(session, _root);
        await Configure(workspace);
        session.AddNode("LogicNot");
        var logic = session.SelectedNode!;
        session.CommitParameters(logic, JsonDefaults.Element(new { Value = false }));
        await session.SaveAsync(path);
        await workspace.FlushAsync();
        var layoutPath = EditorLayoutStore.SidecarPath(path);
        var savedLayout = await File.ReadAllBytesAsync(layoutPath);
        var savedJson = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        session.MoveNode(logic, 70, 80);
        session.CommitParameters(logic, JsonDefaults.Element(new { Value = true }));
        workspace.SelectedProject = Assert.Single(workspace.RecentProjects);
        var lastOpened = workspace.SelectedProject.LastOpened;
        workspace.RenameText = "新名称 {A}";
        await workspace.RenameSelectedProjectAsync();

        var observed = JsonNode.Parse(await File.ReadAllTextAsync(path));
        savedJson["ProjectName"] = "新名称 {A}";
        Assert.True(JsonNode.DeepEquals(savedJson, observed), "Only the persisted project name should change.");
        Assert.Equal(savedLayout, await File.ReadAllBytesAsync(layoutPath));
        Assert.Equal("新名称 {A}", session.ProjectName);
        Assert.True(session.HasChanges);
        Assert.True(logic.Parameters.GetProperty("Value").GetBoolean());
        Assert.Equal(70, logic.X);
        Assert.Equal("新名称 {A}", Assert.Single(workspace.RecentProjects).Name);
        Assert.Equal(lastOpened, workspace.RecentProjects[0].LastOpened);
        session.Undo();
        Assert.Equal("新名称 {A}", session.ProjectName);
        Assert.False(session.Nodes.Single().Parameters.GetProperty("Value").GetBoolean());
        session.Redo();
        Assert.Equal("新名称 {A}", session.ProjectName);
        await session.SaveAsync();
        Assert.True((await new ProjectStore(session.Registry).LoadAsync(path)).Nodes.Single().Parameters.GetProperty("Value").GetBoolean());
        Assert.False(session.HasChanges);
        Assert.Empty(workspace.RunHistory);
        session.ProjectName = "名称草稿";
        Assert.True(session.HasChanges);
        workspace.RenameText = "正式名称";
        await workspace.RenameSelectedProjectAsync();
        Assert.False(session.HasChanges);
        Assert.Equal("正式名称", session.ProjectName);
        await workspace.FlushAsync();
    }

    [Fact]
    public async Task ManualCancellationIsRecordedOnceWithoutPublishingOutputs()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new MonitorTestNode(started);
        var registry = BuiltinRegistration.CreateRegistry();
        registry.Register("MonitorTest", () => gate);
        using var session = new EditorSession(registry);
        session.Catalog.Register<SessionTests.EmptyParameters>("MonitorTest", "Monitor test", "Test");
        session.AddNode("MonitorTest");
        using var workspace = new WorkspaceViewModel(session, _root);
        await Configure(workspace);

        await session.RunAsync();
        gate.WaitForCancellation = true;
        var pending = session.RunAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Cancel();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(session.IsBusy);
        Assert.Empty(session.CurrentOutputs);
        Assert.Empty(session.Results);
        Assert.Equal("Cancelled", workspace.LastRunStatus);
        Assert.Equal("就绪", workspace.RuntimeStatus);
        gate.WaitForCancellation = false;
        await session.RunAsync();
        Assert.Equal(new[] { "Success", "Cancelled", "Success" }, workspace.RunHistory.Reverse().Select(run => run.Status));
        Assert.Equal(3, workspace.Logs.Count);
        gate.Fail = true;
        await session.RunAsync();
        Assert.Equal("Failed", workspace.LastRunStatus);
        Assert.Equal(4, workspace.Logs.Count);
        Assert.Contains("test node execution failure", workspace.Logs[0].Message);
    }

    [Fact]
    public async Task ProjectSearchDoesNotRemoveHomeRecentProjects()
    {
        using var session = new EditorSession();
        using var workspace = new WorkspaceViewModel(session, _root);
        await Configure(workspace);
        await workspace.RememberProjectAsync(Path.Combine(_root, "project.json"), "Recent project");
        workspace.ProjectSearch = "missing match";
        Assert.Equal("Recent project", Assert.Single(workspace.RecentProjects).Name);
    }

    private sealed class MonitorTestNode(TaskCompletionSource started) : IExecutableNode
    {
        public bool WaitForCancellation { get; set; }
        public bool Fail { get; set; }
        public NodeDescriptor Descriptor { get; } = new("MonitorTest", "1.0.0", [], [new("Result", typeof(bool))]);
        public IReadOnlyList<string> ValidateParameters(JsonElement parameters) => [];
        public async ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken)
        {
            if (WaitForCancellation)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            if (Fail) throw new InvalidOperationException("test node execution failure");
            return new(new Dictionary<string, object> { ["Result"] = true });
        }
    }



    public void Dispose()
    {
        var root = Path.GetFullPath(_root); var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!root.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(root).StartsWith("VisionStudio-Workspace-", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected test fixture.");
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}

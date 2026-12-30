using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;
using VisionForge.SDK;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Runtime.Projects;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Graph;
using VisionPlatform.Plugins.Builtin;
using Xunit;
using static VisionPlatform.Editor.Wpf.Tests.StationWindowTests;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class StationOutputTests
{
    private static string CopySample(string root, string name, bool bindings = true, string? release = null)
    {
        var dir = new DirectoryInfo(release ?? AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(dir.FullName, "Samples", "HostOutputs")))
            dir = dir.Parent ?? throw new DirectoryNotFoundException("Samples/HostOutputs");
        foreach (var file in Directory.GetFiles(Path.Combine(dir.FullName, "Samples", "HostOutputs", name)))
            if (bindings || !file.EndsWith(".station.json"))
                File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        return Path.Combine(root, "project.json");
    }

    [Theory]
    [InlineData("HoleSpacing")]
    [InlineData("ReadCode")]
    public void TransferRetainsBindingsAndResolvesTheActualDecision(string project) => Sta(async root =>
    {
        var path = CopySample(root, project);
        using var session = new EditorSession();
        using var workspace = new WorkspaceViewModel(session, Path.Combine(root, "state"))
        {
            DefaultProjectDirectory = Path.Combine(root, "copies"),
            LogDirectory = Path.Combine(root, "logs"),
            LogEnabled = false
        };
        await workspace.SaveSettingsAsync();
        await session.OpenAsync(path);
        await workspace.FlushAsync();
        var settings = session.StationSettings!;
        Assert.All(settings.Options.Outputs!, field => Assert.True(field.Required));
        var saved = Path.Combine(root, "new", "copy.json");
        await session.SaveAsync(saved);
        await workspace.FlushAsync();
        var reloaded = StationProjectSettings.Read(saved, settings.ProjectId)!;
        Assert.Equal(settings.Options.Outputs, reloaded.Options.Outputs);
        Assert.Equal(settings.Options.DecisionId, reloaded.Options.DecisionId);
        Assert.True(File.Exists(saved + ".editor.json"));
        var packages = new ProjectPackageStore(session.Registry);
        var archive = Path.Combine(root, "portable.vspkg");
        await packages.ExportAsync(saved, archive);
        var imported = await packages.ImportAsync(archive, new(Path.Combine(root, "imported")));
        await session.OpenAsync(imported);
        await workspace.FlushAsync();
        Assert.Equal(settings.Options.Outputs, session.StationSettings!.Options.Outputs);
        Assert.True(File.Exists(imported + ".editor.json"));
        await session.RunAsync();
        var expected = project == "ReadCode" ? "尚无判定输出" : "OK";
        Assert.Equal(expected, workspace.CurrentDecision);
        Assert.Equal(expected, workspace.RunHistory[0].Decision);
        if (project == "HoleSpacing")
        {
            Assert.Equal("孔距公差", workspace.DecisionSource);
            foreach (var (image, verdict) in new[] { ("wide.png", "NG"), ("missing.png", "UNKNOWN"), ("good.png", "OK") })
            {
                using var frame = ImageFile.LoadBounded(Path.Combine(root, image));
                await session.RunWithFrameAsync("camera", frame);
                Assert.Equal(verdict, workspace.CurrentDecision);
                Assert.Equal(verdict, workspace.RunHistory[0].Decision);
            }
        }
        workspace.SelectedProject = workspace.RecentProjects.Single(item => item.Path == imported);
        await workspace.CopySelectedProjectAsync();
        var copy = workspace.SelectedProject!.Path;
        await session.OpenAsync(copy);
        await workspace.FlushAsync();
        Assert.NotEqual(settings.ProjectId, session.StationSettings!.ProjectId);
        Assert.Equal(session.SnapshotProject().ProjectId, session.StationSettings.ProjectId);
        Assert.Equal(settings.Options.Outputs, session.StationSettings.Options.Outputs);
        await session.RunAsync();
        Assert.Equal(expected, workspace.CurrentDecision);
    });

    [Fact]
    public void ForwardedDecisionSelectsItsOnlyFinalDisplay() => Sta(async root =>
    {
        var path = CopySample(root, "HoleSpacing", false);
        using var session = new EditorSession();
        var store = new ProjectStore(session.Registry);
        var graph = await store.LoadAsync(path);
        graph.Nodes.Add(new("report", "ResultDisplay", "显示", JsonDefaults.Element(new { })));
        graph.Connections.Add(new("judge", "Decision", "report", "Decision"));
        await store.SaveAsync(path, graph);
        await session.OpenAsync(path);
        var window = Show(session);
        try { Assert.Equal("report", window.ReadOptions().DecisionId); }
        finally { window.Close(); }
    });

    [Fact]
    public void RemovedDecisionAndPortCanBeRepairedAfterImport() => Sta(async root =>
    {
        var path = CopySample(root, "ReadCode");
        using var session = new EditorSession();
        await session.OpenAsync(path);
        var old = session.StationSettings!;
        var missing = old with
        {
            Options = old.Options with
            {
                DecisionId = "removed",
                Outputs = [.. old.Options.Outputs!, new("removed", "IsOk", "oldVerdict", "Boolean")]
            }
        };
        missing.Save(path, File.ReadAllBytes(path + ".station.json"));
        var packages = new ProjectPackageStore(session.Registry);
        var archive = Path.Combine(root, "stale.vspkg");
        await packages.ExportAsync(path, archive);
        var imported = await packages.ImportAsync(archive, new(Path.Combine(root, "import")));
        await session.OpenAsync(imported);
        var window = Show(session);
        try
        {
            Assert.True(window.Decision.IsVisible);
            Assert.Equal(-1, window.Decision.SelectedIndex);
            Assert.Throws<InvalidDataException>(() => window.ReadOptions());
            window.Decision.SelectedIndex = 0;
            Assert.Throws<InvalidDataException>(() => window.ReadOptions());
            var obsolete = (Grid)window.OutputRows.Children[3];
            Assert.Contains("失效", ((TextBlock)obsolete.Children[0]).Text);
            ((Button)obsolete.Children[4]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(3, window.ReadOptions().Outputs!.Length);
        }
        finally { window.Close(); }
        Assert.False(window.IsVisible);
        Assert.Null(session.StationSettings!.Options.DecisionId);
        Assert.Equal(3, session.StationSettings.Options.Outputs!.Length);
    });

    [Fact]
    public void ClosingSavesNewFieldsAndProtectsConflictingChanges() => Sta(async root =>
    {
        var path = CopySample(root, "ReadCode", false);
        using var session = new EditorSession();
        await session.OpenAsync(path);
        var window = Show(session, node: "decode", port: "Text");
        window.Close();
        Assert.False(window.IsVisible);
        var field = Assert.Single(session.StationSettings!.Options.Outputs!);
        Assert.False(field.Required);
        Assert.False(JsonSerializer.SerializeToElement(field, StationProtocol.Json).GetProperty("AffectsDecision").GetBoolean());
        var restored = Show(session);
        try
        {
            restored.AddField("decode", "Count");
            var name = (TextBox)((Grid)restored.OutputRows.Children[1]).Children[1];
            name.Text = field.Name;
            restored.Close();
            Assert.True(restored.IsVisible);
            Assert.True(restored.DiscardBindings.IsVisible);
            Assert.Single(session.StationSettings.Options.Outputs!);
            name.Text = "count";
            File.WriteAllText(path + ".station.json", "external change");
            restored.Close();
            Assert.True(restored.IsVisible);
            Assert.Equal("external change", File.ReadAllText(path + ".station.json"));
        }
        finally { restored.DiscardBindings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
        Assert.False(restored.IsVisible);
    });

    [Fact]
    public void PortShortcutAndPickerUseStableIdsAndShowNativeType() => Sta(async root =>
    {
        using var session = new EditorSession();
        var path = CopySample(root, "HoleSpacing", false);
        await session.OpenAsync(path);
        using var node = new GraphNodeViewModel(session.Nodes.Single(n => n.NodeId == "left"), session);
        Assert.Contains("原生", node.OperatorLabel);
        Assert.Contains("CircleFit", node.OperatorLabel);
        Assert.Contains("圆形拟合", node.OperatorLabel);
        Assert.Contains("ID = left", node.IdentityHint);
        var window = Show(session, node: "pitch", port: "Distance");
        try
        {
            window.AddField("pitch", "Distance");
            window.AddField("camera", "Image");
            var distance = Assert.Single(window.ReadOptions().Outputs!);
            Assert.Equal(("distance", "px"), (distance.Name, distance.Unit));
            Assert.False(distance.Required);
            var row = (Grid)window.OutputRows.Children[0];
            Assert.True(((TextBox)row.Children[2]).IsReadOnly);
            var field = (TextBox)row.Children[1];
            field.Text = "holeDistance";
            window.OutputNode.SelectedItem = window.OutputNode.Items.Cast<StationWindow.Choice>().Single(c => c.Id == "left");
            window.OutputPort.SelectedItem = window.OutputPort.Items.Cast<StationWindow.Choice>().Single(c => c.Id == "Center");
            window.AddOutput.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var options = window.ReadOptions();
            Assert.Equal(["holeDistance", "center"], options.Outputs!.Select(f => f.Name));
            var required = (CheckBox)row.Children[3];
            required.IsChecked = true;
            Assert.True(window.ReadOptions().Outputs![0].Required);
            Assert.Equal(["holeDistance"], StationWindow.ChangedFields(options, window.ReadOptions()));
            required.IsChecked = false;
            field.Text = "CENTER";
            Assert.Throws<ArgumentException>(() => window.ReadOptions());
            field.Text = "length";
            Assert.Equal(["holeDistance"], StationWindow.ChangedFields(options, window.ReadOptions()));
            Assert.Throws<InvalidDataException>(() => StationPorts.Validate(session.SnapshotProject(), session.Registry,
                "camera", [("pitch", "Distance", "Number", "mm")]));
            window.SaveBindingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(File.Exists(path + ".station.json"), window.Notice.Text);
            Assert.False(session.HasChanges);
        }
        finally { window.Close(); }
        var restored = Show(session, theme: "Dark", width: 475);
        try
        {
            Assert.Equal(["length", "center"], restored.ReadOptions().Outputs!.Select(f => f.Name));
            Assert.Equal(0d, restored.Body.ScrollableWidth);
            restored.Decision.SelectedIndex = -1;
            Assert.Throws<InvalidDataException>(() => restored.ReadOptions());
            restored.Decision.SelectedIndex = 0;
            restored.SaveBindingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            File.WriteAllText(path + ".station.json", "external change");
            restored.SaveBindingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("external change", File.ReadAllText(path + ".station.json"));
        }
        finally
        {
            restored.Close();
            if (restored.IsVisible) restored.DiscardBindings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    });

    [Fact]
    public void CanvasShowsCatalogNamesBelowUserNames() => Sta(async root =>
    {
        using var session = new EditorSession();
        await session.OpenAsync(CopySample(root, "HoleSpacing"));
        using var graph = new GraphEditorView { Session = session };
        var window = new Window
        {
            Content = graph,
            Width = 1480,
            Height = 680,
            Left = -20000,
            Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false
        };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            graph.FitToContent();
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var labels = Texts(graph).Where(t => AutomationProperties.GetAutomationId(t) == "OperatorIdentity")
                .Select(t => t.Text).ToList();
            Assert.Contains(labels, text => text.Contains("原生") && text.Contains("圆形拟合") && text.Contains("CircleFit"));
            Assert.Contains(labels, text => text.Contains("DistanceMeasure"));
            Capture(window, "operators.png");
        }
        finally { window.Close(); }

        static IEnumerable<TextBlock> Texts(DependencyObject root)
        {
            if (root is TextBlock text) yield return text;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
                foreach (var child in Texts(VisualTreeHelper.GetChild(root, i))) yield return child;
        }
    });

    [Fact]
    public void UnconfiguredClientsKeepTheirWireShape()
    {
        foreach (var value in new object[] { new StationOptions(), new InspectionResult() })
        {
            var json = JsonSerializer.SerializeToElement(value, StationProtocol.Json);
            Assert.False(json.TryGetProperty("Outputs", out _));
            Assert.False(json.TryGetProperty("ReleaseId", out _));
        }
        var field = new StationOutput("node", "port", "value", "Text");
        Assert.True(field.Required);
        var old = JsonSerializer.SerializeToElement(field, StationProtocol.Json);
        Assert.False(old.TryGetProperty("AffectsDecision", out _));
        Assert.False(old.TryGetProperty("Required", out _));
        foreach (var fields in new StationOutput[][] { [], [field,field with {Name="second"}],
                 [field with {Name="123"}], [field with {Name="a.b"}], [field with {Unit="\t"}], [field with {Type="Image"}], [field with {Unit="mm"}] })
            Assert.Throws<ArgumentException>(() => StationProtocol.Validate(new StationOptions { Outputs = fields }));
    }

    private sealed class ReleaseTheoryAttribute : TheoryAttribute
    {
        public ReleaseTheoryAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VF_STATION_RELEASE")))
                Skip = "Requires a verified offline VF_STATION_RELEASE folder.";
        }
    }

    [ReleaseTheory]
    [InlineData(false, "OK")]
    [InlineData(true, "UNKNOWN")]
    public void OptionalCodeDoesNotOverrideHoleDecision(bool required, string expected) => Sta(async root =>
    {
        var release = Environment.GetEnvironmentVariable("VF_STATION_RELEASE")!;
        var path = CopySample(root, "HoleSpacing", false);
        using var session = new EditorSession();
        using var workspace = new WorkspaceViewModel(session, Path.Combine(root, "state"))
        {
            LogEnabled = false, LogDirectory = Path.Combine(root, "logs")
        };
        await workspace.SaveSettingsAsync();
        var store = new ProjectStore(session.Registry);
        var graph = await store.LoadAsync(path);
        graph.Nodes.Add(new("decode", "QRCodeReader", "附加读码", JsonDefaults.Element(new { })));
        graph.Nodes.Add(new("second", "ResultDecision", "另一判定",
            JsonDefaults.Element(new ResultDecisionParameters { MinimumBlobCount = 1, MaximumBlobCount = 1 })));
        graph.Connections.Add(new("camera", "Image", "decode", "Image"));
        graph.Connections.Add(new("camera", "Width", "second", "BlobCount"));
        await store.SaveAsync(path, graph);
        await session.OpenAsync(path);
        await workspace.FlushAsync();
        var window = Show(session, console: Path.Combine(release, "VisionPlatform.Console.exe"), node: "decode", port: "Text");
        try
        {
            Assert.Equal(-1, window.Decision.SelectedIndex);
            window.Decision.SelectedItem = window.Decision.Items.Cast<StationWindow.Choice>().Single(c => c.Id == "judge");
            window.AddField("judge", "IsOk");
            ((CheckBox)((Grid)window.OutputRows.Children[0]).Children[3]).IsChecked = required;
            window.SaveBindingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await session.RunAsync();
            Assert.Equal(expected, workspace.CurrentDecision);
            Assert.Equal(expected, workspace.RunHistory[0].Decision);
            await window.TestAsync(false);
            Assert.True(window.Results.IsVisible, window.Notice.Text);
            var result = JsonSerializer.Deserialize<InspectionResult>(window.PreviewJson.Text, StationProtocol.Json)!;
            Assert.Equal(expected, result.Status);
            Assert.False(result.Outputs!["text"].Valid);
            Assert.Null(result.Outputs["text"].Value);
            Assert.Equal(!required, result.Outputs["isOk"].Valid);
            if (required) Assert.Null(result.Outputs["isOk"].Value);
            else Assert.True(result.Outputs["isOk"].Value!.Value.GetBoolean());
            await window.TestAsync(false, Path.Combine(root, "wide.png"));
            Assert.Equal(1, window.PreviewLoads);
            var ng = JsonSerializer.Deserialize<InspectionResult>(window.PreviewJson.Text, StationProtocol.Json)!;
            Assert.False(ng.IsOk);
            Assert.False(ng.Outputs!["isOk"].Value!.Value.GetBoolean());
            window.Decision.SelectedItem = window.Decision.Items.Cast<StationWindow.Choice>().Single(c => c.Id == "second");
        }
        finally { window.Close(); }
        Assert.Equal("另一判定", workspace.DecisionSource);
        Assert.Equal("NG", workspace.CurrentDecision);
        Assert.Equal(expected, workspace.RunHistory[0].Decision);
    });

    [ReleaseTheory]
    [InlineData("ReadCode")]
    public void UnexpectedTestWorkerExitClearsOldValuesAndRequiresWarmup(string project) => Sta(async root =>
    {
        var release = Environment.GetEnvironmentVariable("VF_STATION_RELEASE")!;
        var path = CopySample(root, project, release: release);
        var exe = Path.Combine(release, "VisionPlatform.Console.exe");
        var frame = StationWindow.ReadFrame(Path.Combine(root, "code.png"), default);
        var options = new StationOptions { InputId = "camera", Outputs = [new("decode", "Text", "code", "Text")] };
        await using var client = new StationClient();
        await client.InitializeAsync(exe, path, options, frame);
        await client.InspectAsync(1, frame);
        Assert.NotNull(client.GetResult());
        // Only terminate the private child of this disposable test client.
        var process = Assert.IsType<System.Diagnostics.Process>(typeof(StationClient).GetField("_process",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(client));
        Assert.Equal(Path.GetFullPath(exe), process.MainModule!.FileName, ignoreCase: true);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateChanged += state => { if (state == StationState.Faulted) stopped.TrySetResult(); };
        process.Kill();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(client.GetResult());
        Assert.Contains("0x", client.Error);
        Assert.Throws<InvalidOperationException>(() => { _ = client.InspectAsync(2, frame); });
        await client.InitializeAsync(exe, path, options, frame);
        Assert.Equal(3, (await client.InspectAsync(3, frame)).Sequence);
    });

    [ReleaseTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicationChecksRealWarmUpAndExpectedVerdictEvenWithoutFields(bool namedFields) => Sta(async root =>
    {
        var release = Environment.GetEnvironmentVariable("VF_STATION_RELEASE")!;
        using var component = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(release, "component-manifest.json")));
        var runtime = new StandaloneRuntime(release, component.RootElement.GetProperty("source_identity").GetString()!);
        var path = CopySample(root, "HoleSpacing", release: release);
        using var session = new EditorSession();
        await session.OpenAsync(path);
        var saved = session.StationSettings!;
        var options = saved.Options with { Outputs = namedFields ? saved.Options.Outputs : null, ReleaseId = null };
        var target = Path.Combine(root, "已预热");
        Task<InspectionResult> Publish(string file, bool expected) =>
            StationExporter.PublishAsync(runtime, path, target, options, false, null, default, Path.Combine(root, file), saved.ProjectId, expected);
        using (var color = ImageFile.LoadBounded(Path.Combine(root, "good.png"), VisionPlatform.Contracts.Images.PixelFormat.BGR8))
            ImageFile.Save(color, Path.Combine(root, "color.png"));
        var failure = await Record.ExceptionAsync(() => Publish("color.png", true));
        Assert.NotNull(failure);
        Assert.Contains("Mono8", failure.Message);
        Assert.False(Directory.Exists(target));
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => Publish("wide.png", true));
        Assert.Contains("NG", mismatch.Message);
        Assert.False(Directory.Exists(target));
        var result = await Publish("wide.png", false);
        Assert.True(result.Success);
        Assert.False(result.IsOk);
        Assert.True(File.Exists(Path.Combine(target, "StationTest.exe")));
        Assert.Empty(Directory.EnumerateDirectories(root, ".vf-station-*"));
    });

    [ReleaseTheory]
    [InlineData("HoleSpacing", "good.png", "missing.png", "holeDistance")]
    [InlineData("ReadCode", "code.png", "blank.png", "serialNumber")]
    public void PreviewAndPublishedWorkerAgreeAcrossSuccessFailureAndRecovery(
        string project, string sample, string missing, string field) => Sta(async root =>
    {
        var release = Environment.GetEnvironmentVariable("VF_STATION_RELEASE")!;
        using var component = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(release, "component-manifest.json")));
        var runtime = new StandaloneRuntime(release, component.RootElement.GetProperty("source_identity").GetString()!);
        var projectPath = CopySample(root, project, release: release);
        var original = File.ReadAllBytes(projectPath);
        using var session = new EditorSession();
        await session.OpenAsync(projectPath);
        var window = Show(session, console: Path.Combine(release, "VisionPlatform.Console.exe"), runtime: runtime);
        CameraFrame Frame(string name) => StationWindow.ReadFrame(Path.Combine(root, name), default);
        // Publish directly to the optional verification folder. Moving a just-run Windows
        // executable can race the OS closing its handles and cannot cross volume boundaries.
        var dest = Environment.GetEnvironmentVariable("VF_STATION_SAMPLE_OUTPUT") is { Length: > 0 } output
            ? Path.Combine(output, project) : Path.Combine(root, "Published");
        Assert.False(Path.Exists(dest), "Choose a fresh VF_STATION_SAMPLE_OUTPUT directory.");
        try
        {
            Assert.Equal(3, window.ReadOptions().Outputs!.Length);
            await window.TestAsync(false);
            Assert.True(window.Results.IsVisible, window.Notice.Text);
            var preview = JsonSerializer.Deserialize<InspectionResult>(window.PreviewJson.Text, StationProtocol.Json)!;
            Assert.True(preview.Success, window.PreviewJson.Text);
            Assert.True(preview.Outputs![field].Valid, window.PreviewJson.Text);
            Capture(window, "preview-" + project + ".png");
            await window.ExportToAsync(dest);
            Assert.True(Directory.Exists(dest), window.Notice.Text);
            Assert.True(File.Exists(Path.Combine(dest, "CuttingWorker.exe")));
            Assert.Empty(Directory.GetFiles(Path.Combine(dest, "Project"), "*.png", SearchOption.AllDirectories));
            var options = JsonSerializer.Deserialize<StationOptions>(File.ReadAllBytes(Path.Combine(dest, "station.json")), StationProtocol.Json)!;
            Assert.True(Guid.TryParseExact(options.ReleaseId, "N", out _));
            using var saved = JsonDocument.Parse(File.ReadAllBytes(projectPath + ".station.json"));
            Assert.Equal(options.ReleaseId, saved.RootElement.GetProperty("Published").GetProperty("ReleaseId").GetString());
            await using var client = new StationClient();
            await client.InitializePackageAsync(dest, Frame(sample));
            var good = await client.InspectAsync(1, Frame(sample));
            Assert.True(good.Success, good.Error);
            Assert.Equal(options.ReleaseId, good.ReleaseId);
            Assert.Equal(preview.ReleaseId, good.ReleaseId);
            Assert.Equal(JsonSerializer.Serialize(preview.Outputs), JsonSerializer.Serialize(good.Outputs));
            Assert.Equal(preview.IsOk, good.IsOk);
            if (project == "HoleSpacing")
            {
                Assert.True(good.IsOk);
                Assert.Equal("px", good.Outputs![field].Unit);
                Assert.InRange(good.Outputs[field].Value!.Value.GetDouble(), 159.9, 160.1);
                Assert.InRange(good.Outputs["leftCenter"].Value!.Value.GetProperty("X").GetDouble(), 119, 121);
                var wide = await client.InspectAsync(2, Frame("wide.png"));
                Assert.False(wide.IsOk);
                Assert.InRange(wide.Outputs![field].Value!.Value.GetDouble(), 167.9, 168.1);
            }
            else
            {
                Assert.Null(good.IsOk);
                Assert.Equal("VF-075-A123", good.Outputs![field].Value!.Value.GetString());
                Assert.True(good.Outputs["readOk"].Value!.Value.GetBoolean());
                Assert.Equal(1, good.Outputs["codeCount"].Value!.Value.GetInt32());
            }
            var absent = await client.InspectAsync(3, Frame(missing));
            Assert.True(absent.Success, absent.Error);
            Assert.Equal("UNKNOWN", absent.Status);
            if (project == "HoleSpacing")
            {
                Assert.True(absent.Outputs!["leftCenter"].Valid);
                Assert.False(absent.Outputs["rightCenter"].Valid);
                Assert.Null(absent.Outputs["rightCenter"].Value);
            }
            Assert.NotEqual(true, absent.IsOk);
            Assert.False(absent.Outputs![field].Valid, JsonSerializer.Serialize(absent));
            Assert.Null(absent.Outputs[field].Value);
            Assert.NotEmpty(absent.Outputs[field].Reason!);
            await window.TestAsync(false, Path.Combine(root, missing));
            Assert.True(window.Results.IsVisible, window.Notice.Text);
            var badPreview = JsonSerializer.Deserialize<InspectionResult>(window.PreviewJson.Text, StationProtocol.Json)!;
            Assert.Contains(missing, window.Summary.Text);
            Assert.False(badPreview.Outputs![field].Valid);
            Assert.Null(badPreview.Outputs[field].Value);
            Assert.Equal(absent.Status, badPreview.Status);
            Assert.DoesNotContain("Not enough circle", window.Summary.Text + window.PreviewValues.Text);
            if (project == "ReadCode") Assert.Contains("未读到二维码", window.PreviewValues.Text);
            Capture(window, "absent-" + project + ".png");
            await window.TestAsync(false);
            Assert.Equal(2, window.PreviewLoads);
            Assert.True(window.ReadyHint.IsVisible);
            var again = JsonSerializer.Deserialize<InspectionResult>(window.PreviewJson.Text, StationProtocol.Json)!;
            Assert.Equal(badPreview.ReleaseId, again.ReleaseId);
            Assert.True(again.Outputs![field].Valid);
            window.WarmCount.Text = "3";
            await window.TestAsync(false);
            Assert.Equal(3, window.PreviewLoads);
            Assert.True(window.Results.IsVisible, window.Notice.Text);
            File.Copy(Path.Combine(root, sample), Path.Combine(root, "reference.png"));
            window.SetSample(Path.Combine(root, "reference.png"));
            await window.TestAsync(false);
            Assert.True(window.Results.IsVisible, window.Notice.Text);
            Assert.Equal(4, window.PreviewLoads);
            File.Copy(Path.Combine(root, missing), Path.Combine(root, "reference.png"), true);
            await window.TestAsync(false);
            if (project == "HoleSpacing")
            {
                Assert.False(window.Results.IsVisible);
                Assert.False(window.ReadyHint.IsVisible);
            }
            else
            {
                Assert.True(window.Results.IsVisible, window.Notice.Text);
                Assert.Equal(5, window.PreviewLoads);
                Assert.Contains("未读到二维码", window.PreviewValues.Text);
            }
            window.SetSample(Path.Combine(root, sample));
            await window.TestAsync(false);
            Assert.True(window.Results.IsVisible, window.Notice.Text);
            if (project == "ReadCode")
            {
                Assert.False(absent.Outputs["readOk"].Value!.Value.GetBoolean());
                Assert.Equal(0, absent.Outputs["codeCount"].Value!.Value.GetInt32());
                window.SetSample(Path.Combine(root, missing));
                Assert.Empty(window.PreviewJson.Text);
                var rejected = Path.Combine(root, "Rejected");
                await window.ExportToAsync(rejected);
                Assert.False(Directory.Exists(rejected));
                Assert.Empty(Directory.GetDirectories(root, ".vf-station-*"));
            }
            var recovered = await client.InspectAsync(4, Frame(sample));
            Assert.Equal(JsonSerializer.Serialize(good.Outputs), JsonSerializer.Serialize(recovered.Outputs));
            Assert.Equal(original, File.ReadAllBytes(projectPath));
        }
        finally { window.Close(); }
    });
}

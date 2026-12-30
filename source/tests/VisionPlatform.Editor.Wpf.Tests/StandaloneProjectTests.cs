using System.IO;
using System.Text.Json;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Algorithms.Recognition;
using VisionPlatform.Algorithms.Utilities;
using VisionPlatform.Communication.Modbus;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Plugins.Samples;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class StandaloneProjectTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("vf-project-delivery-");
    private string At(string path) => Path.Combine(_root.FullName, path);
    private string Target => At("delivery/Project");
    private static string Example(string name)
    {
        for (var parent = new DirectoryInfo(AppContext.BaseDirectory); parent is not null; parent = parent.Parent)
        {
            var path = Path.Combine(parent.FullName, "Examples", name, "project.json");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(name);
    }

    private async Task<string> Save(ProjectDocument project)
    {
        var path = At("author/project.json");
        await new ProjectStore(BuiltinRegistration.CreateRegistry()).SaveAsync(path, project);
        return path;
    }

    private void NoStagingFiles()
    {
        Assert.Empty(_root.EnumerateDirectories(".vf-project-*", SearchOption.AllDirectories));
        Assert.Empty(_root.EnumerateFiles("*.vspkg", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("basic", "Image")]
    [InlineData("calibration-color", "ColorCalibration")]
    [InlineData("calibration-camera", "CameraCalibration")]
    [InlineData("calibration-workbench", "EyeToHandCalibration")]
    [InlineData("template-follow", "Template")]
    [InlineData("virtual-camera", "VirtualFolder")]
    [InlineData("collection-multi-ocr", "Image")]
    [InlineData("operators-file-read", "DataFile")]
    public async Task OfflineExamplesMoveAndRunWithTheVerifiedFiles(string example, string expectedKind)
    {
        var source = Example(example);
        var before = ProjectPackageStore.HashFile(source);
        var manifest = await StandaloneProject.ExportAsync(source, Target, false, default);
        Assert.Contains(manifest.Resources, r => r.Kind == expectedKind);
        Assert.All(manifest.Resources, r => Assert.True(r.Included));
        if (expectedKind is "CameraCalibration" or "EyeToHandCalibration")
            Assert.Contains("姿态覆盖未知", Assert.Single(manifest.MachineRequirements));
        else
            Assert.Empty(manifest.MachineRequirements);
        Assert.Equal(before, ProjectPackageStore.HashFile(source));
        NoStagingFiles();
        Directory.Move(Target, At("另一台电脑"));
        var destination = At("另一台电脑");
        var path = Path.Combine(destination, "project.json");
        var json = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain(Path.GetDirectoryName(source)!.Replace("\\", "\\\\"), json);
        Assert.Equal(manifest.Files.Count, Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Length);
        foreach (var file in manifest.Files)
            Assert.Equal(file.Sha256, ProjectPackageStore.HashFile(Path.Combine(destination, file.Path)));
        using var session = new EditorSession();
        await session.OpenAsync(path);
        await session.RunAsync();
        Assert.NotEmpty(session.Results);
        Assert.All(session.Results, row => Assert.True(row.Status == "Success", row.Name + " " + row.Error));
    }

    [Theory]
    [InlineData(.618, false)]
    [InlineData(.618, true)]
    [InlineData(null, true)]
    [InlineData(5d, true)]
    public async Task IntrinsicReviewFollowsDeliveryAndRespectsStrictLoader(double? span, bool strict)
    {
        var resource = new CameraCalibrationResource(1, CameraCalibrationResource.PinholeModel,
            960, 720, 740, 760, 477, 361, [0, 0, 0, 0, 0], new("Camera", "Lens", "Test"))
            { MaximumViewNormalAngle = span };
        var file = At("intrinsics.json");
        CameraCalibrationStore.Save(file, resource);
        var source = await Save(new()
        {
            Nodes = [new("load", "LoadCameraCalibration", "Load", JsonDefaults.Element(new CameraCalibrationResourceOptions
                { Path = file, RequirePoseCoverage = strict }))]
        });
        if (strict && span is null or < 5)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, Target, false, default));
            Assert.Contains(span == null ? "未知" : "离线试算", error.Message);
            Assert.False(Directory.Exists(Target));
        }
        else
        {
            var manifest = await StandaloneProject.ExportAsync(source, Target, false, default);
            if (span < 5) Assert.Contains("0.62°", Assert.Single(manifest.MachineRequirements));
            else Assert.Empty(manifest.MachineRequirements);
        }
        NoStagingFiles();
    }

    [Fact]
    public async Task NativeModelRequiresRightsAndWorksAfterAuthorFolderMoves()
    {
        // Same tiny, synthetic opset-13 graph as BuiltInYoloTests.EndToEndModel. No external weights.
        const string fixture = "CAg6owEKGQoFYm94ZXMSBnJlc3VsdCIISWRlbnRpdHkSA2VuZCpBCAEIAggGEAEiMAAAAEEAAEBBAADAQQAAoEHNzEw/AAAAAAAAgD8AAAAAAACgQAAAgEDNzMw+AACAP0IFYm94ZXNaIAoGaW1hZ2VzEhYKFAgBEhAKAggBCgIIAwoCCCAKAgggYhwKBnJlc3VsdBISChAIARIMCgIIAQoCCAIKAggGQgQKABANcg4KBHRhc2sSBmRldGVjdHIjCgVuYW1lcxIaezA6ICfliJLkvKQnLCAxOiAn5rCU5rOhJ30=";
        var model = At("author/测试.onnx");
        Directory.CreateDirectory(At("author"));
        File.WriteAllBytes(model, Convert.FromBase64String(fixture));
        var pinned = ProjectPackageStore.HashFile(model);
        var source = await Save(Detector(new()
        {
            ModelPath = model, ExecutionBackend = YoloExecutionBackends.BuiltInCpu, ExpectedModelSha256 = pinned,
            PythonExecutable = At("private/python.exe"), YoloStudioRoot = At("private/engine")
        }) with { AiProject = new("project-identity", "workspace-identity", At("private/database")) });
        using (var editor = new EditorSession())
        {
            await editor.OpenConfigurationAsync(source);
            Assert.True(StandaloneProject.NeedsAssetRights(editor));
        }
        await File.WriteAllTextAsync(source + ".editor.json", "private layout outside the runtime contract");
        if (Environment.GetEnvironmentVariable("VF_STANDALONE_RELEASE") is { Length: > 0 } release &&
            Environment.GetEnvironmentVariable("VF_STANDALONE_TEST_OUTPUT") is { Length: > 0 } folder)
        {
            using var info = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(release, "component-manifest.json")));
            var runtime = new StandaloneRuntime(release, info.RootElement.GetProperty("source_identity").GetString()!);
            var archive = Path.Combine(folder, "synthetic-model.zip");
            await new StandaloneExporter(runtime).ExportAsync(source, archive, true, true, null, default);
            using var zip = System.IO.Compression.ZipFile.OpenRead(archive);
            Assert.Single(zip.Entries, e => e.Name.EndsWith(".onnx", StringComparison.Ordinal));
            Assert.DoesNotContain(zip.Entries, e => e.Name.EndsWith(".editor.json", StringComparison.Ordinal));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, Target, false, default));
        Assert.False(Directory.Exists(Target));
        var manifest = await StandaloneProject.ExportAsync(source, Target, true, default);
        Assert.Null(manifest.AiProjectId);
        Assert.Null(manifest.AiWorkspaceId);
        var asset = Assert.Single(manifest.Resources);
        Assert.Equal("Model", asset.Kind);
        Assert.Equal(pinned, Assert.Single(asset.Files).Sha256);
        Directory.Move(At("author"), At("unavailable"));
        var imported = Path.Combine(Target, "project.json");
        Assert.False(File.Exists(imported + ".editor.json"));
        Assert.DoesNotContain("private", await File.ReadAllTextAsync(imported));
        using var session = new EditorSession();
        await session.OpenAsync(imported);
        await session.RunAsync();
        Assert.Equal(1, session.CurrentOutputs["detect"]["Count"]);
        File.AppendAllText(At("unavailable/测试.onnx"), "modified");
        Directory.Move(At("unavailable"), At("author"));
        await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, At("stale"), true, default));
        Assert.False(Directory.Exists(At("stale")));
        NoStagingFiles();
    }

    private static ProjectDocument Detector(YoloInferenceOptions model) => new()
    {
        ProjectName = "检测",
        Nodes =
        [
            DemoProjectFactory.Node("input", "GenerateImage", new GenerateImageOptions { Width = 24, Height = 12 }),
            DemoProjectFactory.Node("detect", "YoloInference", model)
        ],
        Connections = [new("input", "Image", "detect", "Image")]
    };

    [Fact]
    public async Task CustomOcrInASubflowRequiresEveryLanguageAndRedistributionPermission()
    {
        var sample = Example("collection-multi-ocr");
        var store = new ProjectStore(BuiltinRegistration.CreateRegistry());
        var project = ProjectResourcePaths.Rebase(await store.LoadAsync(sample), Path.GetDirectoryName(sample)!, At("author"), true);
        var index = project.Nodes.FindIndex(n => n.NodeTypeId == "ForEach");
        var each = project.Nodes[index];
        var options = each.Parameters.Deserialize<ForEachOptions>(JsonDefaults.Options)!;
        var child = options.Body.Nodes.FindIndex(n => n.NodeTypeId == "OCR");
        var languages = Directory.CreateDirectory(At("author/languages")).FullName;
        options.Body.Nodes[child] = options.Body.Nodes[child] with
        {
            Parameters = JsonDefaults.Element(new OcrOptions { Language = "eng+chi_sim", DataPath = languages })
        };
        project.Nodes[index] = each with { Parameters = JsonDefaults.Element(options) };
        var source = await Save(project);
        using var session = new EditorSession();
        await session.OpenConfigurationAsync(source);
        Assert.True(StandaloneProject.NeedsAssetRights(session));
        // Packaging fixtures only. OCR execution is covered separately by the bundled-language example.
        File.WriteAllText(Path.Combine(languages, "eng.traineddata"), "test");
        var missing = await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, Target, true, default));
        Assert.Contains("chi_sim.traineddata", missing.Message);
        File.WriteAllText(Path.Combine(languages, "chi_sim.traineddata"), "test");
        File.WriteAllText(Path.Combine(languages, "private.txt"), "excluded");
        File.WriteAllText(Path.Combine(languages, "private.traineddata"), "not licensed for redistribution");
        await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, Target, false, default));
        var manifest = await StandaloneProject.ExportAsync(source, Target, true, default);
        Assert.Equal(2, Assert.Single(manifest.Resources, r => r.Kind == "OcrLanguage").Files.Count);
        Assert.Empty(Directory.GetFiles(Target, "private.*", SearchOption.AllDirectories));
        Assert.True(File.Exists(Path.Combine(languages, "private.traineddata")));
        NoStagingFiles();
    }

    [Fact]
    public async Task RefusesExternalPythonOrUnresolvedFilesEvenWithPermission()
    {
        var source = await Save(Detector(new() { ModelPath = "absent.onnx" }));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, Target, true, default));
        Assert.Contains("Python", error.Message);
        Assert.Contains("ONNX", error.Message);
        await Save(Detector(new() { ModelPath = "absent.onnx", ExecutionBackend = YoloExecutionBackends.BuiltInCpu }));
        await Assert.ThrowsAsync<FileNotFoundException>(() => StandaloneProject.ExportAsync(source, Target, true, default));
        Assert.False(Directory.Exists(Target));
        NoStagingFiles();
    }

    [Fact]
    public async Task DynamicSourceAndMachineSpecificOutputsRequireCorrectionBeforeDelivery()
    {
        var source = await Save(new ProjectDocument
        {
            Nodes =
            [
                DemoProjectFactory.Node("data", "FileRead", new FileReadOptions { Path = "path.txt" }),
                DemoProjectFactory.Node("input", "ImageInput", new ImageInputParameters())
            ],
            Connections = [new("data", "Text", "input", "FilePath")]
        });
        File.WriteAllText(At("author/path.txt"), "unknown.png");
        await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, Target, false, default));
        await Save(new ProjectDocument
        {
            Nodes =
            [
                DemoProjectFactory.Node("input", "GenerateImage", new GenerateImageOptions()),
                DemoProjectFactory.Node("save", "SaveImage", new SaveImageOptions { OutputDirectory = At("local") })
            ],
            Connections = [new("input", "Image", "save", "Image")]
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, Target, false, default));
        Assert.Contains("Project/outputs", error.Message);
        Assert.False(Directory.Exists(At("local")));
        Assert.False(Directory.Exists(Target));
        NoStagingFiles();
    }

    [Fact]
    public async Task LocalSaveAndReadAreAllowedWithoutWritingDuringExport()
    {
        await StandaloneProject.ExportAsync(Example("image-management-roundtrip"), Target, false, default);
        Assert.False(Directory.Exists(Path.Combine(Target, "outputs")));
        using var session = new EditorSession();
        await session.OpenAsync(Path.Combine(Target, "project.json"));
        await session.RunAsync();
        Assert.All(session.Results, r => Assert.True(r.Status == "Success", r.Error));
        Assert.Single(Directory.GetFiles(Path.Combine(Target, "outputs")));
    }

    [Fact]
    public async Task UndecodableImagePreventsDeliveryAndLeavesNoArchive()
    {
        var source = await Save(new ProjectDocument
        {
            Nodes = [DemoProjectFactory.Node("input", "ImageInput", new ImageInputParameters { Path = "bad.png" })]
        });
        File.WriteAllBytes(At("author/bad.png"), [1, 2]);
        await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, Target, false, default));
        Assert.False(Directory.Exists(Target));
        NoStagingFiles();
    }

    [Fact]
    public void HardwareWarningsAreGroupedByDependencyWithoutOpeningAnyConnections()
    {
        var project = new ProjectDocument
        {
            Nodes =
            [
                DemoProjectFactory.Node("ethernet", "TcpCommunication", new { }),
                DemoProjectFactory.Node("plc", "ModbusCommunication", new ModbusCommunicationOptions { Transport = ModbusTransport.Tcp }),
                DemoProjectFactory.Node("com", "ModbusCommunication", new ModbusCommunicationOptions { Transport = ModbusTransport.Rtu }),
                DemoProjectFactory.Node("arm", "Ros2ReadState", new { }),
                DemoProjectFactory.Node("inactive", "CameraInput", new CameraInputParameters()) with { IsEnabled = false }
            ]
        };
        var notices = StandaloneProject.GetMachineRequirements(project);
        Assert.Equal(3, notices.Count);
        Assert.Contains(notices, n => n.Contains("ROS 2"));
        Assert.DoesNotContain(notices, n => n.Contains("SDK"));
    }

    [Fact]
    public async Task HardwareIsDeclaredWithoutCaptureAndPrivateOptionsAreRejected()
    {
        var source = await Save(new ProjectDocument
        {
            Nodes = [DemoProjectFactory.Node("camera", "CameraInput", new CameraInputParameters { DeviceId = "offline-test" })]
        });
        var manifest = await StandaloneProject.ExportAsync(source, Target, false, default);
        Assert.Contains("SDK", Assert.Single(manifest.MachineRequirements));
        await Save(new ProjectDocument
        {
            Nodes = [DemoProjectFactory.Node("camera", "CameraInput", new CameraInputParameters
            {
                DeviceId = "offline-test", Options = new()
                {
                    Parameters = new Dictionary<string, JsonElement> { ["install"] = JsonDefaults.Element(At("private/sdk.dll")) }
                }
            })]
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => StandaloneProject.ExportAsync(source, At("rejected"), false, default));
        Assert.DoesNotContain(At("private"), error.Message);
        Assert.False(Directory.Exists(At("rejected")));
        NoStagingFiles();
    }

    [Fact]
    public async Task CancellationAndNameConflictsNeverTouchExistingDirectories()
    {
        var source = Example("basic");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StandaloneProject.ExportAsync(source, Target, false, new(true)));
        Assert.False(Directory.Exists(Target));
        Directory.CreateDirectory(Target);
        var original = Path.Combine(Target, "project.json");
        File.WriteAllText(original, "keep");
        await Assert.ThrowsAsync<IOException>(() => StandaloneProject.ExportAsync(source, Target, true, default));
        Assert.Equal("keep", File.ReadAllText(original));
        NoStagingFiles();
    }

    public void Dispose() => _root.Delete(true);
}

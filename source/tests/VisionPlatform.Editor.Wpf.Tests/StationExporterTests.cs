using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using VisionForge.SDK;
using VisionPlatform.Contracts.Build;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class StationExporterTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("vf-sdk-");
    private string At(string relative) => Path.Combine(_temp.FullName, relative);
    private static readonly StationOptions Options = new() { DecisionId = "decision" };
    public void Dispose() => _temp.Delete(true);

    [Theory]
    [InlineData("cutting-host.bin", true)]
    [InlineData("VisionPlatform.Console.exe", true)]
    [InlineData("StationKit/Examples/Python/Station.py", true)]
    [InlineData("StationKit/Examples/C++/main.cpp", true)]
    [InlineData("StationKit/Examples/Wpf/.env.cs", false)]
    [InlineData("StationKit/Examples/Wpf/.env", false)]
    [InlineData("StationKit/Examples/Wpf/obj/File.cs", false)]
    [InlineData("StationKit/Examples/Wpf/.tmp/secret.cs", false)]
    [InlineData("StationKit/Examples/Wpf/../../other.txt", false)]
    [InlineData("StationKit/Examples/Wpf/private.dll", false)]
    [InlineData("StationKit/Examples/Python/debug.py", false)]
    [InlineData("VisionStudio.exe", false)]
    [InlineData("standalone-host.bin", false)]
    public void StationFileSelection(string relative, bool expected) =>
        Assert.Equal(expected, StandaloneRuntime.IsStationFile(relative));

    private string Demo(bool segments = false)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "VisionPlatform.sln"))) folder = folder.Parent;
        var source = Path.Combine(folder!.FullName, "docs", "VF-AI", "demo");
        var demo = JsonSerializer.Deserialize<ProjectDocument>(File.ReadAllText(Path.Combine(source, "project.json")), JsonDefaults.Options)!;
        Directory.CreateDirectory(At("author/anchors"));
        File.Copy(Path.Combine(source, "input.png"), At("author/anchors/fixed.png"));
        var inputIndex = demo.Nodes.FindIndex(n => n.NodeId == "input");
        demo.Nodes[inputIndex] = demo.Nodes[inputIndex] with
        {
            Parameters = JsonDefaults.Element(new ImageInputParameters { Path = At("author/private field image.png") })
        };
        demo.Nodes.Add(new("ref", "VirtualCamera", "Reference", JsonDefaults.Element(new VirtualCameraParameters { FolderPath = "anchors" })));
        if (segments)
        {
            foreach (var id in new[] { "reg", "scan", "quality", "count", "ng" })
            {
                demo.Nodes.Add(new(id, "ImageDisplay", id, JsonDefaults.Element(new ImageDisplayParameters())));
                demo.Connections.Add(new("input", "Image", id, "Image"));
            }
            File.WriteAllText(At("author/segments.csv"), "index,limit,zone,x,y,width_px,height_px,angle_deg\n0,IN,A1,1,2,3,4,0\n");
        }
        File.WriteAllText(At("author/project.json"), JsonSerializer.Serialize(demo, JsonDefaults.Options));
        return At("author/project.json");
    }

    // The fixture runs no executables. The release hook below exercises the same exporter with a verified runtime.
    private StandaloneRuntime Install()
    {
        var entries = new List<object>();
        foreach (var file in StandaloneRuntime.StationRequired.Concat(new[]
        {
            "StationKit/Examples/Python/Station.py", "StationKit/Examples/Wpf/.env", "standalone-host.bin", "machine-v1.json"
        }))
        {
            var path = At("install/" + file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var content = file switch
            {
                "component-manifest.json" => JsonSerializer.Serialize(new { product_version = ProductBuild.Version, source_identity = "test" }),
                "VisionStudio.runtimeconfig.json" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.WindowsDesktop.App"}]}}""",
                "VisionPlatform.Console.runtimeconfig.json" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App"}]}}""",
                _ => "fixture " + file
            };
            File.WriteAllText(path, content);
            var bytes = File.ReadAllBytes(path);
            entries.Add(new { path = file, bytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
        }
        File.WriteAllText(At("install/unlisted.dll"), "private");
        File.WriteAllText(At("install/file-sha256.json"), JsonSerializer.Serialize(entries));
        return new(At("install"), "test");
    }

    [Fact]
    public async Task ExportFromVerifiedRelease()
    {
        string? Env(string suffix) => Environment.GetEnvironmentVariable("VF_STATION_" + suffix);
        var release = Env("RELEASE");
        var project = Env("PROJECT") ?? Demo();
        var destination = Env("TEST_OUTPUT") ?? At("客户 SDK (x64)");
        var options = Options with { InputId = Env("INPUT") ?? "input", DecisionId = Env("DECISION") ?? "decision", OverlayId = Env("OVERLAY") };
        var original = await File.ReadAllBytesAsync(project);
        StandaloneRuntime runtime;
        if (string.IsNullOrEmpty(release)) runtime = Install();
        else
        {
            using var component = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(release, "component-manifest.json")));
            runtime = new(release, component.RootElement.GetProperty("source_identity").GetString()!);
        }
        if (string.IsNullOrEmpty(release))
        {
            // Fixture binaries are inert. Exercise file selection here, never publish this directory.
            Directory.CreateDirectory(destination);
            await StationExporter.StageAsync(runtime, project, destination, options, false, null, default);
        }
        else
        {
            var reference = Env("SAMPLE") ?? (Env("PROJECT") == null ? At("author/anchors/fixed.png") : null);
            await StationExporter.ExportWithRuntimeAsync(runtime, project, destination, options, false, null,
                default, reference);
        }
        string FileAt(string relative) => Path.Combine(destination, relative);
        Assert.Equal(original, await File.ReadAllBytesAsync(project));
        var normalized = JsonSerializer.Deserialize<ProjectDocument>(File.ReadAllText(FileAt("Project/project.json")), JsonDefaults.Options)!;
        Assert.Equal("", normalized.Nodes.Single(n => n.NodeId == options.InputId).Parameters.GetProperty("Path").GetString());
        Assert.Null(normalized.AiProject);
        foreach (var file in new[] { "CuttingWorker.exe", "StationTest.exe", "Runtime/VisionForge.Viewer.dll",
            "Runtime/VisionPlatform.Console.exe", "VisionForge.Viewer.dll",
            "Runtime/VisionForge.SDK.dll", "Examples/Wpf/Wpf.csproj", "Examples/WinForms/WinForms.csproj", "station.json", "README.md" })
            Assert.True(File.Exists(FileAt(file)), file);
        Assert.Equal(File.ReadAllBytes(FileAt("VisionForge.SDK.dll")), File.ReadAllBytes(FileAt("Runtime/VisionForge.SDK.dll")));
        var actual = JsonSerializer.Deserialize<StationOptions>(File.ReadAllText(FileAt("station.json")), StationProtocol.Json);
        var hasSegments = SegmentMap.Applies(project, normalized.Nodes.Where(n => n.IsEnabled).Select(n => n.NodeId));
        Assert.Equal(options with { SegmentInspection = hasSegments }, actual);
        Assert.Equal(hasSegments, File.Exists(FileAt("Project/segments.csv")));
        foreach (var file in new[] { "启动检测.exe", "Start inspection.exe", "Runtime/machine-v1.json", "Runtime/unlisted.dll", "Examples/Wpf/.env" })
            Assert.False(File.Exists(FileAt(file)));
        if (Env("PROJECT") == null)
        {
            Assert.DoesNotContain("private field image", File.ReadAllText(FileAt("Project/project.json")));
            Assert.Equal("fixed.png", Path.GetFileName(Directory.EnumerateFiles(FileAt("Project"), "*.png", SearchOption.AllDirectories).Single()));
        }
    }

    [Fact]
    public async Task NoNamedFieldsStillRequiresAStandardImageBeforePublish()
    {
        var project = Demo();
        var runtime = Install();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StationExporter.ExportWithRuntimeAsync(runtime, project, At("out"), Options, false, null, default));
        Assert.False(Directory.Exists(At("out")));
        Assert.Empty(_temp.EnumerateDirectories(".vf-*"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, null)]
    public void PreflightChecksExpectedVerdictEvenWithoutNamedFields(bool? expected, bool? decision)
    {
        var options = Options with { DecisionId = expected.HasValue ? "decision" : null };
        var result = new InspectionResult { Success = true, IsOk = decision };
        StationExporter.VerifyResult(options, result, expected);
        Assert.Throws<InvalidDataException>(() => StationExporter.VerifyResult(options, result with { Success = false }, expected));
        Assert.Throws<InvalidDataException>(() => StationExporter.VerifyResult(options, result with { IsOk = decision != true }, expected));
        if (expected.HasValue)
        {
            Assert.Throws<InvalidDataException>(() => StationExporter.VerifyResult(options, result with { IsOk = null }, expected));
            Assert.Throws<InvalidDataException>(() => StationExporter.VerifyResult(options, result with { IsOk = null }, null));
        }
    }

    [Fact]
    public async Task HiddenSourceFilesAndCameraSequencesCannotLeakThroughTheProjectPackage()
    {
        var project = Demo();
        var runtime = Install();
        Task Export() => StationExporter.ExportWithRuntimeAsync(runtime, project, At("target"), Options, false, null, default);
        var document = JsonSerializer.Deserialize<ProjectDocument>(File.ReadAllText(project), JsonDefaults.Options)!;
        document.Nodes.Add(new NodeSpecification("old", "ImageInput", "Previous part",
            JsonDefaults.Element(new ImageInputParameters { Path = "anchors/fixed.png" })) { IsEnabled = false });
        File.WriteAllText(project, JsonSerializer.Serialize(document, JsonDefaults.Options));
        await Assert.ThrowsAsync<InvalidDataException>(Export);
        document.Nodes.RemoveAt(document.Nodes.Count - 1);
        File.WriteAllText(project, JsonSerializer.Serialize(document, JsonDefaults.Options));
        File.Copy(At("author/anchors/fixed.png"), At("author/anchors/unrelated.png"));
        await Assert.ThrowsAsync<InvalidDataException>(Export);
        Assert.False(Directory.Exists(At("target")));
        Assert.Empty(_temp.EnumerateDirectories(".vf-*"));
    }

    [Fact]
    public async Task SegmentTableMustValidateAndCannotBeSilentlyOmitted()
    {
        var path = Demo(segments: true);
        var runtime = Install();
        Task Export(string name) => StationExporter.ExportWithRuntimeAsync(runtime, path, At(name), Options, false, null, default);
        Directory.CreateDirectory(At("First"));
        await StationExporter.StageAsync(runtime, path, At("First"), Options, false, null, default);
        Assert.True(JsonSerializer.Deserialize<StationOptions>(File.ReadAllText(At("First/station.json")), StationProtocol.Json)!.SegmentInspection);
        Assert.Equal(File.ReadAllText(At("author/segments.csv")), File.ReadAllText(At("First/Project/segments.csv")));
        await Assert.ThrowsAsync<IOException>(() => Export("First"));
        File.AppendAllText(At("author/segments.csv"), "private text\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => Export("Invalid"));
        Assert.False(Directory.Exists(At("Invalid")));
        Assert.Empty(_temp.EnumerateDirectories(".vf-*"));
    }

    [Fact]
    public async Task RejectDamagedWorkerAndCancelWithoutLeavingFiles()
    {
        var project = Demo();
        var runtime = Install();
        Task Export(CancellationToken ct, IProgress<string>? progress = null) =>
            StationExporter.ExportWithRuntimeAsync(runtime, project, At("target"), Options, false, progress, ct);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Export(cancel.Token, new CancelCopy(cancel)));
        var path = At("install/cutting-host.bin");
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 1;
        File.WriteAllBytes(path, bytes);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Export(default));
        Assert.Contains("cutting-host.bin", error.Message);
        Assert.False(Directory.Exists(At("target")));
        Assert.Empty(_temp.EnumerateDirectories(".vf-*"));
    }

    private sealed class CancelCopy(CancellationTokenSource stop) : IProgress<string>
    {
        public void Report(string value) { if (value.Contains('%')) stop.Cancel(); }
    }
}

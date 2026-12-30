using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Core.Tests;

public sealed class CalibrationPackageCompatibilityTests
{
    [Theory]
    [InlineData("calibration-color", "LoadColorCalibration", "ColorCalibration")]
    [InlineData("calibration-camera", "LoadCameraCalibration", "CameraCalibration")]
    [InlineData("calibration-workbench", "LoadEyeToHandCalibration", "EyeToHandCalibration")]
    public async Task CalibrationTravelsWithProjectAndChangedContentsAreRejected(string example, string type, string kind)
    {
        var directory = Directory.CreateTempSubdirectory("vision-calibration-package-");
        try
        {
            var source = FindExample(example);
            var sourceHash = ProjectPackageStore.HashFile(source);
            var registry = BuiltinRegistration.CreateRegistry();
            var store = new ProjectStore(registry);
            var packageStore = new ProjectPackageStore(registry);
            var package = Path.Combine(directory.FullName, example + ".vspkg");
            var exported = await packageStore.ExportAsync(source, package);
            var calibration = Assert.Single(exported.Resources, resource => resource.Kind == kind);
            var calibrationFile = Assert.Single(calibration.Files);
            Assert.True(calibration.Included);
            if (kind is "CameraCalibration" or "EyeToHandCalibration")
                Assert.Contains("姿态覆盖未知", Assert.Single(exported.MachineRequirements));
            Assert.Equal(sourceHash, ProjectPackageStore.HashFile(source));

            var destination = Path.Combine(directory.FullName, "relocated-inspection");
            var imported = await packageStore.ImportAsync(package, new(destination, "Relocated calibration"));
            var project = await store.LoadAsync(imported);
            var node = Assert.Single(project.Nodes, node => node.NodeTypeId == type);
            var relative = node.Parameters.GetProperty("Path").GetString()!;
            Assert.False(Path.IsPathRooted(relative));
            Assert.Equal(calibration.PortablePath, relative);
            Assert.Equal(calibrationFile.Sha256, node.Parameters.GetProperty("ExpectedSha256").GetString());

            using var session = new EditorSession(registry);
            await session.OpenAsync(imported);
            await session.RunAsync();
            Assert.NotEmpty(session.Results);
            Assert.All(session.Results, row => Assert.True(row.Status == "Success", $"{row.NodeId}: {row.Error}"));

            if (kind == "EyeToHandCalibration")
            {
                var copyDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "save-as"));
                var copy = Path.Combine(copyDirectory.FullName, "project.json");
                await session.SaveAsync(copy);
                var copiedProject = await store.LoadAsync(copy);
                var copiedReference = Assert.Single(copiedProject.Nodes, item => item.NodeTypeId == type).Parameters.GetProperty("Path").GetString()!;
                Assert.Equal(Path.GetFullPath(Path.Combine(destination, relative)), ProjectStore.ResolveResourcePath(copyDirectory.FullName, copiedReference));
                await session.OpenAsync(copy);
                await session.RunAsync();
                Assert.All(session.Results, row => Assert.True(row.Status == "Success", $"{row.NodeId}: {row.Error}"));
                await session.OpenAsync(imported);
            }

            var calibrationPath = Path.Combine(destination, relative);
            await File.AppendAllTextAsync(calibrationPath, "\n");
            var rejected = Path.Combine(directory.FullName, "modified.vspkg");
            await Assert.ThrowsAsync<InvalidDataException>(() => packageStore.ExportAsync(imported, rejected));
            Assert.False(File.Exists(rejected));
            await session.RunAsync();
            Assert.Contains(session.Results, row => row.NodeId == node.NodeId && row.Status == "Failed");
            Assert.Equal(sourceHash, ProjectPackageStore.HashFile(source));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string FindExample(string example)
    {
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            var path = Path.Combine(root.FullName, "Examples", example, "project.json");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException($"Missing example project: {example}");
    }
}

using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Contracts.Build;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Localization;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class StandaloneExportTests
{
    [Theory]
    [InlineData("RuntimeHost.cs", false)]
    [InlineData("VisionStudio.exe", false)]
    [InlineData("VisionForge.exe", false)]
    [InlineData("VisionPlatform.Console.dll", false)]
    [InlineData("VisionPlatform.BoqWorker.exe", true)]
    [InlineData("private/Machine.dll", false)]
    [InlineData("tessdata/custom.traineddata", false)]
    [InlineData("x64/../private.dll", false)]
    [InlineData("licenses/../../notes.txt", false)]
    [InlineData("zh-Hans/PresentationCore.resources.dll", true)]
    [InlineData("standalone-host.bin", true)]
    [InlineData("workspace-state.json", false)]
    [InlineData("project.pt", false)]
    public void RuntimeInventoryIsNarrow(string path, bool include) =>
        Assert.Equal(include, StandaloneRuntime.IsRuntimeFile(path));

    [Fact]
    public async Task FolderMovesWithoutSourceFilesAndCannotOverwriteExistingOutput()
    {
        using var f = new Fixture();
        var exporter = f.TestExporter();
        var target = f.PathFor("ready");
        var result = await exporter.ExportAsync(f.Project, target, false, false, null, default);
        Assert.Equal(1, result.Resources);
        Assert.True(File.Exists(Path.Combine(target, result.Launcher)));
        Assert.False(File.Exists(Path.Combine(target, "Runtime", "private.db")));
        Assert.False(File.Exists(Path.Combine(target, "Runtime", "unlisted.dll")));
        Assert.False(File.Exists(Path.Combine(target, "Runtime", "VisionStudio.exe")));
        await Assert.ThrowsAsync<IOException>(() => exporter.ExportAsync(f.Project, target, false, false, null, default));
        Directory.Move(f.PathFor("source"), f.PathFor("gone"));
        var moved = f.PathFor("离线 测试");
        Directory.Move(target, moved);
        var runtime = Path.Combine(moved, "Runtime");
        File.Delete(Path.Combine(runtime, StandaloneRuntime.LanguageFile));
        Assert.True(StandaloneRuntime.IsCustomerHost(runtime, Path.Combine(moved, "renamed.exe")));
        Assert.False(StandaloneRuntime.IsCustomerHost(runtime, Path.Combine(runtime, "VisionStudio.exe")));
        await RunRelocated(Path.Combine(moved, "Project", "project.json"));
    }

    [Fact]
    public async Task TestExtractionChecksTheExportedArchiveBeforeOpeningIt()
    {
        using var f = new Fixture();
        var path = f.PathFor("独立检测.zip");
        var result = await f.TestExporter().ExportAsync(f.Project, path, true, false, null, default);
        var extracted = await result.ExtractForTestAsync(f.Root, default);
        Assert.True(File.Exists(Path.Combine(extracted, result.Launcher)));
        await RunRelocated(Path.Combine(extracted, "Project", "project.json"));
        await File.AppendAllTextAsync(path, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => result.ExtractForTestAsync(f.Root, default));
    }

    [Fact]
    public async Task RuntimeDamageOrCancellationDoesNotLeaveDeliverables()
    {
        using var f = new Fixture();
        var exporter = f.TestExporter();
        var target = f.PathFor("customer.zip");
        using var stop = new CancellationTokenSource();
        var progress = new CancelDuringCopy(stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            exporter.ExportAsync(f.Project, target, true, false, progress, stop.Token));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.EnumerateDirectories(f.Root, ".vf-*"));
        var host = f.PathFor("installation/standalone-host.bin");
        var bytes = await File.ReadAllBytesAsync(host);
        bytes[0] ^= 1;
        await File.WriteAllBytesAsync(host, bytes);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            exporter.ExportAsync(f.Project, target, true, false, null, default));
        Assert.Contains("standalone-host.bin", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.EnumerateDirectories(f.Root, ".vf-*"));
        await File.WriteAllTextAsync(target, "existing");
        await Assert.ThrowsAsync<IOException>(() => exporter.ExportAsync(f.Project, target, true, false, null, default));
        Assert.Equal("existing", await File.ReadAllTextAsync(target));
    }

    private sealed class CancelDuringCopy(CancellationTokenSource source) : IProgress<string>
    {
        public void Report(string value) { if (value.Contains('%')) source.Cancel(); }
    }

    [Fact]
    public void ExportDialogCreatesMovableZipWithSavedProjectAndNoEditorState() => OnUi(async () =>
    {
        using var f = new Fixture();
        using var session = new EditorSession();
        await session.OpenConfigurationAsync(f.Project);
        var release = Environment.GetEnvironmentVariable("VF_STANDALONE_RELEASE");
        var output = Environment.GetEnvironmentVariable("VF_STANDALONE_TEST_OUTPUT");
        StandaloneRuntime runtime;
        if (string.IsNullOrEmpty(release)) runtime = f.TestRuntime();
        else
        {
            using var component = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(release, "component-manifest.json")));
            runtime = new(release, component.RootElement.GetProperty("source_identity").GetString()!);
        }
        var window = new StandaloneExportWindow(session, runtime) { ShowInTaskbar = false, Left = -20000, Top = -20000 };
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(window.Zip.IsChecked);
            Assert.Equal(Visibility.Collapsed, window.Rights.Visibility);
            if (output is not null) Capture(window, Path.Combine(output, "export.png"));
            var zip = Path.Combine(output ?? f.Root, "demo.zip");
            await window.ExportToAsync(zip);
            Assert.True(File.Exists(zip), window.Notice.Text);
            Assert.Equal(zip, window.CompletedPath.Text);
            if (output is not null) Capture(window, Path.Combine(output, "success.png"));
            using (var archive = ZipFile.OpenRead(zip))
            {
                Assert.NotNull(archive.GetEntry("启动检测.exe"));
                Assert.NotNull(archive.GetEntry("Project/project.json"));
                Assert.NotNull(archive.GetEntry("Runtime/hostfxr.dll"));
                Assert.NotNull(archive.GetEntry("Runtime/PresentationFramework.dll"));
                Assert.DoesNotContain(archive.Entries, e => e.FullName.EndsWith(".vspkg")
                    || e.FullName.EndsWith("VisionStudio.exe") || e.FullName.EndsWith(".py"));
            }
            Directory.Move(f.PathFor("source"), f.PathFor("moved away"));
            var moved = f.PathFor("移动至客户目录");
            ZipFile.ExtractToDirectory(zip, moved);
            var project = Path.Combine(moved, "Project", "project.json");
            await RunRelocated(project);
            if (output != null) await CaptureCustomerWindow(project, output);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ChangedProjectCannotExportThePreviousSelection() => OnUi(async () =>
    {
        using var f = new Fixture();
        using var session = new EditorSession();
        await session.OpenConfigurationAsync(f.Project);
        var window = new StandaloneExportWindow(session, f.TestRuntime());
        try
        {
            await session.NewAsync();
            await window.ExportToAsync(f.PathFor("stale.zip"));
            Assert.False(File.Exists(f.PathFor("stale.zip")));
            Assert.Equal(UiText.Current["PackageSaveBeforeExport"], window.Notice.Text);
        }
        finally { window.Close(); }
    });

    private static async Task RunRelocated(string path)
    {
        using var session = new EditorSession();
        await session.OpenConfigurationAsync(path);
        await session.RunAsync();
        Assert.All(session.Nodes, node => Assert.Equal("Success", node.Status));
        Assert.Equal(3, session.CurrentOutputs.Values.SelectMany(o => o).Single(k => k.Key == "BlobCount").Value);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("vf-portable-test-").FullName;
        public string PathFor(string relative) => Path.Combine(Root, relative);
        public string Project => PathFor("source/project.json");
        public Fixture()
        {
            var repo = new DirectoryInfo(AppContext.BaseDirectory);
            while (repo != null && !File.Exists(Path.Combine(repo.FullName, "VisionPlatform.sln"))) repo = repo.Parent;
            var demo = Path.Combine(repo!.FullName, "docs", "VF-AI", "demo");
            Directory.CreateDirectory(PathFor("source"));
            foreach (var name in new[] { "project.json", "input.png" })
                File.Copy(Path.Combine(demo, name), PathFor("source/" + name));
        }

        public StandaloneExporter TestExporter() => new(TestRuntime());

        // No binary in this fixture is executed. The optional release path above exercises a real build.
        public StandaloneRuntime TestRuntime()
        {
            var install = PathFor("installation");
            var files = new List<object>();
            foreach (var file in StandaloneRuntime.Required.Append("VisionStudio.exe").Append("private.db"))
            {
                var path = Path.Combine(install, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var content = file switch
                {
                    "component-manifest.json" => JsonSerializer.Serialize(new { product_version = ProductBuild.Version, source_identity = "test" }),
                    "VisionStudio.runtimeconfig.json" => """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.WindowsDesktop.App"}]}}""",
                    _ => "Test " + file
                };
                File.WriteAllText(path, content);
                var bytes = File.ReadAllBytes(path);
                files.Add(new { path = file, bytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
            }
            File.WriteAllText(Path.Combine(install, "file-sha256.json"), JsonSerializer.Serialize(files));
            File.WriteAllText(Path.Combine(install, "unlisted.dll"), "unlisted");
            return new(install, "test");
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    private static async Task CaptureCustomerWindow(string project, string output)
    {
        var window = new StandaloneRunWindow(project)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, Left = -20000, Top = -20000
        };
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await window.Operation;
            Assert.True(window.RunButton.IsEnabled);
            window.RunButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await window.Operation;
            await window.Viewport.DrainAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("OK", window.Verdict.Text);
            Capture(window, Path.Combine(output, "customer.png"));
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var width = content.ActualWidth + content.Margin.Left + content.Margin.Right;
        var height = content.ActualHeight + content.Margin.Top + content.Margin.Bottom;
        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Open(path, FileMode.CreateNew);
        encoder.Save(stream);
    }

    private static void OnUi(Func<Task> run)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                var prior = UiText.Current.Language;
                try { UiText.Current.SetLanguage("zh-CN"); await run(); }
                catch (Exception error) { failure = error; }
                finally { UiText.Current.SetLanguage(prior); dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(3)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

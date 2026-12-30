using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using VisionPlatform.Contracts.Deployment;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Examples;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Workspace;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Plugins.Samples;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class DeploymentLocalizationTests
{
    [Fact]
    public void SwitchingLanguageReusesTheSetupReportAndPreservesMachinePaths() => OnUi(async root =>
    {
        var window = new SetupWindow(new MachineConfigurationStore(Path.Combine(root, "machine.json")));
        try
        {
            var config = new MachineConfiguration
            {
                DataDirectory = Path.Combine(root, "数据", "Success"), CacheDirectory = Path.Combine(root, "cache"),
                LogDirectory = Path.Combine(root, "logs"), TrainingEnabled = false, DetectionPython = "", DetectionComponentRoot = ""
            };
            window.SetConfiguration(config);
            Show(window);
            await window.CheckAsync();
            var report = Assert.IsType<Core.Deployment.SetupReport>(window.Report);
            var notice = (TextBlock)window.FindName("Notice");
            var results = (ListView)window.FindName("Results");
            Assert.Contains("检查完成", notice.Text);
            await Switch(window, "en-US");
            Assert.Contains("Checks complete", notice.Text);
            Assert.Contains("Core inspection", Text(results));
            Assert.Contains("Core features", Text(results));
            await Switch(window, "zh-CN");
            Assert.Contains("核心检测平台", Text(results));
            Assert.Contains("检查完成", notice.Text);
            Assert.Same(report, window.Report);
            Assert.Equal(config.DataDirectory, window.Configuration.DataDirectory);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void PackageRowsAndPreflightRefreshWithoutChangingExternalReferences() => OnUi(async root =>
    {
        using var session = new EditorSession();
        var window = new ProjectPackageWindow(session, () => Task.FromResult(false));
        try
        {
            const string projectName = "Image · Success";
            var source = Path.Combine(root, "project.json");
            var folder = Directory.CreateDirectory(Path.Combine(root, "VirtualFolder")).FullName;
            File.WriteAllBytes(Path.Combine(folder, "Failed.pgm"), "P5\n2 2\n255\nABCD"u8.ToArray());
            await new ProjectStore(session.Registry).SaveAsync(source, new ProjectDocument
            {
                ProjectName = projectName,
                Nodes = [new("camera", "VirtualCamera", "Camera", JsonDefaults.Element(new VirtualCameraParameters { FolderPath = folder }))]
            });
            var package = Path.Combine(root, "camera.vspkg");
            await new ProjectPackageStore(session.Registry).ExportAsync(source, package, new() { IncludeVirtualImages = false });
            Show(window);
            await window.PreflightAsync(package);
            var inspection = window.Inspection;
            var grid = (DataGrid)window.FindName("ResourceGrid");
            var summary = (TextBlock)window.FindName("InspectionSummary");
            var row = Assert.Single(window.ResourceRows);
            row.RelocationPath = folder;
            await Switch(window, "en-US");
            Assert.Contains("Virtual camera images", Text(grid));
            Assert.Contains("case-sensitive", summary.Text);
            await Switch(window, "zh-CN");
            Assert.Contains("虚拟相机图片", Text(grid));
            Assert.Contains("需外部定位", Text(grid));
            Assert.Contains("含大小写", summary.Text);
            Assert.Equal("VirtualFolder", row.Kind);
            Assert.Contains("Failed.pgm", row.Name);
            Assert.Equal(folder, row.RelocationPath);
            Assert.Equal(projectName, ((TextBox)window.FindName("ImportName")).Text);
            Assert.Same(inspection, window.Inspection);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ExampleChecksUseLabelsButKeepOcrValuesAndNodeIds() => OnUi(_ =>
    {
        var status = new ExampleCheck("Success", "$status", JsonDefaults.Element("Skipped"));
        var text = new ExampleCheck("result", "Text", JsonDefaults.Element("Skipped"));
        var count = new ExampleCheck("input", "BlobCount", JsonDefaults.Element(3), 0.1);
        Assert.Contains("Success · 运行状态 = 已跳过", ExampleText.Expected(status));
        Assert.Contains("\"Skipped\"", ExampleText.Expected(text));
        Assert.Contains("目标数量", ExampleText.Expected(count));
        Assert.Equal("虚拟相机 · 模板匹配 · 感兴趣区域", ExampleText.Tags("VirtualCamera · 模板匹配 · ROI · 第四阶段C"));
        Assert.Equal("VirtualCamera · 我的自定义标签", ExampleText.Tags("VirtualCamera · 我的自定义标签"));
        Assert.Contains("执行失败", ExampleText.Message("未通过 · result.$status 实际=Failed，预期=\"Success\""));
        UiText.Current.SetLanguage("en-US");
        Assert.Equal("Success · Execution status = Skipped", ExampleText.Expected(status));
        Assert.Contains("Actual", ExampleText.Message("未通过 · result.$status 实际=Failed，预期=\"Success\""));
        Assert.Equal("Image processing · Offline · Synthetic images", UiText.Get("图像处理 · 离线 · 合成图"));
        return Task.CompletedTask;
    });

    [Fact]
    public void StructuredReportsTranslateOnlyKnownFieldsAndLeaveRawContentIntact() => OnUi(_ =>
    {
        const string log = "Failed · 自定义 · Success · 3.541 ms · 尚无判定输出";
        const string identity = "视构 VisionForge 1.2.3\n.NET 10\nabcdef · clean\n源码清单 SHA256：0011\n程序目录：D:\\我的目录\\Failed";
        Assert.Equal("Failed · 自定义 · 成功 · 3.541 ms · 尚无判定输出", WorkspaceDisplayExtension.Format("Message", log));
        Assert.Equal("已发送 · 消息已发送。", WorkspaceDisplayExtension.Format("CommunicationStatus", "Sent · Message sent."));
        Assert.Equal("Sent · custom status", WorkspaceDisplayExtension.Format("Message", "Sent · custom status"));
        Assert.Contains("虚拟相机图片", DeploymentText.Detail("外部资源尚未重定位：r0001 (VirtualFolder)。"));
        UiText.Current.SetLanguage("en-US");
        Assert.Contains("Application folder · D:\\我的目录\\Failed", WorkspaceDisplayExtension.Format("Version", identity));
        Assert.Contains("Use an absolute path", DeploymentText.Detail("训练 Python尚未配置。\n训练工作区必须是完整绝对路径。"));
        Assert.Contains("paired images", DeploymentText.Detail("虚拟相机共 6000 张，2,495.3 MiB。多路虚拟相机超出单包限制。请保留各路配对关系，按批次另存工程副本后导出。"));
        Assert.Equal("Failed · 自定义 · Success · 3.541 ms · No decision output", WorkspaceDisplayExtension.Format("Message", log));
        Assert.Equal("Sent · Message sent.", WorkspaceDisplayExtension.Format("CommunicationStatus", "Sent · Message sent."));
        var model = DeploymentText.Detail("部署schema1；输入640；类别2；SHA256 abc123。实际ONNX输入 [1,3,640,640] / CPUExecutionProvider；未执行推理。");
        Assert.Contains("SHA256 abc123", model);
        Assert.Contains("[1,3,640,640] / CPUExecutionProvider", model);
        Assert.Contains("No inference", model);
        return Task.CompletedTask;
    });

    private static string Text(DependencyObject element) => element is TextBlock text ? new TextRange(text.ContentStart, text.ContentEnd).Text :
        string.Join(" ", Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(element)).Select(i => Text(VisualTreeHelper.GetChild(element, i))));

    private static void Show(Window window)
    {
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Show();
    }

    private static async Task Switch(Window window, string language)
    {
        UiText.Current.SetLanguage(language);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static void OnUi(Func<string, Task> run)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    var language = UiText.Current.Language;
                    var root = Directory.CreateTempSubdirectory("vision-deploy-ui-");
                    try { UiText.Current.SetLanguage("zh-CN"); await run(root.FullName); }
                    finally { UiText.Current.SetLanguage(language); root.Delete(true); }
                }
                catch (Exception error) { failure = error; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

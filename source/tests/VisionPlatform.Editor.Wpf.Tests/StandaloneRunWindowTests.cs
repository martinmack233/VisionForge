using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using VisionForge.SDK;
using VisionPlatform.AI.Inspection;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class StandaloneRunWindowTests
{
    [Fact]
    public void OpeningDoesNotRunAndF5UsesOnlyTheCurrentProduct() => Sta(async folder =>
    {
        var graph = InspectionDemo.Graph() with { ProjectName = "工件表面检测" };
        var path = SaveProject(folder, graph);
        var bytes = File.ReadAllBytes(path);
        var image = Path.Combine(folder, "P04-A.png");
        SaveSample(image, "dent");
        await WithWindow(path, async window =>
        {
            Assert.Equal(graph.ProjectName, window.ProjectTitle.Text);
            Assert.Equal("准备就绪", window.Status.Text);
            Assert.Equal("—", window.Verdict.Text);
            Assert.True(window.RunButton.IsEnabled);
            Assert.Equal(5, window.Operators.Items.Count);
            Assert.Null(window.Viewport.SourceImage);
            Assert.False(window.Viewport.IsRoiEditingEnabled);
            Assert.Equal(Visibility.Collapsed, window.SafetyPanel.Visibility);

            Press(window, Key.F5);
            Assert.False(window.RunButton.IsEnabled);
            var running = window.Operation;
            Press(window, Key.F5);
            Assert.Same(running, window.Operation);
            await running;
            Assert.Equal("运行完成", window.Status.Text);
            Assert.Equal("NG", window.Verdict.Text);
            Assert.NotNull(window.Viewport.SourceImage);
            Assert.Equal(Visibility.Collapsed, window.Alert.Visibility);
            await window.Viewport.WaitForDisplayAsync();
            Assert.True(window.Viewport.PreviewWidth > 0);
            Assert.NotEmpty(window.Viewport.Overlays!);
            Assert.Contains("筛选后目标", window.Images.Text);

            Click(window.LanguageButton);
            Assert.Equal("Run complete", window.Status.Text);
            Assert.Equal("NG", window.Verdict.Text);
            Assert.Equal(graph.ProjectName, window.ProjectTitle.Text);
            Assert.Same(running, window.Operation);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            Assert.Contains("Filtered Blobs", window.Images.Text);
            Assert.True(window.Viewport.ActualWidth > 300);

            SaveSample(image, "normal");
            Click(window.RunButton);
            Assert.Equal("—", window.Verdict.Text);
            Assert.Null(window.Viewport.SourceImage);
            await window.Operation;
            Assert.Equal("OK", window.Verdict.Text);
            File.Delete(image);
            Click(window.RunButton);
            await window.Operation;
            Assert.Equal("Run failed", window.Status.Text);
            Assert.Equal("—", window.Verdict.Text);
            Assert.Equal(Visibility.Visible, window.Alert.Visibility);
            Assert.Null(window.Viewport.SourceImage);
            Assert.True(window.RunButton.IsEnabled);
        });
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(folder));
    });

    [Fact]
    public void SuccessfulImageReadWithoutBusinessDecisionNeverShowsOk() => Sta(async folder =>
    {
        var graph = InspectionDemo.Graph();
        var path = SaveProject(folder, graph with { Nodes = [graph.Nodes[0]], Connections = [] });
        SaveSample(Path.Combine(folder, "P04-A.png"), "normal");
        await WithWindow(path, async window =>
        {
            Click(window.RunButton);
            await window.Operation;
            Assert.Equal("运行完成", window.Status.Text);
            Assert.Equal("无明确判定", window.Verdict.Text);
            Assert.NotNull(window.Viewport.SourceImage);
        });
    });

    [Fact]
    public void MeasurementOnlyDisplayCannotHideAnExistingPassOrRejection() => Sta(async folder =>
    {
        var graph = InspectionDemo.Graph();
        graph.Nodes.Add(new("measure", "Caliper", "Measure", JsonDefaults.Element(new CaliperOptions())));
        graph.Connections.RemoveAll(c => c.TargetNodeId == "report");
        graph.Connections.Add(new("input", "Image", "measure", "Image"));
        graph.Connections.Add(new("measure", "Result", "report", "Measurement"));
        var path = SaveProject(folder, graph);
        await WithWindow(path, async window =>
        {
            foreach (var (kind, verdict) in new[] { ("normal", "OK"), ("dent", "NG"), ("normal", "OK") })
            {
                SaveSample(Path.Combine(folder, "P04-A.png"), kind);
                Press(window, Key.F5);
                await window.Operation;
                Assert.Equal("运行完成", window.Status.Text);
                Assert.Equal(verdict, window.Verdict.Text);
            }
        });
    });

    [Fact]
    public void DisagreeingFinalDisplaysNeverProduceAnOverallPass() => Sta(async folder =>
    {
        var graph = InspectionDemo.Graph();
        var path = SaveProject(folder, graph with
        {
            Nodes = [.. graph.Nodes,
                new("other", "ResultDecision", "One", JsonDefaults.Element(new ResultDecisionParameters
                    { MinimumBlobCount = 1, MaximumBlobCount = 1 })),
                new("otherDisplay", "ResultDisplay", "Other", JsonDefaults.Element(new ResultDisplayParameters()))],
            Connections = [.. graph.Connections,
                new("filter", "BlobCount", "other", "BlobCount"),
                new("other", "Decision", "otherDisplay", "Decision")]
        });
        SaveSample(Path.Combine(folder, "P04-A.png"), "dent");
        await WithWindow(path, async window =>
        {
            Click(window.RunButton);
            await window.Operation;
            Assert.Equal("运行完成", window.Status.Text);
            Assert.Equal("判定冲突", window.Verdict.Text);
        });
    });

    [Theory]
    [InlineData("judge", "OK")]
    [InlineData("strict", "NG")]
    [InlineData("deleted", "无明确判定")]
    public void StandaloneRetainsTheChosenDecisionAcrossExportAndF5(string selected, string expected) => Sta(async folder =>
    {
        var graph = InspectionDemo.Graph();
        graph.Nodes.Add(new("strict", "ResultDecision", "One",
            JsonDefaults.Element(new ResultDecisionParameters { MinimumBlobCount = 1, MaximumBlobCount = 1 })));
        graph.Connections.Add(new("filter", "BlobCount", "strict", "BlobCount"));
        var path = SaveProject(folder, graph);
        SaveSample(Path.Combine(folder, "P04-A.png"), "normal");
        var station = new StationOptions { InputId = "input", DecisionId = selected };
        new StationProjectSettings(graph.ProjectId, station, station).Save(path, null);
        var target = Path.Combine(folder, "独立运行");
        await StandaloneProject.ExportAsync(path, target, false, default);
        var exported = Path.Combine(target, "project.json");
        var settings = StationProjectSettings.Read(exported, graph.ProjectId)!;
        Assert.Equal(selected, settings.Options.DecisionId);
        Assert.Null(settings.Published);
        await WithWindow(exported, async window =>
        {
            Press(window, Key.F5);
            await window.Operation;
            Assert.Equal("运行完成", window.Status.Text);
            Assert.Equal(expected, window.Verdict.Text);
        });
    });

    [Theory]
    [InlineData("Result", "Measurement")]
    [InlineData("Valid", "IsOk")]
    public void MeasurementValidityIsNeverAProductDecision(string source, string target) => Sta(async folder =>
    {
        var path = SaveProject(folder, new ProjectDocument
        {
            ProjectName = "Measure",
            Nodes = [
                new("measure", "DistanceMeasure", "Distance", JsonDefaults.Element(new DistanceMeasureOptions { UseFixedPointA = true, UseFixedPointB = true })),
                new("report", "ResultDisplay", "Report", JsonDefaults.Element(new ResultDisplayParameters())),
                new("copy", "ResultDisplay", "Copy", JsonDefaults.Element(new ResultDisplayParameters()))],
            Connections = [new("measure", source, "report", target), new("report", "IsOk", "copy", "IsOk")]
        });
        await WithWindow(path, async window =>
        {
            Click(window.RunButton);
            await window.Operation;
            Assert.Equal("运行完成", window.Status.Text);
            Assert.Equal("无明确判定", window.Verdict.Text);
        });
    });

    [Fact]
    public void EscapeCancelsWithoutStaleResultsAndCloseDrainsTheNextRun() => Sta(async folder =>
    {
        var path = SaveProject(folder, InspectionDemo.Graph());
        SaveSample(Path.Combine(folder, "P04-A.png"), "dent");
        Task? pending = null;
        await WithWindow(path, async window =>
        {
            Click(window.RunButton);
            await window.Operation;
            Assert.NotNull(window.Viewport.SourceImage);
            Click(window.RunButton);
            Press(window, Key.Escape);
            await window.Operation;
            Assert.Equal("已取消", window.Status.Text);
            Assert.Equal("—", window.Verdict.Text);
            Assert.Null(window.Viewport.SourceImage);
            Assert.True(window.RunButton.IsEnabled);
            Click(window.RunButton);
            pending = window.Operation;
            Assert.False(pending.IsCompleted);
        });
        Assert.True(pending!.IsCompletedSuccessfully);
    });

    [Fact]
    public void CameraConfigurationNeedsConfirmationForButtonAndF5() => Sta(async folder =>
    {
        // This provider is fictitious. Never enumerate or access installed devices in this test.
        var path = SaveProject(folder, new ProjectDocument
        {
            ProjectName = "Safety",
            Nodes = [new("camera", "CameraInput", "Test", JsonDefaults.Element(new CameraInputParameters
                { ProviderId = "nonexistent-test-provider", DeviceId = "test-only" }))]
        });
        await WithWindow(path, window =>
        {
            Assert.Equal(Visibility.Visible, window.SafetyPanel.Visibility);
            Assert.False(window.RunButton.IsEnabled);
            var open = window.Operation;
            Press(window, Key.F5);
            Assert.Same(open, window.Operation);
            window.SafetyCheck.IsChecked = true;
            Assert.True(window.RunButton.IsEnabled);
            window.SafetyCheck.IsChecked = false;
            Assert.False(window.RunButton.IsEnabled);
            Assert.Same(open, window.Operation);
            return Task.CompletedTask;
        });
    });

    [Fact]
    public void MissingConfigurationGivesActionableErrorAndCannotRun() => Sta(folder =>
        WithWindow(Path.Combine(folder, "missing.json"), window =>
        {
            Assert.Equal("工程不可用", window.Status.Text);
            Assert.Contains("完整解压", window.ErrorText.Text);
            Assert.False(window.RunButton.IsEnabled);
            Assert.Null(window.Viewport.SourceImage);
            return Task.CompletedTask;
        }));

    private static string SaveProject(string folder, ProjectDocument project)
    {
        var path = Path.Combine(folder, "project.json");
        File.WriteAllText(path, JsonSerializer.Serialize(project, JsonDefaults.Options));
        return path;
    }

    private static void SaveSample(string path, string kind)
    {
        using var image = InspectionDemo.CreatePlate(kind);
        using var output = File.Create(path);
        ImageFile.Save(image, output, ".png");
    }

    private static void Press(Window window, Key key)
    {
        var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        window.RaiseEvent(input);
        Assert.True(input.Handled);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WithWindow(string path, Func<StandaloneRunWindow, Task> body)
    {
        var window = new StandaloneRunWindow(path)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000
        };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Loaded += (_, _) => loaded.TrySetResult();
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            window.Show();
            await loaded.Task;
            await window.Operation;
            await body(window);
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static void Sta(Func<string, Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                var language = UiText.Current.Language;
                var folder = Path.Combine(AppContext.BaseDirectory, "run-window-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(folder);
                    UiText.Current.SetLanguage("zh-CN");
                    await body(folder);
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    UiText.Current.SetLanguage(language);
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

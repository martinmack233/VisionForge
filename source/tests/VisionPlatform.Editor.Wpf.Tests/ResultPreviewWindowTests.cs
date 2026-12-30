using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PixelFormat = VisionPlatform.Contracts.Images.PixelFormat;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Graph;
using VisionPlatform.Editor.Wpf.Imaging;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class ResultPreviewWindowTests
{
    [Fact]
    public void PracticeCopiesKeepResultsAndEditsOnTheExpectedNode() => RunSta(async () =>
    {
        var folder = Directory.CreateTempSubdirectory("visionforge-practice-");
        using var session = new EditorSession();
        var window = new MainWindow(session, folder.FullName) { Width = 1280, Height = 800, ShowActivated = false };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show();
            await window.WorkspaceReady;
            var path = window.CreatePracticeCopy(folder.FullName);
            var other = window.CreatePracticeCopy(folder.FullName);
            Assert.NotEqual(Path.GetDirectoryName(path), Path.GetDirectoryName(other));
            await session.OpenAsync(path);
            window.Navigate(WorkspacePage.Editor);
            await WaitForUi(window);
            var tabs = Assert.IsType<TabControl>(window.FindName("InspectorTabs"));
            var list = Assert.IsType<ListBox>(window.FindName("ResultNodes"));
            var decision = Assert.IsType<TextBlock>(window.FindName("EditorDecision"));
            var blob = session.Nodes.Single(n => n.NodeId == "blobs");
            var input = session.Nodes.Single(n => n.NodeId == "input");
            session.SelectedNode = input;
            await session.RunAsync();
            await WaitForUi(window);
            Assert.Equal("OK", decision.Text);
            tabs.SelectedIndex = 0;
            list.SelectedItem = blob;
            await WaitForUi(window);
            Assert.Same(input, session.SelectedNode);
            Assert.Equal(1, tabs.SelectedIndex);
            tabs.SelectedIndex = 0;
            await WaitForUi(window);
            Assert.Same(blob, session.SelectedNode);
            Assert.Null(session.ResultPreview);
            session.CommitParameters(blob, JsonDefaults.Element(new { Threshold = 180, MinArea = 2000, MaxArea = int.MaxValue, DarkForeground = false }));
            await WaitForUi(window);
            Assert.NotEqual("OK", decision.Text);
            await session.RunAsync();
            await WaitForUi(window);
            Assert.Equal("NG", decision.Text);
            await session.RunAsync(EditorRunMode.ToSelected);
            await WaitForUi(window);
            Assert.Equal("UNKNOWN", decision.Text);
            await session.OpenAsync(other);
            await WaitForUi(window);
            Assert.DoesNotContain(decision.Text, new[] { "OK", "NG", "UNKNOWN" });
            await session.RunAsync();
            await WaitForUi(window);
            Assert.Equal("OK", decision.Text);
        }
        finally { await window.CloseEditorAsync(true); folder.Delete(true); }
    });

    [Fact]
    public void WindowUsesCurrentNodeResultsInSplitMaximizedAndNarrowViews() => RunSta(async () =>
    {
        var folder = Directory.CreateTempSubdirectory("visionforge-result-preview-");
        using var session = new EditorSession();
        var window = new MainWindow(session, folder.FullName) { Width = 1400, Height = 920, ShowActivated = false };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            var projectPath = await SaveExample(session, folder.FullName);
            window.Show();
            await window.WorkspaceReady;
            await session.OpenAsync(projectPath);
            window.Navigate(WorkspacePage.Editor);
            await WaitForUi(window);
            var list = Find<ListBox>("ResultNodes");
            var ports = Find<ComboBox>("ResultPorts");
            var image = Find<ImageViewportControl>("Viewport");
            var graph = Find<GraphEditorView>("GraphView");
            var title = Find<TextBlock>("ResultPreviewTitle");
            var error = Find<TextBlock>("PreviewMessage");
            var initialEditorNode = session.SelectedNode;
            var completed = 0;
            session.RunCompleted += (_, _) => completed++;
            await session.RunAsync();
            await WaitForUi(window);

            Assert.Equal(2, list.Items.Cast<EditorNode>().Count(n => n.Name == "二值化"));
            var idOrder = list.Items.Cast<EditorNode>().Select(n => n.NodeId).ToArray();
            Assert.True(Array.IndexOf(idOrder, "input") < Array.IndexOf(idOrder, "gray"));
            Assert.True(Array.IndexOf(idOrder, "binary") < Array.IndexOf(idOrder, "blob"));
            var canvas = Assert.IsAssignableFrom<FrameworkElement>(graph.FindName("NodeCanvas"));
            var zoom = canvas.GetType().GetProperty("ViewportZoom")?.GetValue(canvas);
            var location = canvas.GetType().GetProperty("ViewportLocation")?.GetValue(canvas);
            await Select("input");
            Assert.NotEqual(PixelFormat.Mono8, session.DisplayImage!.PixelFormat);
            Assert.EndsWith("/ " + UiText.Term("Image"), title.Text);
            Capture(window, "01-original.png");

            var selectedContainer = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem));
            selectedContainer.Focus();
            selectedContainer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list)!,
                Environment.TickCount, Key.Down) { RoutedEvent = Keyboard.KeyDownEvent });
            await WaitForUi(window);
            Assert.Equal("gray", session.ResultPreview?.Node.NodeId);
            Assert.Equal(PixelFormat.Mono8, session.DisplayImage!.PixelFormat);
            Capture(window, "02-grayscale-keyboard.png");

            await Select("binary");
            Assert.EndsWith("/ " + UiText.Term("ProcessedImage"), title.Text);
            Assert.True(session.DisplayImage is not null);
            Capture(window, "03-binary.png");

            ports.SelectedItem = "ForegroundPixelCount";
            await WaitForUi(window);
            Assert.Equal("ForegroundPixelCount", session.SelectedOutputInspection?.PortName);
            Assert.Null(session.DisplayImage);
            Assert.Empty(session.Overlays);
            Assert.True(Find<DockPanel>("PreviewFieldsPanel").IsVisible);
            Assert.Same(initialEditorNode, session.SelectedNode);
            Assert.Throws<InvalidOperationException>(() => session.BindRoiToSelectedNode());

            await Select("blob");
            ports.SelectedItem = "BlobResults";
            await WaitForUi(window);
            Assert.NotNull(session.DisplayImage);
            Assert.NotEmpty(session.Overlays);
            Capture(window, "04-detection.png");

            await Select("skipped");
            Assert.Equal(ResultPreviewStatus.Skipped, session.ResultPreview?.Status);
            Assert.Null(session.DisplayImage);
            Assert.Empty(session.Overlays);
            Assert.Empty(session.MeasurementOverlays);
            Assert.Equal(1, completed);
            var flag = session.Nodes.Single(n => n.NodeId == "flag");
            session.CommitParameters(flag, JsonDefaults.Element(new { Value = true }));
            await session.RunAsync();
            await Select("failed");
            Assert.Equal(ResultPreviewStatus.Failed, session.ResultPreview?.Status);
            Assert.Contains(session.Nodes.Single(n => n.NodeId == "failed").ErrorMessage, error.Text);
            Assert.Null(session.DisplayImage);
            Capture(window, "09-failed-node.png");
            session.CommitParameters(flag, JsonDefaults.Element(new { Value = false }));
            await session.RunAsync();
            Assert.Equal(zoom, canvas.GetType().GetProperty("ViewportZoom")?.GetValue(canvas));
            Assert.Equal(location, canvas.GetType().GetProperty("ViewportLocation")?.GetValue(canvas));
            Assert.True(graph.InspectOutput("gray", "ConvertedImage"));
            await WaitForUi(window);
            Assert.Equal("gray", ((EditorNode)list.SelectedItem).NodeId);
            Assert.EndsWith("/ " + UiText.Term("ConvertedImage"), title.Text);

            await Select("binary2");
            await session.RunAsync(EditorRunMode.ToSelected);
            await WaitForUi(window);
            Assert.Equal("binary2", ((EditorNode)list.SelectedItem).NodeId);
            Assert.Equal(ResultPreviewStatus.NotExecuted, session.ResultPreview?.Status);
            Assert.Null(session.DisplayImage);

            await session.RunAsync();
            await WaitForUi(window);
            Assert.Equal(ResultPreviewStatus.Ready, session.ResultPreview?.Status);
            Assert.Equal("binary2", ((EditorNode)list.SelectedItem).NodeId);
            Invoke("MaximizeImageButton");
            await WaitForUi(window);
            Assert.True(list.IsVisible);
            Capture(window, "05-maximized-image.png");
            var normalWidth = list.ActualWidth;
            window.Width = 840;
            await WaitForUi(window);
            Assert.True(list.IsVisible && list.ActualWidth <= normalWidth && image.ActualWidth > list.ActualWidth);
            Capture(window, "06-narrow-image.png");

            window.Width = 1400;
            Invoke("RestoreViews");
            await WaitForUi(window);
            Invoke("MaximizeFlowButton");
            await WaitForUi(window);
            graph.State.SelectedCategory = "图像输入";
            await WaitForUi(window);
            Capture(window, "07-toolbox-input.png");
            graph.State.SelectedCategory = "几何测量";
            await WaitForUi(window);
            Capture(window, "08-toolbox-measurement.png");
            graph.State.SelectedCategory = "全部算法";
            graph.State.SearchText = "GaussianBlur";
            await WaitForUi(window);
            var gaussian = Assert.Single(graph.State.ToolboxResults, n => n.TypeId == "GaussianBlur");
            var toolbox = Assert.IsType<ListBox>(graph.FindName("ToolboxList"));
            toolbox.SelectedItem = gaussian;
            toolbox.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Control.MouseDoubleClickEvent });
            Assert.Single(session.Nodes, n => n.TypeId == "GaussianBlur");
            Capture(window, "10-toolbox-search.png");

            using var small = new EditorSession(session.Registry, resultImageBudgetBytes: 1);
            await small.OpenAsync(projectPath);
            await small.RunAsync();
            var binary = small.Nodes.Single(n => n.NodeId == "binary");
            small.BrowseResult(binary, "ProcessedImage");
            Assert.Equal(ResultPreviewStatus.NotRetained, small.ResultPreview?.Status);
            Assert.Null(small.DisplayImage);
            small.BrowseResult(binary, "ForegroundPixelCount");
            Assert.Equal(ResultPreviewStatus.Ready, small.ResultPreview?.Status);

            T Find<T>(string name) where T : class => Assert.IsAssignableFrom<T>(window.FindName(name));
            async Task Select(string id)
            {
                list.SelectedItem = session.Nodes.Single(n => n.NodeId == id);
                await WaitForUi(window);
            }
            void Invoke(string name)
            {
                var peer = new ButtonAutomationPeer(Find<Button>(name));
                Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
            }
        }
        finally { await window.CloseEditorAsync(true); folder.Delete(true); }
    });

    [Fact]
    public void CatalogCategoriesHaveDistinctIconsAndPluginsUseSharedFallback()
    {
        using var session = new EditorSession();
        var categories = session.Catalog.Items.Select(n => n.Category).Distinct().ToArray();
        var fallback = ToolboxCategoryIcon.ForCategory(null);
        Assert.Same(fallback, ToolboxCategoryIcon.ForCategory("第三方算子类别"));
        var icons = categories.Select(ToolboxCategoryIcon.ForCategory).ToArray();
        Assert.DoesNotContain(fallback, icons);
        Assert.All(icons, geometry => Assert.True(geometry.IsFrozen && !geometry.Bounds.IsEmpty));
        Assert.Equal(categories.Length, icons.Select(g => g.ToString()).Distinct().Count());
    }

    private static async Task<string> SaveExample(EditorSession session, string directory)
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "VisionPlatform.sln")))
            repo = repo.Parent ?? throw new DirectoryNotFoundException("VisionPlatform.sln");
        var input = Path.Combine(repo.FullName, "Examples", "inspection-color-shapes", "input.png");
        NodeSpecification Node(string id, string type, string name, object parameters) => new(id, type, name, JsonDefaults.Element(parameters));
        var project = new ProjectDocument
        {
            ProjectName = "算子结果浏览验收",
            Nodes =
            [
                Node("input", "ImageInput", "原图", new { Path = input, PixelFormat = "BGR8" }),
                Node("gray", "PixelFormatConvert", "灰度", new { TargetFormat = "Mono8" }),
                Node("binary", "Threshold", "二值化", new { ThresholdValue = 90 }),
                Node("binary2", "Threshold", "二值化", new { ThresholdValue = 66 }),
                Node("blob", "BlobDetection", "连通域检测", new { MinArea = 30 }),
                Node("flag", "LogicNot", "启用真分支", new { Value = false }),
                Node("branch", "IfElse", "条件分支", new { }),
                Node("skipped", "ImageDisplay", "未选分支", new { }),
                Node("failed", "CropImage", "越界裁切", new { X = 100000, Y = 0, Width = 10, Height = 10 }),
            ],
            Connections =
            [
                new("input", "Image", "gray", "Image"),
                new("gray", "ConvertedImage", "binary", "Image"),
                new("gray", "ConvertedImage", "binary2", "Image"),
                new("binary", "ProcessedImage", "blob", "Image"),
                new("gray", NodePorts.Completed, "flag", NodePorts.Execute),
                new("flag", "Result", "branch", "Condition"),
                new("branch", "False", "skipped", NodePorts.Execute),
                new("input", "Image", "skipped", "Image"),
                new("input", "Image", "failed", "Image"),
                new("branch", "False", "failed", NodePorts.Execute),
            ]
        };
        var file = Path.Combine(directory, "workflow.json");
        await new ProjectStore(session.Registry).SaveAsync(file, project);
        return file;
    }

    private static async Task WaitForUi(MainWindow window)
    {
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        var image = Assert.IsType<ImageViewportControl>(window.FindName("Viewport"));
        for (var i = 0; i < 50 && image.IsPreviewLoading; i++) await Task.Delay(20);
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
    }

    private static void Capture(Window window, string file)
    {
        var path = Environment.GetEnvironmentVariable("VISIONFORGE_EDITOR_QA_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(path)) return;
        Directory.CreateDirectory(path);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(path, file));
        encoder.Save(stream);
    }

    private static void RunSta(Func<Task> action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await action(); }
                catch (Exception ex) { failure = ex; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "Result preview UI test timed out.");
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

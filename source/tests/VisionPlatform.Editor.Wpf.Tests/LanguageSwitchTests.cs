using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Graph;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Parameters;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[CollectionDefinition("Application language", DisableParallelization = true)]
public sealed class ApplicationLanguageCollection;

[Collection("Application language")]
public sealed class LanguageSwitchTests
{
    [Fact]
    public void PortableCameraExportShowsTheCountSizeAndRelocationRuleInBothLanguages() => RunSta(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("vf-package-camera-ui-");
        using var session = new EditorSession();
        var language = UiText.Current.Language;
        var window = new Deployment.ProjectPackageWindow(session, () => Task.FromResult(false)) { ShowInTaskbar = false };
        try
        {
            ApplyWorkspaceTheme(window);
            var source = Path.Combine(directory.FullName, "project.json");
            var frames = Directory.CreateDirectory(Path.Combine(directory.FullName, "images")).FullName;
            File.WriteAllBytes(Path.Combine(frames, "input.pgm"), "P5\n2 2\n255\nABCD"u8.ToArray());
            await new ProjectStore(session.Registry).SaveAsync(source, new ProjectDocument
            {
                ProjectName = "Camera",
                Nodes = [new("camera", "VirtualCamera", "Camera", JsonDefaults.Element(new VirtualCameraParameters { FolderPath = "images" }))]
            });
            var plan = await new ProjectPackageStore(session.Registry).PrepareExportAsync(source, new() { IncludeVirtualImages = false });
            var package = Path.Combine(directory.FullName, "camera.vspkg");
            await plan.WriteAsync(package);
            window.Show();
            foreach (var (locale, count, hint) in new[]
                {
                    ("zh-CN", "虚拟相机 1 张", "含大小写"), ("en-US", "Virtual camera images · 1", "case-sensitive")
                })
            {
                UiText.Current.SetLanguage(locale);
                var preview = Deployment.ProjectPackageWindow.DescribeExport(plan, false);
                Assert.Contains(count, preview);
                Assert.Contains("15 B", preview);
                Assert.Contains(UiText.Current["PackageExternal"], preview);
                await window.PreflightAsync(package);
                Assert.Contains(hint, ((TextBlock)window.FindName("InspectionSummary")).Text);
                Assert.Contains("15 B", Assert.Single(window.ResourceRows).Name);
            }
        }
        finally
        {
            UiText.Current.SetLanguage(language);
            window.Close();
            directory.Delete(recursive: true);
        }
    });

    [Fact]
    public void OpeningPortablePackagePreflightsBeforeCreatingOrRunningAProject() => RunSta(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("vf-package-ui-");
        using var session = new EditorSession();
        MainWindow? window = null;
        try
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "VisionPlatform.sln"))) root = root.Parent;
            var source = Path.Combine(root!.FullName, "docs", "VF-AI", "demo", "project.json");
            var package = Path.Combine(directory.FullName, "计数.VSPKG");
            var destination = Path.Combine(directory.FullName, "imported");
            await new ProjectPackageStore(session.Registry).ExportAsync(source, package);
            await new WorkspaceStateStore(directory.FullName).SaveAsync(new(1,
                new WorkspaceSettings { DefaultProjectDirectory = directory.FullName }, []));
            window = new MainWindow(session, directory.FullName) { Width = 1340, Height = 1000, ShowInTaskbar = false };
            ApplyWorkspaceTheme(window);
            window.Show();
            await window.WorkspaceReady;
            var previous = session.ProjectPath;
            await window.OpenProjectAsync(package);
            var packages = Assert.Single(window.OwnedWindows.OfType<Deployment.ProjectPackageWindow>());
            Assert.True(packages.Inspection?.CanImport);
            Assert.Equal(1, ((TabControl)packages.FindName("PackageTabs")).SelectedIndex);
            Assert.True(((CheckBox)packages.FindName("IncludeVirtualImages")).IsChecked);
            Assert.False(((CheckBox)packages.FindName("IncludeModels")).IsChecked);
            Assert.False(((CheckBox)packages.FindName("Rights")).IsChecked);
            Assert.Equal(previous, session.ProjectPath);
            Assert.Empty(session.Results);
            Assert.False(Directory.Exists(destination));
            await packages.ImportPackageAsync(package, destination);
            Assert.True(File.Exists(packages.ImportedProject));
            await packages.OpenProject!(packages.ImportedProject!);
            packages.Close();
            Assert.Equal(Path.Combine(destination, "project.json"), session.ProjectPath);
            Assert.Empty(session.Results);
            await session.RunAsync();
            Assert.NotEmpty(session.Results);
            Assert.All(session.Results, row => Assert.Equal("Success", row.Status));
            session.SelectedNode = session.Nodes.Single(n => n.NodeId == "blobs");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var graph = Assert.IsType<GraphEditorView>(window.FindName("GraphView"));
            graph.FitToContent();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            SaveWorkspaceScreenshot(window, "portable-example.png");

            window.ShowProjectPackages();
            var export = Assert.Single(window.OwnedWindows.OfType<Deployment.ProjectPackageWindow>());
            ApplyWorkspaceTheme(export);
            Assert.Equal(0, ((TabControl)export.FindName("PackageTabs")).SelectedIndex);
            var sourceBox = (TextBox)export.FindName("SourceProject");
            Assert.Equal(session.ProjectPath, sourceBox.Text);
            sourceBox.Text = @"…\亮块计数\project.json";
            SaveWorkspaceScreenshot(export, "package-options.png");
            export.Close();

            foreach (var node in session.Nodes.Where(n => n.NodeId != "input").ToArray()) session.RemoveNode(node);
            session.ProjectName = "单图检测";
            var input = session.Nodes.Single(n => n.NodeId == "input");
            session.AddNode("YoloInference", input.X + 380, input.Y);
            var yolo = session.SelectedNode!;
            Assert.True(session.TryConnect(input.Outputs.Single(p => p.Name == "Image"),
                yolo.Inputs.Single(p => p.Name == "Image"), out _));
            Assert.Equal(Contracts.Recognition.YoloExecutionBackends.BuiltInCpu,
                yolo.Parameters.GetProperty("ExecutionBackend").GetString());
            session.SelectedNode = yolo;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            graph.FitToContent();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            SaveWorkspaceScreenshot(window, "yolo-node.png");
        }
        finally
        {
            if (window is not null) await window.CloseEditorAsync(true);
            directory.Delete(recursive: true);
        }
    });

    [Fact]
    public void GeneratedWorkflowRepairsCanvasCollisionsAndLocalizesLiveResults()
    {
        RunSta(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("VisionForge-generated-layout-");
            using var session = new EditorSession();
            MainWindow? window = null;
            try
            {
                var path = Path.Combine(directory.FullName, "generated.json");
                var document = new ProjectDocument
                {
                    ProjectName = "Generated layout fixture",
                    Nodes =
                    [
                        Node("image", "GenerateImage", "生成图像", new GenerateImageOptions
                        { Width = 96, Height = 96, Pattern = GeneratedImagePattern.Checkerboard, GrayA = 0, GrayB = 255, CellSize = 23 }),
                        Node("contours", "FindContours", "提取内外轮廓", new { }),
                        Node("display", "CollectionDisplay", "原图显示定位框", new { Fields = "Index,Area" }),
                        Node("text", "TextDisplay", "输出定位字符串", new { }),
                        Node("custom", "TextDisplay", "用户自定义标识", new { Prefix = "中文前缀 " }),
                        Node("count", "TextDisplay", "Contour Count", new { })
                    ],
                    Connections =
                    [
                        new("image", "Image", "contours", "Image"), new("contours", "Collection", "display", "Collection"),
                        new("image", "Image", "display", "Image"), new("display", "Summary", "text", "String"),
                        new("text", "Text", "custom", "String"), new("contours", "Count", "count", "Integer")
                    ]
                };
                await new ProjectStore(session.Registry).SaveAsync(path, document);
                await EditorLayoutStore.SaveAsync(path, new(1, document.ProjectId,
                    document.Nodes.Select((node, i) => new EditorNodeLayout(node.NodeId, 270 * (i % 3), 125 * (i / 3))).ToArray()));
                var originalSidecar = await File.ReadAllTextAsync(EditorLayoutStore.SidecarPath(path));
                await new WorkspaceStateStore(directory.FullName).SaveAsync(new(1, new WorkspaceSettings { DefaultProjectDirectory = directory.FullName }, []));
                window = new MainWindow(session, directory.FullName) { Width = 1300, Height = 820 };
                window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
                window.Show();
                await window.WorkspaceReady;
                await window.OpenProjectAsync(path, true);
                Assert.Contains("重叠", session.StatusMessage);
                Assert.Equal(originalSidecar, await File.ReadAllTextAsync(EditorLayoutStore.SidecarPath(path)));

                await session.RunAsync();
                Assert.All(session.Results, result => Assert.Equal("Success", result.Status));
                Assert.True(session.InspectOutput("text", "Text"));
                var inspector = Assert.IsType<TabControl>(window.FindName("InspectorTabs"));
                inspector.SelectedIndex = 1;
                var rawText = Assert.IsType<string>(session.CurrentOutputs["text"]["Text"]);
                Assert.Contains("项", rawText);
                await ClickLanguageButton(FindControl<Button>(window, "LanguageToggle"), window, "en-US");
                window.UpdateLayout();

                var graph = Assert.IsType<GraphEditorView>(window.FindName("GraphView"));
                var cards = Descendants(graph).OfType<Nodify.Node>().Select(card =>
                {
                    var model = Assert.IsType<GraphNodeViewModel>(card.DataContext);
                    return new Rect(model.Location, new Size(card.ActualWidth, card.ActualHeight));
                }).ToArray();
                Assert.Equal(document.Nodes.Count, cards.Length);
                Assert.All(cards, card => Assert.True(card.Width > 0 && card.Height > 0));
                for (var i = 0; i < cards.Length; i++)
                    Assert.DoesNotContain(cards.Skip(i + 1), other => cards[i].IntersectsWith(other));

                var labels = Descendants(window).OfType<TextBlock>().Select(label => label.Text).ToArray();
                Assert.Contains("Output Location Text", labels);
                Assert.Contains("Find Inner and Outer Contours", labels);
                Assert.Contains("Text", labels);
                Assert.DoesNotContain("输出定位字符串", labels);
                Assert.DoesNotContain("用户自定义标识", labels);
                Assert.DoesNotContain("文本", labels);
                Assert.DoesNotContain(labels, label => label.Contains("项", StringComparison.Ordinal));
                Assert.Contains(labels, label => label.StartsWith("Contour · ", StringComparison.Ordinal) && label.Contains(" item", StringComparison.Ordinal));
                Assert.StartsWith("text.Text — Contour · ", FindControl<TextBlock>(window, "EditorStatus").Text);
                Assert.Equal(rawText, session.SelectedOutputInspection!.FullText);
                Assert.StartsWith("中文前缀 ", Assert.IsType<string>(session.CurrentOutputs["custom"]["Text"]));
                if (Environment.GetEnvironmentVariable("VISIONFORGE_LAYOUT_UI") is { Length: > 0 } screenshot)
                {
                    var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(screenshot); png.Save(stream);
                }

                var savedLocations = session.Nodes.Select(node => (node.X, node.Y)).ToArray();
                await session.SaveAsync();
                await session.OpenAsync(path);
                Assert.Equal(savedLocations, session.Nodes.Select(node => (node.X, node.Y)));
                Assert.Equal(document.Nodes.Select(node => node.Name), session.Nodes.Select(node => node.Name));
                Assert.Equal(document.Connections, session.SnapshotProject().Connections);
            }
            finally
            {
                if (window is not null) await window.CloseEditorAsync(true);
                UiText.Current.SetLanguage("zh-CN");
                directory.Delete(recursive: true);
            }

            NodeSpecification Node(string id, string type, string name, object parameters) =>
                new(id, type, name, JsonDefaults.Element(parameters), session.Registry.Create(type).Descriptor.Version);
        });
    }

    [Fact]
    public void EnglishExamplesAndAllOfflineImagesRemainVisibleAtNarrowWindow()
    {
        RunSta(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("VisionForge-examples-language-");
            using var session = new EditorSession();
            MainWindow? window = null;
            try
            {
                await new UiLanguageStore(directory.FullName).SaveAsync("en-US");
                window = new MainWindow(session, directory.FullName) { Width = 850, Height = 570 };
                window.Show();
                await window.WorkspaceReady;
                window.Navigate(WorkspacePage.Examples);
                window.UpdateLayout();
                var examples = FindControl<ListBox>(window, "ExampleList");
                var builtInExampleIds = window.Examples.Items.Select(entry => entry.Manifest.Id).ToArray();
                Assert.Equal(builtInExampleIds.Length, examples.Items.Count);
                Assert.Contains("calibration-color", builtInExampleIds);
                Assert.Contains("calibration-camera", builtInExampleIds);
                Assert.Contains("ros2-simulation", builtInExampleIds);
                Assert.Contains("01 Display images, numbers, and booleans", Descendants(examples).OfType<TextBlock>().Select(block => block.Text));
                window.Examples.Search = "Straighten a tilted region";
                Assert.Single(examples.Items);
                window.Examples.Search = "";
                await window.Examples.ReloadAsync(Path.Combine(directory.FullName, "old-release", "Examples"));
                Assert.Equal(builtInExampleIds, window.Examples.Items.Select(entry => entry.Manifest.Id));
                Assert.Equal(builtInExampleIds.Length, examples.Items.Count);
                Assert.Contains("自带示例", window.Examples.Status);
                Invoke(FindControl<Button>(window, "OpenAiStarter"));
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.Equal(WorkspacePage.AI, window.Workspace.CurrentPage);
                Assert.True(FindControl<Expander>(window, "AiStarterGuide").IsExpanded);
                Assert.Equal("AI workspace disconnected · Core inspection is available",
                    FindControl<TextBlock>(window, "AiConnectionState").Text);
                Assert.Equal("New AI project", FindControl<TextBox>(window, "AiProjectName").Text);
                Assert.Equal("Defect", FindControl<TextBox>(window, "AiClassName").Text);
                Assert.Equal("Page 1 · 0 images total · 0 loaded", FindControl<TextBlock>(window, "AiPageCount").Text);
                var chooser = FindControl<ComboBox>(window, "AiStarterImagePicker");
                Assert.Equal(12, chooser.Items.Count);
                chooser.SelectedIndex = 11;
                Assert.Equal("source-12.png", Path.GetFileName(window.AiPage.ViewModel.StarterPreviewPath));
                Assert.NotNull(FindControl<Image>(window, "AiStarterImagePreview").Source);
                var guide = FindControl<TextBlock>(window, "AiStarterInstructions");
                Assert.StartsWith("AI quickstart with synthetic data.", guide.Text);
                var gallery = FindControl<ListBox>(window, "AiImageGallery");
                Assert.True(gallery.ActualHeight >= 225);
                var scroll = Assert.IsType<ScrollViewer>(window.AiPage.FindName("AiPageScroll"));
                Assert.True(scroll.ScrollableHeight > 0);
                scroll.ScrollToEnd();
                window.UpdateLayout();
                Assert.True(scroll.VerticalOffset > 0);
                Assert.Empty(window.AiPage.ViewModel.Images);
                Assert.False(window.AiPage.ViewModel.IsConnected);
                var tabs = FindControl<TabControl>(window, "AiWorkspaceTabs");
                for (var tab = 0; tab < tabs.Items.Count; tab++)
                {
                    tabs.SelectedIndex = tab;
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    var visibleLabels = Descendants(window.AiPage).OfType<TextBlock>().Where(label => label.IsVisible);
                    Assert.All(visibleLabels, label => Assert.DoesNotMatch("[\u3400-\u9fff]", label.Text));
                }
            }
            finally
            {
                if (window is not null) await window.CloseEditorAsync(true);
                UiText.Current.SetLanguage("zh-CN");
                directory.Delete(recursive: true);
            }
        });
    }

    [Fact]
    public void BilingualOcrExampleCanBeFoundAndRunFromTheExampleCenter()
    {
        RunSta(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("VisionForge-OCR-guide-");
            using var session = new EditorSession();
            MainWindow? window = null;
            try
            {
                await new WorkspaceStateStore(directory.FullName).SaveAsync(new(1, new WorkspaceSettings
                {
                    DefaultProjectDirectory = directory.FullName,
                    LogEnabled = false
                }, []));
                await new UiLanguageStore(directory.FullName).SaveAsync("en-US");
                window = new MainWindow(session, directory.FullName) { Width = 1260, Height = 760 };
                ApplyWorkspaceTheme(window);
                window.Show();
                await window.WorkspaceReady;
                window.Navigate(WorkspacePage.Examples);
                window.Examples.Search = "Chinese, English, and mixed text";
                window.UpdateLayout();
                var list = FindControl<ListBox>(window, "ExampleList");
                var example = Assert.Single(window.Examples.VisibleItems);
                Assert.Equal("ocr-chinese-excel", example.Manifest.Id);
                list.SelectedIndex = 0;
                window.UpdateLayout();
                Assert.Contains("OCR: Chinese, English, and mixed text",
                    Descendants(list).OfType<TextBlock>().Select(label => label.Text));
                Assert.Contains(Descendants(window).OfType<TextBlock>(),
                    label => label.IsVisible && label.Text.StartsWith("Compare three language settings", StringComparison.Ordinal));
                SaveWorkspaceScreenshot(window, "ocr-guide-en.png");
                UiText.Current.SetLanguage("zh-CN");
                window.Examples.Search = "中英文";
                list.SelectedItem = example;
                window.UpdateLayout();
                Assert.Contains("OCR · 中文、英文与混排",
                    Descendants(list).OfType<TextBlock>().Select(label => label.Text));
                SaveWorkspaceScreenshot(window, "ocr-guide-zh.png");

                Invoke(FindControl<Button>(window, "RunExample"));
                await WaitForWorkspaceAsync(() => window.Examples.LastVerification is not null);
                Assert.True(window.Examples.LastVerification!.Passed, window.Examples.LastVerification.Summary);
                Assert.Equal("产品编号 A0123", session.CurrentOutputs["text"]["Text"]);
                Assert.Equal("产品编号", session.CurrentOutputs["text-zh"]["Text"]);
                Assert.Equal("VISION 12345", session.CurrentOutputs["text-en"]["Text"]);
                var workbook = Assert.IsType<string>(session.CurrentOutputs["excel"]["Path"]);
                Assert.StartsWith(directory.FullName, workbook, StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(workbook));
                Assert.Equal(WorkspacePage.Editor, window.Workspace.CurrentPage);
            }
            finally
            {
                if (window is not null) await window.CloseEditorAsync(true);
                UiText.Current.SetLanguage("zh-CN");
                directory.Delete(recursive: true);
            }
        });
    }

    [Fact]
    public void LanguageButtonUpdatesLiveViewsAndPersistsWithoutChangingTheProject()
    {
        RunSta(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("VisionForge-language-");
            using var session = new EditorSession();
            using var reopenedSession = new EditorSession();
            MainWindow? window = null;
            try
            {
                session.AddNode("CameraInput");
                session.AddNode("ImageInput", 370, 0);
                session.AddNode("GaussianBlur");
                window = new MainWindow(session, directory.FullName);
                window.Show();
                await window.WorkspaceReady;
                window.Navigate(WorkspacePage.Editor);
                var toggle = FindControl<Button>(window, "LanguageToggle");
                var panel = (ParameterPanel)window.FindName("ParametersView");
                var draft = Assert.IsType<VisionPlatform.Editor.Core.Parameters.ParameterDraft>(panel.Draft);
                var kernel = draft.Fields.Single(field => field.Descriptor.Path.EndsWith("KernelSize", StringComparison.Ordinal));
                kernel.Text = "9";
                var revision = session.Revision;
                var run = FindControl<Button>(window, "RunAll");
                var project = FindControl<TextBox>(window, "ProjectName");
                var status = FindControl<TextBlock>(window, "EditorStatus");
                var viewport = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("Viewport"));
                Assert.Equal("EN", toggle.Content);
                Assert.Equal("▶ 运行 F5", run.Content);
                Assert.Equal("新建工程", project.Text);
                Assert.Equal("节点已添加，旧结果已失效。", status.Text);
                Assert.Contains("导入图像或运行节点以查看结果", VisibleDrawnText(viewport));

                await ClickLanguageButton(toggle, window, "en-US");

                Assert.Equal("中", toggle.Content);
                Assert.Equal("▶ Run F5", run.Content);
                Assert.Equal("New project", project.Text);
                Assert.Equal("新建工程", session.ProjectName);
                Assert.StartsWith("New project", window.Title);
                Assert.EndsWith(" · VisionForge", window.Title);
                Assert.Equal("Node added. Previous results were cleared.", status.Text);
                var canvasNodes = Descendants(window).OfType<Nodify.Node>().SelectMany(Descendants).OfType<TextBlock>()
                    .Select(block => block.Text).ToArray();
                Assert.Contains("Camera Input", canvasNodes);
                Assert.Contains("Image Input", canvasNodes);
                Assert.Contains("Not run", canvasNodes);
                Assert.DoesNotContain("工业相机采集", canvasNodes);
                Assert.Contains("Gaussian Blur", Descendants(panel).OfType<TextBlock>().Select(block => block.Text));
                Assert.Contains("Import an image or run a node to see its result.", VisibleDrawnText(viewport));
                Assert.Same(draft, panel.Draft);
                Assert.Equal("9", kernel.Text);
                Assert.Equal(revision, session.Revision);
                session.ProjectName = "焊缝检测";
                Assert.Equal("焊缝检测", project.Text);
                var input = session.Nodes.Single(node => node.TypeId == "ImageInput");
                session.RenameNode(input, "入料图像");
                session.SelectedNode = input;
                Assert.Contains(Descendants(panel).OfType<TextBlock>(), block => block.Text == "Image Input" && Equals(block.ToolTip, "入料图像"));
                Assert.Equal("入料图像", input.Name);
                window.Navigate(WorkspacePage.Projects);
                window.UpdateLayout();
                var projects = FindControl<DataGrid>(window, "ProjectsGrid");
                Assert.Equal("Project name", projects.Columns[0].Header);
                Assert.Equal("en-US", await new UiLanguageStore(directory.FullName).LoadAsync());
                Assert.Equal("zh-CN", (await new WorkspaceStateStore(directory.FullName).LoadAsync()).Settings.Language);

                await window.CloseEditorAsync(true);
                window = null;
                window = new MainWindow(reopenedSession, directory.FullName);
                window.Show();
                await window.WorkspaceReady;
                window.Navigate(WorkspacePage.Settings);
                window.UpdateLayout();
                var settingsToggle = FindControl<Button>(window, "SettingsLanguageToggle");
                Assert.Equal("切换至简体中文", settingsToggle.Content);
                await ClickLanguageButton(settingsToggle, window, "zh-CN");
                Assert.Equal("Switch to English", settingsToggle.Content);
                Assert.Equal("zh-CN", await new UiLanguageStore(directory.FullName).LoadAsync());
            }
            finally
            {
                if (window is not null) await window.CloseEditorAsync(true);
                UiText.Current.SetLanguage("zh-CN");
                directory.Delete(recursive: true);
            }
        });
    }

    private static async Task ClickLanguageButton(Button button, MainWindow window, string language)
    {
        Invoke(button);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (UiText.Current.Language != language || !window.SwitchLanguageCommand.CanExecute(null))
            await Task.Delay(20, timeout.Token);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static void Invoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static T FindControl<T>(DependencyObject root, string automationId) where T : FrameworkElement =>
        Descendants(root).OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == automationId);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        yield return parent;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(parent, i)))
                yield return child;
    }

    private static string VisibleDrawnText(Visual visual) => string.Concat(
        Descendants(visual).OfType<Visual>().SelectMany(child => DrawnCharacters(VisualTreeHelper.GetDrawing(child))));

    private static IEnumerable<char> DrawnCharacters(Drawing? drawing) => drawing switch
    {
        GlyphRunDrawing glyphs => glyphs.GlyphRun.Characters ?? [],
        DrawingGroup group => group.Children.SelectMany(DrawnCharacters),
        _ => []
    };

    [Fact]
    public void ProjectDetailsAndCacheRelocalizeOnTheLiveWindow()
    {
        RunSta(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("VisionForge-workspace-language-");
            using var session = new EditorSession();
            MainWindow? window = null;
            try
            {
                var path = Path.Combine(directory.FullName, "project.json");
                await new ProjectStore(session.Registry).SaveAsync(path, new() { ProjectName = "自定义 {project}", Nodes = [new("logic", "LogicNot", "Logic", JsonDefaults.Element(new { }))] });
                window = new MainWindow(session, directory.FullName) { Width = 1120, Height = 760 };
                ApplyWorkspaceTheme(window);
                window.Show();
                await window.WorkspaceReady;
                await window.Workspace.OpenProjectAsync(path);
                window.Navigate(WorkspacePage.Projects);
                window.Workspace.SelectedProject = Assert.Single(window.Workspace.RecentProjects);
                window.UpdateLayout();
                var detail = Descendants(window).OfType<TextBox>().Single(box => box.IsVisible && box.Text.Contains(path));
                Assert.Contains("最后打开", detail.Text);
                var selection = window.Workspace.SelectedProject;
                await ClickLanguageButton(FindControl<Button>(window, "LanguageToggle"), window, "en-US");
                Assert.Contains("Last opened:", detail.Text);
                Assert.Contains("Status: Available", detail.Text);
                Assert.Contains("自定义 {project}", detail.Text);
                Assert.Contains(path, detail.Text);
                Assert.Same(selection, window.Workspace.SelectedProject);
                window.Navigate(WorkspacePage.Settings);
                window.UpdateLayout();
                var cache = Descendants(window).OfType<TextBlock>().Single(block => block.IsVisible && block.Text.Contains("512 MiB"));
                Assert.Contains("Result image budget", cache.Text);
                await ClickLanguageButton(FindControl<Button>(window, "LanguageToggle"), window, "zh-CN");
                Assert.Contains("当前会话结果图像预算", cache.Text);
                Assert.Contains("512 MiB", cache.Text);
                window.Navigate(WorkspacePage.Projects);
                Assert.Contains("最后打开", detail.Text);
                Assert.Same(selection, window.Workspace.SelectedProject);
            }
            finally
            {
                if (window is not null) await window.CloseEditorAsync(true);
                UiText.Current.SetLanguage("zh-CN");
                directory.Delete(recursive: true);
            }
        });
    }

    [Fact]
    public void ExamplesApplyOnlyTheLatestRequestedDirectoryAfterAnActiveOperation()
    {
        RunSta(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("VisionForge-example-directories-");
            using var session = new EditorSession();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var a = CreateFixture("a"); var b = CreateFixture("b"); var c = CreateFixture("c");
                using var examples = new VisionPlatform.Editor.Wpf.Examples.ExamplesViewModel(session, a,
                    () => Path.Combine(directory.FullName, "opened"), () => { entered.TrySetResult(); return release.Task; }, () => { });
                using var workspace = new WorkspaceViewModel(session, directory.FullName);
                workspace.ExamplesDirectory = a;
                await workspace.SaveSettingsAsync();
                var reloads = new List<Task>();
                var loadedRoots = new List<string>();
                workspace.ExamplesDirectoryChanged += (_, _) => reloads.Add(examples.ReloadAsync(workspace.Settings.ExamplesDirectory));
                examples.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(examples.CatalogRoot)) loadedRoots.Add(examples.CatalogRoot);
                };
                await examples.InitializeAsync();
                Assert.Equal("workspace-a", Assert.Single(examples.Items).Manifest.Id);
                var active = examples.OpenSelectedAsync();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                workspace.ExamplesDirectory = b;
                await workspace.SaveSettingsAsync();
                workspace.ExamplesDirectory = c;
                await workspace.SaveSettingsAsync();
                Assert.Equal(c, (await new WorkspaceStateStore(directory.FullName).LoadAsync()).Settings.ExamplesDirectory);
                Assert.Equal(a, examples.CatalogRoot);
                Assert.True(examples.CatalogStatus?.Pending);
                release.TrySetResult(false);
                await Task.WhenAll(reloads.Append(active)).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(new[] { a, c }, loadedRoots);
                Assert.Equal(c, examples.CatalogRoot);
                var entry = Assert.Single(examples.Items);
                Assert.Equal("workspace-c", entry.Manifest.Id);
                Assert.Equal(Path.Combine(c, "project.json"), entry.ProjectPath);
                var copied = await examples.CopyProjectPathAsync(entry.ProjectPath);
                Assert.Equal("workspace-c · 副本", (await new ProjectStore(session.Registry).LoadAsync(copied)).ProjectName);
                await examples.ReloadAsync(Path.Combine(directory.FullName, "missing"));
                Assert.Equal(c, examples.CatalogRoot);
                Assert.Equal(entry, Assert.Single(examples.Items));
            }
            finally
            {
                release.TrySetResult(false);
                directory.Delete(recursive: true);
            }

            string CreateFixture(string id)
            {
                var root = Path.Combine(directory.FullName, id);
                Directory.CreateDirectory(root);
                var identity = "workspace-" + id;
                File.WriteAllText(Path.Combine(root, "project.json"),
                    System.Text.Json.JsonSerializer.Serialize(new ProjectDocument { ProjectName = identity, Nodes = [new("logic", "LogicNot", "Logic", JsonDefaults.Element(new { }))] }, JsonDefaults.Options));
                File.WriteAllText(Path.Combine(root, "README.md"), identity);
                File.WriteAllBytes(Path.Combine(root, "preview.png"), [0]);
                var files = Directory.GetFiles(root).ToDictionary(file => Path.GetFileName(file)!,
                    file => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))));
                File.WriteAllText(Path.Combine(root, "manifest.json"), System.Text.Json.JsonSerializer.Serialize(
                    new VisionPlatform.Plugins.Samples.ExampleManifest
                    { Id = identity, Name = identity, Preview = "preview.png", Project = "project.json", Files = files }, JsonDefaults.Options));
                return root;
            }
        });
    }



    [Fact]
    public void RenameSearchAndCancellationWorkThroughTheWindowControls()
    {
        RunSta(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("VisionForge-management-window-");
            var registry = BuiltinRegistration.CreateRegistry();
            var gate = new WorkspaceRunNode();
            registry.Register("WorkspaceRunTest", () => gate);
            using var session = new EditorSession(registry);
            session.Catalog.Register<EmptyWorkspaceParameters>("WorkspaceRunTest", "Run test", "Test");
            MainWindow? window = null;
            try
            {
                var path = Path.Combine(directory.FullName, "project.json");
                var store = new ProjectStore(registry);
                await new WorkspaceStateStore(directory.FullName).SaveAsync(new(1, new WorkspaceSettings
                {
                    DefaultProjectDirectory = directory.FullName, LogEnabled = false
                }, []));
                await store.SaveAsync(path, new()
                {
                    ProjectName = "用户工程",
                    Nodes = [new("run", "WorkspaceRunTest", "Run test", JsonDefaults.Element(new { Value = false }))]
                });
                window = new MainWindow(session, directory.FullName) { Width = 1160, Height = 790 };
                ApplyWorkspaceTheme(window);
                window.Show();
                await window.WorkspaceReady;
                await window.Workspace.OpenProjectAsync(path);
                session.CommitParameters(Assert.Single(session.Nodes), JsonDefaults.Element(new { Value = true }));
                window.Navigate(WorkspacePage.Projects);
                window.UpdateLayout();
                var search = FindControl<TextBox>(window, "ProjectSearch");
                var grid = FindControl<DataGrid>(window, "ProjectsGrid");
                search.Text = "no matching project";
                Assert.Empty(grid.Items);
                window.Navigate(WorkspacePage.Dashboard);
                var recent = FindControl<ItemsControl>(window, "DashboardRecentProjects");
                Assert.Equal("用户工程", Assert.IsType<RecentProjectEntry>(Assert.Single(recent.Items.Cast<object>())).Name);
                window.Navigate(WorkspacePage.Projects);
                Assert.Equal("no matching project", search.Text);
                Assert.Empty(grid.Items);
                search.Clear();
                grid.SelectedIndex = 0;

                window.Workspace.RenameText = "仅改工程名";
                Invoke(FindControl<Button>(window, "RenameManagedProject"));
                await WaitForWorkspaceAsync(() => session.ProjectName == "仅改工程名" && !window.Workspace.IsWorking);
                var renamed = await store.LoadAsync(path);
                Assert.Equal("仅改工程名", renamed.ProjectName);
                Assert.False(renamed.Nodes.Single().Parameters.GetProperty("Value").GetBoolean());
                Assert.Contains("仅改工程名 *", window.Title);
                Assert.True(session.Nodes.Single().Parameters.GetProperty("Value").GetBoolean());
                Assert.Equal("仅改工程名", Assert.IsType<RecentProjectEntry>(Assert.Single(grid.Items.Cast<object>())).Name);
                Assert.Equal("仅改工程名", Assert.IsType<RecentProjectEntry>(Assert.Single(recent.Items.Cast<object>())).Name);

                window.Navigate(WorkspacePage.Editor);
                window.UpdateLayout();
                var save = FindControl<Button>(window, "SaveProject");
                await WaitForWorkspaceAsync(() => !session.IsBusy && save.IsEnabled);
                Invoke(save);
                await WaitForWorkspaceAsync(() => !session.HasChanges);
                Assert.True((await store.LoadAsync(path)).Nodes.Single().Parameters.GetProperty("Value").GetBoolean());
                Assert.Empty(window.Workspace.RunHistory);
                var run = FindControl<Button>(window, "RunAll");
                var cancel = FindControl<Button>(window, "CancelRun");
                await WaitForWorkspaceAsync(() => run.IsEnabled);
                Invoke(run);
                await WaitForWorkspaceAsync(() => window.Workspace.RunHistory.Count == 1 && !session.IsBusy);
                gate.WaitForCancel = true;
                await WaitForWorkspaceAsync(() => run.IsEnabled);
                Invoke(run);
                await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitForWorkspaceAsync(() => cancel.IsEnabled);
                Invoke(cancel);
                await WaitForWorkspaceAsync(() => window.Workspace.RunHistory.Count == 2 && !session.IsBusy);
                Assert.Empty(session.Results);
                Assert.Empty(session.CurrentOutputs);
                window.Navigate(WorkspacePage.Dashboard);
                window.UpdateLayout();
                Assert.Equal("已取消", FindControl<TextBlock>(window, "DashboardLastRunStatus").Text);
                Assert.Equal("就绪", FindControl<TextBlock>(window, "WorkbenchReadiness").Text);
                SaveWorkspaceScreenshot(window, "dashboard-cancelled.png");

                window.Navigate(WorkspacePage.Editor);
                gate.WaitForCancel = false;
                await WaitForWorkspaceAsync(() => run.IsEnabled);
                Invoke(run);
                await WaitForWorkspaceAsync(() => window.Workspace.RunHistory.Count == 3 && !session.IsBusy);
                Assert.Equal(new[] { "Success", "Cancelled", "Success" }, window.Workspace.RunHistory.Reverse().Select(record => record.Status));
            }
            finally
            {
                if (window is not null) await window.CloseEditorAsync(true);
                UiText.Current.SetLanguage("zh-CN");
                directory.Delete(recursive: true);
            }
        });
    }

    [Fact]
    public void SettingsShowTheActiveDirectoryOnFailureAndRetryTheSavedPath()
    {
        RunSta(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("VisionForge-settings-window-");
            using var session = new EditorSession();
            MainWindow? window = null;
            try
            {
                var active = Path.Combine(directory.FullName, "first");
                Directory.CreateDirectory(active);
                await new WorkspaceStateStore(directory.FullName).SaveAsync(new(1, new WorkspaceSettings
                {
                    DefaultProjectDirectory = Path.Combine(directory.FullName, "projects"),
                    ExamplesDirectory = active, LogDirectory = Path.Combine(directory.FullName, "logs"), LogEnabled = false
                }, []));
                window = new MainWindow(session, directory.FullName) { Width = 1160, Height = 790 };
                ApplyWorkspaceTheme(window);
                window.Show();
                await window.WorkspaceReady;
                window.Navigate(WorkspacePage.Settings);
                window.UpdateLayout();
                var next = Path.Combine(directory.FullName, "missing");
                FindControl<TextBox>(window, "ExamplesDirectory").Text = next;
                Invoke(FindControl<Button>(window, "SaveWorkspaceSettings"));
                var retry = FindControl<Button>(window, "RetryExampleDirectory");
                await WaitForWorkspaceAsync(() => retry.IsEnabled);
                Assert.Equal(next, (await new WorkspaceStateStore(directory.FullName).LoadAsync()).Settings.ExamplesDirectory);
                Assert.Equal(active, window.Examples.CatalogRoot);
                Assert.Equal(next, window.Workspace.ExamplesDirectoryStatus?.Requested);
                var message = FindControl<TextBlock>(window, "ExampleDirectoryLoadStatus");
                Assert.Contains(next, message.Text);
                Assert.Contains(active, message.Text);
                Assert.Contains("加载失败", message.Text);
                SaveWorkspaceScreenshot(window, "examples-directory-failure.png");

                var sample = Path.Combine(WorkspaceSettings.FindExamples(), "image-management-roundtrip");
                Directory.CreateDirectory(next);
                foreach (var file in Directory.GetFiles(sample))
                    File.Copy(file, Path.Combine(next, Path.GetFileName(file)));
                Invoke(retry);
                await WaitForWorkspaceAsync(() => window.Examples.CatalogRoot == next && !window.Examples.IsBusy);
                Assert.Null(window.Workspace.ExamplesDirectoryStatus?.Error);
                Assert.Equal(Path.Combine(next, "project.json"), Assert.Single(window.Examples.Items).ProjectPath);
                window.Navigate(WorkspacePage.Examples);
                window.UpdateLayout();
                Assert.Single(FindControl<ListBox>(window, "ExampleList").Items.Cast<object>());
                Invoke(FindControl<Button>(window, "OpenExample"));
                await WaitForWorkspaceAsync(() => session.ProjectPath is not null && !window.Examples.IsBusy);
                var opened = Assert.IsType<string>(session.ProjectPath);
                Assert.StartsWith(window.Workspace.Settings.DefaultProjectDirectory, opened, StringComparison.OrdinalIgnoreCase);
                Assert.NotEqual(Path.Combine(next, "project.json"), opened);
                Assert.Contains(session.Nodes, node => node.TypeId == "GenerateImage");
            }
            finally
            {
                if (window is not null) await window.CloseEditorAsync(true);
                UiText.Current.SetLanguage("zh-CN");
                directory.Delete(recursive: true);
            }
        });
    }

    private static async Task WaitForWorkspaceAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!ready()) await Task.Delay(20, timeout.Token);
    }

    private static void ApplyWorkspaceTheme(Window window) =>
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });

    private static void SaveWorkspaceScreenshot(Window window, string file)
    {
        if (Environment.GetEnvironmentVariable("VISIONFORGE_WORKSPACE_UI") is not { Length: > 0 } directory) return;
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var width = (int)(content.ActualWidth + content.Margin.Left + content.Margin.Right);
        var height = (int)(content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, file));
        encoder.Save(stream);
    }

    public sealed record EmptyWorkspaceParameters
    {
        public bool Value { get; init; }
    }

    private sealed class WorkspaceRunNode : IExecutableNode
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WaitForCancel { get; set; }
        public NodeDescriptor Descriptor { get; } = new("WorkspaceRunTest", "1.0.0", [], [new("Result", typeof(bool))]);
        public IReadOnlyList<string> ValidateParameters(System.Text.Json.JsonElement parameters) => [];
        public async ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
        {
            if (WaitForCancel)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new(new Dictionary<string, object> { ["Result"] = true });
        }
    }

    private static void RunSta(Func<Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await test(); }
                catch (Exception ex) { failure = ex; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(40)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

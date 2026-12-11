using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Graph;
using VisionPlatform.Editor.Wpf.Parameters;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class ImageManagementWindowTests
{
    [Fact]
    public void WindowFindsOperatorsAndRunsOfflineExamplesWithRealResults()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await RunAsync(); }
                catch (Exception e) { failure = e; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static async Task RunAsync()
    {
        var state = Directory.CreateTempSubdirectory("VisionForge-065-window-");
        await new WorkspaceStateStore(state.FullName).SaveAsync(new(1,
            new WorkspaceSettings { DefaultProjectDirectory = Path.Combine(state.FullName, "Projects"), LogDirectory = Path.Combine(state.FullName, "Logs") }, []));
        using var session = new EditorSession();
        var window = new MainWindow(session, state.FullName) { Width = 1300, Height = 820 };
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show();
            await window.WorkspaceReady;
            foreach (var (query, id) in new[] { ("读取图像", "ImageInput"), ("保存图像", "SaveImage"),
                       ("生成图像", "GenerateImage"), ("生成 Excel", "GenerateExcel"), ("文件读取", "FileRead") })
            {
                using var toolbox = new GraphEditorState();
                toolbox.Attach(session);
                toolbox.SearchText = query;
                Assert.Contains(toolbox.Toolbox, choice => choice.TypeId == id);
            }
            await ExampleAsync("image-management-roundtrip");
            Assert.True(session.InspectOutput("read", "Image"));
            Assert.True(File.Exists(Assert.IsType<string>(session.CurrentOutputs["save"]["Path"])));
            Assert.True(session.InspectOutput("generate", "Image"));
            await CaptureAsync(window, "图像管理-棋盘格");
            await ExampleAsync("ocr-chinese-excel");
            Assert.Equal("产品编号 A0123", session.CurrentOutputs["text"]["Text"]);
            Assert.True(session.InspectOutput("ocr", "Result"));
            var tabs = Assert.IsType<TabControl>(window.FindName("InspectorTabs"));
            tabs.SelectedIndex = 0;
            await Arrange(window);
            var panel = Assert.IsType<ParameterPanel>(window.FindName("ParametersView"));
            var languages = Walk(panel).OfType<OcrLanguageEditor>().Single();
            Assert.Equal("chi_sim+eng", languages.SelectedValue);
            Assert.Equal(3, languages.Items.Count);
            await CaptureAsync(window, "中英OCR-语言与识别结果");
            Assert.True(session.InspectOutput("excel", "Path"));
            await Arrange(window);
            Assert.NotNull(Walk(panel).OfType<DisplayFieldSelector>().FirstOrDefault());
            Assert.True(File.Exists(Assert.IsType<string>(session.CurrentOutputs["excel"]["Path"])));
            await CaptureAsync(window, "生成Excel-列与保存路径");
        }
        finally
        {
            await window.CloseEditorAsync(true);
            state.Delete(recursive: true);
        }

        async Task ExampleAsync(string id)
        {
            window.Navigate(WorkspacePage.Examples);
            window.Examples.Selected = window.Examples.Items.Single(e => e.Manifest.Id == id);
            await window.Examples.OpenSelectedAsync();
            Assert.False(Directory.Exists(Path.Combine(session.ResourceRoot, "outputs")));
            await session.RunAsync();
            window.Navigate(WorkspacePage.Editor);
            await Arrange(window);
        }
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject visual)
    {
        yield return visual;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            foreach (var item in Walk(VisualTreeHelper.GetChild(visual, i))) yield return item;
    }

    private static async Task Arrange(Window window) =>
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);

    private static async Task CaptureAsync(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("VISIONFORGE_065_UI") is not { Length: > 0 } folder) return;
        await Arrange(window);
        Directory.CreateDirectory(folder);
        var rendered = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        rendered.Render(window);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(rendered));
        using var stream = File.Create(Path.Combine(folder, name + ".png"));
        png.Save(stream);
    }
}

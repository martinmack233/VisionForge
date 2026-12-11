using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VisionPlatform.Algorithms.ImageProcessing;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Runtime.Projects;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Graph;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Parameters;
using VisionPlatform.Editor.Wpf.Workspace;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class DesktopEditorInteractionTests
{
    [Fact]
    public Task GraphDeleteUsesActualFocusAndLeavesResultAndTextEditingCommandsAvailable() => InWindowAsync(async (window, session, _) =>
    {
        session.AddNode("GenerateImage", 50, 60);
        session.AddNode("GenerateImage", 450, 60);
        await session.RunAsync();
        var graph = (GraphEditorView)window.FindName("GraphView");
        var canvas = (FrameworkElement)graph.FindName("NodeCanvas");
        var inspector = (TabControl)window.FindName("InspectorTabs");
        inspector.SelectedIndex = 1;
        await Arrange(window);
        var grid = (DataGrid)window.FindName("ExecutionGrid");
        grid.SelectedIndex = 0;
        grid.UpdateLayout();
        var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
        var cell = Descendants(row).OfType<DataGridCell>().First();
        graph.State.SelectAllCommand.Execute(null);
        Focus(window, cell);
        PressDelete(cell);
        Assert.Equal(2, session.Nodes.Count);
        Assert.True(ApplicationCommands.Copy.CanExecute(null, cell));
        var copiedRows = new List<string>();
        grid.CopyingRowClipboardContent += (_, e) => copiedRows.AddRange(e.ClipboardRowContent.Select(value => value.Content?.ToString() ?? ""));
        var previousClipboard = Clipboard.GetDataObject();
        try
        {
            ApplicationCommands.Copy.Execute(null, cell);
            Assert.Contains("Success", copiedRows);
        }
        finally
        {
            if (previousClipboard is not null) Clipboard.SetDataObject(previousClipboard, true);
            else Clipboard.Clear();
        }

        Focus(window, canvas);
        PressDelete(canvas);
        Assert.Empty(session.Nodes);
        graph.UndoCommand.Execute(null);
        Assert.Equal(2, session.Nodes.Count);

        var project = Find<TextBox>(window, "ProjectName");
        Focus(window, project);
        project.SetCurrentValue(TextBox.TextProperty, "temporary");
        ApplicationCommands.SelectAll.Execute(null, project);
        Assert.Equal("temporary", project.SelectedText);
        PressDelete(project);
        if (project.Text.Length > 0) EditingCommands.Delete.Execute(null, project);
        Assert.Empty(project.Text);
        Assert.Equal(2, session.Nodes.Count);
    });

    [Fact]
    public Task ParameterDraftsKeepInvalidTextAcrossSelectionAndClearOnApplyDeleteOrProjectChange() => InWindowAsync(async (window, session, _) =>
    {
        session.AddNode("GaussianBlur", 50, 60);
        var first = session.SelectedNode!;
        session.AddNode("GaussianBlur", 450, 60);
        var second = session.SelectedNode!;
        var panel = (ParameterPanel)window.FindName("ParametersView");
        int AppliedKernel() => first.Parameters.GetProperty("Options").GetProperty("KernelSize").GetInt32();
        TextBox Kernel() => Find<TextBox>(panel, "Parameter.Options.KernelSize");

        session.SelectedNode = first;
        await Arrange(window);
        Assert.Equal(5, AppliedKernel());
        Kernel().SetCurrentValue(TextBox.TextProperty, "9");
        Assert.True(panel.HasUnappliedDraft);
        Assert.Equal(Visibility.Visible, Find<TextBlock>(panel, "ParameterDraftStatus").Visibility);
        session.SelectedNode = second;
        await Arrange(window);
        Assert.Equal("5", Kernel().Text);
        Kernel().SetCurrentValue(TextBox.TextProperty, "not a number");
        session.SelectedNode = first;
        await Arrange(window);
        Assert.Equal("9", Kernel().Text);
        Assert.Equal(5, AppliedKernel());
        Assert.True(panel.ApplyChanges());
        Assert.Equal(9, AppliedKernel());
        Assert.False(panel.HasUnappliedDraft);
        Assert.True(panel.HasAnyUnappliedDraft);
        session.SelectedNode = second;
        await Arrange(window);
        Assert.Equal("not a number", Kernel().Text);
        Assert.False(panel.ApplyChanges());
        session.RemoveNode(second);
        Assert.False(panel.HasAnyUnappliedDraft);

        session.SelectedNode = first;
        await Arrange(window);
        Kernel().SetCurrentValue(TextBox.TextProperty, "13");
        await session.NewAsync();
        session.AddNode("GaussianBlur");
        await Arrange(window);
        Assert.Equal("5", Kernel().Text);
        Assert.False(panel.HasAnyUnappliedDraft);
    });

    [Fact]
    public Task CompactLayoutKeepsCanvasAvailableAndRestoresTheStoredInspectorWidth() => InWindowAsync(async (window, session, state) =>
    {
        session.AddNode("GenerateImage", 50, 60);
        await session.RunAsync();
        var graph = (GraphEditorView)window.FindName("GraphView");
        var canvas = (Nodify.NodifyEditor)graph.FindName("NodeCanvas");
        var inspector = (TabControl)window.FindName("InspectorTabs");
        var view = (FrameworkElement)window.FindName("Viewport");
        var status = Find<TextBlock>(window, "EditorStatus");
        var selected = session.SelectedNode;
        var image = session.DisplayImage;
        foreach (var language in new[] { "zh-CN", "en-US" })
        {
            UiText.Current.SetLanguage(language);
            foreach (var (width, height) in new[] { (1550, 800), (1280, 800), (1024, 600), (820, 600) })
            {
                window.Width = width; window.Height = height;
                session.SetStatus("Ready");
                await Arrange(window);
                var singleLineHeight = canvas.ActualHeight;
                var full = string.Join("\r\n", Enumerable.Range(1, 16).Select(i => "Output " + i));
                session.SetStatus(full);
                await Arrange(window);
                Assert.Equal(singleLineHeight, canvas.ActualHeight, 3);
                Assert.DoesNotContain('\n', status.Text);
                Assert.Equal(full, status.ToolTip);
                Assert.True(canvas.ActualWidth >= 320);
                Assert.True(view.ActualHeight > 0);
                Assert.True(Find<Button>(window, "ImportImage").IsVisible);
                Assert.True(Find<Button>(window, "SaveProject").IsVisible);
                Assert.True(Find<Button>(window, "RunAll").IsVisible);
                Assert.True(Find<Button>(window, "RunSingle").IsVisible);
                Assert.True(Find<Button>(window, "CancelRun").IsVisible);
                if (width <= 1024)
                {
                    Assert.False(inspector.IsVisible);
                    var toolboxButton = (Button)graph.FindName("ToggleToolboxButton");
                    Assert.True(toolboxButton.IsVisible);
                    Invoke(toolboxButton);
                    await Arrange(window);
                    Assert.True(((ListBox)graph.FindName("ToolboxList")).IsVisible);
                    var inspectorButton = Find<Button>(window, "ToggleInspector");
                    Invoke(inspectorButton);
                    await Arrange(window);
                    Assert.True(inspector.IsVisible);
                    Assert.True(((ParameterPanel)window.FindName("ParametersView")).IsVisible);
                    Assert.True(canvas.ActualWidth >= 320);
                    Invoke(inspectorButton);
                    await Arrange(window);
                }
            }
        }
        window.Width = 1550;
        await Arrange(window);
        Assert.True(inspector.IsVisible);
        Assert.Equal(410, inspector.ActualWidth, 0);
        Assert.Equal(410, (await new EditorWorkspaceLayoutStore(state).LoadAsync()).InspectorWidth);
        Assert.Same(selected, session.SelectedNode);
        Assert.Same(image, session.DisplayImage);
        Assert.Same(graph, window.FindName("GraphView"));

        window.Width = 820; window.Height = 600;
        await Arrange(window);
        Invoke((Button)graph.FindName("ToggleToolboxButton"));
        await Arrange(window);
        graph.State.SearchText = "GenerateImage";
        var toolbox = (ListBox)graph.FindName("ToolboxList");
        await Arrange(window);
        toolbox.SelectedIndex = 0;
        toolbox.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = Control.MouseDoubleClickEvent });
        Assert.Equal(2, session.Nodes.Count);
        Invoke(Find<Button>(window, "RunAll"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (session.IsBusy || session.Results.Count < 2) await Task.Delay(25, timeout.Token);
        await Arrange(window);
        Assert.All(session.Results, result => Assert.Equal("Success", result.Status));
        Assert.True(inspector.IsVisible);
        Assert.Equal(1, inspector.SelectedIndex);
    }, inspectorWidth: 410);

    [Fact]
    public Task RoundThreeUndoAndRedoPreserveDraftForTheSameParameterBaseline() => InWindowAsync(async (window, session, state) =>
    {
        session.AddNode("GenerateImage", 50, 60);
        var source = session.SelectedNode!;
        session.CommitParameters(source, JsonDefaults.Element(new GenerateImageOptions
        { Pattern = GeneratedImagePattern.Checkerboard, Width = 48, Height = 32, CellSize = 4 }));
        session.AddNode("GaussianBlur", 450, 60);
        var blur = session.SelectedNode!;
        var nodeId = blur.NodeId;
        Assert.True(session.TryConnect(source.Outputs.Single(p => p.Name == "Image"), blur.Inputs.Single(p => p.Name == "Image"), out _));
        var panel = (ParameterPanel)window.FindName("ParametersView");
        var graph = (GraphEditorView)window.FindName("GraphView");
        TextBox Kernel() => Find<TextBox>(panel, "Parameter.Options.KernelSize");
        int AppliedKernel() => session.Nodes.Single(n => n.NodeId == nodeId).Parameters.GetProperty("Options").GetProperty("KernelSize").GetInt32();
        var a = Path.Combine(state, "a.json");
        var b = Path.Combine(state, "b.json");
        await session.SaveAsync(a);
        File.Copy(a, b); // Deliberately reuse the same project and node IDs in another file.
        await Arrange(window);
        Assert.Equal(5, AppliedKernel());
        Kernel().SetCurrentValue(TextBox.TextProperty, "9");
        session.AddNode("LogicNot");
        graph.UndoCommand.Execute(null);
        await Arrange(window);
        Assert.DoesNotContain(session.Nodes, node => node.TypeId == "LogicNot");
        Assert.Equal("9", Kernel().Text);
        Assert.True(panel.HasUnappliedDraft);
        Assert.Equal(Visibility.Visible, Find<TextBlock>(panel, "ParameterDraftStatus").Visibility);
        Assert.Equal(5, AppliedKernel());

        Invoke(Find<Button>(window, "RunAll"));
        await Eventually(() => !session.IsBusy && session.Results.Any(result => result.NodeId == nodeId));
        Assert.All(session.Results, result => Assert.Equal("Success", result.Status));
        var input = Assert.IsType<ImageFrame>(session.CurrentOutputs[source.NodeId]["Image"]);
        var actual = Assert.IsType<ImageFrame>(session.CurrentOutputs[nodeId]["ProcessedImage"]);
        using (var expectedFive = GaussianBlurProcessor.Process(input, new() { KernelSize = 5 }))
        using (var expectedNine = GaussianBlurProcessor.Process(input, new() { KernelSize = 9 }))
        using (var actualPixels = actual.Lease())
        using (var fivePixels = expectedFive.Lease())
        using (var ninePixels = expectedNine.Lease())
        {
            Assert.All(Enumerable.Range(0, actual.Height), y =>
                Assert.True(actualPixels.GetRowSpan(y).SequenceEqual(fivePixels.GetRowSpan(y))));
            Assert.Contains(Enumerable.Range(0, actual.Height), y =>
                !actualPixels.GetRowSpan(y).SequenceEqual(ninePixels.GetRowSpan(y)));
        }
        ((TabControl)window.FindName("InspectorTabs")).SelectedIndex = 0;
        await Arrange(window);
        Assert.Equal("9", Kernel().Text);
        Kernel().SetCurrentValue(TextBox.TextProperty, "invalid-kernel");
        graph.RedoCommand.Execute(null);
        Assert.Contains(session.Nodes, node => node.TypeId == "LogicNot");
        graph.UndoCommand.Execute(null);
        await Arrange(window);
        Assert.Equal("invalid-kernel", Kernel().Text);
        Assert.False(panel.ApplyChanges());
        Assert.Equal(5, AppliedKernel());
        session.CommitParameters(session.Nodes.Single(n => n.NodeId == nodeId),
            JsonDefaults.Element(new { Options = new { KernelSize = 7 } }));
        await Arrange(window);
        Assert.Equal("7", Kernel().Text);
        Assert.False(panel.HasUnappliedDraft);
        graph.UndoCommand.Execute(null);
        await Arrange(window);
        Assert.Equal("5", Kernel().Text);
        Assert.False(panel.HasUnappliedDraft);
        Kernel().SetCurrentValue(TextBox.TextProperty, "11");
        await session.OpenConfigurationAsync(b);
        session.SelectedNode = session.Nodes.Single(n => n.NodeId == nodeId);
        await Arrange(window);
        Assert.Equal("5", Kernel().Text);
        Assert.False(panel.HasAnyUnappliedDraft);
        Kernel().SetCurrentValue(TextBox.TextProperty, "unapplied before deletion");
        session.RemoveNode(session.SelectedNode!);
        graph.UndoCommand.Execute(null);
        await Arrange(window);
        Assert.Equal("5", Kernel().Text);
        Assert.False(panel.HasUnappliedDraft);
    });

    [Fact]
    public Task RoundThreeFileMenuOpensIndependentDemoCopies() => InWindowAsync(async (window, session, state) =>
    {
        var menu = Find<Menu>(window, "EditorMenu");
        var file = menu.Items.OfType<MenuItem>().First();
        var demo = file.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == "DemoProject");
        async Task OpenDemo(string? previous)
        {
            file.IsSubmenuOpen = true;
            await Arrange(window);
            var peer = new MenuItemAutomationPeer(demo);
            Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
            await Eventually(() => !session.IsBusy && session.ProjectPath is { } path && path != previous);
        }

        await OpenDemo(null);
        var first = session.ProjectPath!;
        Assert.StartsWith(state, first, StringComparison.OrdinalIgnoreCase);
        session.RenameNode(session.Nodes.Single(n => n.NodeId == "blur"), "Edited synthetic demo");
        Invoke(Find<Button>(window, "SaveProject"));
        await Eventually(() => !session.IsBusy && !session.HasChanges);
        var firstFiles = Directory.EnumerateFiles(Path.GetDirectoryName(first)!).ToDictionary(path => path, File.ReadAllBytes);
        await OpenDemo(first);
        Assert.Equal("DemoInspection-B", session.ProjectName);
        Assert.Equal("GaussianBlur", session.Nodes.Single(n => n.NodeId == "blur").Name);
        foreach (var (path, bytes) in firstFiles)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        await window.OpenProjectAsync(first);
        Assert.Equal("Edited synthetic demo", session.Nodes.Single(n => n.NodeId == "blur").Name);
    });

    [Fact]
    public Task RoundThreeSaveCommandsKeepAOnFailureAndSwitchToBOnSuccess()
    {
        string? selectedTarget = null;
        return InWindowAsync(async (window, session, state) =>
        {
            var a = Path.Combine(state, "a", "A.json");
            var b = Path.Combine(state, "b", "B.json");
            session.AddNode("LogicNot", 50, 60);
            await session.SaveAsync(a);
            var sidecar = EditorLayoutStore.SidecarPath(b);
            Directory.CreateDirectory(sidecar);
            var sentinel = Path.Combine(sidecar, "keep.txt");
            await File.WriteAllTextAsync(sentinel, "preserve");
            session.RenameNode(session.Nodes.Single(), "Pending before Save As");

            var canvas = (FrameworkElement)((GraphEditorView)window.FindName("GraphView")).FindName("NodeCanvas");
            Focus(window, canvas);
            StudioCommands.SaveAs.Execute(null, canvas);
            await Eventually(() => !session.IsBusy && session.StatusMessage.Contains(sidecar));
            Assert.Equal(a, session.ProjectPath);
            Assert.Equal(Path.GetDirectoryName(a), session.ResourceRoot);
            Assert.True(session.HasChanges);
            Assert.False(File.Exists(b));
            Assert.Equal("preserve", await File.ReadAllTextAsync(sentinel));
            Assert.Contains(" *", window.Title);

            var gesture = Assert.IsType<KeyGesture>(Assert.Single(StudioCommands.Save.InputGestures.Cast<InputGesture>()));
            Assert.Equal(Key.S, gesture.Key);
            Assert.Equal(ModifierKeys.Control, gesture.Modifiers);
            session.RenameNode(session.Nodes.Single(), "Ctrl+S updates A");
            StudioCommands.Save.Execute(null, canvas);
            await Eventually(() => !session.IsBusy && !session.HasChanges);
            var store = new ProjectStore(session.Registry);
            Assert.Equal("Ctrl+S updates A", (await store.LoadAsync(a)).Nodes.Single().Name);

            // Use a different target for the successful command. The failed target remains untouched.
            selectedTarget = Path.Combine(state, "c", "B-ok.json");
            StudioCommands.SaveAs.Execute(null, canvas);
            await Eventually(() => !session.IsBusy && session.ProjectPath == selectedTarget);
            Assert.Equal(Path.GetDirectoryName(selectedTarget), session.ResourceRoot);
            session.RenameNode(session.Nodes.Single(), "Ctrl+S updates B");
            StudioCommands.Save.Execute(null, canvas);
            await Eventually(() => !session.IsBusy && !session.HasChanges);
            Assert.Equal("Ctrl+S updates A", (await store.LoadAsync(a)).Nodes.Single().Name);
            Assert.Equal("Ctrl+S updates B", (await store.LoadAsync(selectedTarget)).Nodes.Single().Name);
        }, chooseSavePath: (root, _) => selectedTarget ?? Path.Combine(root, "b", "B.json"));
    }

    [Fact]
    public Task RoundThreeGraphClipboardAndUndoRespectProjectState() => InWindowAsync(async (window, session, state) =>
    {
        var graph = (GraphEditorView)window.FindName("GraphView");
        session.AddNode("LogicNot");
        session.UpdateRoi(new(44, 42, 14, 16, 20, "source:unrelated"));
        graph.State.SelectAllCommand.Execute(null);
        graph.CopyCommand.Execute(null);
        await session.NewAsync();
        session.AddNode("LogicOr", 400, 60);
        session.UpdateRoi(new(14, 12, 10, 8, 5, "target:keep"));
        var roi = session.SnapshotProject().ROI.ToArray();
        await session.SaveAsync(Path.Combine(state, "target.json"));

        Assert.DoesNotContain(" *", window.Title);
        graph.PasteCommand.Execute(null);
        Assert.Equal(2, session.Nodes.Count);
        Assert.Equal<VisionPlatform.Contracts.Geometry.RotatedRectRoi>(roi, session.SnapshotProject().ROI);
        Assert.Contains(" *", window.Title);
        graph.UndoCommand.Execute(null);
        Assert.Single(session.Nodes);
        Assert.DoesNotContain(" *", window.Title);
        graph.RedoCommand.Execute(null);
        Assert.Equal(2, session.Nodes.Count);
        Assert.Contains(" *", window.Title);
    });

    private static async Task Eventually(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!ready()) await Task.Delay(20, timeout.Token);
    }

    private static Task InWindowAsync(Func<MainWindow, EditorSession, string, Task> test, double inspectorWidth = 315,
        Func<string, string?, string?>? chooseSavePath = null)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                var state = Directory.CreateTempSubdirectory("vf-desktop-test-");
                MainWindow? window = null;
                Exception? failure = null;
                try
                {
                    await new WorkspaceStateStore(state.FullName).SaveAsync(new(1,
                        new WorkspaceSettings { DefaultProjectDirectory = state.FullName, LogDirectory = state.FullName }, []));
                    await new EditorWorkspaceLayoutStore(state.FullName).SaveAsync(new(InspectorWidth: inspectorWidth));
                    using var session = new EditorSession();
                    window = new MainWindow(session, state.FullName,
                        chooseSavePath is null ? null : path => chooseSavePath(state.FullName, path)) { Width = 1550, Height = 800 };
                    window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
                    window.Show(); await window.WorkspaceReady;
                    window.Navigate(WorkspacePage.Editor);
                    await Arrange(window);
                    try { await test(window, session, state.FullName); }
                    finally { await window.CloseEditorAsync(true); }
                }
                catch (Exception error) { failure = error; }
                finally
                {
                    UiText.Current.SetLanguage("zh-CN");
                    state.Delete(recursive: true);
                    if (failure is not null) completion.TrySetException(failure);
                    else completion.TrySetResult();
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    private static async Task Arrange(Window window)
    {
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        await Task.Delay(35);
        window.UpdateLayout();
    }

    private static void Focus(Window window, FrameworkElement element)
    {
        window.Activate();
        Keyboard.Focus(element);
        Assert.True(element.IsKeyboardFocusWithin);
    }

    private static void PressDelete(FrameworkElement element)
    {
        var source = PresentationSource.FromVisual(element)!;
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Delete) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        element.RaiseEvent(args);
    }

    private static void Invoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static T Find<T>(DependencyObject root, string automationId) where T : FrameworkElement =>
        Descendants(root).OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == automationId);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var element in Descendants(VisualTreeHelper.GetChild(root, i))) yield return element;
    }
}

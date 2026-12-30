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
using VisionPlatform.Editor.Wpf.Collections;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Parameters;
using VisionPlatform.Editor.Wpf.Workspace;
using VisionPlatform.Plugins.Samples;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class DesktopEditorInteractionTests
{
    [Fact]
    public Task BindingFromImageMenuReturnsUndoFocusToGraph() => InWindowAsync(async (window, session, root) =>
    {
        var path = Path.Combine(root, "source.bmp");
        using (var image = VisionPlatform.Imaging.FrameFactory.CopyFrom(new byte[160 * 160], 160, 160, VisionPlatform.Contracts.Images.PixelFormat.Mono8))
            VisionPlatform.Imaging.ImageFile.Save(image, path);
        await session.ImportImageAsync(path);
        session.AddNode("CropImage", 450, 20);
        session.UpdateRoi(new(80.5, 80.5, 70.4, 55.4));
        var graph = (GraphEditorView)window.FindName("GraphView");
        var canvas = (FrameworkElement)graph.FindName("NodeCanvas");
        var menu = (Menu)window.FindName("ImageRoiMenu");
        var binding = (MenuItem)((MenuItem)menu.Items[0]).Items[0];
        await Arrange(window);
        Focus(window, Find<TextBox>(window, "ProjectName"));
        binding.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Arrange(window);
        Assert.True(canvas.IsKeyboardFocusWithin);
        int Width() => session.Nodes.Single(n => n.TypeId == "CropImage").Parameters.GetProperty("Width").GetInt32();
        Assert.Equal(71, Width());
        Assert.True(graph.RouteEditorCommand("Undo"));
        Assert.Equal(100, Width());
        Assert.True(graph.RouteEditorCommand("Redo"));
        Assert.Equal(71, Width());
    });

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
            Assert.Contains(UiText.Current.Language == "en-US" ? "Success" : "成功", copiedRows);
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task SubflowSaveUsesEveryDraftAtomicallyAndCancelLeavesOriginal(bool invalid, bool cancel) => InWindowAsync(async (owner, session, state) =>
    {
        var original = CollectionSubflows.Measure();
        var dialog = new SubflowEditorWindow(session.Registry, state) { Owner = owner };
        await dialog.LoadBodyAsync(original);
        dialog.Show();
        try
        {
            await Arrange(dialog);
            var panel = Descendants(dialog).OfType<ParameterPanel>().Single();
            var editor = panel.Session!;
            var judge = editor.Nodes.Single(n => n.NodeId == "judge");
            var roi = editor.Nodes.Single(n => n.NodeId == "roi");
            editor.SelectedNode = judge;
            panel.Draft!.Fields.Single(f => f.Descriptor.Path == "ValueB").Text = invalid ? "missing" : "99";
            editor.SelectedNode = roi;
            panel.Draft!.Fields.Single(f => f.Descriptor.Path == "AxisAlignedEnvelope").BooleanValue = true;
            if (cancel) { Assert.Null(dialog.Result); return; }
            if (invalid)
            {
                Assert.False(dialog.TrySaveBody());
                Assert.True(dialog.IsVisible);
                Assert.Null(dialog.Result);
                Assert.Same(judge, editor.SelectedNode);
                Assert.Equal("missing", panel.Draft!.Fields.Single(f => f.Descriptor.Path == "ValueB").Text);
                Assert.Equal(12, judge.Parameters.GetProperty("ValueB").GetDouble());
                Assert.False(roi.Parameters.TryGetProperty("AxisAlignedEnvelope", out _));
                panel.Draft.Fields.Single(f => f.Descriptor.Path == "ValueB").Text = "99";
            }
            Assert.True(dialog.TrySaveBody());
        }
        finally
        {
            dialog.Close();
            Assert.Equal(12, original.Nodes.Single(n => n.NodeId == "judge").Parameters.GetProperty("ValueB").GetDouble());
        }
        var body = Assert.IsType<VisionPlatform.Contracts.Collections.SubflowDefinition>(dialog.Result);
        var reopened = new SubflowEditorWindow(session.Registry, state);
        await reopened.LoadBodyAsync(body);
        var parameters = Descendants(reopened.Content as DependencyObject ?? throw new InvalidOperationException())
            .OfType<ParameterPanel>().Single();
        Assert.Equal(99, parameters.Session!.Nodes.Single(n => n.NodeId == "judge").Parameters.GetProperty("ValueB").GetDouble());
        Assert.True(parameters.Session.Nodes.Single(n => n.NodeId == "roi").Parameters.GetProperty("AxisAlignedEnvelope").GetBoolean());
        reopened.Close();

    });

    [Fact]
    public Task ParameterEditorsDetachAcrossTwentySwitchesButKeepTheDraft() => InWindowAsync(async (window, session, _) =>
    {
        session.AddNode("GenerateExcel");
        var excel = session.SelectedNode!;
        session.AddNode("GaussianBlur");
        var blur = session.SelectedNode!;
        session.AddNode("CollectionDisplay");
        var display = session.SelectedNode!;
        var panel = (ParameterPanel)window.FindName("ParametersView");
        var removed = new List<WeakReference>();
        session.SelectedNode = excel;
        var excelDraft = panel.Draft!.Fields.Single(f => f.Descriptor.Path == "Fields");
        excelDraft.Text = "Index";
        for (var i = 0; i < 20; i++)
        {
            session.SelectedNode = excel;
            await Arrange(window);
            Capture<DisplayFieldSelector>();
            session.SelectedNode = blur;
        }
        session.SelectedNode = display;
        await Arrange(window);
        Capture<ColorParameterEditor>();
        Capture<DisplayNumberEditor>();
        session.SelectedNode = blur;
        await Arrange(window);
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }
        Assert.All(removed, reference => Assert.False(reference.IsAlive));
        session.SelectedNode = excel;
        await Arrange(window);
        Assert.Same(excelDraft, panel.Draft!.Fields.Single(f => f.Descriptor.Path == "Fields"));
        Assert.Equal("Index", excelDraft.Text);
        var old = Descendants(panel).OfType<DisplayFieldSelector>().Single();
        var oldRow = Descendants(old).OfType<CheckBox>().First();
        session.SelectedNode = blur;
        session.SelectedNode = excel;
        await Arrange(window);
        var active = Descendants(panel).OfType<DisplayFieldSelector>().Single();
        var activeRow = Descendants(active).OfType<CheckBox>().First();
        excelDraft.Text = "Width";
        Assert.Same(oldRow, Descendants(old).OfType<CheckBox>().First());
        Assert.NotSame(activeRow, Descendants(active).OfType<CheckBox>().First());
        var refreshes = 0;
        var probe = new DisplayFieldSelector(excelDraft, () => { refreshes++; return []; }, "");
        refreshes = 0;
        excelDraft.Text = "Index";
        Assert.Equal(1, refreshes);
        GC.KeepAlive(probe);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        void Capture<T>() where T : DependencyObject
        {
            foreach (var item in Descendants(panel).OfType<T>()) removed.Add(new(item));
        }
    });

    [Fact]
    public Task ShortViewportKeepsReadoutRoiAndResultSelectionThroughViewModes() => InWindowAsync(async (window, session, _) =>
    {
        session.AddNode("GenerateImage");
        var selected = session.SelectedNode!;
        await session.RunAsync();
        var view = (VisionPlatform.Editor.Wpf.Imaging.ImageViewportControl)window.FindName("Viewport");
        var imagePane = (FrameworkElement)window.FindName("ImagePane");
        var list = (FrameworkElement)window.FindName("ResultListPane");
        window.Width = 820;
        window.Height = 520;
        await Arrange(window);
        Invoke(Find<Button>(window, "ToggleInspector"));
        await Arrange(window);
        Assert.False(list.IsVisible);
        CheckReadout();
        session.UpdateRoi(new(320, 240, 120, 96));
        Invoke(Find<Button>(window, "CompactImageView"));
        await Arrange(window);
        view.FitToWindow();
        var corner = view.ImageToScreen(new(380, 288));
        Assert.InRange(corner.X, 0, view.ViewportWidth);
        Assert.InRange(corner.Y, 0, view.ViewportHeight);
        CheckReadout();
        var roi = session.EditedRoi;
        view.ShowOneToOne();
        var zoom = view.ViewTransform.Zoom;
        Invoke(Find<Button>(window, "CompactFlowView"));
        await Arrange(window);
        Assert.False(imagePane.IsVisible);
        Invoke(Find<Button>(window, "CompactSplitView"));
        await Arrange(window);
        Assert.True(imagePane.IsVisible);
        Assert.Equal(zoom, view.ViewTransform.Zoom);
        Assert.Equal(roi, session.EditedRoi);
        Assert.Same(selected, session.SelectedNode);
        CheckReadout();
        await session.RunAsync();
        session.BrowseResult(selected, "Image");
        await Arrange(window);
        Invoke(Find<Button>(window, "ToggleResultList"));
        await Arrange(window);
        Assert.True(list.IsVisible);
        Assert.Equal("Image", session.ResultPreview?.Port);
        Invoke(Find<Button>(window, "ToggleResultList"));
        await Arrange(window);
        Assert.False(list.IsVisible);
        Assert.Equal("Image", session.ResultPreview?.Port);
        CheckReadout();
        window.Width = 1400; window.Height = 900;
        await Arrange(window);
        Assert.True(list.IsVisible);
        Assert.False(((FrameworkElement)window.FindName("CompactViewButtons")).IsVisible);

        void CheckReadout()
        {
            var readout = Find<TextBlock>(view, "ImagePixelReadout");
            Assert.True(view.ViewportHeight > 15);
            Assert.True(readout.IsVisible);
            Assert.InRange(readout.TranslatePoint(new(0, readout.ActualHeight), imagePane).Y, 1, imagePane.ActualHeight + 1);
        }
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
                Assert.True(actualPixels.GetRowSpan(y).SequenceEqual(ninePixels.GetRowSpan(y))));
            Assert.Contains(Enumerable.Range(0, actual.Height), y =>
                !actualPixels.GetRowSpan(y).SequenceEqual(fivePixels.GetRowSpan(y)));
        }
        ((TabControl)window.FindName("InspectorTabs")).SelectedIndex = 0;
        await Arrange(window);
        Assert.Equal("9", Kernel().Text);
        Assert.Equal(9, AppliedKernel());
        Assert.False(panel.HasAnyUnappliedDraft);
        // Auto-applying the parameter was an edit. Create a new redo entry against that baseline.
        session.AddNode("LogicNot");
        graph.UndoCommand.Execute(null);
        await Arrange(window);
        Kernel().SetCurrentValue(TextBox.TextProperty, "invalid-kernel");
        graph.RedoCommand.Execute(null);
        Assert.Contains(session.Nodes, node => node.TypeId == "LogicNot");
        graph.UndoCommand.Execute(null);
        await Arrange(window);
        Assert.Equal("invalid-kernel", Kernel().Text);
        Assert.False(panel.ApplyChanges());
        Assert.Equal(9, AppliedKernel());
        session.CommitParameters(session.Nodes.Single(n => n.NodeId == nodeId),
            JsonDefaults.Element(new { Options = new { KernelSize = 7 } }));
        await Arrange(window);
        Assert.Equal("7", Kernel().Text);
        Assert.False(panel.HasUnappliedDraft);
        graph.UndoCommand.Execute(null);
        await Arrange(window);
        Assert.Equal("9", Kernel().Text);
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
    public Task FirstSavePublishesProjectInstructionsAndTheFileMenuSupportsExistingProjects() =>
        InWindowAsync(async (window, session, state) =>
        {
            var file = Find<Menu>(window, "EditorMenu").Items.OfType<MenuItem>().First();
            var item = file.Items.OfType<MenuItem>().Single(i => AutomationProperties.GetAutomationId(i) == "EnableLocalAi");
            UiText.Current.SetLanguage("zh-CN");
            await Arrange(window);
            Assert.Equal("启用本地 AI 开发…", item.Header);
            UiText.Current.SetLanguage("en-US");
            await Arrange(window);
            Assert.Equal("Enable local AI development…", item.Header);
            var folder = Directory.CreateDirectory(Path.Combine(state, "测量 01")).FullName;
            var rule = Path.Combine(folder, "AGENTS.md");
            session.AddNode("GenerateImage", 50, 60);
            Invoke(Find<Button>(window, "SaveProject"));
            await Eventually(() => File.Exists(rule) && session.StatusMessage == UiText.Current["LocalAiAuto"]);
            Assert.Equal(Path.Combine(folder, "检测.json"), session.ProjectPath);
            Assert.True(File.Exists(Path.Combine(folder, "VF-AI", "NativeOperators.json")));
            Assert.False(session.HasChanges);
            await File.WriteAllTextAsync(rule, "team instructions");
            session.RenameNode(session.Nodes.Single(), "test");
            Invoke(Find<Button>(window, "SaveProject"));
            await Eventually(() => !session.IsBusy && !session.HasChanges);
            Assert.Equal("team instructions", await File.ReadAllTextAsync(rule));
        }, chooseSavePath: (root, _) => Path.Combine(root, "测量 01", "检测.json"));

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
    public Task SavingCommitsAllOperatorDraftsWithoutApplyAndRejectsInvalidHiddenFields() =>
        InWindowAsync(async (window, session, state) =>
        {
            session.AddNode("GenerateImage");
            var source = session.SelectedNode!;
            session.AddNode("GaussianBlur");
            var blur = session.SelectedNode!;
            Assert.True(session.TryConnect(source.Outputs.Single(p => p.Name == "Image"),
                blur.Inputs.Single(p => p.Name == "Image"), out _));
            var path = Path.Combine(state, "operator.json");
            await session.SaveAsync(path);
            var original = await File.ReadAllBytesAsync(path);
            var panel = (ParameterPanel)window.FindName("ParametersView");
            await Arrange(window);
            Find<TextBox>(panel, "Parameter.Options.KernelSize").SetCurrentValue(TextBox.TextProperty, "invalid");
            session.SelectedNode = source;
            await Arrange(window);
            var width = Find<TextBox>(panel, "Parameter.Width");
            var previous = width.Text;
            width.SetCurrentValue(TextBox.TextProperty, "83");
            StudioCommands.Save.Execute(null, width);
            await Arrange(window);
            Assert.Same(blur, session.SelectedNode);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Equal(previous, source.Parameters.GetProperty("Width").ToString());
            Assert.True(panel.HasAnyUnappliedDraft);
            Assert.Equal("invalid", Find<TextBox>(panel, "Parameter.Options.KernelSize").Text);
            var kernel = Find<TextBox>(panel, "Parameter.Options.KernelSize");
            kernel.SetCurrentValue(TextBox.TextProperty, "9");
            StudioCommands.Save.Execute(null, kernel);
            await Eventually(() => !session.IsBusy && !session.HasChanges && !panel.HasAnyUnappliedDraft);
            var saved = await new ProjectStore(session.Registry).LoadAsync(path);
            Assert.Equal(83, saved.Nodes.Single(n => n.NodeId == source.NodeId).Parameters.GetProperty("Width").GetInt32());
            Assert.Equal(9, saved.Nodes.Single(n => n.NodeId == blur.NodeId).Parameters.GetProperty("Options").GetProperty("KernelSize").GetInt32());
            session.Undo();
            Assert.Equal(previous, session.Nodes.Single(n => n.NodeId == source.NodeId).Parameters.GetProperty("Width").ToString());
            Assert.Equal(5, session.Nodes.Single(n => n.NodeId == blur.NodeId).Parameters.GetProperty("Options").GetProperty("KernelSize").GetInt32());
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

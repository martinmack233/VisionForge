using System.IO;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Editor.Wpf.Calibration;
using VisionPlatform.Editor.Wpf.Imaging;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class CameraCalibrationWindowTests
{
    [Fact]
    public void ExampleLookupSkipsTheEditorsSourceDirectory()
    {
        var root = Directory.CreateTempSubdirectory("vf-calibration-example-").FullName;
        try
        {
            const string tag = "checker-9x6";
            var editor = Path.Combine(root, "src", "editor");
            var application = Directory.CreateDirectory(Path.Combine(editor, "bin", "Release")).FullName;
            Directory.CreateDirectory(Path.Combine(editor, "Examples"));
            File.WriteAllText(Path.Combine(root, "VisionPlatform.sln"), "");
            var sample = Directory.CreateDirectory(Path.Combine(root, "Examples", "calibration-workbench", tag)).FullName;
            File.WriteAllText(Path.Combine(sample, "review.json"), "{}");
            Assert.Equal(sample, CalibrationTaskPage.FindExampleDirectory(application, tag));
            Assert.Throws<FileNotFoundException>(() => CalibrationTaskPage.FindExampleDirectory(application, "missing"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void LoadsExampleDetectsSolvesAndUpdatesBothViewsInRealWindow()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await VerifyAsync(); }
                catch (Exception ex) { error = ex; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static async Task VerifyAsync()
    {
        var window = new CameraCalibrationWindow { Width = 1310, Height = 810, ShowInTaskbar = false };
        window.Resources.MergedDictionaries.Add(new()
        {
            Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml")
        });
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        var temporary = Directory.CreateTempSubdirectory("vf-calibration-ui-");
        using var session = new EditorSession();
        window.Intrinsic.UseProject(session);
        window.EyeToHand.UseProject(session);
        var projectPath = Path.Combine(temporary.FullName, "station.json");
        T Element<T>(string name) => Assert.IsType<T>(window.Intrinsic.FindName(name));
        T External<T>(string name) => Assert.IsType<T>(window.EyeToHand.FindName(name));
        window.Show();
        try
        {
            Invoke(Element<Button>("SampleButton"));
            await UntilAsync(() => Element<Button>("DetectButton").IsEnabled);
            Assert.Equal(12, Element<DataGrid>("SampleList").Items.Count);
            Invoke(Element<Button>("DetectButton"));
            await UntilAsync(() => Element<Button>("SolveButton").IsEnabled);
            Assert.Contains("12/12", Element<TextBlock>("CoverageText").Text);
            Invoke(Element<Button>("SolveButton"));
            await UntilAsync(() => Element<Button>("ExportButton").IsEnabled && Element<ImageViewportControl>("Viewport").SourceImage is not null);
            var summary = Element<TextBlock>("SummaryText").Text;
            Assert.Contains("打开或保存方案", Element<TextBlock>("DestinationText").Text);
            Assert.False(Element<Button>("UseInProjectButton").IsEnabled);
            Invoke(Element<Button>("ContinueExtrinsics"));
            await UntilAsync(() => External<TabControl>("Steps").IsVisible);
            Assert.Contains("本次相机内参求解结果", External<TextBlock>("IntrinsicsLabel").Text);
            Assert.Contains("960×720", External<TextBlock>("IntrinsicsLabel").Text);
            Assert.Equal("9", External<TextBox>("BoardColumns").Text);
            Assert.IsType<RadioButton>(window.FindName("IntrinsicTab")).IsChecked = true;
            session.ProjectName = "工位 A";
            session.AddNode("LogicNot");
            var source = Path.Combine(WorkspaceSettings.FindExamples(), "calibration-workbench", "checker-11x8", "intrinsics.json");
            var legacy = Path.Combine(temporary.FullName, "existing-calibration.json");
            File.Copy(source, legacy);
            var legacyHash = ProjectPackageStore.HashFile(legacy);
            session.AddNode("LoadCameraCalibration");
            var originalLoaderId = session.SelectedNode!.NodeId;
            session.CommitParameters(session.SelectedNode, JsonDefaults.Element(new { Path = legacy, ExpectedSha256 = legacyHash }));
            await session.SaveAsync(projectPath);
            await UntilAsync(() => Element<Button>("UseInProjectButton").IsEnabled);
            Assert.Contains("工位 A", Element<TextBlock>("DestinationText").Text);
            Invoke(Element<Button>("UseInProjectButton"));
            await UntilAsync(() => session.Nodes.Count(n => n.TypeId == "LoadCameraCalibration") == 2);
            var intrinsicBinding = Assert.Single(window.InputBindings.OfType<KeyBinding>());
            Assert.Same(window.Intrinsic, intrinsicBinding.CommandTarget);
            Assert.Equal(Key.I, intrinsicBinding.Key);
            Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, intrinsicBinding.Modifiers);
            var import = Assert.IsType<RoutedUICommand>(intrinsicBinding.Command);
            await UntilAsync(() => import.CanExecute(null, window.Intrinsic));
            import.Execute(null, window.Intrinsic);
            await UntilAsync(() => Element<TextBlock>("StatusText").Text.Contains("已有该结果"));
            Assert.Equal(2, session.Nodes.Count(n => n.TypeId == "LoadCameraCalibration"));
            Assert.Equal(legacyHash, ProjectPackageStore.HashFile(legacy));
            Assert.StartsWith("拟合 RMS ", summary);
            var rms = double.Parse(summary.Split(' ')[2], CultureInfo.CurrentCulture);
            Assert.InRange(rms, 0, .35);
            var viewport = Element<ImageViewportControl>("Viewport");
            await viewport.WaitForDisplayAsync();
            Assert.NotEmpty(viewport.RecognitionOverlays!);
            if (Environment.GetEnvironmentVariable("VISIONFORGE_CAMERA_CAPTURE") is { Length: > 0 } screenshot)
                Capture(window, screenshot);
            var original = viewport.SourceImage!.CoordinateSpace.Id;
            Element<CheckBox>("CorrectedToggle").IsChecked = true;
            await UntilAsync(() => viewport.SourceImage is { } source && source.CoordinateSpace.Id != original);
            await viewport.WaitForDisplayAsync();
            var path = Path.Combine(temporary.FullName, "内参.json");
            window.Intrinsic.SelectOutputPath = _ => path;
            Invoke(Element<Button>("ExportButton"));
            await UntilAsync(() => File.Exists(path) && Element<Button>("ExportButton").IsEnabled);
            Assert.Equal(960, CameraCalibrationStore.Load(path).Width);

            Assert.IsType<RadioButton>(window.FindName("EyeToHandTab")).IsChecked = true;
            Assert.True(External<Button>("UseSavedIntrinsics").IsEnabled);
            Invoke(External<Button>("UseSavedIntrinsics"));
            await UntilAsync(() => External<TextBlock>("IntrinsicsLabel").Text.Contains("本次相机内参求解结果", StringComparison.Ordinal));
            External<ComboBox>("BoardKind").SelectedValue = CalibrationBoardKind.AsymmetricCircles;
            Invoke(External<Button>("SampleButton"));
            await UntilAsync(() => External<DataGrid>("SampleList").Items.Count > 0 ||
                External<TextBlock>("StatusText").Text.StartsWith("载入示例失败"));
            Assert.DoesNotContain("载入示例失败", External<TextBlock>("StatusText").Text);
            Assert.Equal(12, External<DataGrid>("SampleList").Items.Count);
            Assert.Equal(CalibrationLengthUnit.Millimetres, External<ComboBox>("LengthUnit").SelectedValue);
            Assert.Equal(RobotMatrixDirection.EndFromBase, External<ComboBox>("Direction").SelectedValue);
            Invoke(External<Button>("DetectButton"));
            await UntilAsync(() => External<Button>("SolveButton").IsEnabled);
            Invoke(External<Button>("SolveButton"));
            await UntilAsync(() => External<Button>("ExportButton").IsEnabled);
            var outerBinding = Assert.Single(window.InputBindings.OfType<KeyBinding>());
            Assert.Same(window.EyeToHand, outerBinding.CommandTarget);
            var outerImport = Assert.IsType<RoutedUICommand>(outerBinding.Command);
            Assert.Same(import, outerImport);
            Assert.False(import.CanExecute(null, window.Intrinsic));
            Assert.Same(outerImport, External<Button>("UseInProjectButton").Command);
            await UntilAsync(() => outerImport.CanExecute(null, window.EyeToHand));
            outerImport.Execute(null, window.EyeToHand);
            await UntilAsync(() => session.Nodes.Any(n => n.TypeId == "LoadEyeToHandCalibration"));
            await UntilAsync(() => External<Button>("UseInProjectButton").IsEnabled);
            Invoke(External<Button>("UseInProjectButton"));
            await UntilAsync(() => External<TextBlock>("StatusText").Text.Contains("已有该结果"));
            Assert.Single(session.Nodes, n => n.TypeId == "LoadEyeToHandCalibration");
            await session.SaveAsync();
            await session.OpenAsync(projectPath);
            await session.RunAsync();
            var loadedTypes = session.Nodes.Select(node => node.TypeId).Order().ToArray();
            Assert.Equal(new[] { "LoadCameraCalibration", "LoadCameraCalibration", "LoadEyeToHandCalibration", "LogicNot" }, loadedTypes);
            Assert.All(session.Results, row => Assert.Equal("Success", row.Status));
            Assert.Equal(legacy, ProjectStore.ResolveResourcePath(session.ResourceRoot, session.Nodes.Single(n => n.NodeId == originalLoaderId).Parameters.GetProperty("Path").GetString()!));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(temporary.FullName, "resources", "calibration"), "*.json").Length);
            var package = Path.Combine(temporary.FullName, "station.vspkg");
            var packages = new ProjectPackageStore(session.Registry);
            var exported = await packages.ExportAsync(projectPath, package);
            Assert.Equal(3, exported.Resources.Count(r => r.Kind is "CameraCalibration" or "EyeToHandCalibration"));
            var portable = await packages.ImportAsync(package, new(Path.Combine(temporary.FullName, "portable")));
            using (var relocated = new EditorSession())
            {
                await relocated.OpenAsync(portable);
                await relocated.RunAsync();
                Assert.All(relocated.Results, row => Assert.Equal("Success", row.Status));
            }
            Assert.Equal(4, External<DataGrid>("ValidationTable").Items.Count);
            var externalView = External<ImageViewportControl>("Viewport");
            var oldFrame = externalView.SourceImage?.FrameId;
            var validation = External<DataGrid>("ValidationTable");
            validation.SelectedIndex = 1;
            await UntilAsync(() => externalView.SourceImage is { } source && source.FrameId != oldFrame &&
                externalView.RecognitionOverlays?.Count > 4);
            await externalView.WaitForDisplayAsync();
            window.UpdateLayout();
            Assert.All(validation.Columns, column => Assert.True(column.ActualWidth >= 45, column.Header?.ToString()));
            if (Environment.GetEnvironmentVariable("VISIONFORGE_HANDEYE_CAPTURE") is { Length: > 0 } handEye)
                Capture(window, handEye);
            var externalPath = Path.Combine(temporary.FullName, "外参.json");
            window.EyeToHand.SelectOutputPath = _ => externalPath;
            Invoke(External<Button>("ExportButton"));
            await UntilAsync(() => File.Exists(externalPath) && External<Button>("ExportButton").IsEnabled);
            Assert.Equal(RobotEndKind.FixedTcp, EyeToHandCalibration.Load(externalPath).Evidence!.PoseConvention.EndKind);
            External<TextBox>("MaxMm").Text = "0.001";
            Assert.False(External<Button>("ExportButton").IsEnabled);
            Assert.False(outerImport.CanExecute(null, window.EyeToHand));
            Invoke(External<Button>("SolveButton"));
            await UntilAsync(() => window.EyeToHand.SnapshotDiagnostics().State == CalibrationReviewState.VerificationFailed);
            Assert.False(External<Button>("ExportButton").IsEnabled);
            Assert.Contains("独立验证", External<TextBlock>("ImportHint").Text);
            window.Width = 820; window.Height = 600;
            UiText.Current.SetLanguage("en-US");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.True(External<TabControl>("Steps").IsVisible);
            Assert.Equal(1, Grid.GetRow(External<TabControl>("Steps")));
            Assert.True(External<Button>("DetectButton").IsVisible);
            Assert.InRange(External<ImageViewportControl>("Viewport").ViewportWidth, 350, 800);
            Assert.True(External<DataGrid>("SampleList").Columns[2].ActualWidth >= 64);
            Assert.Equal("Extrinsic calibration", External<TextBlock>("TaskTitle").Text);
            if (Environment.GetEnvironmentVariable("VISIONFORGE_CALIBRATION_COMPACT_CAPTURE") is { Length: > 0 } compact)
                Capture(window, compact);
            var diagnostics = Path.Combine(temporary.FullName, "diagnostics.json");
            await window.EyeToHand.ExportDiagnosticsAsync(diagnostics);
            Assert.True(File.Exists(diagnostics));
            Assert.Null(window.EyeToHand.FindName("DiagnosticsButton"));
            Assert.Contains("\"State\": \"VerificationFailed\"", File.ReadAllText(diagnostics));
            Assert.Contains("\"Code\": \"over_limit\"", File.ReadAllText(diagnostics));
            Assert.IsType<RadioButton>(window.FindName("IntrinsicTab")).IsChecked = true;
            Assert.Equal(12, Element<DataGrid>("SampleList").Items.Count);
            Assert.True(Element<Button>("ExportButton").IsEnabled);
            UiText.Current.SetLanguage("zh-CN");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.True(Element<TabControl>("Steps").IsVisible);
            Assert.Equal(1, Grid.GetRow(Element<TabControl>("Steps")));
            Assert.InRange(Element<ImageViewportControl>("Viewport").ViewportWidth, 350, 800);
            if (Environment.GetEnvironmentVariable("VISIONFORGE_CALIBRATION_COMPACT_CAPTURE") is { Length: > 0 } intrinsicCompact)
                Capture(window, Path.Combine(Path.GetDirectoryName(intrinsicCompact)!, "compact-intrinsics-zh.png"));
            Element<TextBox>("MeasuredPitch").Text = "19";
            Assert.False(Element<Button>("ExportButton").IsEnabled);
            Assert.False(Element<Button>("SolveButton").IsEnabled);

            window.EyeToHand.Confirm = (_, _) => MessageBoxResult.Yes;
            window.Width = 1310;
            window.Height = 810;
            Assert.IsType<RadioButton>(window.FindName("EyeToHandTab")).IsChecked = true;
            External<ComboBox>("MountSelection").SelectedValue = CameraMount.EyeInHand;
            External<TextBox>("MaxMm").Text = "5";
            Invoke(External<Button>("SampleButton"));
            await UntilAsync(() => External<TextBlock>("StatusText").Text.StartsWith("已载入", StringComparison.Ordinal) &&
                External<Button>("DetectButton").IsEnabled);
            Invoke(External<Button>("DetectButton"));
            await UntilAsync(() => External<Button>("SolveButton").IsEnabled);
            await window.EyeToHand.SolveAsync();
            Assert.True(External<Button>("ExportButton").IsEnabled, External<TextBlock>("SummaryText").Text + "\n" + External<TextBlock>("StatusText").Text);
            Assert.Contains("end_T_camera", External<TextBlock>("SummaryText").Text);
            if (Environment.GetEnvironmentVariable("VISIONFORGE_EYE_IN_HAND_CAPTURE") is { Length: > 0 } movingScreenshot)
                Capture(window, movingScreenshot);
            await UntilAsync(() => External<Button>("UseInProjectButton").IsEnabled);
            Invoke(External<Button>("UseInProjectButton"));
            await UntilAsync(() => session.Nodes.Count(n => n.TypeId == "LoadEyeToHandCalibration") == 2);
            await session.SaveAsync();
            await session.OpenAsync(projectPath);
            await session.RunAsync();
            Assert.All(session.Results, row => Assert.Equal("Success", row.Status));
            var bothModes = Path.Combine(temporary.FullName, "station-both-modes.vspkg");
            Assert.Equal(2, (await packages.ExportAsync(projectPath, bothModes)).Resources.Count(r => r.Kind == "EyeToHandCalibration"));
            using var reloaded = new EditorSession();
            await reloaded.OpenAsync(await packages.ImportAsync(bothModes, new(Path.Combine(temporary.FullName, "portable-both-modes"))));
            await reloaded.RunAsync();
            Assert.All(reloaded.Results, row => Assert.Equal("Success", row.Status));
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            UiText.Current.SetLanguage("zh-CN");
            temporary.Delete(recursive: true);
        }
    }

    private static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        var render = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        render.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(render));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void Invoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!predicate()) await Task.Delay(30, budget.Token);
    }
}

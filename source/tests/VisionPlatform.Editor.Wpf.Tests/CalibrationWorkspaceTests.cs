using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Imaging;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[CollectionDefinition("Calibration workspace", DisableParallelization = true)]
public sealed class CalibrationWorkspaceCollection;

[Collection("Calibration workspace")]
public sealed class CalibrationWorkspaceTests
{
    [Fact]
    public void DesktopRoutesToCalibrationAndRobotWindows()
    {
        RunSta(async () =>
        {
            var state = Directory.CreateTempSubdirectory("vision-calibration-workspace-");
            using var session = new EditorSession();
            var window = new MainWindow(session, state.FullName) { Width = 1220, Height = 780 };
            try
            {
                window.Show();
                await window.WorkspaceReady;
                window.Navigate(WorkspacePage.Dashboard);
                window.UpdateLayout();
                OpenDialog(window, "OpenColorCalibration", "ColorCalibrationWindow", "color-calibration");
                OpenDialog(window, "OpenCameraCalibration", "CameraCalibrationWindow", "camera-calibration",
                    async dialog =>
                    {
                        Click(Find<Button>(dialog, "CameraCalExample"));
                        Assert.Equal(12, Find<DataGrid>(dialog, "CameraCalSamples").Items.Count);
                        Click(Find<Button>(dialog, "CameraCalDetect"));
                        var solve = Find<Button>(dialog, "CameraCalSolve");
                        await UntilAsync(() => solve.IsEnabled);
                        Click(solve);
                        await UntilAsync(() => Find<Button>(dialog, "CameraCalSave").IsEnabled);
                        var before = Find<ImageViewportControl>(dialog, "CameraCalBefore");
                        Assert.NotNull(before.SourceImage);
                        Find<CheckBox>(dialog, "CameraCalCorrectedToggle").IsChecked = true;
                        await UntilAsync(() => AutomationProperties.GetAutomationId(before) == "CameraCalAfter" && before.SourceImage is not null);
                        Assert.Contains("RMS", Find<TextBlock>(dialog, "CameraCalSummary").Text);
                    });
                window.Navigate(WorkspacePage.Devices);
                window.UpdateLayout();
                Find<RadioButton>(window, "DeviceRobotTab").IsChecked = true;
                window.UpdateLayout();
                Assert.True(Find<Button>(window, "Ros2Connect").IsVisible);
                if (Environment.GetEnvironmentVariable("VISIONFORGE_064_ROS_PORT") is { Length: > 0 } port)
                {
                    Find<TextBox>(window, "Ros2Port").Text = port;
                    Find<CheckBox>(window, "Ros2Simulation").IsChecked = true;
                    Click(Find<Button>(window, "Ros2Connect"));
                    var read = Find<Button>(window, "Ros2Read");
                    await UntilAsync(() => read.IsEnabled);
                    Click(read);
                    await UntilAsync(() => Find<TextBox>(window, "Ros2StateResult").Text.Contains("JointState", StringComparison.Ordinal));
                    Find<RadioButton>(window, "DeviceCameraTab").IsChecked = true;
                    Find<RadioButton>(window, "DeviceRobotTab").IsChecked = true;
                    Assert.True(read.IsEnabled);
                    Capture(window, "ros2-device");
                }
                Assert.Empty(session.Nodes);
                Assert.False(session.HasChanges);
            }
            finally
            {
                await window.CloseEditorAsync(true);
                state.Delete(recursive: true);
            }
        });
    }

    private static void OpenDialog(Window owner, string buttonId, string type, string evidenceName,
        Func<Window, Task>? exercise = null)
    {
        var button = Find<Button>(owner, buttonId);
        Assert.True(button.IsVisible);
        Assert.True(button.IsEnabled);

        var timeout = DateTime.UtcNow.AddSeconds(5);
        Exception? failure = null;
        var opened = false;
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += async (_, _) =>
        {
            var dialog = PresentationSource.CurrentSources.OfType<HwndSource>()
                .Where(source => source.Dispatcher == owner.Dispatcher)
                .Select(source => source.RootVisual).OfType<DependencyObject>()
                .Select(Window.GetWindow).FirstOrDefault(window => window?.GetType().Name == type && window.Owner == owner);
            if (dialog is null)
            {
                if (DateTime.UtcNow > timeout)
                {
                    timer.Stop();
                    failure = new TimeoutException($"The {type} window did not open.");
                    foreach (Window child in owner.OwnedWindows) child.Close();
                }
                return;
            }
            timer.Stop();
            try
            {
                dialog.UpdateLayout();
                if (exercise is not null) await exercise(dialog);
                Assert.InRange(dialog.ActualWidth, 300, 3000);
                Assert.InRange(dialog.ActualHeight, 240, 3000);
                Capture(dialog, evidenceName);
                opened = true;
            }
            catch (Exception ex) { failure = ex; }
            finally { dialog.Close(); }
        };
        timer.Start();
        try { Click(button); }
        finally { timer.Stop(); }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        Assert.True(opened, $"No {type} was observed through the {buttonId} button.");
    }

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Descendants(root).OfType<T>().Single(item => AutomationProperties.GetAutomationId(item) == id);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!predicate()) await Task.Delay(30, timeout.Token);
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("VISIONFORGE_064_UI_EVIDENCE") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        var visual = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth),
            (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        visual.Render(window);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(visual));
        using var stream = File.Create(Path.Combine(folder, name + ".png"));
        png.Save(stream);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i)))
                yield return child;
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
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)), "Calibration workspace test did not exit.");
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

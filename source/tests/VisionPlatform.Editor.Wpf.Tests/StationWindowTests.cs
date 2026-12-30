using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionForge.SDK;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class StationWindowTests
{
    [Theory]
    [InlineData("zh-CN", "LightBlue", "上位机接入", 660)]
    [InlineData("en-US", "Dark", "Host integration", 475)]
    public void DefaultsSelectOnlyUnconnectedInputsAndLinkedOutputs(string language, string theme, string title, int width)
        => Sta(async root =>
        {
            UiText.Current.SetLanguage(language);
            using var session = await Project(root);
            var window = Show(session, theme, width);
            try
            {
                Assert.Equal(title, window.Title);
                Assert.Single(window.Input.Items.Cast<object>());
                Assert.False(window.Advanced.IsExpanded);
                Assert.Equal("100", window.TestCount.Text);
                var options = window.ReadOptions();
                Assert.Equal("camera-frame", options.InputId);
                Assert.Equal("judge", options.DecisionId);
                Assert.Null(options.OverlayId);
                Assert.False(options.IncludeGraphics);
                Assert.False(options.SegmentInspection);
                Assert.Equal(5, options.WarmUpCount);
                Assert.Null(options.TargetMs);
                Assert.Equal(30000, options.TimeoutMs);
                Assert.False(options.GuardFrames);
                window.GuardFrames.IsChecked = true;
                Assert.True(window.ReadOptions().GuardFrames);
                window.GuardFrames.IsChecked = false;
                Assert.Equal(Visibility.Collapsed, window.Results.Visibility);
                Assert.True(window.ExportButton.IsEnabled);
                Assert.InRange(window.ExportButton.ActualWidth, 10d, window.ActualWidth);
                Assert.True(window.ExportButton.TranslatePoint(new Point(0, 0), window).Y < window.ActualHeight);
                Capture(window, "station-" + language + ".png");
                window.Advanced.IsExpanded = true;
                window.UpdateLayout();
                Assert.Equal(0d, window.Body.ScrollableWidth);
                window.Target.Text = "125.5";
                Assert.Equal(125.5, window.ReadOptions().TargetMs);
                window.Target.Text = "NaN";
                Assert.Throws<InvalidDataException>(() => window.ReadOptions());
                window.Target.Text = "";
                window.WarmCount.Text = "2";
                Assert.Throws<InvalidDataException>(() => window.ReadOptions());
                window.WarmCount.Text = "3";
                window.Deadline.Text = "0";
                Assert.Throws<InvalidDataException>(() => window.ReadOptions());
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(session.HasChanges);
            }
            finally { window.Close(); }
        });

    [Fact]
    public void MissingSampleAndBadCycleCountNeverPublishAResult() => Sta(async root =>
    {
        using var session = await Project(root);
        var window = Show(session);
        try
        {
            await window.TestAsync(false);
            Assert.Equal(UiText.Current["StationPickHint"], window.Notice.Text);
            Assert.Equal(Visibility.Collapsed, window.Results.Visibility);
            window.TestCount.Text = "10001";
            await window.TestAsync(true);
            Assert.Equal(UiText.Current["StationInvalidCount"], window.Notice.Text);
            Assert.True(window.Settings.IsEnabled);
            Assert.False(session.HasChanges);
            session.ProjectName = "Unsaved";
            await window.TestAsync(false);
            Assert.Equal(UiText.Current["PackageSaveBeforeExport"], window.Notice.Text);
            Assert.Equal(Visibility.Collapsed, window.Results.Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SelectedFrameRetainsActualDimensionsAndSupportsCancellation() => Sta(root =>
    {
        var file = Path.Combine(root, "test.png");
        WriteSample(file);
        var frame = StationWindow.ReadFrame(file, default);
        Assert.Equal((44, 31, 44, FrameFormat.Mono8), (frame.Width, frame.Height, frame.Stride, frame.Format));
        Assert.Equal(197, frame.Pixels.Span[^1]);
        Assert.Throws<OperationCanceledException>(() => StationWindow.ReadFrame(file, new CancellationToken(true)));
        Assert.Single(Directory.GetFiles(root));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancelOrProjectSwitchDiscardsPendingOutput(bool replace) => Sta(async root =>
    {
        using var session = await Project(root);
        var release = Environment.GetEnvironmentVariable("VF_STATION_RELEASE");
        var console = Path.Combine(release ?? root, "VisionPlatform.Console.exe");
        var window = Show(session, console: console);
        try
        {
            var file = Path.Combine(root, "test.png");
            WriteSample(file);
            window.SetSample(file);
            if (string.IsNullOrEmpty(release))
            {
                // The loader alone is testable without the deployed worker.
                using var cancel = new CancellationTokenSource();
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    Task.Run(() => StationWindow.ReadFrame(file, cancel.Token)));
            }
            else
            {
                var run = window.TestAsync(true);
                Assert.False(window.Settings.IsEnabled);
                if (replace) await session.OpenConfigurationAsync(session.ProjectPath!);
                else window.Dismiss.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await run;
                Assert.Equal(!replace, window.IsVisible);
                Assert.True(window.Settings.IsEnabled);
            }
            Assert.Equal(Visibility.Collapsed, window.Results.Visibility);
            Assert.True(File.Exists(file));
        }
        finally { if (window.IsVisible) window.Close(); }
    });

    [Fact]
    public void SavedConfigurationRunsWithLocalWorkerWhenReleaseIsSupplied() => Sta(async root =>
    {
        using var session = await Project(root);
        var file = Path.Combine(root, "test.png");
        WriteSample(file);
        var release = Environment.GetEnvironmentVariable("VF_STATION_RELEASE");
        var window = Show(session, console: Path.Combine(release ?? root, "VisionPlatform.Console.exe"));
        try
        {
            window.SetSample(file);
            window.TestCount.Text = "3";
            window.Target.Text = "2000";
            await window.TestAsync(false);
            if (string.IsNullOrEmpty(release))
            {
                Assert.Equal(UiText.Current["StationNeedRuntime"], window.Notice.Text);
                Assert.Equal(Visibility.Collapsed, window.Results.Visibility);
                return;
            }
            Assert.True(window.Results.IsVisible, window.Notice.Text);
            Assert.Contains("OK", window.Summary.Text);
            Assert.Contains("44 × 31", window.Summary.Text);
            await window.TestAsync(true);
            Assert.True(window.Results.IsVisible, window.Notice.Text);
            Assert.True(window.Metrics.IsVisible);
            Assert.EndsWith(" ms", window.P95.Text);
            Assert.EndsWith(" ms", window.P99.Text);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Capture(window, "station.png");
            Assert.Equal(3, window.Times.Items.Count);
            var report = Path.Combine(root, "checks.json");
            await window.SaveReportAsync(report);
            var saved = await File.ReadAllBytesAsync(report);
            using var json = JsonDocument.Parse(saved);
            var metrics = json.RootElement.GetProperty("Benchmark");
            Assert.Equal(3, metrics.GetProperty("SamplesMs").GetArrayLength());
            Assert.Equal(2000d, metrics.GetProperty("TargetMs").GetDouble());
            await window.SaveReportAsync(report);
            Assert.Equal(saved, await File.ReadAllBytesAsync(report));
            Assert.Equal(UiText.Current["StationFailed"], window.StateLabel.Text);
            window.SetSample(null);
            Assert.Equal(Visibility.Collapsed, window.Results.Visibility);
            Assert.False(session.HasChanges);
        }
        finally { window.Close(); }
    });

    internal static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("VF_STATION_UI_OUTPUT") is not { } directory) return;
        Directory.CreateDirectory(directory);
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        using var output = new FileStream(Path.Combine(directory, name), FileMode.CreateNew);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(output);
    }

    internal static StationWindow Show(EditorSession session, string theme = "LightBlue", int width = 660,
        string? console = null, StandaloneRuntime? runtime = null, string? node = null, string? port = null)
    {
        var window = new StationWindow(session, console, node, port, runtime)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = width, ShowInTaskbar = false
        };
        window.Resources.MergedDictionaries.Add(new()
        {
            Source = new Uri($"pack://application:,,,/VisionStudio;component/Themes/{theme}.xaml")
        });
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static async Task<EditorSession> Project(string root)
    {
        var graph = new ProjectDocument
        {
            ProjectName = "Line 03",
            Nodes =
            [
                new("camera-frame", "ImageInput", "Image", JsonDefaults.Element(new ImageInputParameters())),
                new("next", "ImageInput", "Second", JsonDefaults.Element(new ImageInputParameters())),
                new("judge", "ResultDecision", "Decision", JsonDefaults.Element(new ResultDecisionParameters
                    { MinimumBlobCount = 44, MaximumBlobCount = 44 }))
            ],
            Connections = [new("camera-frame", "Image", "next", "Image"), new("next", "Width", "judge", "BlobCount")]
        };
        var path = Path.Combine(root, "project.json");
        await new ProjectStore(BuiltinRegistration.CreateRegistry()).SaveAsync(path, graph);
        var session = new EditorSession();
        await session.OpenConfigurationAsync(path);
        return session;
    }

    [Fact]
    public void ReferenceCacheIsScopedToOneStationAndNeverBypassesLoopOrCancellation()
    {
        var folder = Directory.CreateTempSubdirectory("vf-reference-");
        try
        {
            WriteSample(Path.Combine(folder.FullName, "reference.png"));
            var camera = new VisionPlatform.Contracts.Acquisition.CameraOpenOptions { FolderPath = folder.FullName };
            using var first = new StationResources();
            var loaded = first.Reference(camera, default);
            Assert.Same(loaded, first.Reference(camera, default));
            Assert.Throws<InvalidDataException>(() => first.Reference(camera with { Loop = false }, default));
            Assert.Throws<OperationCanceledException>(() => first.Reference(camera, new CancellationToken(true)));
            using var next = new StationResources();
            Assert.NotSame(loaded, next.Reference(camera, default));
            Assert.Equal(1, first.ReferenceCount);
            Assert.Equal(1, next.ReferenceCount);
        }
        finally { folder.Delete(true); }
    }

    private static void WriteSample(string file)
    {
        using var image = FrameFactory.CopyFrom(Enumerable.Repeat((byte)197, 44 * 31).ToArray(), 44, 31,
            VisionPlatform.Contracts.Images.PixelFormat.Mono8);
        using var output = File.Create(file);
        ImageFile.Save(image, output, ".png");
    }

    internal static void Sta(Func<string, Task> test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                var language = UiText.Current.Language;
                var folder = Directory.CreateTempSubdirectory("vf-station-window-");
                try { UiText.Current.SetLanguage("zh-CN"); await test(folder.FullName); }
                catch (Exception ex) { error = ex; }
                finally
                {
                    UiText.Current.SetLanguage(language);
                    folder.Delete(true);
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(2)));
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}

using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Calibration;
using VisionPlatform.Editor.Wpf.Devices;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Parameters;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Calibration workspace")]
public sealed class CalibrationLanguageTests
{
    [Theory]
    [InlineData("Image_20261208145429904.bmp", "14:54:29.904")]
    [InlineData("Image_20261208145429905.bmp", "14:54:29.905")]
    [InlineData("Image_20261208149929904.bmp", "Image_20261208149929904.bmp")]
    [InlineData("角点.png", "角点.png")]
    public void CameraTimestampsStayDistinctInNarrowPhotoLists(string name, string expected) =>
        Assert.Equal(expected, CalibrationTaskPage.PhotoListLabel(name));

    [Fact]
    public void SamplingHintDistinguishesMaskFromAreaAndWarnsBeforeRotation() => RunSta(() =>
    {
        var roi = new VisionPlatform.Contracts.Geometry.RotatedRectRoi(833.468, 830.639, 160, 160, 36);
        var defaults = JsonDefaults.Element(new { });
        var current = RoiSamplingHint.Describe("RegionStatistics", defaults, true, roi, null, null);
        Assert.Contains("需要勾选", current);
        Assert.Contains("36°", current);
        var blobs = new VisionPlatform.Contracts.Results.BlobResults([]) { SamplePixelCount = 25601 };
        var result = RoiSamplingHint.Describe("BlobDetection", defaults, true, roi, null,
            new Dictionary<string, object> { ["BlobResults"] = blobs });
        Assert.Contains("25601", result);
        UiText.Current.SetLanguage("en-US");
        Assert.Contains("bilinear", RoiSamplingHint.Describe("RegionStatistics",
            JsonDefaults.Element(new { ResampleRoi = true }), true, roi, null, null));
        return Task.CompletedTask;
    });

    [Fact]
    public void IntrinsicHandoffExplainsPoseCoverageAndTransferInBothLanguages() => RunSta(async () =>
    {
        var page = new CalibrationTaskPage(true);
        try
        {
            CameraCalibrationResource Make(double? angle) => new(1, CameraCalibrationResource.PinholeModel,
                960, 720, 740, 760, 477, 361, [0, 0, 0, 0, 0], new("Camera", "Lens", "Test"))
                { MaximumViewNormalAngle = angle };
            page.UseIntrinsicResult(Make(.618));
            var warning = Assert.IsType<TextBlock>(page.FindName("IntrinsicQuality"));
            var handoff = Assert.IsType<TextBlock>(page.FindName("IntrinsicHandoff"));
            Assert.Equal(Visibility.Visible, handoff.Visibility);
            Assert.Contains("960×720", handoff.Text);
            Assert.Contains("待复验", warning.Text);
            var limited = page.SnapshotDiagnostics();
            Assert.Equal(.618, limited.IntrinsicsMaximumViewNormalAngle);
            Assert.Contains(limited.Issues, issue => issue.Code == "intrinsic_pose_limited" && issue.Action.Contains("靠近镜头"));
            UiText.Current.SetLanguage("en-US");
            Assert.Contains("Board normals", warning.Text);
            page.UseIntrinsicResult(Make(4.9999));
            Assert.Contains("4.9999°", warning.Text);
            page.UseIntrinsicResult(Make(null));
            Assert.Contains("does not record", warning.Text);
            Assert.Contains(page.SnapshotDiagnostics().Issues, issue => issue.Code == "intrinsic_pose_unknown");
            page.UseIntrinsicResult(Make(30));
            Assert.Equal(Visibility.Collapsed, warning.Visibility);
            Assert.DoesNotContain(page.SnapshotDiagnostics().Issues, issue => issue.Code.StartsWith("intrinsic_pose_"));
        }
        finally { await page.CloseAsync(); }
    });

    [Theory]
    [InlineData(1220, 660)]
    [InlineData(870, 640)]
    public void IntrinsicImportSkipsCopiesAndNextRevealsEachMissingField(int width, int height) => RunSta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-cal-copies-");
        var page = new CalibrationTaskPage(false);
        var window = new Window { Content = page, Width = width, Height = height, WindowStyle = WindowStyle.None,
            Left = -30000, Top = -30000, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show();
            var welcome = Assert.IsType<Border>(page.FindName("CaptureWelcome"));
            Assert.True(welcome.IsVisible);
            var guide = Assert.IsType<ContentControl>(page.FindName("CaptureExample"));
            Assert.True(guide.ActualWidth > 200 && guide.ActualHeight > 50);
            Assert.IsType<Viewbox>(guide.Content);
            var first = Path.Combine(root.FullName, "photo.bmp");
            var copy = Path.Combine(root.FullName, "renamed.bmp");
            using var builder = new ImageFrameBuilder(120, 90, PixelFormat.Mono8);
            using var image = builder.Build();
            ImageFile.Save(image, first);
            File.Copy(first, copy);
            Assert.True(await page.ApplySampleSelectionAsync([first, copy]));
            Assert.Equal(Visibility.Collapsed, welcome.Visibility);
            Assert.Single(Assert.IsType<DataGrid>(page.FindName("SampleList")).Items.Cast<object>());
            Assert.Contains("跳过 1", Assert.IsType<TextBlock>(page.FindName("StatusText")).Text);
            var next = Assert.IsType<Button>(page.FindName("NextButton"));
            foreach (var name in new[] { "CameraName", "LensName", "CaptureNotes" })
            {
                var field = Assert.IsType<TextBox>(page.FindName(name));
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var location = field.TransformToAncestor(window).Transform(new Point());
                Assert.InRange(location.Y, 0, window.ActualHeight - field.ActualHeight);
                field.Text = "Test " + name;
            }
        }
        finally { await page.CloseAsync(); window.Close(); root.Delete(recursive: true); }
    });

    [Fact]
    public void CameraMessagesAndChoicesPreserveDeviceValues() => RunSta(() =>
    {
        var folder = Path.Combine("示例", "Manual", "Auto");
        var message = new DeviceDiagnostic("Virtual-camera folder does not exist: " + folder);
        var parameter = new CameraParameterEditor(
            new("PixelFormat", "文件像素解释", CameraParameterKind.Enumeration, true, true, AllowedValues: ["Auto", "RGB8"]),
            JsonDefaults.Element("Auto"));
        Assert.Contains("文件夹不存在", message.ToString());
        Assert.EndsWith(folder, message.ToString());
        Assert.Equal("自动 / 彩色（RGB8）", parameter.RangeDescription);
        Assert.Equal("Auto", parameter.ToJson().GetString());
        Assert.Equal(UiText.Current["CalPoseFrameConflict"], CalibrationMessage.Resolve("CalPoseFrameConflict"));
        Assert.Contains("位姿", CalibrationMessage.Resolve("Invalid Cartesian pose values or units."));
        Assert.Equal("Vendor 17/ABC", new DeviceDiagnostic("Vendor 17/ABC").ToString());
        UiText.Current.SetLanguage("en-US");
        Assert.Equal("Virtual-camera folder does not exist: " + folder, message.ToString());
        Assert.Equal("Auto / RGB8", parameter.RangeDescription);
        Assert.Equal("Auto", parameter.ValueText);
        Assert.Equal("Use different poses instead of repeated views.", CalibrationMessage.Resolve("相同视角样本不能代替多个不同姿态。"));
        Assert.Contains("P01 and P02", CalibrationMessage.Resolve("对应点 P01 和 P02 重复或过近，验证点必须独立。"));
        return Task.CompletedTask;
    });

    [Fact]
    public void ExampleChangesLanguageWithoutOverwritingUserOrStoredMetadata() => RunSta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-cal-language-");
        var page = new CalibrationTaskPage(false);
        try
        {
            var example = Assert.IsType<Button>(page.FindName("SampleButton"));
            example.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var camera = Assert.IsType<TextBox>(page.FindName("CameraName"));
            var lens = Assert.IsType<TextBox>(page.FindName("LensName"));
            Assert.Equal("模拟针孔相机", camera.Text);
            Assert.Equal("模拟镜头", lens.Text);
            lens.Text = "Lens A · 我的镜头";
            UiText.Current.SetLanguage("en-US");
            Assert.Equal("Synthetic pinhole", camera.Text);
            Assert.Equal("Lens A · 我的镜头", lens.Text);
            UiText.Current.SetLanguage("zh-CN");
            Assert.Equal("模拟针孔相机", camera.Text);
            var path = Path.Combine(root.FullName, "task.json");
            await page.SaveTaskAsync(path);
            var task = CalibrationTaskStore.Load(path);
            Assert.Equal("Synthetic pinhole", task.Conditions.Camera);
            Assert.Equal(lens.Text, task.Conditions.Lens);
        }
        finally { await page.CloseAsync(); root.Delete(recursive: true); }
    });

    [Fact]
    public void ChartLabelsAndActiveValidationChangeLanguageInPlace() => RunSta(async () =>
    {
        var window = new ColorCalibrationWindow { Width = 1100, Height = 700, ShowActivated = false, ShowInTaskbar = false };
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show();
            var status = Assert.IsType<TextBlock>(window.FindName("Status"));
            var table = Assert.IsType<DataGrid>(window.FindName("PatchTable"));
            await window.DetectAsync();
            Assert.Contains("原图", status.Text);
            Assert.Equal("测得 RGB", table.Columns[1].Header);
            UiText.Current.SetLanguage("en-US");
            window.UpdateLayout();
            Assert.Equal("Color calibration · CCM", window.Title);
            Assert.Contains("original chart image", status.Text);
            Assert.Equal("Measured RGB", table.Columns[1].Header);
            await window.OpenImageAsync(Path.Combine(WorkspaceSettings.FindExamples(), "calibration-color", "chart.png"));
            Assert.Contains("four corners", status.Text);
            var preview = Assert.IsType<Image>(window.FindName("Before"));
            var bitmap = preview.Source;
            UiText.Current.SetLanguage("zh-CN");
            window.UpdateLayout();
            Assert.Contains("选取四角", status.Text);
            Assert.Equal("测得 RGB", table.Columns[1].Header);
            Assert.Same(bitmap, preview.Source);
        }
        finally { window.Close(); }
    });

    private static void RunSta(Func<Task> action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                var previous = UiText.Current.Language;
                try { UiText.Current.SetLanguage("zh-CN"); await action(); }
                catch (Exception ex) { error = ex; }
                finally { UiText.Current.SetLanguage(previous); dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)));
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}

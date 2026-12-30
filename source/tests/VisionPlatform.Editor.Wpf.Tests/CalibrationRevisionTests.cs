using System.IO;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Calibration;
using VisionPlatform.Editor.Wpf.Imaging;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Calibration workspace")]
public sealed class CalibrationRevisionTests
{
    [Fact]
    public void ScaraExplainsDisabledSolveAndClearsTheHintWhenSwitchingMounts() => Sta(async () =>
    {
        var language = UiText.Current.Language;
        UiText.Current.SetLanguage("zh-CN");
        var window = Window();
        try
        {
            var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
            var mounts = E<ListBox>(page, "MountSelection");
            mounts.SelectedValue = CameraMount.FourAxisPlane;
            await Until(() => E<ScrollViewer>(page, "PlaneCalibrationLayout").IsVisible);
            page.UseIntrinsicResult(new CameraCalibrationResource(1, CameraCalibrationResource.PinholeModel, 960, 720,
                840, 830, 480, 360, [0, 0, 0, 0, 0], new("Synthetic", "Pinhole", "Full sensor")));
            E<CheckBox>(page, "UseScaraContacts").IsChecked = true;
            E<CheckBox>(page, "PlaneFullGeometry").IsChecked = true;
            E<TextBox>(page, "PlaneHeight").Text = "-130";
            var solve = E<Button>(page, "SolveButton");
            var frame = E<TextBox>(page, "PlaneBase");
            frame.Text = "different-base";
            Assert.Contains("different-base", Txt(page, "PlaneStatus"));
            Assert.Contains("控制器", Assert.IsType<string>(solve.ToolTip));
            Assert.False(solve.IsEnabled);
            Assert.True(ToolTipService.GetShowOnDisabled(solve));
            frame.Text = E<TextBox>(page, "BaseFrame").Text;
            Assert.Contains("0/6", Txt(page, "PlaneStatus"));
            Assert.Equal(Txt(page, "PlaneStatus"), solve.ToolTip);
            UiText.Current.SetLanguage("en-US");
            await Until(() => Txt(page, "PlaneStatus").Contains("0/6 usable boards"));
            Assert.Contains("measured poses", Assert.IsType<string>(solve.ToolTip));
            Assert.False(solve.IsEnabled);
            Assert.False(E<Button>(page, "ExportButton").IsEnabled);
            mounts.SelectedValue = CameraMount.EyeToHand;
            await Until(() => !E<ScrollViewer>(page, "PlaneCalibrationLayout").IsVisible);
            Assert.Null(solve.ToolTip);
            Assert.False(ToolTipService.GetShowOnDisabled(solve));
        }
        finally
        {
            await window.CloseWorkbenchAsync();
            UiText.Current.SetLanguage(language);
        }
    });

    [Fact]
    public void ScaraGuidanceReportsOnlyIndependentFailuresWithTheWorstPhotoAndUnit()
    {
        ScaraContactCheck[] rows =
        [
            new("fit.png", CalibrationGroup.Fit, new(0, 0, 0), 0, 30, 45),
            new("angle.png", CalibrationGroup.Validation, new(0, 0, 0), 0, 1, -5),
            new("position.png", CalibrationGroup.Validation, new(0, 0, 0), 0, 4, 2)
        ];
        var issues = CalibrationTaskPage.ScaraLimitGuidance(3, rows, 1, 1, 2).ToArray();
        Assert.Equal(3, issues.Length);
        Assert.Contains("3 px", issues[0]);
        Assert.Contains("position.png", issues[1]);
        Assert.Contains("4 mm", issues[1]);
        Assert.Contains("angle.png", issues[2]);
        Assert.Contains("5°", issues[2]);
        Assert.Empty(CalibrationTaskPage.ScaraLimitGuidance(1, rows, 1, 4, 5));
    }

    [Fact]
    public void ScaraContinuationLoadsThreeContactsAndKeepsFrameConfirmationExplicit()
    {
        var directory = Directory.CreateTempSubdirectory("vf-scara-contact-input-");
        try
        {
            var file = Path.Combine(directory.FullName, "four-axis-contact-inputs.json");
            ScaraContact[] contacts = [new("p1.bmp", new(200, 310), new(220, 240), new(80, 50), -22, CalibrationGroup.Fit),
                new("p2.bmp", new(500, 310), new(520, 240), new(130, 50), -22, CalibrationGroup.Fit),
                new("p3.bmp", new(330, 315), new(320, 240), new(100, 51), -5, CalibrationGroup.Validation)];
            var saved = new CalibrationTaskPage.ScaraContinuationFile("visionforge.scara-contact-inputs", -130,
                false, contacts, ["different-frame.bmp"]);
            File.WriteAllText(file, JsonSerializer.Serialize(saved, JsonDefaults.Options));
            var loaded = CalibrationTaskPage.LoadScaraContactInputs(file);
            Assert.False(loaded.SameBaseConfirmed);
            Assert.Equal(-130, loaded.PlaneZmm);
            Assert.Equal(contacts, loaded.ContactInputs);
            Assert.Equal(saved.ExcludedBoardPhotos, loaded.ExcludedBoardPhotos);
            File.WriteAllText(file, JsonSerializer.Serialize(saved with { ContactInputs = [contacts[2], contacts[0], contacts[1]] }, JsonDefaults.Options));
            Assert.Equal(CalibrationGroup.Validation, CalibrationTaskPage.LoadScaraContactInputs(file).ContactInputs[0].Group);
            File.WriteAllText(file, JsonSerializer.Serialize(saved with
                { ContactInputs = [contacts[0], contacts[1], contacts[2] with { Group = CalibrationGroup.Fit }] }, JsonDefaults.Options));
            Assert.Throws<InvalidDataException>(() => CalibrationTaskPage.LoadScaraContactInputs(file));
            File.WriteAllText(file, JsonSerializer.Serialize(saved with { ContactInputs = contacts[..2] }, JsonDefaults.Options));
            Assert.Throws<InvalidDataException>(() => CalibrationTaskPage.LoadScaraContactInputs(file));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ScaraReportCanResumeWithProductPhotosOutsideTheBoardDataset()
    {
        var directory = Directory.CreateTempSubdirectory("vf-scara-report-input-");
        try
        {
            var photo = Path.Combine(directory.FullName, "product", "p1.bmp");
            var file = Path.Combine(directory.FullName, "trial.json");
            ScaraContact[] contacts = [new("p1.bmp", new(200, 310), new(220, 240), new(80, 50), -22, CalibrationGroup.Fit),
                new("p2.bmp", new(500, 310), new(520, 240), new(130, 50), -22, CalibrationGroup.Fit),
                new("p3.bmp", new(330, 315), new(320, 240), new(100, 51), -5, CalibrationGroup.Validation)];
            var references = new Dictionary<string, CalibrationReference> { ["p1.bmp"] = new(photo, new string('A', 64)) };
            File.WriteAllText(file, JsonSerializer.Serialize(new
            {
                Type = "visionforge.scara-contact-diagnostic", PlaneZmm = -130, SameBaseConfirmed = true,
                InputContacts = contacts, ContactPhotoReferences = references
            }, JsonDefaults.Options));

            var input = CalibrationTaskPage.LoadScaraContactInputs(file);
            Assert.False(input.SameBaseConfirmed);
            Assert.Equal(contacts, input.ContactInputs);
            Assert.Equal(photo, input.ContactPhotoReferences!["p1.bmp"].Path);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void FourAxisWorkbenchEntersPointsTestsPixelsAndPackagesTheVerifiedMap() => Sta(async () =>
    {
        var temporary = Directory.CreateTempSubdirectory("vf-planar-ui-");
        var previousLanguage = UiText.Current.Language;
        var window = Window();
        var session = new EditorSession();
        try
        {
            var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
            VerifyConfirmations(page);
            var modes = E<ListBox>(page, "MountSelection");
            Assert.Equal(3, modes.Items.Count);
            modes.SelectedValue = CameraMount.FourAxisPlane;
            await Until(() => E<ScrollViewer>(page, "PlaneCalibrationLayout").IsVisible);
            Assert.Contains("1/3", Txt(page, "StepText"));
            Assert.True(E<Button>(page, "ImportButton").IsVisible);
            Assert.False(E<Button>(page, "SolveButton").IsVisible);
            Capture(window, "plane-mode.png");

            var calibration = new CameraCalibrationResource(1, CameraCalibrationResource.PinholeModel, 960, 720,
                840, 830, 480, 360, [0, 0, 0, 0, 0], new("Synthetic fixed camera", "Pinhole", "Original sensor geometry"));
            page.UseIntrinsicResult(calibration);
            var photo = Path.Combine(temporary.FullName, "planar-grid.png");
            Point2D[] pixels = [new(208, 128), new(756, 128), new(756, 580), new(208, 580),
                new(482, 354), new(482, 128), new(482, 580), new(338, 287), new(622, 455)];
            using (var builder = new ImageFrameBuilder(960, 720, VisionPlatform.Contracts.Images.PixelFormat.Mono8))
            {
                for (var y = 0; y < 720; y++) builder.GetRowSpan(y).Fill((byte)(y is < 85 or >= 628 ? 108 : 200));
                foreach (var pixel in pixels)
                {
                    var x = (int)pixel.X;
                    var y = (int)pixel.Y;
                    for (var row = y - 12; row <= y + 12; row++) builder.GetRowSpan(row).Slice(x - 12, 25).Fill(38);
                    for (var row = y - 3; row <= y + 3; row++) builder.GetRowSpan(row).Slice(x - 3, 7).Fill(230);
                }
                using var frame = builder.Build();
                ImageFile.Save(frame, photo);
            }
            var smaller = Path.Combine(temporary.FullName, "wrong-resolution.png");
            using (var builder = new ImageFrameBuilder(64, 64, VisionPlatform.Contracts.Images.PixelFormat.Mono8))
            using (var frame = builder.Build()) ImageFile.Save(frame, smaller);
            await page.AddSamplesAsync([photo, smaller]);
            var viewport = E<ImageViewportControl>(page, "PlaneViewport");
            await Until(() => viewport.SourceImage is not null);
            await viewport.WaitForDisplayAsync();
            var save = Path.Combine(temporary.FullName, "project.json");
            session.AddNode("ImageInput");
            session.CommitParameters(session.SelectedNode!, VisionPlatform.Contracts.Nodes.JsonDefaults.Element(
                new ImageInputParameters { Path = photo }));
            await session.SaveAsync(save);
            page.UseProject(session);
            var height = E<TextBox>(page, "PlaneHeight");
            Assert.False(height.IsVisible);
            E<CheckBox>(page, "PlaneFullGeometry").IsChecked = true;
            Assert.Contains("2/3", Txt(page, "StepText"));
            var grid = E<DataGrid>(page, "PlanePoints");
            var photos = E<ComboBox>(page, "PlanePhotos");
            photos.SelectedIndex = 1;
            await Until(() => viewport.SourceImage?.Width == 64);
            await viewport.WaitForDisplayAsync();
            Assert.True(viewport.TryPickDisplayedPoint(viewport.ImageToScreen(new(32, 32))));
            E<TextBox>(page, "PlaneX").Text = E<TextBox>(page, "PlaneY").Text = "0";
            Invoke(E<Button>(page, "PlaneAdd"));
            await Until(() => Txt(page, "PlaneStatus").Contains("64×64"));
            Assert.Empty(grid.Items);
            photos.SelectedIndex = 0;
            await Until(() => viewport.SourceImage?.Width == 960);
            await viewport.WaitForDisplayAsync();
            for (var i = 0; i < pixels.Length; i++)
            {
                var pixel = pixels[i];
                Assert.True(viewport.TryPickDisplayedPoint(viewport.ImageToScreen(pixel)));
                E<TextBox>(page, "PlaneX").Text = ((pixel.X - 482) * .5).ToString(CultureInfo.InvariantCulture);
                E<TextBox>(page, "PlaneY").Text = ((pixel.Y - 354) * .5).ToString(CultureInfo.InvariantCulture);
                if (i < 5) Assert.Equal(i == 4 ? CalibrationGroup.Validation : CalibrationGroup.Fit,
                    E<ComboBox>(page, "PlaneGroup").SelectedValue);
                else if (i >= 7) E<ComboBox>(page, "PlaneGroup").SelectedValue = CalibrationGroup.Validation;
                Invoke(E<Button>(page, "PlaneAdd"));
                var expected = i + 1;
                await Until(() => grid.Items.Count == expected);
            }
            var contactMode = E<CheckBox>(page, "UseScaraContacts");
            contactMode.IsChecked = true;
            Assert.Empty(grid.Items);
            height.Text = "-130";
            page.PickPlanarPixel(new(480, 260));
            Invoke(E<Button>(page, "ScaraMarkHeading"));
            await Until(() => Txt(page, "ScaraHeadingStatus").Length > 0);
            page.PickPlanarPixel(new(480, 360));
            E<TextBox>(page, "PlaneX").Text = "5";
            E<TextBox>(page, "PlaneY").Text = "-3";
            E<TextBox>(page, "ScaraAngle").Text = "22";
            Invoke(E<Button>(page, "PlaneAdd"));
            await Until(() => grid.Items.Count == 1);
            Assert.Single(grid.Items.Cast<object>());
            Invoke(E<Button>(page, "PlaneAdd"));
            await Until(() => Txt(page, "PlaneStatus").Contains("已有接触点"));
            contactMode.IsChecked = false;
            Assert.Equal(pixels.Length, grid.Items.Count);
            Assert.Equal("", height.Text);
            Assert.False(E<Button>(page, "PlaneAdd").IsEnabled);
            contactMode.IsChecked = true;
            Assert.Single(grid.Items.Cast<object>());
            Assert.Equal("-130", height.Text);
            contactMode.IsChecked = false;
            Capture(window, "plane-points.png");
            Assert.Contains("3/3", Txt(page, "StepText"));
            Invoke(E<Button>(page, "SolveButton"));
            await Until(() => height.IsVisible);
            Assert.False(E<Button>(page, "ExportButton").IsEnabled);
            Assert.Contains("填写输出 Z", Txt(page, "PlaneResult"));
            height.Text = "116.5";
            await Until(() => E<Button>(page, "ExportButton").IsEnabled);
            await Until(() => viewport.SourceImage is not null);
            await viewport.WaitForDisplayAsync();
            grid.SelectedIndex = 4;
            Assert.Contains("116.500", Txt(page, "PlaneTrial"));
            Assert.Contains("0.000", Txt(page, "PlaneTrial"));
            Capture(window, "plane-trial.png");
            window.Width = 820;
            window.Height = 600;
            UiText.Current.SetLanguage("en-US");
            window.UpdateLayout();
            Assert.Contains("Independent checks passed", Txt(page, "PlaneResult"));
            Assert.True(E<Button>(page, "SolveButton").IsVisible);
            Capture(window, "plane-compact-en.png");
            UiText.Current.SetLanguage(previousLanguage);
            var import = E<Button>(page, "PlaneImportProject");
            Invoke(import);
            await Until(() => import.IsEnabled && session.Nodes.Count == 2);
            Capture(window, "plane-imported.png");
            Invoke(import);
            await Until(() => Txt(page, "PlaneStatus").Contains("已有该结果"));
            Assert.Single(session.Nodes, node => node.TypeId == "LoadPlanarCalibration");
            await session.SaveAsync();
            var package = new ProjectPackageStore(BuiltinRegistration.CreateRegistry());
            var archive = Path.Combine(temporary.FullName, "planar.vfpkg");
            var manifest = await package.ExportAsync(save, archive);
            Assert.Contains(manifest.Resources, row => row.Kind == "PlanarCalibration" && row.Included);
            var moved = await package.ImportAsync(archive, new(Path.Combine(temporary.FullName, "moved")));
            await session.OpenAsync(moved);
            await session.RunAsync();
            var movedMap = PlanarCalibration.Load(Path.GetFullPath(
                Assert.Single(session.Nodes, node => node.TypeId == "LoadPlanarCalibration").Parameters.GetProperty("Path").GetString()!, session.ResourceRoot));
            Assert.Equal(116.5, movedMap.PlaneZmm);
            Assert.True(movedMap.TryProject(pixels[4], out var center));
            Assert.InRange(Math.Abs(center.Xmm) + Math.Abs(center.Ymm), 0, .0001);

            var product = Path.Combine(temporary.FullName, "product-reference.png");
            using (var builder = new ImageFrameBuilder(960, 720, VisionPlatform.Contracts.Images.PixelFormat.Mono8))
            {
                for (var y = 0; y < 720; y++) builder.GetRowSpan(y).Fill(212);
                for (var y = 281; y < 398; y++) builder.GetRowSpan(y).Slice(461, 56).Fill(42);
                for (var y = 288; y < 299; y++) builder.GetRowSpan(y).Slice(467, 18).Fill(151);
                for (var y = 298; y < 311; y++) builder.GetRowSpan(y).Slice(491, 17).Fill(234);
                for (var y = 300; y < 318; y++) builder.GetRowSpan(y).Slice(469, 11).Fill(77);
                using var original = builder.Build();
                ImageFile.Save(original, product);
            }
            await page.AddSamplesAsync([product]);
            photos.SelectedIndex = photos.Items.Count - 1;
            E<Expander>(page, "PlaneProductSetup").IsExpanded = true;
            var draw = E<Button>(page, "PlaneProductDraw");
            await Until(() => draw.IsEnabled);
            await viewport.WaitForDisplayAsync();
            Invoke(draw);
            await Until(() => viewport.IsRoiEditingEnabled);
            page.CommitPlaneProductRoi(new(490, 300, 88, 62));
            Assert.True(viewport.TryPickDisplayedPoint(viewport.ImageToScreen(new(489, 293))));
            Invoke(E<Button>(page, "PlaneProductMarkHead"));
            await Until(() => Txt(page, "PlaneProductStatus").Contains("点选产品中心"));
            Assert.True(viewport.TryPickDisplayedPoint(viewport.ImageToScreen(new(489, 339))));
            Assert.Contains("示教预览", Txt(page, "PlaneProductStatus"));
            E<TextBox>(page, "PlaneToolX").Text = "5";
            Assert.False(E<Button>(page, "PlaneProductCreate").IsEnabled);
            E<TextBox>(page, "PlaneProductAngle").Text = "-270";
            Assert.Contains("-270.000", Txt(page, "PlaneProductStatus"));
            E<TextBox>(page, "PlaneToolX").Text = "500";
            Assert.False(E<Button>(page, "PlaneProductCreate").IsEnabled);
            Assert.Contains("转轴超出", Txt(page, "PlaneProductStatus"));
            Invoke(draw);
            await Until(() => viewport.IsRoiEditingEnabled);
            page.CommitPlaneProductRoi(new(490, 300, 88, 62));
            Assert.Equal("", E<TextBox>(page, "PlaneProductAngle").Text);
            Assert.Equal("0", E<TextBox>(page, "PlaneToolX").Text);
            Assert.False(E<Button>(page, "PlaneProductCreate").IsEnabled);
            Assert.False(E<Button>(page, "PlaneProductMarkHead").IsEnabled);
            page.PickPlanarPixel(new(489, 293));
            Invoke(E<Button>(page, "PlaneProductMarkHead"));
            await Until(() => Txt(page, "PlaneProductStatus").Contains("点选产品中心"));
            page.PickPlanarPixel(new(489, 339));
            Assert.True(E<Button>(page, "PlaneProductCreate").IsEnabled, Txt(page, "PlaneProductStatus"));
            await page.CreatePlaneProductFlowAsync();
            var locator = Assert.Single(session.Nodes, node => node.TypeId == "PixelToCalibratedPlane");
            Assert.Equal(3, session.Connections.Count(edge => edge.Target.Node == locator));
            await session.RunAsync();
            session.SelectedNode = locator;
            Assert.Contains(session.SelectedOutputs, row => row.NodeId == locator.NodeId && row.PortName == "Found" && Equals(row.Value, true));
            var angle = Assert.IsType<double>(Assert.Single(session.SelectedOutputs,
                row => row.NodeId == locator.NodeId && row.PortName == "BaseRDegrees").Value);
            Assert.InRange(angle, -90.7, -89.3);

            height.Text = "150";
            Assert.True(E<Button>(page, "ExportButton").IsEnabled);
            Assert.True(E<Button>(page, "SolveButton").IsEnabled);
            Assert.Contains("150.000", Txt(page, "PlaneTrial"));
        }
        finally
        {
            await window.CloseWorkbenchAsync();
            await session.CloseAsync();
            if (UiText.Current.Language != previousLanguage) UiText.Current.SetLanguage(previousLanguage);
            temporary.Delete(recursive: true);
        }
    });

    [Fact]
    public void DatasetImportDiagnosesUnverifiedPosesAndFiltersTheActualPhotos() => Sta(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("vf-dataset-");
        var fixture = Path.Combine(WorkspaceSettings.FindExamples(), "calibration-workbench", "checker-9x6");
        var fieldPath = Environment.GetEnvironmentVariable("VISIONFORGE_EXTRINSICS_FIELD");
        var sourcePath = fieldPath ?? temp.FullName;
        var window = Window();
        try
        {
            var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
            VerifyConfirmations(page);
            SetBoard(page, CalibrationBoardKind.Chessboard, 9, 6, 10);
            if (fieldPath is null)
            {
                var options = new RobotPoseConvention(RobotMatrixDirection.BaseFromEnd, CalibrationLengthUnit.Metres, "base", RobotEndKind.Flange, "flange");
                var rows = RobotPoseFile.Load(Path.Combine(fixture, "poses.json"), options);
                foreach (var path in Directory.GetFiles(fixture, "view-*.png").Order()) Copy(path, sourcePath);
                File.Copy(Path.Combine(fixture, "intrinsics.json"), Path.Combine(sourcePath, "file-a.json"));
                File.WriteAllText(Path.Combine(sourcePath, "file-b.json"), JsonSerializer.Serialize(new
                {
                    samples = rows.Values.Take(11).Select(r => new
                    {
                        image = r.Image, matrix = r.BaseFromEnd!.Rows(), source = "场景目标位姿，实际停稳反馈未核验"
                    })
                }));
                File.WriteAllText(Path.Combine(sourcePath, "extra.json"), """{"annotations":[1,2,3]}""");
            }
            var dataset = CalibrationDataset.Scan(sourcePath);
            Assert.Single(dataset.RobotPoses);
            await page.LoadIntrinsicsAsync(dataset.RobotPoses[0]);
            Assert.Contains("这是机器人位姿文件", Txt(page, "IntrinsicsLabel"));
            await Until(() => E<Button>(page, "PoseFileShortcut").IsVisible);
            await page.ImportDatasetAsync(sourcePath);
            var records = page.SnapshotDiagnostics().Samples;
            Assert.Equal(fieldPath is null ? 12 : 20, records.Length);
            Assert.Equal(fieldPath is null ? 11 : 16, records.Count(r => r.PoseSource is not null));
            Assert.Contains("仅供诊断", Txt(page, "DatasetWarnings"));
            Assert.False(E<CheckBox>(page, "LegacyFeedbackConfirmed").IsVisible);
            E<Button>(page, "UnpairedLink").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(fieldPath is null ? 1 : 4, E<DataGrid>(page, "SampleList").Items.Count);
            Assert.NotNull(E<DataGrid>(page, "SampleList").SelectedItem);
            E<Button>(page, "AllPhotosLink").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await page.DetectAsync();
            var dimensions = new Dictionary<string, string>();
            foreach (var row in records)
            {
                using var frame = ImageFile.Load(row.ImagePath);
                dimensions.Add(row.Photo, $"{frame.Width}×{frame.Height}");
            }
            if (fieldPath is not null) Assert.All(dimensions.Values, size => Assert.Equal("3072×2048", size));
            var report = page.SnapshotDiagnostics();
            if (Evidence() is { } evidence)
            {
                File.WriteAllText(Path.Combine(evidence, "dataset-result.json"),
                    JsonSerializer.Serialize(new { Images = dimensions, Report = report, Coverage = Txt(page, "CoverageText") },
                        new JsonSerializerOptions { WriteIndented = true }));
            }
            if (fieldPath is null)
            {
                Assert.Contains("12/12", Txt(page, "CoverageText"));
                Assert.Contains("960×720", Txt(page, "IntrinsicsLabel"));
                var list = E<DataGrid>(page, "SampleList");
                list.SelectedIndex = list.Items.Count - 1;
                E<Button>(page, "ExcludeButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ConfirmGeometry(page);
                Assert.True(E<Button>(page, "SolveButton").IsEnabled, Txt(page, "ValidationHint"));
                await page.SolveAsync();
                Assert.Equal(CalibrationReviewState.DiagnosticOnly, page.SnapshotDiagnostics().State);
                Assert.Contains("仅供诊断", Txt(page, "SummaryText"));
                Assert.False(E<Button>(page, "ExportButton").IsEnabled);
                var selectedPreview = E<ImageViewportControl>(page, "Viewport");
                await Until(() => selectedPreview.SourceImage is not null);
                await selectedPreview.WaitForDisplayAsync();
                Capture(window, "diagnostic-only.png");
                E<ListBox>(page, "MountSelection").SelectedValue = CameraMount.EyeInHand;
                Assert.Equal(CalibrationReviewState.NotSolved, page.SnapshotDiagnostics().State);
                Assert.Contains("end_T_camera", Txt(page, "MountExplanation"));
            }
            else
            {
                Assert.Contains(report.Issues, issue => issue.Photo!.Contains("17-27-04") && issue.Code == "unpaired");
                Assert.Contains(report.Samples, row => row.Photo.Contains("17-27-57"));
                if (E<Button>(page, "FailedLink").IsVisible)
                    E<Button>(page, "FailedLink").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var focused = E<ImageViewportControl>(page, "Viewport");
                await Until(() => focused.SourceImage is { Width: 3072, Height: 2048 } &&
                    Txt(page, "PhotoDetails").Contains("17-27-57"));
            }
            await E<ImageViewportControl>(page, "Viewport").WaitForDisplayAsync();
            Capture(window, "dataset-review.png");
            if (fieldPath is not null)
            {
                E<ListBox>(page, "MountSelection").SelectedValue = CameraMount.FourAxisPlane;
                await page.DetectAsync();
                Assert.Contains("20 张照片", Txt(page, "PlaneReuseSummary"));
                Assert.Contains("19 张检出", Txt(page, "PlaneReuseSummary"));
                Assert.Contains("16 张有位姿", Txt(page, "PlaneReuseSummary"));
                Assert.Contains("仅供诊断", Txt(page, "PlaneReuseSummary"));
                Assert.Empty(E<DataGrid>(page, "PlanePoints").Items);
                Assert.False(E<Button>(page, "SolveButton").IsEnabled);
                Assert.False(E<Button>(page, "ExportButton").IsEnabled);
                await Until(() => E<ImageViewportControl>(page, "PlaneViewport").SourceImage is not null);
                await E<ImageViewportControl>(page, "PlaneViewport").WaitForDisplayAsync();
                Capture(window, "plane-field-readonly.png");
            }
            if (fieldPath is null)
            {
                SetBoard(page, CalibrationBoardKind.Chessboard, 11, 8, 14);
                await page.DetectAsync();
                Assert.True(E<Button>(page, "BoardSuggestion").IsVisible, Txt(page, "StatusText"));
                Assert.Contains("9×6", E<Button>(page, "BoardSuggestion").Content.ToString());
                Assert.Equal("14", E<TextBox>(page, "MeasuredPitch").Text);
            }
        }
        finally { await window.CloseWorkbenchAsync(); temp.Delete(recursive: true); }
    });

    [Fact]
    public void ExternalDetectionAutomaticallySetsDirectionAndIndependentGroups() => Sta(async () =>
    {
        var fixture = Fixture("checker-11x8", "B");
        var photos = Directory.GetFiles(fixture, "B-*.png").Order().ToArray();
        var window = Window();
        try
        {
            var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
            VerifyConfirmations(page);
            SetBoard(page, CalibrationBoardKind.Chessboard, 11, 8, 10);
            await page.LoadIntrinsicsAsync(Path.Combine(fixture, "intrinsics.json"));
            await page.ImportPoseDocumentAsync(Path.Combine(fixture, "poses.json"));
            Assert.True(await page.AddSamplesAsync(photos));
            ConfirmGeometry(page);
            await page.DetectAsync();

            Assert.Null(page.FindName("OrientationConfirmed"));
            Assert.Contains("拟合 9 张 · 验证 3 张", Txt(page, "GroupingSummary"));
            var first = page.SnapshotDiagnostics().Samples;
            Assert.Equal(3, first.Count(s => s.Group == CalibrationGroup.Validation));
            Assert.DoesNotContain(page.SnapshotDiagnostics().Issues, i => i.Code == "direction_unconfirmed");
            E<CheckBox>(page, "LegacyFeedbackConfirmed").IsChecked = true;
            Assert.True(E<Button>(page, "SolveButton").IsEnabled);
            await page.SolveAsync();
            Assert.True(E<Button>(page, "ExportButton").IsEnabled, Txt(page, "StatusText"));
            Assert.Equal(3, E<DataGrid>(page, "ValidationTable").Items.Count);
            Capture(window, "automatic-split-validation.png");

            Assert.True(await page.ApplySampleSelectionAsync(photos.Take(8)));
            Assert.Contains("拟合 5 张 · 验证 3 张", Txt(page, "GroupingSummary"));
            var groups = page.SnapshotDiagnostics().Samples;
            var held = Array.FindIndex(groups, s => s.Group == CalibrationGroup.Validation);
            E<DataGrid>(page, "SampleList").SelectedIndex = held;
            E<ComboBox>(page, "Group").SelectedValue = CalibrationGroup.Fit;
            Assert.Contains("当前分组 · 拟合 6 张 · 验证 2 张", Txt(page, "GroupingSummary"));
            Assert.False(E<Button>(page, "SolveButton").IsEnabled);
            await page.DetectAsync();
            Assert.Equal(CalibrationGroup.Fit, page.SnapshotDiagnostics().Samples[held].Group);
            Assert.False(E<Button>(page, "SolveButton").IsEnabled);
        }
        finally { await window.CloseWorkbenchAsync(); }
    });

    [Fact]
    public void SelectPhotosDialogCommitsOnlyConfirmedPathsAndKeepsDistinctFilesWithTheSameName() => Sta(async () =>
    {
        var previous = Path.GetFullPath("fixtures-one/view-06.png");
        var added = Path.GetFullPath("fixtures-two/view-06.png");
        var owner = Window();
        try
        {
            owner.Width = 820; owner.Height = 600;
            var cancelled = Dialog();
            _ = cancelled.Dispatcher.BeginInvoke(() => cancelled.Close());
            Assert.False(cancelled.ShowDialog());
            Assert.Null(cancelled.ConfirmedPaths);

            var dialog = Dialog();
            Exception? dialogError = null;
            _ = dialog.Dispatcher.BeginInvoke(() =>
            {
              try
              {
                dialog.UpdateLayout();
                var add = FindById<Button>(dialog, "CalibrationAddPhotos");
                add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var list = Assert.IsType<ListBox>(dialog.FindName("Photos"));
                Assert.Equal(2, list.Items.Count);
                Assert.Contains("2 / 2", Assert.IsType<TextBlock>(dialog.FindName("CountText")).Text);
                Capture(dialog, "sample-selection.png");
                FindById<Button>(dialog, "CalibrationDeselectAllPhotos").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                dialog.UpdateLayout();
                var boxes = VisualChildren(list).OfType<CheckBox>().ToArray();
                Assert.Equal(2, boxes.Length);
                Assert.All(boxes, box => Assert.False(box.IsChecked));
                FindById<Button>(dialog, "CalibrationSelectAllPhotos").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.All(boxes, box => Assert.True(box.IsChecked));
                boxes[0].IsChecked = false;
                Assert.IsType<Button>(dialog.FindName("AcceptButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
              }
              catch (Exception error) { dialogError = error; dialog.Close(); }
            });
            var accepted = dialog.ShowDialog();
            if (dialogError is not null) ExceptionDispatchInfo.Capture(dialogError).Throw();
            Assert.True(accepted);
            Assert.Equal(new[] { added }, dialog.ConfirmedPaths);
        }
        finally { await owner.CloseWorkbenchAsync(); }
        CalibrationSamplesWindow Dialog()
        {
            var dialog = new CalibrationSamplesWindow([previous], _ => [previous, added]) { Owner = owner };
            dialog.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
            return dialog;
        }
    });

    [Fact]
    public void ExclusionAndResolutionSelectionUseOnlyActiveSamplesAndPreserveTheCurrentTab() => Sta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-calib-sizes-");
        var fixture = Fixture("checker-11x8", "A");
        var photos = Directory.GetFiles(fixture, "A-*.png").Order().Take(8).ToArray();
        var blank = Path.Combine(root.FullName, "blank-64.png");
        using (var builder = new VisionPlatform.Contracts.Images.ImageFrameBuilder(64, 64, VisionPlatform.Contracts.Images.PixelFormat.Mono8))
        using (var image = builder.Build()) ImageFile.Save(image, blank);
        var window = Window();
        var page = window.Intrinsic;
        try
        {
            SetBoard(page, CalibrationBoardKind.Chessboard, 11, 8, 10);
            Assert.Contains("11", E<TextBlock>(page, "ColumnsLabel").ToolTip!.ToString());
            E<ComboBox>(page, "BoardKind").SelectedValue = CalibrationBoardKind.SymmetricCircles;
            Assert.Contains("圆心", E<TextBlock>(page, "ColumnsLabel").Text);
            Assert.Contains("圆心", E<TextBlock>(page, "MeasuredLabel").ToolTip!.ToString());
            SetBoard(page, CalibrationBoardKind.Chessboard, 11, 8, 10);
            Assert.True(await page.AddSamplesAsync([blank, .. photos]));
            await page.DetectAsync();
            var resolution = E<ComboBox>(page, "Resolution");
            Assert.Equal(2, resolution.Items.Count);
            Assert.Contains("64×64", Txt(page, "ResolutionSummary"));
            Assert.Contains("960×720", Txt(page, "ResolutionSummary"));
            Assert.Equal(-1, resolution.SelectedIndex);
            var table = E<DataGrid>(page, "SampleList");
            table.SelectedIndex = 0;
            var activeTab = E<TabControl>(page, "Steps").SelectedItem;
            var selected = table.SelectedItem;
            E<Button>(page, "ExcludeButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(page.SnapshotDiagnostics().Samples[0].Excluded);
            Assert.Same(selected, table.SelectedItem);
            Assert.Same(activeTab, E<TabControl>(page, "Steps").SelectedItem);
            await page.DetectAsync();
            Assert.Contains("8/8", Txt(page, "CoverageText"));
            Assert.False(E<Button>(page, "SolveButton").IsEnabled);
            Assert.Contains("请填写", Txt(page, "CameraNameError"));
            E<TextBox>(page, "CameraName").Text = "Synthetic camera";
            E<TextBox>(page, "LensName").Text = "Synthetic lens";
            E<TextBox>(page, "CaptureNotes").Text = "960×720 Mono8 original";
            await page.SolveAsync();
            Assert.True(E<Button>(page, "ExportButton").IsEnabled);
            Assert.False(await page.ApplySampleSelectionAsync([blank, .. photos]));
            Assert.True(E<Button>(page, "ExportButton").IsEnabled);

            table.SelectedItems.Clear();
            table.SelectedItems.Add(table.Items[1]);
            table.SelectedItems.Add(table.Items[2]);
            E<Button>(page, "ExcludeButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(3, page.SnapshotDiagnostics().Samples.Count(s => s.Excluded));
            Assert.Contains("2 张", Txt(page, "UndoText"));
            Assert.False(E<Button>(page, "ExportButton").IsEnabled);
            E<Button>(page, "UndoExcludeButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(page.SnapshotDiagnostics().Samples, s => s.Excluded);
            Assert.Contains("8/8", Txt(page, "CoverageText"));
            table.ScrollIntoView(table.Items[0]);
            window.UpdateLayout();
            var restore = FindById<Button>(table, "CalibrationRestoreSample");
            restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.DoesNotContain(page.SnapshotDiagnostics().Samples, s => s.Excluded);
            Assert.Equal(-1, resolution.SelectedIndex);
        }
        finally
        {
            await window.CloseWorkbenchAsync();
            root.Delete(recursive: true);
        }
    });

    [Fact]
    public void ManualPoseBindsWithoutImportedFileAndRestoresEditableValues() => Sta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-manual-pose-");
        var fixture = Path.Combine(WorkspaceSettings.FindExamples(), "calibration-workbench", "checker-9x6");
        var image = Copy(Path.Combine(fixture, "view-01.png"), root.FullName);
        var path = Path.Combine(root.FullName, "calibration-task.json");
        var window = Window();
        var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
        try
        {
            Assert.True(await page.AddSamplesAsync([image]));
            E<DataGrid>(page, "SampleList").SelectedIndex = 0;
            var fields = new[] { "X", "Y", "Z", "A", "B", "C" };
            var readings = new[] { "120", "-45", "0", "0", "0", "90" };

            void OpenManual(Action<Window> verify, bool fromPicker = false)
            {
                Exception? failure = null;
                void VerifyManual()
                {
                    var dialog = window.OwnedWindows.Cast<Window>().Single(item => item.IsVisible);
                    try
                    {
                        Assert.Equal("CalibrationManualPoseDialog", AutomationProperties.GetAutomationId(dialog));
                        verify(dialog);
                    }
                    catch (Exception ex) { failure = ex; dialog.Close(); }
                }
                _ = page.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!fromPicker) { VerifyManual(); return; }
                    var picker = window.OwnedWindows.Cast<Window>().Single(item => item.IsVisible);
                    try
                    {
                        var manual = FindById<Button>(picker, "CalibrationChooseManualPose");
                        _ = page.Dispatcher.BeginInvoke(new Action(VerifyManual), DispatcherPriority.Background);
                        manual.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    catch (Exception ex) { failure = ex; picker.Close(); }
                }), DispatcherPriority.Background);
                E<Button>(page, "BindPoseButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            }

            OpenManual(dialog =>
            {
                var accept = FindById<Button>(dialog, "CalibrationManualPoseAccept");
                Assert.False(accept.IsEnabled);
                FindById<ComboBox>(dialog, "CalibrationManualPoseLengthUnit").SelectedValue = CalibrationLengthUnit.Millimetres;
                FindById<ComboBox>(dialog, "CalibrationManualPoseAngleUnit").SelectedValue = RobotPoseAngleUnit.Degrees;
                FindById<ComboBox>(dialog, "CalibrationManualPoseRotationMode").SelectedValue = RobotPoseRotationMode.FixedAxes;
                Assert.False(accept.IsEnabled);
                FindById<ComboBox>(dialog, "CalibrationManualPoseAxisOrder").SelectedItem = "XYZ";
                for (var i = 1; i < fields.Length; i++)
                    FindById<TextBox>(dialog, "CalibrationManualPose" + fields[i]).Text = readings[i];
                Assert.False(accept.IsEnabled);
                FindById<TextBox>(dialog, "CalibrationManualPoseX").Text = "120";
                Assert.True(accept.IsEnabled);
                FindById<TextBox>(dialog, "CalibrationManualPoseC").Text = "NaN";
                accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(dialog.IsVisible);
                FindById<TextBox>(dialog, "CalibrationManualPoseC").Text = "90";
                accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            await page.SaveTaskAsync(path);
            var saved = Assert.IsType<CalibrationManualPose>(Assert.Single(CalibrationTaskStore.Load(path).Samples).ManualPose);
            Assert.Equal(RobotPoseProvenance.Unknown, saved.Provenance);
            Assert.False(saved.SettledConfirmed);
            Assert.Equal(90, saved.CartesianInput!.C);
            Assert.Equal(0, saved.CartesianInput.A);
            Assert.Equal(0, saved.CartesianInput.B);
            var (x, y, z) = RigidCalibrationPose.Read(saved.BaseFromEndMetres).Map(1, 0, 0);
            Assert.Equal(.12, x, 9);
            Assert.Equal(.955, y, 9);
            Assert.Equal(0, z, 9);

            await page.OpenTaskAsync(path);
            void VerifySavedReadings(Window dialog)
            {
                for (var i = 0; i < fields.Length; i++)
                    Assert.Equal(readings[i], FindById<TextBox>(dialog, "CalibrationManualPose" + fields[i]).Text);
                Capture(dialog, "manual-pose.png");
                dialog.Close();
            }
            OpenManual(VerifySavedReadings);
            VerifyConfirmations(page);
            await page.ImportPoseDocumentAsync(Path.Combine(fixture, "poses.json"));
            OpenManual(VerifySavedReadings, fromPicker: true);
        }
        finally { await window.CloseWorkbenchAsync(); root.Delete(recursive: true); }
    });

    [Fact]
    public void TcpFeedbackAndFlangeOffsetUseSeparateRawPosesAcrossSwitchesAndReload() => Sta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-tcp-batch-");
        var fixture = Path.Combine(WorkspaceSettings.FindExamples(), "calibration-workbench", "checker-9x6");
        var images = new[] { "view-01.png", "view-02.png" };
        var photos = images.Select(name => Copy(Path.Combine(fixture, name), root.FullName)).ToArray();
        var window = Window();
        var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
        string PoseFile(bool flange, bool mixed = false)
        {
            var name = flange ? "flange" : "suction";
            var path = Path.Combine(root.FullName, name + (mixed ? "-mixed" : "") + ".json");
            double[][] raw = [[0,-1,0,100],[1,0,0,200],[0,0,1,300],[0,0,0,1]];
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                format_version = 1, matrix_direction = "base_T_end", translation_unit = "mm", base_frame = "base",
                end_kind = flange ? "flange" : "fixed_tcp", end_frame = name, pose_kind = "actual_feedback",
                matrix_layout = "row-major 4x4; translation in last column; last row [0,0,0,1]",
                tool_id = flange ? null : "7",
                samples = images.Select((image, i) => new { image, matrix = raw, tool_id = flange ? null : (mixed && i == 1 ? "8" : "7") })
            }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
            return path;
        }
        void Expected((double X, double Y, double Z) value, double x, double y, double z)
        {
            Assert.Equal(x, value.X, 9);
            Assert.Equal(y, value.Y, 9);
            Assert.Equal(z, value.Z, 9);
        }

        try
        {
            VerifyConfirmations(page);
            await page.LoadIntrinsicsAsync(Path.Combine(fixture, "intrinsics.json"));
            Assert.True(await page.AddSamplesAsync(photos));
            ConfirmGeometry(page);
            E<DataGrid>(page, "SampleList").SelectedIndex = 0;
            var kind = E<ComboBox>(page, "EndKind");
            var offset = E<CheckBox>(page, "UseTcpOffset");
            await page.ImportPoseDocumentAsync(PoseFile(flange: false));
            Assert.Equal(RobotEndKind.FixedTcp, kind.SelectedValue);
            Assert.Equal("suction", E<TextBox>(page, "EndFrame").Text);
            Assert.False(offset.IsVisible);
            Assert.False(E<Expander>(page, "PoseAdvanced").IsExpanded);
            Expected(Assert.IsType<RigidCalibrationPose>(page.PairedPose(images[0])).Map(0, 0, 0), .1, .2, .3);
            Assert.NotNull(page.PairedPose(images[1]));
            Capture(window, "pose-first-screen.png");
            await page.ImportPoseDocumentAsync(PoseFile(flange: false, mixed: true));
            Assert.Null(page.PairedPose(images[1]));
            E<DataGrid>(page, "SampleList").SelectedIndex = 1;
            Assert.True(E<StackPanel>(page, "SelectedPoseIssue").IsVisible);
            E<DataGrid>(page, "SampleList").SelectedIndex = 0;
            await page.ImportPoseDocumentAsync(PoseFile(flange: true));
            Assert.Equal(RobotEndKind.Flange, kind.SelectedValue);
            Assert.Equal("flange", E<TextBox>(page, "EndFrame").Text);
            Expected(Assert.IsType<RigidCalibrationPose>(page.PairedPose(images[0])).Map(0, 1, 0), -.9, .2, .3);
            offset.IsChecked = true;
            Assert.Null(page.PairedPose(images[0]));
            window.UpdateLayout();
            FindById<ComboBox>(window, "CalibrationTcpOffsetLengthUnit").SelectedValue = CalibrationLengthUnit.Millimetres;
            FindById<ComboBox>(window, "CalibrationTcpOffsetAngleUnit").SelectedValue = RobotPoseAngleUnit.Degrees;
            FindById<ComboBox>(window, "CalibrationTcpOffsetRotationMode").SelectedValue = RobotPoseRotationMode.FixedAxes;
            FindById<ComboBox>(window, "CalibrationTcpOffsetAxisOrder").SelectedItem = "XYZ";
            foreach (var (field, value) in new[] { ("X", "20"), ("Y", "0"), ("Z", "0"), ("A", "90"), ("B", "0"), ("C", "0") })
                FindById<TextBox>(window, "CalibrationTcpOffset" + field).Text = value;
            var converted = Assert.IsType<RigidCalibrationPose>(page.PairedPose(images[0]));
            Assert.Equal(RobotEndKind.FixedTcp, page.SnapshotDiagnostics().Convention!.EndKind);
            Expected(converted.Map(0, 0, 0), .1, .22, .3);
            Expected(converted.Map(0, 1, 0), .1, .22, 1.3);
            FindById<Expander>(window, "CalibrationTcpOffsetAdvanced").IsExpanded = false;
            Capture(window, "pose-tool-offset.png");

            kind.SelectedValue = RobotEndKind.FixedTcp;
            Assert.Null(page.PairedPose(images[0]));
            kind.SelectedValue = RobotEndKind.Flange;
            Expected(page.PairedPose(images[0])!.Map(0, 1, 0), .1, .22, 1.3);
            offset.IsChecked = false;
            Expected(page.PairedPose(images[0])!.Map(0, 1, 0), -.9, .2, .3);
            offset.IsChecked = true;
            E<ListBox>(page, "MountSelection").SelectedValue = CameraMount.EyeInHand;
            var path = Path.Combine(root.FullName, "task.json");
            await page.SaveTaskAsync(path);
            var document = CalibrationTaskStore.Load(path);
            Assert.Equal(CameraMount.EyeInHand, document.Mount);
            Assert.Equal(RobotEndKind.Flange, document.PoseFileConvention!.EndKind);
            Assert.True(document.ToolOffset!.Enabled);
            await page.OpenTaskAsync(path);
            Assert.Equal("tcp", page.SnapshotDiagnostics().Convention!.EndFrame);
            Expected(page.PairedPose(images[0])!.Map(0, 1, 0), .1, .22, 1.3);
            offset.IsChecked = false;
            Expected(page.PairedPose(images[0])!.Map(0, 1, 0), -.9, .2, .3);
        }
        finally { await window.CloseWorkbenchAsync(); root.Delete(recursive: true); }
    });

    [Fact]
    public void PosePickerDefaultsToMatchingPhotoAndRelocatesAllEightLiveSamples() => Sta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-live-calib-");
        var old = Directory.CreateDirectory(Path.Combine(root.FullName, "old")).FullName;
        var moved = Directory.CreateDirectory(Path.Combine(root.FullName, "moved")).FullName;
        var fixture = Path.Combine(WorkspaceSettings.FindExamples(), "calibration-workbench", "checker-9x6");
        var paths = Directory.GetFiles(fixture, "view-*.png").Order().Take(8).Select(path => Copy(path, old)).ToArray();
        foreach (var path in paths) Copy(path, moved);
        var window = Window();
        var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
        try
        {
            VerifyConfirmations(page);
            await page.LoadIntrinsicsAsync(Path.Combine(fixture, "intrinsics.json"));
            await page.ImportPoseDocumentAsync(Path.Combine(fixture, "poses.json"));
            Assert.True(await page.AddSamplesAsync(paths[..6]));
            ConfirmGeometry(page);
            var table = E<DataGrid>(page, "SampleList");
            table.SelectedIndex = 5;
            var bind = E<Button>(page, "BindPoseButton");
            Exception? dialogFailure = null;
            _ = page.Dispatcher.BeginInvoke(new Action(() =>
            {
                var dialog = window.OwnedWindows.Cast<Window>().Single(item => item.IsVisible);
                try
                {
                    var picker = FindById<ComboBox>(dialog, "CalibrationPosePicker");
                    Assert.Contains("view-06.png", picker.SelectedItem!.ToString());
                    picker.Focus();
                    picker.IsDropDownOpen = true;
                    dialog.UpdateLayout();
                    var popup = Assert.IsType<Popup>(picker.Template.FindName("PART_Popup", picker));
                    Assert.True(popup.IsOpen);
                    CaptureVisual(Assert.IsAssignableFrom<FrameworkElement>(popup.Child), "pose-dropdown.png");
                    picker.IsDropDownOpen = false;
                    FindById<Button>(dialog, "CalibrationConfirmPoseBinding").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception error) { dialogFailure = error; dialog.Close(); }
            }), DispatcherPriority.Background);
            bind.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (dialogFailure is not null) ExceptionDispatchInfo.Capture(dialogFailure).Throw();
            Assert.Contains("view-06.png", page.SnapshotDiagnostics().Samples[5].PoseSource);
            E<ComboBox>(page, "Group").SelectedValue = CalibrationGroup.Validation;
            E<Button>(page, "ExcludeButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await page.AddSamplesAsync(paths[6..]));
            await page.RelocateSamplesAsync(old, moved);
            var rows = page.SnapshotDiagnostics().Samples;
            Assert.Equal(8, rows.Length);
            Assert.All(rows, row => Assert.Equal(moved, Path.GetDirectoryName(row.ImagePath)));
            Assert.True(rows[5].Excluded);
            Assert.Equal(CalibrationGroup.Validation, rows[5].Group);
            Assert.Contains("view-06.png", rows[5].PoseSource);
        }
        finally
        {
            await window.CloseWorkbenchAsync();
            root.Delete(recursive: true);
        }
    });

    [Fact]
    public void PortableTaskRestoresAfterSourceDisappearsAndRejectsChangedPhotos() => Sta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-portable-task-");
        var window = Window();
        try
        {
            var source = root.CreateSubdirectory("旧资料").FullName;
            var original = Fixture("checker-11x8", "A");
            var image = Copy(Directory.GetFiles(original, "A-*.png").Order().First(), source);
            var camera = Copy(Path.Combine(original, "intrinsics.json"), source);
            var poses = Copy(Path.Combine(original, "poses.json"), source);
            var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
            VerifyConfirmations(page);
            SetBoard(page, CalibrationBoardKind.Chessboard, 11, 8, 10);
            await page.LoadIntrinsicsAsync(camera);
            await page.ImportPoseDocumentAsync(poses);
            Assert.True(await page.AddSamplesAsync([image]));
            Assert.True(E<Button>(page, "PortableTaskButton").IsEnabled);
            var folder = Path.Combine(root.FullName, "export");
            await page.SaveTaskAsync(folder, portable: true);
            await window.CloseWorkbenchAsync();
            var moved = Path.Combine(root.FullName, "另一台电脑");
            Directory.Move(folder, moved);
            Directory.Move(source, source + "-offline");
            var path = Path.Combine(moved, "task.json");
            var task = CalibrationTaskStore.Load(path);
            var photo = Assert.Single(task.Samples).Image;
            Assert.Equal(Path.GetFileName(image), Path.GetFileName(photo.Path));
            foreach (var reference in new[] { photo, task.Intrinsics!, task.Poses! })
            {
                Assert.StartsWith(moved + Path.DirectorySeparatorChar, reference.Path);
                Assert.Equal(CalibrationReferenceState.Matched, reference.Check());
            }
            window = Window();
            var restored = window.SelectTask(CalibrationTaskMode.EyeToHand);
            await restored.OpenTaskAsync(path);
            Assert.Equal(photo.Path, Assert.Single(restored.SnapshotDiagnostics().Samples).ImagePath);
            await window.CloseWorkbenchAsync();
            Assert.Throws<IOException>(() => CalibrationTaskStore.SavePortable(moved, task));
            var cameraValue = CameraCalibrationStore.Load(task.Intrinsics!.Path);
            CalibrationTaskStore.SavePortable(folder, task with { Intrinsics = null }, cameraValue);
            Assert.Equal(cameraValue.GeometryId, CameraCalibrationStore.Load(
                CalibrationTaskStore.Load(Path.Combine(folder, "task.json")).Intrinsics!.Path).GeometryId);
            File.AppendAllText(photo.Path, "changed");
            var failed = Path.Combine(root.FullName, "failed");
            Assert.Throws<InvalidDataException>(() => CalibrationTaskStore.SavePortable(failed, task));
            Assert.False(Directory.Exists(failed));
            Assert.Empty(root.GetDirectories(".calibration-*"));
        }
        finally
        {
            await window.CloseWorkbenchAsync();
            root.Delete(recursive: true);
        }
    });

    [Fact]
    public void SavesTwentyReviewedPhotosThenAppendsRelocatesAndRecoversPartialTask() => Sta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-066-task-").FullName;
        var source = Path.Combine(root, "photos");
        Directory.CreateDirectory(source);
        var a = Fixture("checker-11x8", "A");
        var photos = Directory.GetFiles(a, "A-*.png").Order().Select(path => Copy(path, source)).ToArray();
        var calibration = Copy(Path.Combine(a, "intrinsics.json"), source);
        var poses = Copy(Path.Combine(a, "poses.json"), source);
        var path = Path.Combine(root, "operator.task.json");
        var window = Window();
        try
        {
            var task = window.SelectTask(CalibrationTaskMode.EyeToHand);
            VerifyConfirmations(task);
            SetBoard(task, CalibrationBoardKind.Chessboard, 11, 8, 10);
            await task.LoadIntrinsicsAsync(calibration);
            await task.ImportPoseDocumentAsync(poses);
            Assert.True(await task.AddSamplesAsync(photos));
            ConfirmGeometry(task);
            Invoke(E<Button>(task, "DetectButton"));
            await Until(() => Txt(task, "CoverageText").Contains("20/20"));
            var list = E<DataGrid>(task, "SampleList");
            for (var n = 0; n < 20; n++)
            {
                list.SelectedIndex = n;
                if (n % 4 == 0) E<ComboBox>(task, "Orientation").SelectedValue = BoardOrientation.HalfTurn;
                E<ComboBox>(task, "Group").SelectedValue = n >= 16 ? CalibrationGroup.Validation : CalibrationGroup.Fit;
            }
            list.SelectedIndex = 3;
            Invoke(E<Button>(task, "ExcludeButton"));
            await Until(() => task.SnapshotDiagnostics().Samples[3].Excluded);
            await task.SaveTaskAsync(path);
            var twenty = CalibrationTaskStore.Load(path);
            Assert.Equal(20, twenty.Samples.Length);
            Assert.All(twenty.Samples, s => Assert.True(s.OrientationConfirmed));
            Assert.Equal(4, twenty.Samples.Count(s => s.Group == CalibrationGroup.Validation));
            Assert.True(twenty.Samples[3].Excluded);
            twenty.Samples[3] = twenty.Samples[3] with { Excluded = null, Exclusion = "legacy edge review" };
            CalibrationTaskStore.Save(path, twenty);
            await task.OpenTaskAsync(path);
            Assert.True(task.SnapshotDiagnostics().Samples[3].Excluded);
            Assert.Equal("legacy edge review", task.SnapshotDiagnostics().Samples[3].Exclusion);
            var add = Directory.GetFiles(Fixture("checker-11x8", "C"), "C-*.png").Order().Take(3).Select(file => Copy(file, source)).ToArray();
            Assert.True(await task.AddSamplesAsync(add));
            Assert.False(await task.AddSamplesAsync([photos[0]]));
            var conflicting = Directory.CreateDirectory(Path.Combine(root, "conflicting")).FullName;
            var other = Path.Combine(conflicting, "A-01.png");
            File.Copy(Directory.GetFiles(Fixture("checker-9x6", "C"), "C-*.png")[0], other);
            Assert.True(await task.AddSamplesAsync([other]));
            Assert.Equal(2, task.SnapshotDiagnostics().Samples.Count(row => row.Photo == "A-01.png"));
            Assert.True(await task.ApplySampleSelectionAsync(photos.Concat(add)));
            Assert.True(File.Exists(other));
            await task.SaveTaskAsync(path);
            var appended = CalibrationTaskStore.Load(path);
            Assert.Equal(23, appended.Samples.Length);
            foreach (var (first, next) in twenty.Samples.Zip(appended.Samples))
            {
                Assert.Equal(first.Group, next.Group); Assert.Equal(first.Orientation, next.Orientation);
                Assert.Equal(first.OrientationConfirmed, next.OrientationConfirmed); Assert.Equal(first.Exclusion, next.Exclusion);
            }
            await window.CloseWorkbenchAsync();
            window = Window();
            task = window.SelectTask(CalibrationTaskMode.EyeToHand);
            await task.OpenTaskAsync(path);
            Assert.Equal(23, E<DataGrid>(task, "SampleList").Items.Count);
            await window.CloseWorkbenchAsync();
            var moved = Path.Combine(root, "moved");
            Directory.Move(source, moved);
            window = Window();
            task = window.SelectTask(CalibrationTaskMode.EyeToHand);
            await task.OpenTaskAsync(path);
            await task.RelocateSamplesAsync(source, moved);
            await task.SaveTaskAsync(path);
            Assert.All(CalibrationTaskStore.Load(path).Samples, s =>
                Assert.Equal(CalibrationReferenceState.Matched, s.Image.Check()));
            await window.CloseWorkbenchAsync();
            var movedFile = Path.Combine(moved, "A-01.png");
            File.WriteAllBytes(movedFile, [1, 4, 7]);
            File.Delete(Path.Combine(moved, "A-02.png"));
            window = Window();
            task = window.SelectTask(CalibrationTaskMode.EyeToHand);
            await task.OpenTaskAsync(path);
            var report = task.SnapshotDiagnostics();
            Assert.Contains(report.Issues, i => i.Photo == "A-01.png" && i.Actual == "Changed");
            Assert.Contains(report.Issues, i => i.Photo == "A-02.png" && i.Actual == "Missing");
            Assert.DoesNotContain(report.Issues, i => i.Photo == "A-03.png" && i.Code == "image_reference");
            Assert.False(E<Button>(task, "ExportButton").IsEnabled);
        }
        finally
        {
            await window.CloseWorkbenchAsync();
            Directory.Delete(root, recursive:true);
        }
    });

    [Fact]
    public void DiagnosticsBeforeSolveAndFailureNavigationAcrossLanguages() => Sta(async () =>
    {
        var root = Directory.CreateTempSubdirectory("vf-066-diagnostics-").FullName;
        var folder = Fixture("checker-11x8", "B");
        var sourceImages = Directory.GetFiles(folder, "B-*.png").Order().ToArray();
        var miss = Path.Combine(root, "unpaired.json");
        var degenerate = Path.Combine(root, "degenerate.json");
        using (var raw = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "poses.json"))))
        {
            var rows = raw.RootElement.GetProperty("samples").EnumerateArray().Select(r => r.Clone()).ToArray();
            File.WriteAllText(miss, JsonSerializer.Serialize(new { samples = rows.Skip(1).ToArray() }));
            File.WriteAllText(degenerate, JsonSerializer.Serialize(new { samples = rows.Select((row, i) => new
            {
                image = row.GetProperty("image").GetString(),
                matrix = new[] { new[] {1d,0,0,i*.01}, new[] {0d,1,0,0}, new[] {0d,0,1,.5}, new[] {0d,0,0,1} }
            }).ToArray() }));
        }
        var window = Window();
        try
        {
            var page = window.SelectTask(CalibrationTaskMode.EyeToHand);
            VerifyConfirmations(page);
            SetBoard(page, CalibrationBoardKind.Chessboard, 11, 8, 10);
            await page.LoadIntrinsicsAsync(Path.Combine(folder,"intrinsics.json"));
            await page.ImportPoseDocumentAsync(miss);
            Assert.True(await page.AddSamplesAsync(sourceImages));
            await Report(page, root, "missing-pose", "unpaired");
            Assert.All(page.SnapshotDiagnostics().Samples, sample => Assert.Null(sample.ReprojectionPx));
            await page.ImportPoseDocumentAsync(degenerate);
            await Report(page, root, "degenerate-motion", "pose_degenerate");
            var damaged = Path.Combine(root, "blank.png");
            using (var builder = new VisionPlatform.Contracts.Images.ImageFrameBuilder(960,720,VisionPlatform.Contracts.Images.PixelFormat.Mono8))
            using (var image = builder.Build()) ImageFile.Save(image, damaged);
            Assert.True(await page.AddSamplesAsync([damaged]));
            Invoke(E<Button>(page, "DetectButton"));
            await Until(() => page.SnapshotDiagnostics().Issues.Any(i => i.Code == "detection_failed"));
            await Report(page, root, "pattern-not-found", "detection_failed");
            var steps = E<TabControl>(page, "Steps");
            steps.SelectedItem = E<TabItem>(page, "PairTab");
            var list = E<DataGrid>(page, "SampleList");
            list.SelectedIndex = list.Items.Count - 1;
            await Until(() => Txt(page, "ReviewDetails").Contains("blank.png"));
            Assert.Same(E<TabItem>(page, "PairTab"), steps.SelectedItem);
            Capture(window, "failure-zh.png");
            window.Width = 820; window.Height = 600;
            UiText.Current.SetLanguage("en-US");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.Equal(1, Grid.GetRow(steps));
            Assert.True(steps.IsVisible);
            Assert.Null(page.FindName("DiagnosticsButton"));
            Assert.Null(page.FindName("IssuesButton"));
            Assert.Contains("blank.png", Txt(page, "ReviewDetails"));
            Capture(window, "failure-compact-en.png");
            var scroll = E<ScrollViewer>(page, "PageScroll");
            Assert.True(scroll.ScrollableHeight > 0);
            scroll.ScrollToVerticalOffset(140);
            window.UpdateLayout();
            Capture(window, "compact-parameters.png");
            CaptureVisual(window, "compact-150-percent-render.png", 144);
            if (Evidence() is { } evidence)
                File.WriteAllText(Path.Combine(evidence, "desktop-dpi.txt"), VisualTreeHelper.GetDpi(window).PixelsPerInchX.ToString());
            Invoke(E<Button>(page, "ExcludeButton"));
            await Until(() => page.SnapshotDiagnostics().Samples.Any(s => s.Photo == "blank.png" && s.Excluded));
            await Report(page, root, "resolved-input", "pose_degenerate");
            ConfirmGeometry(page);
            E<ComboBox>(page, "SampleFilter").SelectedValue = 0;
            Assert.Equal("Automatic split · 9 fit · 3 validation", Txt(page, "GroupingSummary"));
            Invoke(E<Button>(page, "SolveButton"));
            await Until(() => page.SnapshotDiagnostics().State == CalibrationReviewState.SolveFailed);
            await Report(page, root, "solve-failed", "solve_failed");
        }
        finally
        {
            await window.CloseWorkbenchAsync();
            UiText.Current.SetLanguage("zh-CN");
            Directory.Delete(root, recursive:true);
        }
    });

    [Fact]
    public void CameraCaptureFeedsCalibrationAndExportsAResourceTheEditorCanExecute() => Sta(async () =>
    {
        var tmp = Directory.CreateTempSubdirectory("vf-066-camera-cal-");
        using var session = new EditorSession();
        var main = new MainWindow(session, tmp.FullName) { Width = 1370, Height = 830 };
        try
        {
            main.Show();
            await main.WorkspaceReady;
            main.Navigate(WorkspacePage.Devices);
            var b = Fixture("checker-11x8", "B");
            main.Devices.FolderPath = b;
            await main.Devices.OpenAsync();
            main.DevicePage.ChooseTask = () => CalibrationTaskMode.EyeToHand;
            var orderedNames = Directory.GetFiles(b, "B-*.png").Order().Select(Path.GetFileName).ToArray();
            for (var i = 0; i < 12; i++)
            {
                await main.Devices.CaptureAsync();
                await main.DevicePage.PreviewViewport.WaitForDisplayAsync();
                var id = main.DevicePage.PreviewViewport.PresentedFrameId;
                Assert.NotNull(id);
                await main.DevicePage.ExportAsync(toCalibration:true);
                var active = Assert.IsType<CameraCalibrationWindow>(main.ActiveCalibration);
                var diagnostic = active.EyeToHand.SnapshotDiagnostics();
                var capture = Assert.IsType<CalibrationCaptureSource>(diagnostic.Samples[^1].Capture);
                Assert.Equal(id, capture.Frame.FrameId);
                Assert.Equal(orderedNames[i], capture.Frame.SourceName);
                Assert.Equal(i+1, capture.Frame.Sequence);
            }
            var workbench = main.ActiveCalibration!;
            var page = workbench.EyeToHand;
            VerifyConfirmations(page);
            SetBoard(page, CalibrationBoardKind.Chessboard, 11, 8, 10);
            await page.LoadIntrinsicsAsync(Path.Combine(b, "intrinsics.json"));
            await page.ImportPoseDocumentAsync(Path.Combine(b, "poses.json"));
            var rows = page.SnapshotDiagnostics().Samples;
            foreach (var row in rows)
                page.BindImportedPose(row.Photo, row.Capture!.Frame.SourceName, settled:true);
            ConfirmGeometry(page);
            Invoke(E<Button>(page,"DetectButton"));
            await Until(() => Txt(page,"CoverageText").Contains("12/12"));
            using var review = JsonDocument.Parse(File.ReadAllText(Path.Combine(b,"review.json")));
            var truth = review.RootElement.GetProperty("samples").EnumerateArray().ToDictionary(r => r.GetProperty("image").GetString()!);
            var list = E<DataGrid>(page,"SampleList");
            var viewport = E<ImageViewportControl>(page,"Viewport");
            E<CheckBox>(page,"ShowIds").IsChecked = true;
            for (var i = 0; i < rows.Length; i++)
            {
                list.SelectedIndex = i;
                await Until(() => Txt(page,"PhotoDetails").Contains(rows[i].Photo) && viewport.RecognitionOverlays?.Any(o => o.Kind == RecognitionOverlayKind.Points) == true);
                await viewport.WaitForDisplayAsync();
                var entry = truth[rows[i].Capture!.Frame.SourceName];
                var origin = entry.GetProperty("origin");
                var points = viewport.RecognitionOverlays!.First(o => o.Kind == RecognitionOverlayKind.Points).Points;
                if (Distance(points[^1], origin) < Distance(points[0], origin))
                    E<ComboBox>(page,"Orientation").SelectedValue = BoardOrientation.HalfTurn;
                E<ComboBox>(page,"Group").SelectedValue = Enum.Parse<CalibrationGroup>(entry.GetProperty("group").GetString()!);
            }
            Assert.True(E<Button>(page,"SolveButton").IsEnabled);
            Invoke(E<Button>(page,"SolveButton"));
            await Until(() => E<Button>(page,"ExportButton").IsEnabled ||
                page.SnapshotDiagnostics().State is CalibrationReviewState.SolveFailed or CalibrationReviewState.VerificationFailed);
            Assert.True(E<Button>(page,"ExportButton").IsEnabled, Txt(page,"StatusText"));
            var resource = Path.Combine(tmp.FullName,"capture-calibration.json");
            page.SelectOutputPath = _ => resource;
            Invoke(E<Button>(page,"ExportButton"));
            await Until(() => File.Exists(resource) && E<Button>(page,"ExportButton").IsEnabled);
            Assert.Equal(4, EyeToHandCalibration.Load(resource).Evidence!.Validation.Count);
            if (Evidence() is { } directory)
                File.Copy(resource, Path.Combine(directory, Path.GetFileName(resource)), overwrite: true);
            E<TextBox>(page,"MaxMm").Text = "0.0001";
            Assert.False(E<Button>(page,"ExportButton").IsEnabled);
            Invoke(E<Button>(page,"SolveButton"));
            await Until(() => page.SnapshotDiagnostics().State == CalibrationReviewState.VerificationFailed);
            await Report(page, tmp.FullName, "above-limit", "over_limit");
            Assert.False(E<Button>(page,"ExportButton").IsEnabled);
            Capture(workbench,"capture-calibration.png");
            var changed = Path.Combine(tmp.FullName,"changed-intrinsics.json");
            var k = CameraCalibrationStore.Load(Path.Combine(b,"intrinsics.json"));
            CameraCalibrationStore.Save(changed, new(1,k.Model,k.Width,k.Height,k.Fx+1,k.Fy,k.Cx,k.Cy,k.Distortion,k.Conditions));
            await page.LoadIntrinsicsAsync(changed);
            Assert.False(E<Button>(page,"ExportButton").IsEnabled);
            Assert.False(E<Button>(page,"SolveButton").IsEnabled);
        }
        finally
        {
            await main.CloseEditorAsync(true);
            tmp.Delete(recursive:true);
        }
    });

    private static double Distance(VisionPlatform.Contracts.Geometry.Point2D p, JsonElement origin) =>
        Math.Pow(p.X-origin[0].GetDouble(),2)+Math.Pow(p.Y-origin[1].GetDouble(),2);

    private static async Task Report(CalibrationTaskPage page, string temporary, string name, string expected)
    {
        var path = Path.Combine(temporary, name + ".json");
        await page.ExportDiagnosticsAsync(path);
        Assert.Contains(expected, File.ReadAllText(path));
        if (Evidence() is { } directory) File.Copy(path,Path.Combine(directory,Path.GetFileName(path)),overwrite:true);
    }

    private static void ConfirmGeometry(CalibrationTaskPage page)
    {
        E<TextBox>(page,"GeometryNotes").Text = "Verified synthetic source conditions";
        E<CheckBox>(page,"GeometryConfirmed").IsChecked = true;
    }
    private static void VerifyConfirmations(CalibrationTaskPage page)
    {
        page.Confirm = (_, _) => MessageBoxResult.Yes;
        page.ConfirmPoseImport = _ => MessageBoxResult.Yes;
    }
    private static void SetBoard(CalibrationTaskPage page, CalibrationBoardKind kind,int cols,int rows,int pitch)
    {
        E<ComboBox>(page,"BoardKind").SelectedValue = kind;
        E<TextBox>(page,"BoardColumns").Text = cols.ToString();
        E<TextBox>(page,"BoardRows").Text = rows.ToString();
        E<TextBox>(page,"MeasuredPitch").Text = pitch.ToString();
    }
    private static CameraCalibrationWindow Window()
    {
        var window = new CameraCalibrationWindow {Width=1290,Height=800,ShowInTaskbar=false};
        window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml")});
        window.Show(); return window;
    }
    private static void Invoke(Button button)
    {
        Assert.True(button.IsEnabled, button.Name);
        var peer = new ButtonAutomationPeer(button);
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private static T E<T>(CalibrationTaskPage page,string name) => Assert.IsType<T>(page.FindName(name));
    private static string Txt(CalibrationTaskPage page,string name) => E<TextBlock>(page,name).Text;
    private static string Copy(string file,string folder)
    {
        var dest=Path.Combine(folder,Path.GetFileName(file)); File.Copy(file,dest); return dest;
    }
    private static string Fixture(string board,string batch) => Path.Combine(WorkspaceSettings.FindExamples(),"calibration-workbench","validation-066",board,batch);
    private static string? Evidence()=>Environment.GetEnvironmentVariable("VISIONFORGE_066_EVIDENCE");
    private static void Capture(Window window,string name)
    {
        window.UpdateLayout();
        CaptureVisual(window, name);
    }
    private static void CaptureVisual(FrameworkElement visual, string name, double? rasterDpi = null)
    {
        if (Evidence() is not { } directory) return;
        var dpi = VisualTreeHelper.GetDpi(visual);
        var x = rasterDpi ?? dpi.PixelsPerInchX;
        var y = rasterDpi ?? dpi.PixelsPerInchY;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth * x / 96),
            (int)Math.Ceiling(visual.ActualHeight * y / 96), x, y, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file=File.Create(Path.Combine(directory,name));encoder.Save(file);
    }
    private static IEnumerable<DependencyObject> VisualChildren(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var visual in VisualChildren(VisualTreeHelper.GetChild(root, i))) yield return visual;
    }
    private static T FindById<T>(DependencyObject root, string id) where T : FrameworkElement =>
        VisualChildren(root).OfType<T>().First(item => item.IsVisible && AutomationProperties.GetAutomationId(item) == id);
    private static async Task Until(Func<bool> expected)
    {
        var budget=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while(!expected()) await Task.Delay(25,budget.Token);
    }
    private static void Sta(Func<Task> run)
    {
        Exception? error=null;
        var thread=new Thread(() =>
        {
            var dispatcher=Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await run(); } catch(Exception ex) { error=ex; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)));
        if(error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}

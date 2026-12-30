using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Calibration;
using VisionPlatform.Editor.Wpf.Localization;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Calibration workspace")]
public sealed class CalibrationRelocationTests
{
    [Fact]
    public void RepairsSeparateMissingFoldersAndDropsOnlyResolvedIssues() => WithPage(async (page, root, task) =>
    {
        var oldPhotos = Path.Combine(root, "原始照片");
        var oldJson = Path.Combine(root, "原始参数");
        var photo = task.Samples.Single().Image;
        var file = Path.Combine(root, "task.json");
        CalibrationTaskStore.Save(file, task with
        {
            Samples = [task.Samples[0] with { Image = At(photo, oldPhotos) }],
            Intrinsics = At(task.Intrinsics!, oldJson), Poses = At(task.Poses!, oldJson)
        });
        await page.OpenTaskAsync(file);
        Assert.Equal([oldPhotos, oldJson], page.ProblemFolders());
        Assert.Contains("照片已核对 0/1", Text(page, "StatusText"));
        Assert.Contains("重新定位目录", Text(page, "DatasetWarnings"));
        var missing = page.SnapshotDiagnostics().Issues;
        Assert.Contains(missing, i => i.Code == "image_reference" && i.Actual == "Missing");
        Assert.Contains(missing, i => i.Code == "intrinsics_reference" && i.Actual!.Contains(oldJson));
        Assert.Contains(missing, i => i.Code == "pose_reference" && i.Actual == "Missing");

        await page.DetectAsync();
        Assert.Contains(page.SnapshotDiagnostics().Issues, i => i.Code == "detection_failed");
        var photos = CopyTo(root, "照片", photo);
        await page.RelocateSamplesAsync(oldPhotos, photos, repairOnly: true);
        Assert.DoesNotContain(page.SnapshotDiagnostics().Issues, i => i.Code is "image_reference" or "detection_failed");
        Assert.Equal(oldJson, Assert.Single(page.ProblemFolders()));
        Assert.Contains("内参 文件缺失", Text(page, "StatusText"));

        var partial = CopyTo(root, "部分恢复", task.Intrinsics!);
        var changed = At(task.Poses!, partial).Path;
        File.WriteAllText(changed, "{}");
        await page.RelocateSamplesAsync(oldJson, partial, repairOnly: true);
        var report = page.SnapshotDiagnostics();
        Assert.Equal(task.IntrinsicsFingerprint, report.IntrinsicsFingerprint);
        Assert.DoesNotContain(report.Issues, i => i.Code == "intrinsics_reference");
        var issue = Assert.Single(report.Issues, i => i.Code == "pose_reference");
        Assert.Equal("Changed", issue.Actual);
        Assert.Equal(changed, issue.PoseRecord);
        Assert.Contains("位姿文件 内容已变", Text(page, "StatusText"));
        Assert.False(Assert.IsType<CheckBox>(page.FindName("GeometryConfirmed")).IsChecked);

        UiText.Current.SetLanguage("en-US");
        Assert.Contains("Pose file Changed", Text(page, "StatusText"));
        Assert.Contains("Relocate folder", Text(page, "DatasetWarnings"));
        await page.ImportPoseDocumentAsync(changed);
        Assert.Contains(page.SnapshotDiagnostics().Issues, i => i.Code == "pose_import" && i.PoseRecord == changed);
        var poses = CopyTo(root, "位姿", task.Poses!);
        await page.RelocateSamplesAsync(partial, poses, repairOnly: true);
        report = page.SnapshotDiagnostics();
        Assert.Empty(page.ProblemFolders());
        Assert.DoesNotContain(report.Issues, i => i.Code is "image_reference" or "intrinsics_reference" or "pose_reference" or "pose_import" or "unpaired");
        Assert.Equal(CalibrationReviewState.NotSolved, report.State);
        Assert.Contains("Photos verified 1/1 · Intrinsics Verified · Pose file Verified", Text(page, "StatusText"));
        Assert.DoesNotContain("Relocate folder", Text(page, "DatasetWarnings"));
        Assert.False(Assert.IsType<Button>(page.FindName("ExportButton")).IsEnabled);

        var saved = Path.Combine(root, "relocated.json");
        await page.SaveTaskAsync(saved);
        var restored = CalibrationTaskStore.Load(saved);
        Assert.Equal(At(task.Intrinsics!, partial), restored.Intrinsics);
        Assert.Equal(At(task.Poses!, poses), restored.Poses);
        Assert.Equal(At(photo, photos), restored.Samples.Single().Image);
    });

    [Fact]
    public void MatchingHashesStillRequireMatchingGeometryAndReadablePoseData() => WithPage(async (page, root, task) =>
    {
        var invalid = Path.Combine(root, "broken.json");
        File.WriteAllText(invalid, "{bad");
        var file = Path.Combine(root, "task.json");
        CalibrationTaskStore.Save(file, task with
        {
            IntrinsicsFingerprint = "other-camera",
            Poses = CalibrationReference.Read(invalid)
        });
        await page.OpenTaskAsync(file);
        await page.RelocateSamplesAsync(root, root);
        var report = page.SnapshotDiagnostics();
        Assert.Null(report.IntrinsicsFingerprint);
        Assert.Single(report.Issues, i => i.Code == "intrinsics_reference" && i.Actual!.Contains("Changed"));
        Assert.Single(report.Issues, i => i.Code == "pose_reference" && i.PoseRecord == invalid);
        Assert.Contains("位姿文件 无效", Text(page, "StatusText"));
        Assert.Empty(page.ProblemFolders());
        Assert.Contains(UiText.Current["CalActionIntrinsics"], Text(page, "DatasetWarnings"));
        Assert.False(Assert.IsType<CheckBox>(page.FindName("GeometryConfirmed")).IsChecked);
        Assert.False(Assert.IsType<Button>(page.FindName("SolveButton")).IsEnabled);
    });

    [Fact]
    public void LiveMemoryIntrinsicsSurviveMovesButFilelessDraftsNeedReattachment() => WithPage(async (page, root, task) =>
    {
        var camera = CameraCalibrationStore.Load(task.Intrinsics!.Path);
        var photo = task.Samples[0].Image;
        page.UseIntrinsicResult(camera);
        Assert.True(await page.AddSamplesAsync([photo.Path]));
        var moved = CopyTo(root, "移动后的照片", photo);
        await page.RelocateSamplesAsync(Path.GetDirectoryName(photo.Path)!, moved);
        Assert.Contains("内参 本次结果", Text(page, "StatusText"));
        Assert.Contains("位姿文件 未引用", Text(page, "StatusText"));
        Assert.Equal(camera.GeometryId, page.SnapshotDiagnostics().IntrinsicsFingerprint);

        var draft = Path.Combine(root, "draft.json");
        await page.SaveTaskAsync(draft);
        await page.OpenTaskAsync(draft);
        Assert.Null(page.SnapshotDiagnostics().IntrinsicsFingerprint);
        Assert.Single(page.SnapshotDiagnostics().Issues, i => i.Code == "intrinsics_reference");
        Assert.Empty(page.ProblemFolders());
        await page.LoadIntrinsicsAsync(task.Intrinsics.Path);
        Assert.Equal(camera.GeometryId, page.SnapshotDiagnostics().IntrinsicsFingerprint);
        Assert.DoesNotContain(page.SnapshotDiagnostics().Issues, i => i.Code == "intrinsics_reference");
    });

    private static string Text(CalibrationTaskPage page, string name) => Assert.IsType<TextBlock>(page.FindName(name)).Text;
    private static CalibrationReference At(CalibrationReference file, string folder) =>
        file with { Path = Path.Combine(folder, Path.GetFileName(file.Path)) };

    private static string CopyTo(string root, string name, CalibrationReference file)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        File.Copy(file.Path, At(file, folder).Path);
        return folder;
    }

    private static CalibrationTaskDocument SyntheticTask()
    {
        var source = Path.Combine(WorkspaceSettings.FindExamples(), "calibration-workbench", "checker-9x6");
        var camera = CalibrationReference.Read(Path.Combine(source, "intrinsics.json"));
        var model = CameraCalibrationStore.Load(camera.Path);
        var image = CalibrationReference.Read(Path.Combine(source, "view-01.png"));
        return new(1, CalibrationTaskMode.EyeToHand, new() { SquareSize = 14 }, 14, 14, model.Conditions,
            [new(image, CalibrationGroup.Fit, BoardOrientation.Detected, false, "")], camera, model.GeometryId,
            CalibrationReference.Read(Path.Combine(source, "poses.json")),
            new(RobotMatrixDirection.BaseFromEnd, CalibrationLengthUnit.Metres, "base", RobotEndKind.Flange, "flange"),
            "synthetic", new(), "", true);
    }

    private static void WithPage(Func<CalibrationTaskPage, string, CalibrationTaskDocument, Task> test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                var previous = UiText.Current.Language;
                try
                {
                    UiText.Current.SetLanguage("zh-CN");
                    var root = Directory.CreateTempSubdirectory("vf-relocate-");
                    var page = new CalibrationTaskPage(true);
                    try { await test(page, root.FullName, SyntheticTask()); }
                    finally { await page.CloseAsync(); root.Delete(recursive: true); }
                }
                catch (Exception ex) { error = ex; }
                finally
                {
                    UiText.Current.SetLanguage(previous);
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)));
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}

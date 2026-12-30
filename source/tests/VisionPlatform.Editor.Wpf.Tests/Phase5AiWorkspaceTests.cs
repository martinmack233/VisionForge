using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.AI;
using VisionPlatform.AI.Inspection;
using VisionPlatform.AI.Deployment;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Imaging;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.AI;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class Phase5AiWorkspaceTests
{
    [Fact]
    public void AllSevenPagesRenderWithoutStartingPythonOrMutatingInspection() => Sta(async () =>
    {
        using var session = new EditorSession(); var client = new IdleClient();
        var page = new AiWorkspacePage(session, client, new());
        var window = Window(page);
        try
        {
            window.Show(); await page.InitializeAsync();
            var tabs = Assert.IsType<TabControl>(page.FindName("AiTabs")); Assert.Equal(7, tabs.Items.Count);
            foreach (var tab in tabs.Items.Cast<TabItem>()) { tabs.SelectedItem = tab; window.UpdateLayout(); await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); }
            Assert.False(client.IsRunning); Assert.Equal(0, client.Calls); Assert.Empty(session.Nodes); Assert.False(session.HasChanges);
            Assert.True(await page.PrepareCloseAsync(_ => Task.FromResult(AiCloseChoice.Cancel)));
        }
        finally { await page.DisposeAsync(); window.Close(); await session.CloseAsync(); }
    });

    [Fact]
    public void DisconnectedWorkspaceRendersBothLanguagesAtScaledDesktopSizes() => Sta(async () =>
    {
        using var session=new EditorSession(); var client=new IdleClient();
        var page=new AiWorkspacePage(session,client,new()); var window=Window(page);
        var text=VisionPlatform.Editor.Wpf.Localization.UiText.Current; var language=text.Language;
        try
        {
            window.Show(); await page.InitializeAsync();
            var tabs=Assert.IsType<TabControl>(page.FindName("AiTabs"));
            var models=Assert.IsType<Grid>(((TabItem)tabs.Items[5]).Content);
            var nested=Assert.Single(models.Children.OfType<TabControl>());
            foreach(var locale in new[]{"en-US","zh-CN"})
            {
                text.SetLanguage(locale);
                foreach(var (width,height,scale) in new[]{(1366,768,1d),(1920,1080,1.25),(1920,1080,1.5)})
                {
                    window.Width=width/scale; window.Height=height/scale;
                    foreach(int index in new[]{3,5,6})
                    {
                        tabs.SelectedIndex=index; nested.SelectedIndex=1;
                        await Dispatcher.CurrentDispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                        Assert.Equal(locale=="en-US"?"Compare versions":"新旧对比",((TabItem)nested.Items[1]).Header);
                        Assert.True(tabs.ActualWidth>0 && tabs.ActualHeight>0);
                        var target=new RenderTargetBitmap(width,height,96*scale,96*scale,PixelFormats.Pbgra32);
                        target.Render(page);
                        if(index==5 && Environment.GetEnvironmentVariable("VF_DEMO_OUTPUT") is { } folder)
                        {
                            Directory.CreateDirectory(folder);
                            var png=new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(target));
                            using var stream=File.Open(Path.Combine(folder,$"compare-{locale}-{scale:0.00}.png"),FileMode.CreateNew);
                            png.Save(stream);
                        }
                    }
                }
            }
            Assert.Equal(0,client.Calls); Assert.Empty(session.Nodes);
        }
        finally { text.SetLanguage(language); await page.DisposeAsync(); window.Close(); await session.CloseAsync(); }
    });

    [Fact]
    public void RealPythonServiceImportsAnnotatesUndoReloadAndReleasesSeventyNativeTiles() => Sta(async () =>
    {
        using var fixture = new Fixture(); using var session = new EditorSession(); await using var client = new AiWorkspaceClient();
        var page = new AiWorkspacePage(session, client, fixture.Settings); var vm = page.ViewModel; var window = Window(page);
        try
        {
            window.Show(); await page.InitializeAsync(); await vm.ConnectAsync(); Assert.True(vm.IsConnected);
            vm.NewProjectName = "WPF独立服务验收"; await vm.CreateProjectAsync(); await Until(() => vm.Classes.Count > 0 && vm.HasProject);
            await vm.ImportAsync([fixture.ImagePath], false); await UntilAsync(async () => { await vm.PollAsync(); return vm.Images.Count == 1 && vm.Tasks.All(t => !t.Active); });
            vm.SelectedImage = vm.Images[0]; await Until(() => vm.ImageWidth == 64 && vm.PreviewPath.Length > 0);
            Assert.Equal("", vm.Error); Assert.False(vm.SelectedImage.Reviewed);
            var box = new AiBox { ClassId = vm.Classes[0].Id, X = 8, Y = 6, Width = 16, Height = 12 };
            vm.BeginAnnotationEdit(); vm.Boxes.Add(box); vm.AnnotationEdited(); await vm.FlushAnnotationsAsync();
            var saved = await client.CallAsync("annotations.get", new { project_id = vm.SelectedProject!.Id, image_id = vm.SelectedImage.Id });
            Assert.Single(saved.GetProperty("boxes").EnumerateArray()); Assert.True(saved.GetProperty("reviewed").GetBoolean());
            await Assert.ThrowsAsync<InvalidOperationException>(vm.MarkCurrentNormalAsync);
            vm.UndoAnnotation(); await vm.FlushAnnotationsAsync();
            var undone = await client.CallAsync("annotations.get", new { project_id = vm.SelectedProject.Id, image_id = vm.SelectedImage.Id }); Assert.Empty(undone.GetProperty("boxes").EnumerateArray());
            Assert.False(undone.GetProperty("reviewed").GetBoolean());
            vm.BeginAnnotationEdit(); vm.Boxes.Add(box.Copy()); vm.AnnotationEdited(); await vm.FlushAnnotationsAsync();
            var canvas = Assert.IsType<AiAnnotationCanvas>(page.FindName("AnnotationCanvas"));
            for (var n = 0; n < 70; n++) await vm.RequestNativeTileAsync(8, 6, 16, 12);
            Assert.Equal(new Rect(8, 6, 16, 12), canvas.NativeTileRegion); Assert.Equal(16, canvas.NativeTilePixelWidth); Assert.Equal(12, canvas.NativeTilePixelHeight);
            Assert.InRange(Directory.GetFiles(fixture.Settings.TransferRoot, "*.png").Length, 0, 2);
            var original = new Point(12.25, 10.75); canvas.OneToOne(); var restored = canvas.ToOriginal(canvas.ToViewport(original)); Assert.Equal(original.X, restored.X, 7); Assert.Equal(original.Y, restored.Y, 7);
            Assert.Equal(fixture.OriginalHash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(fixture.ImagePath))));
            Assert.Empty(session.Nodes); Assert.False(session.HasChanges);
            var projectId = vm.SelectedProject.Id;
            await vm.RefreshImagesAsync(); vm.SelectedImage = vm.Images[0]; await Until(() => vm.Boxes.Count == 1 && vm.AnnotationState.Contains("已保存")); Assert.Equal(8, vm.Boxes[0].X);
            Assert.Equal(projectId, vm.SelectedProject.Id);
            Assert.True(await page.PrepareCloseAsync(_ => Task.FromResult(AiCloseChoice.StopTasks)));
        }
        finally { await page.DisposeAsync(); window.Close(); await session.CloseAsync(); }
    });

    [Fact]
    public void RealServiceReviewFilterAndClassStatisticsPreserveNormalVersusUnchecked() => Sta(async () =>
    {
        using var fixture = new Fixture(); using var session = new EditorSession(); await using var client = new AiWorkspaceClient();
        var page = new AiWorkspacePage(session, client, fixture.Settings); var vm = page.ViewModel;
        try
        {
            await vm.ConnectAsync(); vm.NewProjectName = "WPF筛选验收"; await vm.CreateProjectAsync(); await Until(() => vm.Classes.Count > 0);
            await vm.ImportAsync([fixture.ImagePath], false); await UntilAsync(async () => { await vm.PollAsync(); return vm.Images.Count == 1 && vm.Tasks.All(t => !t.Active); });
            vm.ReviewFilter = "正常样本"; await vm.RefreshImagesAsync(); Assert.Empty(vm.Images);
            vm.ReviewFilter = "全部"; await vm.RefreshImagesAsync(); await vm.ReviewAsync([vm.Images[0]], true);
            vm.ReviewFilter = "正常样本"; await vm.RefreshImagesAsync(); Assert.Single(vm.Images); Assert.Equal("已检查 / 正常", vm.Images[0].State);
            vm.ReviewFilter = "未检查"; await vm.RefreshImagesAsync(); Assert.Empty(vm.Images);
        }
        finally { await page.DisposeAsync(); await session.CloseAsync(); }
    });

    [Fact]
    public void AnalysisPageRunsSyntheticCpuAndReopensHistoryWithoutInference() => Sta(async () =>
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings;
        var setup = new System.Diagnostics.ProcessStartInfo(settings.PythonPath)
        {
            WorkingDirectory = Path.Combine(Path.GetDirectoryName(settings.ServiceScript)!, "tests"),
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-B", "-c", "import sys; from test_service import tiny_onnx,Path; from test_industrial import dataset; root=Path(sys.argv[1]); tiny_onnx(root/'model'); dataset(root)", fixture.Root }
        };
        using var generator = System.Diagnostics.Process.Start(setup)!;
        await generator.WaitForExitAsync(); Assert.Equal(0, generator.ExitCode);
        for (var pass = 0; pass < 2; pass++)
        {
            using var session = new EditorSession();
            await using var client = new AiWorkspaceClient();
            var page = new AiWorkspacePage(session, client, settings);
            var vm = page.ViewModel; var window = Window(page);
            try
            {
                window.Show(); await page.InitializeAsync(); await vm.ConnectAsync();
                if (pass == 0) { vm.NewProjectName = "Synthetic CPU"; await vm.CreateProjectAsync(); }
                else vm.SelectedProject = Assert.Single(vm.Projects);
                await Until(() => vm.Classes.Count > 0 && vm.HasProject);
                var tabs = Assert.IsType<TabControl>(page.FindName("AiTabs"));
                if (pass == 0)
                {
                    tabs.SelectedIndex = 4; window.UpdateLayout();
                    vm.TestModelPath = Path.Combine(fixture.Root,"model","contract.onnx");
                    vm.EvaluationDataset = Path.Combine(fixture.Root,"fixture","data.yaml");
                    var confidence = Assert.IsType<TextBox>(page.FindName("EvaluationConfidence"));
                    confidence.SetCurrentValue(TextBox.TextProperty, "0.60");
                    confidence.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                    Assert.Equal("0.60",vm.ConfidenceText);
                    vm.MatchIouText = "0.65"; vm.IouText = "0.37";
                    vm.ClassIdsText = "0"; vm.NgCountText = "2";
                    await vm.StartEvaluationAsync(false);
                    await UntilAsync(async () => { await vm.PollAsync(); return vm.Tasks.Any(t => t.Kind=="evaluation" && !t.Active); });
                    Assert.Equal("completed", vm.Tasks.Single(t => t.Kind=="evaluation").Status);
                }
                tabs.SelectedIndex = 6; window.UpdateLayout();
                try { await Until(() => vm.AnalysisPath.Length > 0 || vm.Error.Length > 0); }
                catch (TimeoutException ex) { throw new TimeoutException($"pass={pass} {vm.AnalysisInfo} {vm.AnalysisEvidence} runs={vm.AnalysisRuns.Count}, rows={vm.AnalysisCount}", ex); }
                Assert.Empty(vm.Error);
                Assert.Equal("miss", Assert.Single(vm.AnalysisRows).Outcome);
                Assert.Contains("1/1", vm.AnalysisMiss);
                var cfg = JsonSerializer.Deserialize<JsonElement>(vm.AnalysisConfig);
                Assert.Equal(.6,cfg.GetProperty("conf").GetDouble());
                Assert.Equal(.37,cfg.GetProperty("iou").GetDouble());
                Assert.Equal(.65,cfg.GetProperty("match_iou").GetDouble());
                Assert.Equal("ONNX Runtime CPUExecutionProvider",cfg.GetProperty("provider").GetString());
                Assert.Equal(64,cfg.GetProperty("imgsz").GetInt32());
                Assert.Equal(2,vm.AnalysisBoxes.Count);
                vm.ShowTruth = false; Assert.Single(vm.AnalysisBoxes); vm.ShowTruth = true;
                var canvas = Assert.IsType<AiAnnotationCanvas>(page.FindName("AnalysisCanvas"));
                await Until(() => canvas.NativeTilePixelWidth == 64);
                Assert.True(canvas.ActualWidth > 300);
                if (pass == 0 && Environment.GetEnvironmentVariable("VF_YOLO_CAPTURE") is { } output)
                {
                    var target = new RenderTargetBitmap(1280,800,96,96,PixelFormats.Pbgra32);
                    target.Render(page); var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
                    using var stream = File.Open(output, FileMode.CreateNew);
                    encoder.Save(stream);
                }
                var outcomes = Assert.IsType<ListBox>(page.FindName("AnalysisOutcomes"));
                Assert.True(outcomes.IsVisible); Assert.Equal(5,outcomes.Items.Count);
                Assert.Equal("all",outcomes.SelectedValue);
                Assert.False(((Expander)page.FindName("AnalysisFilters")).IsExpanded);
                Assert.True(canvas.ActualHeight > 230);
                var filters = (Expander)page.FindName("AnalysisFilters");
                filters.IsExpanded = true;
                vm.AnalysisFilterKey = "fn"; window.UpdateLayout();
                Assert.True(vm.ObjectLevel); Assert.Equal("fn",vm.AnalysisFilterKey);
                vm.ResetAnalysisView(); window.UpdateLayout();
                Assert.Equal("all",outcomes.SelectedValue); Assert.False(vm.ObjectLevel);
                filters.IsExpanded = false;
                outcomes.SelectedValue = "overkill"; Assert.Empty(vm.AnalysisRows); Assert.True(vm.NoAnalysisMatch);
                outcomes.SelectedValue = "miss"; Assert.Single(vm.AnalysisRows); Assert.False(vm.NoAnalysisMatch);
                Assert.Equal("miss", vm.AnalysisFilterKey);
                if (pass == 0)
                {
                    await Until(() => vm.ReviewReady && vm.AnalysisPath.Length>0);
                    var source = vm.SelectedAnalysisRow; var filter = vm.AnalysisFilter;
                    await vm.BeginReviewEditAsync(); window.UpdateLayout();
                    Assert.True(vm.HasAnnotationImage);
                    Assert.Same(Assert.Single(vm.Boxes),vm.SelectedBox);
                    vm.SuggestReviewBoxes(); Assert.Single(vm.Boxes); // The constant detector matches this GT box exactly.
                    vm.DeleteAnnotation(); Assert.Empty(vm.Boxes);
                    vm.SuggestReviewBoxes(); Assert.Single(vm.Boxes);
                    await vm.EndReviewEditAsync(false);
                    Assert.Equal(6,tabs.SelectedIndex); Assert.Equal(source,vm.SelectedAnalysisRow);
                    Assert.Equal(filter,vm.AnalysisFilter);
                    var language = VisionPlatform.Editor.Wpf.Localization.UiText.Current;
                    var priorLanguage = language.Language;
                    try
                    {
                        language.SetLanguage("en-US"); window.Width=940; window.Height=690;
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                        Assert.Equal("miss",outcomes.SelectedValue);
                        Assert.True(canvas.ActualWidth>420);
                        Assert.Equal("Escapes",vm.AnalysisVerdict);
                        Assert.Equal("Image level",vm.AnalysisUnit);
                        Assert.Contains("Review",vm.ReviewStatus);
                        Assert.Equal("All",vm.AnalysisClass);
                        Assert.Equal("All",vm.AnalysisBatch);
                        if (Environment.GetEnvironmentVariable("VF_UI_DEFAULTS_CAPTURE") is {Length:>0} path)
                        {
                            Directory.CreateDirectory(path);
                            var frame = new RenderTargetBitmap((int)page.ActualWidth,(int)page.ActualHeight,96,96,PixelFormats.Pbgra32);
                            frame.Render(page);
                            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(frame));
                            using var file = File.Open(Path.Combine(path,"analysis-en.png"),FileMode.CreateNew);
                            png.Save(file);
                        }
                    }
                    finally { language.SetLanguage(priorLanguage); }
                    Assert.Empty(vm.ReviewHistory);
                }
                var tasks = await client.CallAsync("tasks.list", new { project_id=vm.SelectedProject!.Id });
                Assert.Single(tasks.GetProperty("items").EnumerateArray());
                vm.SelectedProject = null;
                Assert.Empty(vm.AnalysisRows); Assert.Empty(vm.AnalysisPath);
            }
            finally { await page.DisposeAsync(); window.Close(); await session.CloseAsync(); }
        }
    });

    [Fact]
    public void ReviewDraftReturnsToSameRowAndBuildsIsolatedVersion() => Sta(async () =>
    {
        using var fixture = new Fixture(); using var session = new EditorSession(); await using var client = new AiWorkspaceClient();
        var page = new AiWorkspacePage(session, client, fixture.Settings); var vm = page.ViewModel; var window = Window(page);
        try
        {
            window.Show(); await page.InitializeAsync(); await vm.ConnectAsync();
            vm.NewProjectName = "Synthetic review"; await vm.CreateProjectAsync();
            await Until(() => vm.Classes.Count > 0 && vm.HasProject);
            var tabs = Assert.IsType<TabControl>(page.FindName("AiTabs"));
            tabs.SelectedIndex=6; window.UpdateLayout();
            var scratch=Path.Combine(fixture.Root,"scratch.png");
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(64,48,96,96,PixelFormats.Gray8,null,new byte[64*48],64)));
            using (var output=File.Create(scratch)) encoder.Save(output);
            await vm.ImportFieldAsync([fixture.ImagePath,scratch]);
            await Until(() => vm.ReviewReady && vm.AnalysisPath.Length>0);
            Assert.Equal(2,vm.AnalysisRows.Count);
            vm.ReviewReason="反光"; await vm.SubmitReviewAsync("OK");
            await vm.SubmitReviewAsync("queue");
            Assert.False(vm.CanQueueReview);
            var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(() => vm.SubmitReviewAsync("queue"));
            Assert.Equal(vm.ReviewQueueHint, duplicate.Message);
            vm.FilterAnalysis("pending"); vm.MoveAnalysis(1);
            await Until(() => vm.ReviewReady && vm.AnalysisPath.Length>0);
            var selected=vm.SelectedAnalysisRow; var filter=vm.AnalysisFilter;
            Assert.Equal(1,selected!.Index);
            vm.ReviewReason="浅划伤"; await vm.SubmitReviewAsync("NG");
            await Assert.ThrowsAnyAsync<Exception>(()=>vm.SubmitReviewAsync("queue"));
            await vm.BeginReviewEditAsync(); window.UpdateLayout();
            Assert.Equal(1,tabs.SelectedIndex); Assert.True(vm.ReviewEditing); Assert.True(vm.HasAnnotationImage); Assert.Empty(vm.Boxes);
            vm.BeginAnnotationEdit();
            vm.Boxes.Add(new AiBox { ClassId=vm.Classes[0].Id,X=8,Y=10,Width=15,Height=9 });
            vm.AnnotationEdited(); await vm.EndReviewEditAsync(true); window.UpdateLayout();
            Assert.Equal(6,tabs.SelectedIndex); Assert.False(vm.ReviewEditing);
            Assert.Equal(selected,vm.SelectedAnalysisRow); Assert.Equal(filter,vm.AnalysisFilter);
            await vm.SubmitReviewAsync("queue");
            await vm.ShowQueueAsync(text=>{Assert.Contains("scratch.png",text); Assert.Contains("sample.png",text);});
            tabs.SelectedIndex=2; window.UpdateLayout();
            vm.DatasetTiled=false;
            var preview="";
            await vm.PreviewVersionAsync(text=>{preview=text;return false;});
            Assert.Contains("scratch.png",preview); Assert.False(vm.CanUsePreparedDataset);
            await vm.PreviewVersionAsync(text=>{Assert.Equal(preview,text);return true;});
            Assert.True(vm.CanUsePreparedDataset,vm.Error);
            var root=Path.GetDirectoryName(vm.PreparedDatasetPath)!;
            using var data=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"version.json")));
            var stats=data.RootElement.GetProperty("stats");
            Assert.Equal(1,stats.GetProperty("positive").GetInt32());
            Assert.Equal(1,stats.GetProperty("negative").GetInt32());
            Assert.Equal(vm.VersionParent!.Id,data.RootElement.GetProperty("id").GetString());
            await vm.PollAsync();
            Assert.DoesNotContain(vm.Tasks,t=>t.Kind=="training");
            Assert.Equal("",vm.Error); Assert.Empty(session.Nodes);
            window.UpdateLayout();
            if (Environment.GetEnvironmentVariable("VF_VERSION_CAPTURE") is { } path)
            {
                var target=new RenderTargetBitmap(1280,800,96,96,PixelFormats.Pbgra32);
                target.Render(page); var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(target));
                using var stream=File.Open(path,FileMode.CreateNew); png.Save(stream);
            }
        }
        finally { await page.DisposeAsync(); window.Close(); await session.CloseAsync(); }
    });

    [Fact]
    public void OfflineDemoExportsEvidenceAndRestoresActualOnnxNode() => Sta(async () =>
    {
        using var fixture=new Fixture(); using var session=new EditorSession(); await using var client=new AiWorkspaceClient();
        var settings=fixture.Settings;
        var script=Path.GetDirectoryName(settings.ServiceScript)!;
        var setup=new System.Diagnostics.ProcessStartInfo(settings.PythonPath)
        {
            WorkingDirectory=Path.Combine(script,"tests"), UseShellExecute=false,CreateNoWindow=true,
            ArgumentList={"-B","offline_demo.py",fixture.Root}
        };
        using var generator=System.Diagnostics.Process.Start(setup)!;
        await generator.WaitForExitAsync(); Assert.Equal(0,generator.ExitCode);
        var page=new AiWorkspacePage(session,client,settings); var vm=page.ViewModel; var window=Window(page);
        try
        {
            window.Show(); await page.InitializeAsync(); await vm.ConnectAsync();
            vm.NewProjectName="离线演示 · 合成图与合成 ONNX"; await vm.CreateProjectAsync();
            await Until(()=>vm.HasProject && vm.Classes.Count>0);
            var id=vm.SelectedProject!.Id;
            var a=await AiModelDeployment.VerifyAsync(client,Path.Combine(fixture.Root,"baseline","contract.onnx"),64,id);
            var b=await AiModelDeployment.VerifyAsync(client,Path.Combine(fixture.Root,"candidate","contract.onnx"),64,id);
            var cfg=new AiNodeApplyOptions{Confidence=.6,ClassIds="0",ProjectId=id};
            var node=AiModelDeployment.ApplyToNode(session,a,settings,cfg,true);
            var baseline=DeploymentHistory.Current(session);
            var candidate=AiModelDeployment.Preview(session,b,settings,cfg);
            Assert.NotEqual(a.ModelSha256,b.ModelSha256);
            using var frame=ImageFile.Load(Path.Combine(fixture.Root,"images","test","浅划伤.png"));
            var engine=new PythonYoloInference(bridgeScript:Path.GetFullPath(Path.Combine(script,"..","yolo_bridge","yolo_bridge.py")));
            var before=await engine.InferAsync(frame,baseline);
            Assert.True(before.Success,before.FailureReason);
            Assert.Single(before.Detections);
            var tabs=Assert.IsType<TabControl>(page.FindName("AiTabs")); tabs.SelectedIndex=5; window.UpdateLayout();
            vm.SelectedModel=new AiModelItem("fixture","candidate",b.ModelPath,"fixture","","",b.ModelSha256);
            vm.EvaluationDataset=Path.Combine(fixture.Root,"data.yaml"); vm.NgCountText="1"; vm.CriticalIds="0";
            await vm.CompareRunsAsync(true);
            Assert.Equal(4,vm.VisibleChanges.Count());
            Assert.Contains(vm.VisibleChanges,i=>i.Group=="added" && i.Label.Contains("浅划伤"));
            AiModelSelection? approved=null;
            vm.ApplyModelAsync=(ticket,create)=>{Assert.False(create); approved=ticket; return Task.CompletedTask;};
            await Assert.ThrowsAsync<InvalidOperationException>(()=>vm.ApplyModelToNodeAsync(false));
            Assert.Null(approved);
            var item=vm.VisibleChanges.First(i=>i.Group=="added");
            await vm.FocusObservationAsync(item);
            await Until(()=>vm.ReviewReady && vm.AnalysisPath.Length>0);
            var folder=Environment.GetEnvironmentVariable("VF_DEMO_OUTPUT")??fixture.Root;
            Directory.CreateDirectory(folder);
            await vm.ExportAnalysisAsync(folder);
            Assert.True(File.Exists(vm.ExportedWorkbook));
            using(var zip=System.IO.Compression.ZipFile.OpenRead(vm.ExportedWorkbook!))
                Assert.Equal(7,zip.Entries.Count(e=>e.FullName.StartsWith("xl/worksheets/sheet") && e.FullName.EndsWith(".xml")));
            // Explicit synthetic conditions exercise the successful handoff separately from the failing report.
            vm.CompareMiss="0.5"; vm.CompareOverkill="0.5"; vm.CriticalIds="";
            await vm.CompareRunsAsync(true);
            vm.ConfidenceText="0.97"; // an unrelated test draft must not replace compared settings
            await vm.ApplyModelToNodeAsync(false);
            Assert.NotNull(approved);
            Assert.Equal(baseline.Confidence,approved.Confidence);
            Assert.Equal(baseline.ClassIds,approved.ClassIds);
            Assert.Equal(node.NodeId,approved.ComparedTarget!.Value.Node);
            await DeploymentHistory.ReplaceAsync(session,settings.DataHome,candidate);
            var after=await engine.InferAsync(frame,DeploymentHistory.Current(session));
            Assert.True(after.Success,after.FailureReason); Assert.Empty(after.Detections);
            var previous=await DeploymentHistory.RestorePreviewAsync(session,settings.DataHome);
            File.Delete(b.ModelPath); // Only the generated candidate in this temporary fixture.
            await DeploymentHistory.RestoreAsync(session,settings.DataHome,previous);
            Assert.Equal(baseline,DeploymentHistory.Current(session));
            var restored=await engine.InferAsync(frame,DeploymentHistory.Current(session));
            Assert.Equal(before.ModelSha256,restored.ModelSha256);
            Assert.Equal(before.Detections.ToArray(),restored.Detections.ToArray());
            Assert.Same(node,session.SelectedNode);
            using var regenerate=System.Diagnostics.Process.Start(setup)!;
            await regenerate.WaitForExitAsync(); Assert.Equal(0,regenerate.ExitCode);
            vm.TestModelPath=b.ModelPath; vm.TestDevice="cpu"; vm.TestBackend="onnx";
            vm.EvaluationSplit="val"; vm.ConfidenceText="0.6";
            await vm.StartEvaluationAsync(false);
            await UntilAsync(async ()=>{await vm.PollAsync();return vm.Tasks.Any(t=>t.Kind=="evaluation" && t.Status=="completed");});
            await vm.RefreshAnalysisAsync(true);
            await Until(()=>vm.AnalysisRows.Count==4 && vm.ReviewReady);
            var validation=Assert.Single(vm.ValidationRuns);
            vm.SelectedAnalysisRun=vm.AnalysisRuns.First(r=>r.Split=="test" && r.Model==validation.Model);
            vm.SelectValidationRun();
            await Until(()=>vm.ValidationRun==validation && vm.ReviewReady && vm.AnalysisRows.Count==4);
            vm.Thresholds="0.10,0.60,0.95";
            var dialog=new ThresholdWindow(vm){Owner=window,ShowInTaskbar=false};
            dialog.Resources.MergedDictionaries.Add(window.Resources.MergedDictionaries[0]);
            dialog.Show(); dialog.UpdateLayout();
            try
            {
                await vm.RunSweepAsync();
                Assert.Equal(3,vm.SweepPoints.Length);
                vm.SelectedThreshold=vm.SweepPoints[0];
                Assert.NotEmpty(vm.SweepChanges);
                await vm.ApplyThresholdAsync(); Assert.Equal("0.1",vm.ConfidenceText);
                await Assert.ThrowsAsync<InvalidOperationException>(()=>vm.ApplyModelToNodeAsync(false,true));
                vm.UndoThreshold(); Assert.Equal("0.6",vm.ConfidenceText);
                await vm.ExportAnalysisAsync(folder);
                Assert.Equal(baseline,DeploymentHistory.Current(session));
            }
            finally {dialog.Close();}
        }
        finally {await page.DisposeAsync();window.Close();await session.CloseAsync();}
    });

    [Fact]
    public void AnalysisPageCentersLargeOriginalCoordinates() => Sta(async () =>
    {
        var canvas = new AiAnnotationCanvas { SourceWidth=16384, SourceHeight=45000, IsReadOnly=true };
        canvas.Measure(new Size(640,360)); canvas.Arrange(new Rect(0,0,640,360));
        canvas.CenterOn(new AiBox { X=15123, Y=42030, Width=10, Height=20 });
        var center = canvas.ToOriginal(new Point(320,180));
        Assert.Equal(15128,center.X,5); Assert.Equal(42040,center.Y,5);
        canvas.Fit(); Assert.True(canvas.Zoom < 0.01); await Task.CompletedTask;
    });

    [Theory]
    [InlineData("{}", "AiConfirmFirst")]
    [InlineData("""{"latest":{"quality":"defer"}}""", "AiConfirmFirst")]
    [InlineData("""{"latest":{"quality":"NG","boxes":[]}}""", "ReviewNeedsBoxes")]
    [InlineData("""{"latest":{"quality":"OK","use":"train"}}""", "AiAlreadyInQueue")]
    [InlineData("""{"latest":{"quality":"NG","boxes":[{}]},"reserved":"test"}""", "AiHoldoutHint")]
    [InlineData("""{"latest":{"quality":"NG","boxes":[{}]}}""", "")]
    [InlineData("""{"latest":{"quality":"OK"}}""", "")]
    public void ReviewActionMatchesSampleEligibility(string json, string message)
        => Assert.Equal(message, AiWorkspaceViewModel.QueueBlock(JsonSerializer.Deserialize<JsonElement>(json)));

    [Fact]
    public void InspectionExamplesOpenOfflineReplayBothCasesAndExport() => Sta(async () =>
    {
        using var session=new EditorSession();
        var client=new IdleClient();
        var page=new AiWorkspacePage(session,client,new());
        var owner=Window(page);
        var directory=Directory.CreateTempSubdirectory("VisionForge-Review-Report-");
        var capture=Environment.GetEnvironmentVariable("VF_REVIEW_CAPTURE");
        owner.Left = owner.Top = -24000;
        owner.Show();
        ((TabItem)page.FindName("AnalysisTab")).IsSelected = true;
        owner.UpdateLayout();
        Assert.True(((Button)page.FindName("PracticeGlare")).IsVisible);
        Assert.True(((Button)page.FindName("PracticeScratch")).IsVisible);
        var dialog=new InspectionWindow(page.ViewModel){Owner=owner,ShowInTaskbar=false};
        dialog.Resources.MergedDictionaries.Add(owner.Resources.MergedDictionaries[0]);
        var loc=VisionPlatform.Editor.Wpf.Localization.UiText.Current;
        string language=loc.Language;
        try
        {
            dialog.WindowStartupLocation=WindowStartupLocation.Manual;
            dialog.Left=dialog.Top=-24000;
            dialog.Show();
            await dialog.OpenAsync(null, "scratch");
            Assert.Equal("P02-B", Assert.Single(Assert.IsType<InspectionReview>(dialog.Review).Attempts).Image.Frame.EventId);
            Assert.True(dialog.Area.IsVisible);
            await dialog.OpenAsync(null, "glare");
            dialog.UpdateLayout();
            Assert.True(dialog.Review!=null,dialog.Status.Text);
            var review=dialog.Review!;
            var first=Assert.Single(review.Attempts);
            Assert.True(first.Result.Error=="",first.Result.Error);
            Assert.Equal(Verdict.NG,first.Result.Decision);
            Assert.Equal(8,dialog.Rows.Items.Count);
            await Until(()=>dialog.Preview.Source!=null);
            void Capture(string name, FrameworkElement? target = null)
            {
                if(string.IsNullOrEmpty(capture)) return;
                Directory.CreateDirectory(capture);
                target ??= (FrameworkElement)dialog.Content;
                target.UpdateLayout();
                var image=new RenderTargetBitmap((int)target.ActualWidth*2,(int)target.ActualHeight*2,192,192,PixelFormats.Pbgra32);
                image.Render(target);
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var file=File.Create(Path.Combine(capture,name+".png"));
                encoder.Save(file);
            }
            Assert.Single(dialog.Overlay.Children.Cast<object>());
            Capture("entry", page);
            Capture("glare");
            Assert.False(dialog.Area.IsVisible);
            dialog.Rows.SelectedIndex = 2;
            await Until(()=>dialog.Preview.Source!=null);
            Capture("select");
            await dialog.StartReplayAsync(false);
            Assert.True(dialog.Area.IsVisible);
            Assert.Contains("70 px", dialog.Trace.Text);
            Capture("scratch-image");
            dialog.Level.SelectedIndex=1;
            Assert.Equal(5,dialog.Rows.Items.Count);
            await Until(()=>dialog.Preview.Source!=null);
            Capture("parts");
            dialog.Filter.SelectedIndex=2;
            Assert.Single(dialog.Rows.Items.Cast<object>());
            await Until(()=>dialog.Preview.Source!=null);
            Capture("filtered");
            await dialog.StartReplayAsync(false);
            Assert.Equal(3,review.Count);
            Assert.Contains("70 px",dialog.Trace.Text);
            Assert.Contains("超出范围=1",dialog.Trace.Text);
            Assert.Contains("outside=1", string.Join(" ", review.Attempts.SelectMany(a => a.Result.Steps).Select(s => s.Evidence)));
            var originalPreview = dialog.Preview.Source;
            var selectedIndex = dialog.Rows.SelectedIndex;
            loc.SetLanguage("en-US");
            Assert.Contains("Outside range=1",dialog.Trace.Text);
            Assert.Contains("Success", dialog.Trace.Text);
            Assert.Same(originalPreview, dialog.Preview.Source);
            Assert.Equal(selectedIndex, dialog.Rows.SelectedIndex);
            Assert.Equal(3, review.Count);
            loc.SetLanguage("zh-CN");
            Assert.Contains("超出范围=1",dialog.Trace.Text);
            Assert.DoesNotContain("Success", dialog.Trace.Text);
            dialog.Details.IsExpanded=true;
            await Until(()=>dialog.Preview.Source!=null);
            Capture("scratch");
            dialog.Details.IsExpanded = false;
            Capture("part");
            dialog.Level.SelectedIndex=0;
            Assert.Equal(2,dialog.Rows.Items.Count);
            await Until(()=>dialog.Preview.Source!=null);
            Capture("images");
            await dialog.StartReplayAsync(true);
            Assert.Equal(8,review.Count);
            Assert.All(review.Attempts,r=>Assert.Empty(r.Result.Error));
            Assert.Equal(review.Summary.PartScores,review.ReplayPartScores);
            Assert.Equal(review.Summary.ImageScores,review.ReplayImageScores);
            await Until(()=>dialog.Preview.Source!=null);
            Capture("original");
            review.Export(Path.Combine(capture??directory.FullName,"report"),default);
            if(!string.IsNullOrEmpty(capture)) InspectionDemo.Create(Path.Combine(capture,"sample"));
            dialog.Area.IsChecked=true;
            dialog.Area.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0,review.Count);
            Capture("change");
            await dialog.StartReplayAsync(false);
            Assert.Equal(Verdict.NG,Assert.Single(review.Attempts).Result.Decision);
            Assert.Equal(Verdict.OK,Assert.Single(review.Attempts).Image.Decision);
            Capture("fixed");
            await dialog.StartReplayAsync(true);
            Assert.Equal(8,review.Count);
            Assert.Equal(0,review.ReplayImageScores.Misses);
            Assert.Equal(1,review.ReplayImageScores.Overkills);
            Assert.Equal(2,review.Summary.ImageScores.Misses);
            Capture("replayed");
            loc.SetLanguage("en-US");
            dialog.Width=850;dialog.Height=570;
            dialog.Filter.SelectedIndex=0;
            await Task.Delay(100);
            Capture("english");
            var pending=dialog.StartReplayAsync(true);
            dialog.CancelTask.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pending;
            Assert.Equal(0,review.Count);
            var sample=InspectionDemo.Create(Path.Combine(directory.FullName,"second"));
            await dialog.OpenAsync(sample);
            Assert.Contains("Synthetic",dialog.Counts.Text);
            await dialog.UseProjectAsync(Path.Combine(directory.FullName,"second","demo.json"));
            await dialog.StartReplayAsync(false);
            Assert.Equal(Verdict.NG,Assert.Single(dialog.Review!.Attempts).Result.Decision);
            var stale=dialog.StartReplayAsync(true);
            await session.NewAsync();
            await stale;
            await Until(()=>dialog.Review==null);
            Assert.Empty(dialog.Rows.Items.Cast<object>());
            Assert.Null(dialog.Preview.Source);
            Assert.Equal(0,client.Calls);
            Assert.Empty(session.SnapshotProject().Nodes);
        }
        finally
        {
            loc.SetLanguage(language);dialog.Close();owner.Close();await page.DisposeAsync();directory.Delete(true);
        }
    });

    [Fact]
    public void InspectionRunsPinnedExternalOnnxWithWorkspaceInterpreterAndDetectsTampering() => Sta(async () =>
    {
        using var fixture=new Fixture();
        var settings=fixture.Settings;
        var setup=new System.Diagnostics.ProcessStartInfo(settings.PythonPath)
        {
            WorkingDirectory=Path.Combine(Path.GetDirectoryName(settings.ServiceScript)!,"tests"),
            UseShellExecute=false,CreateNoWindow=true,ArgumentList={"-B","offline_demo.py",fixture.Root}
        };
        using var generator=System.Diagnostics.Process.Start(setup)!;
        await generator.WaitForExitAsync();Assert.Equal(0,generator.ExitCode);
        var model=Path.Combine(fixture.Root,"baseline","contract.onnx");
        var deployment=Path.Combine(fixture.Root,"baseline","deployment.json");
        var image=Path.Combine(fixture.Root,"images","test","浅划伤.png");
        var graph=InspectionDemo.Graph();
        var options=new YoloInferenceOptions{
            ModelPath="baseline/contract.onnx",PythonExecutable="NEVER.exe",YoloStudioRoot="unknown",
            ExecutionBackend=VisionPlatform.Contracts.Recognition.YoloExecutionBackends.ExternalCpu,ExpectedModelSha256=InspectionImport.Hash(model),
            ExpectedDeploymentSha256=InspectionImport.Hash(deployment),ClassIds="0",ImageSize=64,Confidence=.6};
        graph.Nodes[1]=new("detect","YoloInference","YOLO",VisionPlatform.Contracts.Nodes.JsonDefaults.Element(options));
        graph.Nodes.RemoveAt(2);
        graph.Connections.RemoveRange(1,2);
        graph.Connections.Add(new("detect","Count","judge","BlobCount"));
        var request=new ReplayRequest(graph,fixture.Root,"report","IsOk",
            [new("input",image,InspectionImport.Hash(image),"fixture")],settings.PythonPath,settings.YoloRoot,OfflineReplay.Fingerprint(graph));
        var result=await ReplayWorker.StartAsync(request,default);
        Assert.True(result.Error=="",result.Error);
        Assert.Equal(Verdict.NG,result.Decision);
        Assert.Single(result.Steps.Single(s=>s.NodeId=="detect").Boxes);
        File.AppendAllText(deployment," ");
        var changed=await ReplayWorker.StartAsync(request,default);
        Assert.Equal(Verdict.Unknown,changed.Decision);
        Assert.Contains("Deployment hash",changed.Error);
    });

    [Fact]
    public void InspectionLayoutSeparatesMeasuredOperatorsWithLongMessagesAndWrappedBranches() => Sta(async () =>
    {
        using var session = new EditorSession();
        for (int i = 0; i < 7; i++)
        {
            var previous = session.SelectedNode;
            session.AddNode("LogicNot");
            if (previous != null)
                Assert.True(session.TryConnect(previous.Outputs.Single(), session.SelectedNode!.Inputs.Single(), out _));
        }
        session.AddNode("ResultDisplay");
        session.AddNode("YoloInference");
        session.AddNode("BlobFilter");
        using var graph = new VisionPlatform.Editor.Wpf.Graph.GraphEditorView { Session = session };
        var window = Window(graph);
        try
        {
            window.Show();
            graph.State.LayoutNodes();
            foreach (var node in session.Nodes)
            {
                node.Summary = new string('测', 480);
                node.ErrorMessage = new string('错', 280);
            }
            window.UpdateLayout();
            graph.FitToContent();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var bounds = graph.State.Nodes.Select(n =>
            {
                var container = Assert.IsAssignableFrom<FrameworkElement>(graph.NodeCanvas.ItemContainerGenerator.ContainerFromItem(n));
                Assert.True(container.ActualWidth > 0 && container.ActualHeight > 0);
                return new Rect(n.Location, new Size(container.ActualWidth, container.ActualHeight));
            }).ToArray();
            Assert.Equal(10, bounds.Length);
            foreach (var rect in bounds)
            {
                var top = (rect.Top - graph.NodeCanvas.ViewportLocation.Y) * graph.NodeCanvas.ViewportZoom;
                var bottom = top + rect.Height * graph.NodeCanvas.ViewportZoom;
                Assert.True(top >= 40 && bottom <= graph.NodeCanvas.ActualHeight - 25, $"{top} - {bottom}");
            }
            for (int i = 0; i < bounds.Length; i++)
                for (int j = i + 1; j < bounds.Length; j++)
                {
                    var a = bounds[i]; var b = bounds[j];
                    Assert.True(a.Right + 100 <= b.Left || b.Right + 100 <= a.Left ||
                        a.Bottom + 60 <= b.Top || b.Bottom + 60 <= a.Top, $"{a} vs {b}");
                }
            if (Environment.GetEnvironmentVariable("VF_REVIEW_CAPTURE") is {Length: >0} folder)
            {
                Directory.CreateDirectory(folder);
                foreach (var node in session.Nodes)
                {
                    node.Summary = ""; node.ErrorMessage = "";
                }
                graph.FitToContent();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap(1280, 800, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(graph);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(folder, "layout.png"));
                png.Save(file);
            }
        }
        finally { window.Close(); }
    });

    private static Window Window(FrameworkElement content)
    {
        var window = new Window { Width = 1280, Height = 800, Content = content, ShowInTaskbar = false };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") }); return window;
    }
    private static async Task Until(Func<bool> condition) => await UntilAsync(() => Task.FromResult(condition()));
    private static async Task UntilAsync(Func<Task<bool>> condition)
    { var watch = System.Diagnostics.Stopwatch.StartNew(); while (!await condition()) { if (watch.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("AI WPF服务验收等待超时。"); await Task.Delay(40); } }
    private static void Sta(Func<Task> action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher; SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () => { try { await action(); } catch (Exception ex) { failure = ex; } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } })); Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); Assert.True(thread.Join(TimeSpan.FromSeconds(90)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private sealed class IdleClient : IAiWorkspaceClient
    {
        public int Calls; public bool IsRunning => false; public AiServiceSettings Settings { get; } = new();
        public event EventHandler<AiServiceEvent>? EventReceived { add { } remove { } }
        public Task StartAsync(AiServiceSettings settings, CancellationToken ct = default) { Calls++; return Task.CompletedTask; }
        public Task<JsonElement> CallAsync(string method, object? payload = null, CancellationToken ct = default) { Calls++; return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "VisionStudio-AiWpf-" + Guid.NewGuid().ToString("N"));
        public AiServiceSettings Settings { get; }
        public string ImagePath { get; }
        public string OriginalHash { get; }
        public Fixture()
        {
            var repository = new DirectoryInfo(AppContext.BaseDirectory); while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "VisionPlatform.sln"))) repository = repository.Parent;
            if (repository is null) throw new DirectoryNotFoundException("找不到源码解决方案根目录。");
            var yolo = Environment.GetEnvironmentVariable("VISIONSTUDIO_TEST_YOLO_ROOT") ?? Path.Combine(repository.Parent!.FullName, "YOLOStudio"); Directory.CreateDirectory(Root);
            Settings = new() { YoloRoot = yolo, PythonPath = Path.Combine(yolo, ".venv", "Scripts", "python.exe"), DataHome = Path.Combine(Root, "data"), TransferRoot = Path.Combine(Root, "transfer"), ServiceScript = Path.Combine(repository.FullName, "tools", "ai_workspace_service", "service.py") };
            ImagePath = Path.Combine(Root, "sample.png"); var pixels = Enumerable.Range(0, 64 * 48).Select(i => (byte)(i % 256)).ToArray();
            var bitmap = BitmapSource.Create(64, 48, 96, 96, PixelFormats.Gray8, null, pixels, 64); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using (var stream = File.Create(ImagePath)) encoder.Save(stream);
            OriginalHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(ImagePath)));
        }
        public void Dispose()
        { var full = Path.GetFullPath(Root); if (!full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("VisionStudio-AiWpf-")) throw new InvalidOperationException("测试目录保护。"); if (Directory.Exists(full)) Directory.Delete(full, true); }
    }
}

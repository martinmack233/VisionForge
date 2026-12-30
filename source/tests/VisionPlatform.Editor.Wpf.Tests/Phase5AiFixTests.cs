using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.AI;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.AI;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class Phase5AiFixTests
{
    [Fact]
    public void LargeImagePlanningUsesTheFullEdgeTileAndEffectiveBackend()
    {
        Assert.Equal(25, YoloImagePlan.TileCount(7776,8192,2048,2048,.15));
        Assert.Equal(1, YoloImagePlan.TileCount(800,600,1024,1024,.15));
        Assert.Contains("25 MP", YoloImagePlan.Describe((7776,8192),true,false,"2048","2048","0.15"));
        Assert.Contains("100 MP", YoloImagePlan.Describe((16384,42500),false,false,"2048","2048","0.15"));
        Assert.DoesNotContain("25 MP", YoloImagePlan.Describe((7776,8192),false,false,"2048","2048","0.15"));
    }

    [Fact]
    public void ModelManagementPinsStaticInputsAndRejectsFp16OnBuiltInCpu() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession();
        await using var client = new RecordingClient(files);
        await using var vm = new AiWorkspaceViewModel(session, client, new());
        await Initialize(vm);
        Assert.Null(vm.SelectedClass);
        Assert.Contains("测试斑块", vm.TrainingCoverage);
        vm.SelectedClass = vm.Classes.Single();
        Assert.Contains("测试斑块", vm.DrawingClassHint);
        Assert.Single(client.Requests, r => r.Method == "classes.select");
        var contract = Path.Combine(Path.GetDirectoryName(files.Onnx)!, "deployment.json");
        void Select(string dtype)
        {
            File.WriteAllText(contract, JsonSerializer.Serialize(new { input = new { height=320, width=320, batch=1, dtype, dynamic=false } }));
            vm.SelectedModel = new(dtype, "model", files.Onnx, "", "", "", "");
        }
        vm.TestInputSizeText = "640"; vm.TestBatchText = "8";
        AiModelSelection? applied = null;
        vm.ApplyModelAsync = (item, _) => { applied = item; return Task.CompletedTask; };
        Select("tensor(float16)");
        Assert.Contains("FP16", vm.ModelBackendHint);
        Assert.False(vm.CanDeploySelection);
        vm.DeploymentBackend = 1;
        Assert.True(vm.CanDeploySelection);
        vm.DeploymentBackend = 0;
        Select("tensor(float)");
        Assert.True(vm.CanDeploySelection);
        await vm.ApplyModelToNodeAsync(true);
        Assert.True(applied!.BuiltIn);
        Assert.Equal(320, applied.ImageSize);
        Assert.Equal(1, applied.BatchSize);
        var inspect = Assert.Single(client.Requests, r => r.Method == "deployment.inspect");
        Assert.Equal(320, inspect.Payload.GetProperty("image_size").GetInt32());
        Assert.Equal(1, inspect.Payload.GetProperty("batch").GetInt32());
    });

    [Fact]
    public void ModelEvidenceSeparatesHeldOutImagesAndObjects()
    {
        var coverage = JsonSerializer.SerializeToElement(new { sources = new { train=5, val=1, test=1 },
            classes = new[] { new { name="scratch", train=0, val=0, test=0 } } });
        var evaluation = JsonSerializer.SerializeToElement(new { val = new { valid=1, image_count=1, confidence=.25, matching_iou=.5,
            miss=0, overkill=0, object_counts = new { tp=0, fp=1, fn=1 } } });
        var summary = AiWorkspaceViewModel.DescribeEvidence(coverage, evaluation);
        Assert.Contains("5 / 1 / 1", summary);
        Assert.Contains("scratch", summary);
        Assert.Contains("TP 0 / FP 1 / FN 1", summary);
        Assert.Contains("0.25", summary);
        Assert.Contains("test", summary);
    }

    [Fact]
    public void SplitPresetsValidatePercentagesBeforeSubmittingDataset() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession();
        await using var client = new RecordingClient(files);
        await using var vm = new AiWorkspaceViewModel(session, client, new());
        await Initialize(vm);
        Assert.Equal(new[] { .8, .1, .1 }, vm.SplitRatios());
        vm.SplitPreset = 1;
        Assert.Equal(new[] { .7, .2, .1 }, vm.SplitRatios());
        vm.SplitPreset = 3; vm.TrainPercent = "66.66"; vm.ValidationPercent = vm.TestPercent = "16.66";
        Assert.NotEmpty(vm.SplitError);
        await Assert.ThrowsAsync<ArgumentException>(() => vm.StartSlicesAsync(true));
        Assert.DoesNotContain(client.Requests, r => r.Method == "dataset.build");
        vm.TrainPercent = "0"; vm.ValidationPercent = "100"; vm.TestPercent = "0";
        Assert.NotEmpty(vm.SplitError);
        vm.TrainPercent = "72.5"; vm.ValidationPercent = "17.5"; vm.TestPercent = "10";
        Assert.Empty(vm.SplitError);
        vm.SelectedImage = vm.Images[0]; await vm.PreviewSlicesAsync();
        var payload = Assert.Single(client.Requests, r => r.Method == "slices.preview").Payload;
        Assert.Equal(new[] { .725, .175, .1 }, payload.GetProperty("options").GetProperty("ratios").Deserialize<double[]>());
        vm.ResetSplit();
        Assert.False(vm.CustomSplit); Assert.Equal(0, vm.SplitPreset);
    });

    [Fact]
    public void NewTrainingOnlySuggestsKnownLocalWeightsAndKeepsManualChoices() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession();
        await using var client = new RecordingClient(files);
        var folder = Directory.CreateDirectory(Path.Combine(files.Root, "models", "pretrained")).FullName;
        File.Copy(files.Model, Path.Combine(folder,"best.pt"));
        await using var vm = new AiWorkspaceViewModel(session, client, new() { YoloRoot = files.Root });
        Assert.Empty(vm.TrainingModel);
        var nano = Path.Combine(folder,"yolo26n.pt");
        var small = Path.Combine(folder,"yolo26s.pt");
        File.Copy(files.Model,small);
        vm.ResetTrainingDefaults(); Assert.Equal(small,vm.TrainingModel);
        File.Copy(files.Model,nano);
        vm.ResetTrainingDefaults(); Assert.Equal(nano,vm.TrainingModel);
        vm.YoloRoot = Path.Combine(files.Root,"absent"); Assert.Empty(vm.TrainingModel);
        vm.YoloRoot = files.Root; Assert.Equal("yolo26n.pt",vm.TrainingModelName);
        vm.TrainingMode = 1; Assert.Empty(vm.TrainingModel);
        vm.ResetTrainingDefaults(); Assert.Empty(vm.TrainingModel);
        vm.TrainingMode = 0; Assert.Equal(nano,vm.TrainingModel);
        vm.TrainingMode = 2; Assert.Empty(vm.TrainingModel);
        vm.TrainingMode = 0; vm.TrainingModel = files.Model; vm.TrainingDataset = files.Dataset;
        vm.EpochsText = "23"; vm.BatchText = "3"; vm.UseAmp = false;
        vm.ResetTrainingDefaults(); await vm.ConnectAsync();
        Assert.Equal("100",vm.EpochsText); Assert.Equal("8",vm.BatchText); Assert.True(vm.UseAmp);
        Assert.Equal(files.Model,vm.TrainingModel); Assert.Equal(files.Dataset,vm.TrainingDataset);
        Assert.DoesNotContain(client.Requests, r => r.Method.StartsWith("training.") || r.Method.StartsWith("candidate."));
    });

    [Fact]
    public void BeginnerPagesUseCompactControlsAndHideReviewUntilResultsArrive() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession();
        await using var client = new RecordingClient(files);
        client.History.SetResult(JsonSerializer.SerializeToElement(new { items=Array.Empty<object>() }));
        var folder = Directory.CreateDirectory(Path.Combine(files.Root, "models", "pretrained")).FullName;
        File.Copy(files.Model,Path.Combine(folder,"yolo26n.pt"));
        var page = new AiWorkspacePage(session,client,new()
        {
            YoloRoot = @"…\YOLOStudio", PythonPath = @"…\YOLOStudio\.venv\Scripts\python.exe",
            ServiceScript = @"…\tools\ai_workspace_service\service.py", DataHome = @"…\VisionStudio\AIData",
            TransferRoot = @"…\VisionStudio\AITransfer"
        });
        var window = new Window { Content = page, Width = 1060, Height = 760, ShowInTaskbar = false, Left = -22000, Top = -22000 };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show();
            var tabs = Assert.IsType<TabControl>(page.FindName("AiTabs"));
            var split = Assert.IsType<ComboBox>(page.FindName("SplitChoices"));
            async Task Show(int index, string name)
            {
                tabs.SelectedIndex = index;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (Environment.GetEnvironmentVariable("VF_UI_DEFAULTS_CAPTURE") is not {Length:>0} path) return;
                Directory.CreateDirectory(path);
                var bitmap = new RenderTargetBitmap((int)page.ActualWidth,(int)page.ActualHeight,96,96,PixelFormats.Pbgra32);
                bitmap.Render(page);
                var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Open(Path.Combine(path,name+".png"),FileMode.CreateNew);
                png.Save(output);
            }
            var environment = Assert.IsType<Expander>(page.FindName("EnvironmentOptions"));
            environment.IsExpanded = true;
            await Show(0, "setup");
            Assert.True(environment.IsVisible);
            Assert.Empty(client.Requests);
            environment.IsExpanded = false;
            page.ViewModel.YoloRoot = files.Root;
            await Initialize(page.ViewModel);
            var starter = Assert.IsType<Expander>(page.FindName("StarterGuide"));
            starter.IsExpanded = true;
            await Show(0, "starter");
            starter.IsExpanded = false;
            await Show(2,"standard");
            Assert.Equal(0,split.SelectedIndex);
            await page.ViewModel.PrepareStarterExampleAsync(false);
            await Show(2,"split");
            Assert.Equal(2,split.SelectedIndex); Assert.True(split.ActualWidth > 190);
            Assert.Contains("4", ((ComboBoxItem)split.SelectedItem).Content.ToString());
            split.SelectedIndex = 3;
            await Show(2,"percent");
            Assert.True(page.ViewModel.CustomSplit);
            await Show(3,"training");
            Assert.Equal("yolo26n.pt",page.ViewModel.TrainingModelName);
            Assert.False(((Expander)page.FindName("TrainOptions")).IsExpanded);
            await Show(5, "deploy");
            await Show(6,"empty");
            Assert.False(((ListBox)page.FindName("AnalysisOutcomes")).IsVisible);
            Assert.False(((Expander)page.FindName("AnalysisFilters")).IsExpanded);
            Assert.False(((FrameworkElement)page.FindName("AiHeader")).IsVisible);
            Assert.True(page.ViewModel.AnalysisIsEmpty);
            Assert.Empty(page.ViewModel.Error);
            tabs.SelectedIndex=0; window.UpdateLayout();
            Assert.True(((FrameworkElement)page.FindName("AiHeader")).IsVisible);
            Assert.DoesNotContain(client.Requests, r => r.Method is "training.start" or "evaluation.start");
        }
        finally { await page.DisposeAsync(); window.Close(); }
    });

    [Fact]
    public void InvalidNewTrainingFieldsNeverSendOrCreateTrainingTasks() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession(); await using var client = new RecordingClient(files);
        await using var vm = new AiWorkspaceViewModel(session, client, new()); await Initialize(vm);
        vm.TrainingDataset = files.Dataset;
        foreach (var (path, message) in new[] { ("", "请先选择初始权重。"), ("relative.pt", "请选择完整路径"), (files.Root + "/missing.pt", "所选初始权重不存在"), (files.Onnx, "训练初始权重需要 .pt 文件") })
        {
            vm.TrainingModel = path; var error = await Assert.ThrowsAsync<ArgumentException>(() => vm.StartTrainingAsync(false));
            Assert.StartsWith(message, error.Message); Assert.Equal(error.Message, vm.TrainingModelError);
            Assert.DoesNotContain(client.Requests, r => r.Method == "training.start"); Assert.Empty(vm.Tasks);
            vm.TrainingModel = files.Model; Assert.Empty(vm.TrainingModelError);
        }
        vm.TrainingDataset = ""; await Assert.ThrowsAsync<ArgumentException>(() => vm.StartTrainingAsync(false)); Assert.Equal("请先选择已生成的数据集 data.yaml。", vm.TrainingDatasetError);
        vm.TrainingDataset = files.Dataset; Assert.Empty(vm.TrainingDatasetError);
        vm.InputSizeText = "33"; await Assert.ThrowsAsync<ArgumentException>(() => vm.StartTrainingAsync(false)); Assert.Contains("32", vm.TrainingSettingsError);
        Assert.DoesNotContain(client.Requests, r => r.Method == "training.start");
    });

    [Fact]
    public void ValidNewRunNormalizesOnlyOuterQuotesAndResumeUsesOriginalTaskWithoutNewDraft() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession(); await using var client = new RecordingClient(files);
        await using var vm = new AiWorkspaceViewModel(session, client, new()); await Initialize(vm);
        vm.TrainingModel = " \"" + files.Model + "\" "; vm.TrainingDataset = " '" + files.Dataset + "' "; vm.InputSizeText = "64";
        await vm.StartTrainingAsync(false);
        var request = Assert.Single(client.Requests, r => r.Method == "training.start");
        Assert.Equal(files.Model, request.Payload.GetProperty("config").GetProperty("model").GetString());
        Assert.Equal(files.Dataset, request.Payload.GetProperty("config").GetProperty("dataset").GetString()); Assert.False(request.Payload.GetProperty("config").GetProperty("allow_download").GetBoolean());
        vm.TrainingModel = ""; vm.TrainingDataset = ""; vm.EpochsText = "invalid-new-draft";
        await vm.StartTrainingAsync(true);
        var resume = Assert.Single(client.Requests, r => r.Method == "training.resume");
        Assert.Equal("original-task", resume.Payload.GetProperty("task_id").GetString()); Assert.False(resume.Payload.TryGetProperty("config", out _));
        Assert.Empty(vm.TrainingModelError);
    });

    [Fact]
    public void AnnotationFormattingAndFailedEditsNeverRoundOrOverwriteOriginalValues() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession(); await using var client = new RecordingClient(files);
        await using var vm = new AiWorkspaceViewModel(session, client, new()); await Initialize(vm); vm.SelectedImage = vm.Images[0];
        var box = Assert.Single(vm.Boxes); vm.SelectedBox = box;
        var x = box.X; var y = box.Y; var width = box.Width; var height = box.Height;
        Assert.Equal("12.123", vm.AnnotationDraft.XText); Assert.Equal("1. 测试斑块", box.DisplayName);
        vm.ApplyAnnotationCoordinates(); await vm.FlushAnnotationsAsync();
        Assert.Equal(x, box.X); Assert.Equal(y, box.Y); Assert.Equal(width, box.Width); Assert.Equal(height, box.Height);
        Assert.DoesNotContain(client.Requests, r => r.Method == "annotations.save");
        vm.AnnotationDraft.XText = "bad-value"; vm.ApplyAnnotationCoordinates();
        Assert.Equal("bad-value", vm.AnnotationDraft.XText); Assert.Contains("X", vm.AnnotationEditError); Assert.Equal(x, box.X);
        vm.AnnotationDraft.XText = "15.25"; vm.ApplyAnnotationCoordinates(); await vm.FlushAnnotationsAsync();
        Assert.Equal(15.25, box.X); Assert.Equal(y, box.Y); Assert.Equal(width, box.Width); Assert.Equal(height, box.Height);
        var saved = Assert.Single(client.Requests, r => r.Method == "annotations.save").Payload.GetProperty("boxes")[0];
        Assert.Equal(y, saved.GetProperty("y").GetDouble()); Assert.Equal(box.Id, saved.GetProperty("id").GetString());
        vm.UndoAnnotation(); Assert.Equal(x, Assert.Single(vm.Boxes).X); await vm.FlushAnnotationsAsync();
    });

    [Fact]
    public void MissingModelFocusAndAnnotationSidebarUseActualWpfControls() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession(); await using var client = new RecordingClient(files);
        var page = new AiWorkspacePage(session, client, new()); var vm = page.ViewModel;
        var window = new Window { Content = page, Width = 1100, Height = 720, ShowInTaskbar = false, Left = -22000, Top = -22000 };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show(); await Initialize(vm); vm.TrainingDataset = files.Dataset;
            await vm.RunUiAsync(() => vm.StartTrainingAsync(false)); await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var input = Assert.IsType<TextBox>(page.FindName("TrainingModelInput")); Assert.True(input.IsKeyboardFocused || ReferenceEquals(FocusManager.GetFocusedElement(window), input));
            Assert.Equal("请先选择初始权重。", vm.TrainingModelError); Assert.Equal(3, ((TabControl)page.FindName("AiTabs")).SelectedIndex);
            Assert.Empty(vm.Tasks); Assert.DoesNotContain(client.Requests, r => r.Method == "training.start");
            Assert.Equal(new Thickness(14), ((ScrollViewer)page.FindName("AnnotationPropertiesScroll")).Padding);
            Assert.False(vm.HasSelectedAnnotation); vm.SelectedImage = vm.Images[0]; vm.SelectedBox = vm.Boxes[0]; Assert.True(vm.HasSelectedAnnotation);
        }
        finally { await page.DisposeAsync(); window.Close(); }
    });

    [Fact]
    public void RealStarterAndDatasetHandoffRemainIsolatedAndNeverStartTraining() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession(); await using var real = new AiWorkspaceClient();
        await using var client = new NoTrainingClient(real); var repository = Repository(); var yolo = Environment.GetEnvironmentVariable("VISIONSTUDIO_TEST_YOLO_ROOT") ?? Path.Combine(Directory.GetParent(repository)!.FullName, "YOLOStudio");
        var settings = new AiServiceSettings { YoloRoot = yolo, PythonPath = Path.Combine(yolo, ".venv/Scripts/python.exe"), DataHome = Path.Combine(files.Root, "data"), TransferRoot = Path.Combine(files.Root, "transfer"), ServiceScript = Path.Combine(repository, "tools/ai_workspace_service/service.py") };
        await using var vm = new AiWorkspaceViewModel(session, client, settings); await vm.ConnectAsync(); vm.TrainingModel = "keep-my-selection.pt";
        await vm.PrepareStarterExampleAsync(false); var projectId = vm.SelectedProject!.Id; Assert.Equal(12, vm.Images.Count); Assert.Equal(4, vm.Classes.Count);
        Assert.Equal(2,vm.SplitPreset);
        Assert.Contains("4", vm.StarterSplitLabel);
        vm.Grouping = "image"; Assert.Equal("4  :  1  :  1", vm.StarterSplitLabel);
        Assert.Equal(new[] { 2d/3, 1d/6, 1d/6 }, vm.SplitRatios());
        vm.SplitPreset=0; vm.ResetSplit(); Assert.Equal(2,vm.SplitPreset); Assert.Equal("batch",vm.Grouping);
        vm.SearchText = "does-not-match-the-sample";
        await vm.RefreshImagesAsync();
        Assert.Empty(vm.Images);
        await vm.PrepareStarterExampleAsync(false); Assert.Single(vm.Projects); Assert.Equal(projectId, vm.SelectedProject!.Id);
        Assert.Equal(12, vm.Images.Count);
        Assert.Empty(vm.SearchText);
        await vm.StartSlicesAsync(true);
        await Until(async () => { await vm.PollAsync(); return vm.CanUsePreparedDataset || vm.Tasks.Any(t => t.Kind == "dataset" && t.Status == "failed"); });
        Assert.True(vm.CanUsePreparedDataset, vm.Error + vm.DataPreparationStatus);
        var requested = false; vm.TrainingPageRequested += () => requested = true; vm.UsePreparedDatasetForTraining();
        Assert.True(requested); Assert.True(File.Exists(vm.TrainingDataset)); Assert.Equal("keep-my-selection.pt", vm.TrainingModel);
        Assert.Contains("未", vm.Status); Assert.Equal(0, client.TrainingRequests);
        var training = await client.CallAsync("training.list", new { project_id = projectId }); Assert.Empty(training.GetProperty("items").EnumerateArray());
        Assert.Empty(session.Nodes); Assert.False(session.HasChanges);
    });

    [Fact]
    public void EvaluationAndApplyUseTestInputsAndSeparateQualityFromFiltering() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession(); await using var client = new RecordingClient(files);
        await using var vm = new AiWorkspaceViewModel(session, client, new()); await Initialize(vm);
        vm.TestModelPath = files.Onnx; vm.EvaluationDataset = files.Dataset;
        vm.TestInputSizeText = "64"; vm.InputSizeText = "320"; vm.TestBatchText = "2";
        vm.ConfidenceText = "0.60"; vm.IouText = "0.37"; vm.MergeIouText = "0"; vm.MatchIouText = "0.65";
        vm.ClassIdsText = "0,1"; vm.NgClassesText = "1"; vm.NgCountText = "2";
        await vm.StartEvaluationAsync(false);
        var payload = Assert.Single(client.Requests, r => r.Method == "evaluation.start").Payload;
        var cfg = payload.GetProperty("config");
        Assert.Equal(.6, cfg.GetProperty("conf").GetDouble()); Assert.Equal(.37, cfg.GetProperty("iou").GetDouble());
        Assert.Equal(0, cfg.GetProperty("merge_iou").GetDouble());
        Assert.Equal(.65, payload.GetProperty("options").GetProperty("match_iou").GetDouble());
        Assert.Equal("0,1", cfg.GetProperty("class_ids").GetString()); Assert.Equal("1", cfg.GetProperty("ng_classes").GetString());
        Assert.Equal(64, cfg.GetProperty("imgsz").GetInt32());
        await Assert.ThrowsAsync<ArgumentException>(() => vm.StartEvaluationAsync(false, true));
        AiModelSelection? applied = null;
        vm.ApplyModelAsync = (item, _) => { applied = item; return Task.CompletedTask; };
        await vm.ApplyModelToNodeAsync(true, true);
        Assert.Equal(64, applied!.ImageSize); Assert.Equal(2, applied.BatchSize); Assert.Equal("0,1", applied.ClassIds);
        Assert.Equal(64, Assert.Single(client.Requests, r => r.Method == "deployment.inspect").Payload.GetProperty("image_size").GetInt32());
    });

    [Fact]
    public void AnalysisPageIgnoresLateHistoryAfterLeavingProject() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession(); await using var client = new RecordingClient(files);
        await using var vm = new AiWorkspaceViewModel(session, client, new()); await Initialize(vm);
        var pending = vm.RefreshAnalysisAsync();
        Assert.False(pending.IsCompleted);
        vm.SelectedProject = null;
        client.History.SetResult(JsonSerializer.SerializeToElement(new { items = new[] { new { id = "stale", status = "completed" } } }));
        await pending;
        Assert.Empty(vm.AnalysisRuns); Assert.Empty(vm.AnalysisRows);
        Assert.DoesNotContain(client.Requests, r => r.Method == "analysis.results");
    });

    [Fact]
    public void IncrementalTrainingRequiresExplicitPreviewApproval() => Sta(async () =>
    {
        using var files = new Files(); using var session = new EditorSession(); await using var client = new RecordingClient(files);
        await using var vm = new AiWorkspaceViewModel(session, client, new()); await Initialize(vm);
        vm.TrainingMode=1; vm.TrainingModel=files.Model; vm.TrainingDataset=files.Dataset;
        vm.InputSizeText="64"; vm.CandidateName="scratch-v2";
        await vm.StartTrainingAsync(false, text => { Assert.Contains(vm.CandidateName,text); return false; });
        Assert.DoesNotContain(client.Requests,r=>r.Method=="candidate.launch");
        await vm.StartTrainingAsync(false, text => text.Contains("scratch-v2"));
        var sent=Assert.Single(client.Requests,r=>r.Method=="candidate.launch").Payload;
        Assert.Equal("frozen",sent.GetProperty("confirm").GetString());
        Assert.False(sent.GetProperty("config").GetProperty("allow_download").GetBoolean());
        Assert.DoesNotContain(client.Requests,r=>r.Method is "training.start" or "training.resume");
    });

    [Fact]
    public void ReviewButtonsSubmitHumanTruthAndNeverTrainOnClick() => Sta(async () =>
    {
        using var files = new Files();
        using var session = new EditorSession();
        await using var client = new RecordingClient(files) { ReviewFixture = true };
        client.History.SetResult(JsonSerializer.SerializeToElement(new
        {
            items = new[] { new { id = "demo", status = "completed", kind = "inference" } }
        }));
        await using var page = new AiWorkspacePage(session, client, new());
        var vm = page.ViewModel;
        var window = new Window { Content = page, Width = 1100, Height = 800, Left = -24000, Top = -24000, ShowInTaskbar = false };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show();
            await Initialize(vm);
            ((TabItem)page.FindName("AnalysisTab")).IsSelected = true;
            await Until(() => Task.FromResult(vm.ReviewReady && vm.AnalysisPath.Length > 0));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var ok = (Button)page.FindName("ReviewAsOk");
            var ng = (Button)page.FindName("ReviewAsNg");
            var queue = (Button)page.FindName("QueueReview");
            var text = VisionPlatform.Editor.Wpf.Localization.UiText.Current;
            Assert.True(ok.IsVisible);
            Assert.Equal(text["AiConfirmOverkill"],ok.Content);
            Assert.Equal(text["AiRejectCorrect"],ng.Content);
            Assert.False(queue.IsEnabled);
            await Assert.ThrowsAsync<InvalidOperationException>(() => vm.SubmitReviewAsync("queue"));
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Task.FromResult(queue.IsEnabled));
            queue.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Task.FromResult(!queue.IsEnabled));

            vm.AnalysisFilterKey = "miss";
            await Until(() => Task.FromResult(vm.ReviewReady && ng.Content.Equals(text["AiConfirmMiss"])));
            Assert.Equal(text["AiAcceptCorrect"],ok.Content);
            ng.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(vm.CanQueueReview); // human NG has no boxes yet
            Assert.Equal(text["ReviewNeedsBoxes"],vm.ReviewQueueHint);
            vm.AnalysisFilterKey = "pending";
            await Until(() => Task.FromResult(vm.ReviewReady && ng.Content.Equals(text["ReviewNg"])));
            Assert.Equal(text["ReviewOk"],ok.Content);
            Assert.False(queue.IsEnabled);
            var actions = client.Requests.Where(r=>r.Method=="review.save").Select(r=>r.Payload.GetProperty("action").GetString());
            Assert.Equal(new [] {"OK","queue","NG"}, actions);
            Assert.DoesNotContain(client.Requests, r=>r.Method=="training.start" || r.Method=="candidate.launch");
            Assert.Empty(vm.Error);
        }
        finally { window.Close(); }
    });

    private static async Task Initialize(AiWorkspaceViewModel vm) { await vm.ConnectAsync(); vm.SelectedProject = vm.Projects[0]; await Until(() => Task.FromResult(vm.Images.Count == 1)); }
    private static async Task Until(Func<Task<bool>> predicate) { var clock = System.Diagnostics.Stopwatch.StartNew(); while (!await predicate()) { if (clock.Elapsed.TotalSeconds > 30) throw new TimeoutException(); await Task.Delay(40); } }
    private static void Sta(Func<Task> body)
    {
        Exception? failure = null; var thread = new Thread(() => { var dispatcher = Dispatcher.CurrentDispatcher; SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher)); dispatcher.BeginInvoke(new Action(async () => { try { await body(); } catch (Exception ex) { failure = ex; } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } })); Dispatcher.Run(); });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); Assert.True(thread.Join(TimeSpan.FromSeconds(80))); if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private static string Repository() { var directory = new DirectoryInfo(AppContext.BaseDirectory); while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "VisionPlatform.sln"))) directory = directory.Parent; return directory?.FullName ?? throw new DirectoryNotFoundException(); }
    private sealed class Files : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "v5fix-" + Guid.NewGuid().ToString("N")[..8]);
        public string Model => Path.Combine(Root, "validation-only.pt"); public string Dataset => Path.Combine(Root, "data.yaml"); public string Onnx => Path.Combine(Root, "validation-only.onnx"); public string Image => Path.Combine(Root, "sample.png");
        public Files() { Directory.CreateDirectory(Root); File.WriteAllText(Model, "client-validation-only"); File.WriteAllText(Dataset, "names: [defect]\n"); File.WriteAllText(Onnx, "client-validation-only"); File.Copy(Path.Combine(Repository(), "AIExamples/starter-v1/source-01.png"), Image); }
        public void Dispose() { var full = Path.GetFullPath(Root); if (!full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("v5fix-")) throw new InvalidOperationException("Fixture path guard"); Directory.Delete(full, true); }
    }
    private sealed class RecordingClient(Files files) : IAiWorkspaceClient
    {
        public bool ReviewFixture { get; init; }
        public TaskCompletionSource<JsonElement> History { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(string Method, JsonElement Payload)> Requests { get; } = [];
        public bool IsRunning { get; private set; } public AiServiceSettings Settings { get; private set; } = new();
        public event EventHandler<AiServiceEvent>? EventReceived { add { } remove { } }
        public Task StartAsync(AiServiceSettings settings, CancellationToken ct = default) { Settings = settings; IsRunning = true; return Task.CompletedTask; }
        public Task<JsonElement> CallAsync(string method, object? payload = null, CancellationToken ct = default)
        {
            Requests.Add((method, JsonSerializer.SerializeToElement(payload ?? new { })));
            if (method == "analysis.runs") return History.Task;
            if (ReviewFixture)
            {
                var args = Requests[^1].Payload;
                var index = args.TryGetProperty("index", out var value) ? value.GetInt32() : 0;
                var action = args.TryGetProperty("action", out var act) ? act.GetString() : "";
                object? reviewResponse = method switch
                {
                    "hello" => new { workspace_id = "test", capabilities = new[] { "industrial_evaluation_v2", "review" } },
                    "analysis.results" => new { total = 3, items = new[] {"overkill","miss","pending"}
                        .Select((outcome, index) => new { index, name = $"review-{index}", outcome, unit = "image" }) },
                    "analysis.detail" => new { predicted_quality = new[] {"NG","OK",""}[index],
                        ground_truth_quality = new[] {"OK","NG",""}[index] },
                    "analysis.preview" => new { path = files.Image, width = 320, height = 240 },
                    "review.get" => new { revision = "", latest = new { } },
                    "review.save" => new { revision = action, latest = new { quality = index==0 ? "OK" : "NG",
                        use = action=="queue" ? "train" : "" } },
                    _ => null
                };
                if (reviewResponse != null) return Task.FromResult(JsonSerializer.SerializeToElement(reviewResponse));
            }
            object response = method switch
            {
                "deployment.inspect" when File.Exists(Path.Combine(Path.GetDirectoryName(files.Onnx)!, "deployment.json")) =>
                    new { deployment = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(Path.GetDirectoryName(files.Onnx)!, "deployment.json"))) },
                "hello" => new { workspace_id = "fixture-workspace", capabilities = new[] { "industrial_evaluation_v2" } }, "projects.list" => new { items = new[] { new { id = "fixture-project", name = "独立测试" } } },
                "context.select" => new { settings = new { } }, "classes.list" => new { items = new[] { new { class_id = 0, name = "测试斑块", color = "#2C7BE5" } } },
                "examples.starter.prepare" => new { project = new { id = "fixture-project" }, recommended = new { tile_width=128, tile_height=128, overlap=.25 } },
                "images.list" => new { total = 1, items = new[] { new { id = "fixture-image", filename = "sample.png", managed_absolute = files.Image, width = 320, height = 240 } } },
                "annotations.get" => new { revision = "initial", boxes = new[] { new { id = "preserve-original-id", class_id = 0, x = 12.1234567890123, y = 15.9876543210987, w = 31.123456789, h = 24.987654321 } } },
                "preview" => new { path = files.Image, width = 320, height = 240 }, "annotations.save" => new { revision = Guid.NewGuid().ToString() },
                "candidate.preview" or "candidate.launch" => new { task_id=method, status="waiting" },
                "tasks.list" when Requests.Any(r=>r.Method=="candidate.preview") => new { items=new object[] {
                    new {task_id="candidate.preview",status="completed",result=new {token="frozen",
                        stats=new {splits=new { train=2 },classes=new { scratch=1 },skipped=new { }}}},
                    new {task_id="candidate.launch",status="completed",result=new {task_id="training-child"}}
                }},
                "evaluation.start" or "training.start" or "training.resume" => new { task_id = "original-task", status = "recording-only" }, _ => new { items = Array.Empty<object>() }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(response));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class NoTrainingClient(IAiWorkspaceClient inner) : IAiWorkspaceClient
    {
        public int TrainingRequests; public bool IsRunning => inner.IsRunning; public AiServiceSettings Settings => inner.Settings;
        public event EventHandler<AiServiceEvent>? EventReceived { add => inner.EventReceived += value; remove => inner.EventReceived -= value; }
        public Task StartAsync(AiServiceSettings s, CancellationToken ct = default) => inner.StartAsync(s, ct);
        public Task<JsonElement> CallAsync(string method, object? payload = null, CancellationToken ct = default) { if (method is "training.start" or "training.resume" or "candidate.launch") { TrainingRequests++; throw new InvalidOperationException("Real training forbidden in acceptance tests."); } return inner.CallAsync(method, payload, ct); }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using VisionPlatform.AI;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.AI;
using VisionPlatform.Editor.Wpf.Localization;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class AiLocalizationTests
{
    [Fact]
    public void ReviewAndModelHistoryRelabelWithoutRefetchOrDraftLoss() => Sta(async () =>
    {
        var client = new RecordedReview();
        using var session = new EditorSession();
        await using var vm = new AiWorkspaceViewModel(session, client, new());
        await vm.ConnectAsync();
        vm.SelectedProject = Assert.Single(vm.Projects);
        await vm.RefreshAnalysisAsync();
        Assert.Empty(vm.Error);
        var run = Assert.Single(vm.AnalysisRuns);
        var row = Assert.Single(vm.AnalysisRows);
        Assert.Equal("running", vm.SelectedProject!.Name);
        Assert.Equal("completed", run.Status);
        Assert.Contains("已完成", run.LocalizedLabel);
        Assert.Contains("验收集", run.LocalizedLabel);
        Assert.Contains("operator.onnx", run.LocalizedLabel);
        Assert.Contains("人工复判", vm.ReviewHistory);
        Assert.Contains("加入改进样本", vm.ReviewHistory);
        Assert.Contains("训练集", vm.ReviewStatus);
        Assert.Contains("queue · operator", vm.ReviewHistory);
        Assert.DoesNotContain("unknown", vm.AnalysisDecision);
        vm.ReviewReason = "operator 自定 queue";
        var calls = client.Requests;
        UiText.Current.SetLanguage("en-US");
        Assert.Contains("Completed", run.LocalizedLabel);
        Assert.Contains("Operator review", vm.ReviewHistory);
        Assert.Contains("Add to improvement set", vm.ReviewHistory);
        Assert.Contains("Training set", vm.ReviewStatus);
        Assert.Contains("Unknown", vm.AnalysisDecision);
        Assert.Equal("operator 自定 queue", vm.ReviewReason);
        Assert.Same(row, vm.SelectedAnalysisRow);
        Assert.Same(run, vm.SelectedAnalysisRun);
        UiText.Current.SetLanguage("zh-CN");
        Assert.Equal("operator 自定 queue", vm.ReviewReason);
        Assert.Equal(calls, client.Requests);
        Assert.Contains("人工复判", vm.ReviewStatus);
        Assert.Equal("running", vm.SelectedProject.Name);
    });

    [Fact]
    public void OnlyKnownMetadataIsTranslatedAndStoredCodesStayUnchanged() => Sta(() =>
    {
        var task = new AiTaskItem("job", "dataset", "running", 1, 5, "customer name", "");
        var label = new TextBlock { DataContext = task };
        label.SetBinding(TextBlock.TextProperty, (System.Windows.Data.MultiBinding)
            new AiTextExtension("Status").ProvideValue(null!));
        Assert.Equal("进行中", label.Text);
        const string change = "ModelPath  operator.onnx → dataset.onnx";
        Assert.Equal("ONNX 模型  operator.onnx → dataset.onnx", AiDisplay.DeploymentDifferences(change));
        Assert.Equal("进行中", AiDisplay.Token(task.Status));
        Assert.Contains("数据集生成", AiDisplay.TaskProgress(task));
        Assert.Equal("未登记-value", AiDisplay.Token("未登记-value"));
        Assert.Equal("验收集", AiDisplay.Token("test"));
        Assert.Equal("百分位拉伸", AiDisplay.Token("percentile"));
        const string history = "evaluation · completed · 2026 · dataset · test";
        Assert.Equal("模型评估 · 已完成 · 2026 · dataset · test", AiDisplay.History(history));
        UiText.Current.SetLanguage("en-US");
        Assert.Equal("Running", label.Text);
        Assert.Equal("Model Path  operator.onnx → dataset.onnx", AiDisplay.DeploymentDifferences(change));
        Assert.Equal("Running", AiDisplay.Token(task.Status));
        Assert.Equal("Acceptance set", AiDisplay.Token("test"));
        Assert.Contains("Dataset generation", AiDisplay.TaskProgress(task));
        Assert.Equal("running", task.Status);
        Assert.Equal("dataset", task.Kind);
        Assert.True(task.Active);
        Assert.Equal("customer name",task.Message);
        return Task.CompletedTask;
    });

    private static void Sta(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                var language = UiText.Current.Language;
                try { UiText.Current.SetLanguage("zh-CN"); await body(); }
                catch (Exception ex) { failure = ex; }
                finally { UiText.Current.SetLanguage(language); dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class RecordedReview : IAiWorkspaceClient
    {
        public event EventHandler<AiServiceEvent>? EventReceived { add { } remove { } }
        public AiServiceSettings Settings { get; private set; } = new();
        public bool IsRunning { get; private set; }
        public int Requests { get; private set; }
        public Task StartAsync(AiServiceSettings settings, CancellationToken cancellationToken = default)
        {
            Settings = settings;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task<JsonElement> CallAsync(string method, object? payload = null, CancellationToken cancellationToken = default)
        {
            Requests++;
            object data = method switch
            {
                "hello" => new { workspace_id = "fixture", capabilities = new[] { "industrial_evaluation_v2", "review" } },
                "projects.list" => new { items = new[] { new { id = "project", name = "running" } } },
                "analysis.runs" => new { items = new[] { new { id = "2026-04-001", model = "operator.onnx", dataset = "queue", split = "test", status = "completed", kind = "evaluation", created_at = "2026-04-14" } } },
                "analysis.results" => new { total = 1, items = new[] { new { name = "running", unit = "image", index = 0, batch = "completed", outcome = "pending" } } },
                "analysis.detail" => new { predicted_quality = "NG", ground_truth_quality = "unknown" },
                "review.get" => new
                {
                    latest = new { quality = "OK", use = "train" }, queue_count = 1,
                    history = new[] { new { time = "2026-04-14", source = "operator", action = "queue", quality = "OK", reason = "queue · operator" } }
                },
                _ => new { items = Array.Empty<object>() }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(data));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

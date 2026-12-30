using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VisionPlatform.AI;
using VisionPlatform.Contracts.Deployment;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.AI;
using VisionPlatform.Editor.Wpf.Localization;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class WorkspaceSetupTests
{
    [Fact]
    public void DiagnoseUsesLocalFilesOnlyAndKeepsConnectedPathsAcrossSetupAndRestart() => Sta(async () =>
    {
        using var fixture = new Fixture();
        var store = new AiServiceSettingsStore(fixture.Root);
        using var session = new EditorSession();
        var client = new FakeClient();
        await using var vm = new AiWorkspaceViewModel(session, client, fixture.Settings with { PythonPath = "" });
        vm.SaveSettingsAsync = settings => store.SaveAsync(settings);
        await vm.InitializeAsync();
        Assert.False(vm.HasPython);
        Assert.NotEmpty(vm.LocalProblem);
        await vm.DiagnoseAsync();
        Assert.Empty(vm.LocalProblem);
        Assert.Equal(fixture.Settings.PythonPath, vm.PythonPath);
        Assert.EndsWith("yolo26n.pt", vm.TrainingModel);
        Assert.False(client.IsRunning);
        Assert.Empty(client.Requests);
        Assert.False(Directory.Exists(vm.DataHome));
        Assert.False(Directory.Exists(vm.TransferRoot));
        vm.PythonPath = fixture.File("manual/other-python.exe");
        vm.ChooseSource(fixture.Root);
        await vm.DiagnoseAsync();
        Assert.EndsWith("other-python.exe", vm.PythonPath);
        await vm.ConnectAsync();
        var saved = client.Settings;
        await vm.DisconnectAsync();
        vm.ApplyTrainingMachineConfiguration(new MachineConfiguration
        {
            TrainingEnabled = true, TrainingPython = fixture.Settings.PythonPath, TrainingRoot = fixture.Root
        });
        Assert.Equal(saved.PythonPath, vm.PythonPath);
        Assert.Equal(saved, await store.LoadAsync());
        Assert.Equal(78000, saved.RequestTimeoutMilliseconds);
        Assert.DoesNotContain(client.Requests, method => method is "training.start" or "training.resume");
    });

    [Fact]
    public void EnvironmentIsLockedDuringHandshakeAndLinkedToTheConfirmedHome() => Sta(async () =>
    {
        using var fixture = new Fixture();
        using var session = new EditorSession();
        var delay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeClient { Ready = delay.Task };
        await using var vm = new AiWorkspaceViewModel(session, client, fixture.Settings);
        var connect = vm.ConnectAsync();
        Assert.False(vm.CanEditEnvironment);
        vm.DataHome = Path.Combine(fixture.Root, "other");
        vm.PythonPath = "other.exe";
        delay.SetResult();
        await connect;
        Assert.False(vm.CanEditEnvironment);
        Assert.Contains("1", vm.EnvironmentSummary);
        Assert.Null(vm.SelectedProject);
        vm.DataHome = Path.Combine(fixture.Root, "another");
        vm.YoloRoot = vm.TransferRoot = vm.ServiceScript = "incorrect";
        Assert.Equal(client.Settings, fixture.Settings);
        Assert.Equal(client.Settings.DataHome, vm.DataHome);
        Assert.Equal(client.Settings.YoloRoot, vm.YoloRoot);
        Assert.Equal(client.Settings.PythonPath, vm.PythonPath);
        Assert.Equal(client.Settings.TransferRoot, vm.TransferRoot);
        Assert.Equal(client.Settings.ServiceScript, vm.ServiceScript);
        vm.SelectedProject = Assert.Single(vm.Projects);
        AiProjectSelection? link = null;
        vm.LinkProjectAsync = selected => { link = selected; return Task.CompletedTask; };
        await vm.LinkProjectToInspectionAsync();
        Assert.Equal(client.Settings.DataHome, link!.DataHome);
        Assert.Equal(client.Id, link.WorkspaceId);
        Assert.Equal("p", link.ProjectId);
        await vm.DiagnoseAsync();
        Assert.Contains("diagnostics", client.Requests);
        await vm.DisconnectAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(vm.LinkProjectToInspectionAsync);
        Assert.True(vm.CanEditEnvironment);
        Assert.Empty(vm.Projects);
        Assert.Null(vm.SelectedProject);
    });

    [Fact]
    public void DisconnectChecksOtherProjectsAndProtectsDraftsWithoutCancellingTasks() => Sta(async () =>
    {
        using var fixture = new Fixture();
        using var session = new EditorSession();
        var client = new FakeClient { BusyMethod = "tasks.list" };
        await using var vm = new AiWorkspaceViewModel(session, client, fixture.Settings);
        await vm.ConnectAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(vm.DisconnectAsync);
        client.BusyMethod = "training.list";
        await Assert.ThrowsAsync<InvalidOperationException>(vm.DisconnectAsync);
        client.BusyMethod = null;
        vm.AnnotationDraft.XText = "12";
        await Assert.ThrowsAsync<InvalidOperationException>(vm.DisconnectAsync);
        Assert.True(vm.IsConnected);
        Assert.Equal(0, client.Disconnects);
        Assert.DoesNotContain("training.stop", client.Requests);
        Assert.DoesNotContain("tasks.cancel", client.Requests);
        vm.AnnotationDraft.Load(null);
        await vm.DisconnectAsync();
        Assert.False(vm.IsConnected);
        Assert.Equal(1, client.Disconnects);
    });

    [Fact]
    public void ReconnectClearsPreviousContextAndDropsDelayedOldWorkspaceResponses() => Sta(async () =>
    {
        using var fixture = new Fixture();
        using var session = new EditorSession();
        var client = new FakeClient();
        await using var vm = new AiWorkspaceViewModel(session, client, fixture.Settings);
        await vm.ConnectAsync();
        vm.SelectedProject = Assert.Single(vm.Projects);
        vm.Models.Add(new("m", "A", "A.onnx", "", "", "", ""));
        vm.SelectedModel = vm.Models[0];
        vm.TestModelPath = "A.onnx";
        vm.TrainingDataset = "A.yaml";
        var delay = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Delay = delay.Task;
        var oldList = vm.RefreshProjectsAsync();
        await vm.DisconnectAsync();
        Assert.Empty(vm.Models);
        Assert.Null(vm.SelectedModel);
        Assert.Empty(vm.TestModelPath);
        Assert.Empty(vm.TrainingDataset);
        client.Delay = null;
        client.Id = "B";
        vm.DataHome = Path.Combine(fixture.Root, "new-data");
        await vm.ConnectAsync();
        delay.SetResult(JsonSerializer.SerializeToElement(new { items = new[] { new { id = "z", name = "A" } } }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldList);
        Assert.Equal("B", Assert.Single(vm.Projects).Name);
        Assert.Equal("B", vm.WorkspaceId);
        Assert.Equal(vm.DataHome, client.Settings.DataHome);
    });

    [Fact]
    public void MismatchedHandshakeDoesNotSaveAndLostConnectionProtectsDirtyWorkspace() => Sta(async () =>
    {
        using var fixture = new Fixture();
        using var session = new EditorSession();
        var client = new FakeClient { HomeOverride = Path.Combine(fixture.Root, "wrong") };
        await using var vm = new AiWorkspaceViewModel(session, client, fixture.Settings);
        var saves = 0;
        vm.SaveSettingsAsync = _ => { saves++; return Task.CompletedTask; };
        await Assert.ThrowsAsync<InvalidOperationException>(vm.ConnectAsync);
        Assert.False(client.IsRunning);
        Assert.True(vm.CanEditEnvironment);
        Assert.Equal(0, saves);
        client.HomeOverride = null;
        await vm.ConnectAsync();
        vm.SelectedProject = Assert.Single(vm.Projects);
        vm.AnnotationDraft.XText = "1.2";
        client.IsRunning = false;
        await vm.PollAsync();
        Assert.False(vm.IsConnected);
        Assert.False(vm.CanEditEnvironment);
        client.Id = "another";
        await Assert.ThrowsAsync<InvalidOperationException>(vm.ConnectAsync);
        Assert.Equal(1, saves);
        client.Id = "A";
        await vm.ConnectAsync();
        Assert.Equal("1.2", vm.AnnotationDraft.XText);
        Assert.True(vm.IsConnected);
    });

    [Fact]
    public void DeploymentCannotFollowANewNodeWhileAwaitingVerification() => Sta(async () =>
    {
        using var fixture = new Fixture();
        using var session = new EditorSession();
        var client = new FakeClient();
        await using var vm = new AiWorkspaceViewModel(session, client, fixture.Settings);
        await vm.ConnectAsync();
        vm.SelectedProject = Assert.Single(vm.Projects);
        vm.SelectedModel = new("m", "model", fixture.File("export/model.onnx"), "", "", "", "");
        fixture.File("export/deployment.json");
        session.AddNode("YoloInference");
        var edits = 0;
        vm.ApplyModelAsync = (_, _) => { edits++; return Task.CompletedTask; };
        var verification = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Inspection = verification.Task;
        var apply = vm.DeployAsync(false);
        Assert.True(vm.IsBusy);
        Assert.False(vm.ConnectionIdle);
        session.AddNode("YoloInference");
        verification.SetResult(JsonSerializer.SerializeToElement(new { }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => apply);
        Assert.Equal(0, edits);
        Assert.True(vm.ConnectionIdle);
    });

    [Fact]
    public void ModelActionsFollowActualFilesNodeSelectionAndConnectionInWpf() => Sta(async () =>
    {
        using var fixture = new Fixture();
        using var session = new EditorSession();
        var client = new FakeClient();
        var page = new AiWorkspacePage(session, client, fixture.Settings);
        var vm = page.ViewModel;
        vm.ApplyModelAsync = (_, _) => Task.CompletedTask;
        var window = new Window { Content = page, Width = 1060, Height = 760, ShowInTaskbar = false, Left = -22000, Top = -22000 };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            window.Show();
            await vm.InitializeAsync();
            var fields = Assert.IsType<Grid>(page.FindName("EnvironmentFields"));
            Assert.True(fields.IsEnabled);
            await vm.ConnectAsync();
            vm.SelectedProject = Assert.Single(vm.Projects);
            var tabs = Assert.IsType<TabControl>(page.FindName("AiTabs"));
            tabs.SelectedIndex = 5;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(fields.IsEnabled);
            var deploy = Assert.IsType<Button>(page.FindName("DeployModel"));
            var test = Assert.IsType<Button>(page.FindName("UseModelForTest"));
            Assert.False(deploy.IsEnabled);
            Assert.False(test.IsEnabled);
            vm.SelectedModel = new("pt", "PT", fixture.File("models/trained.pt"), "", "", "", "");
            Assert.True(test.IsEnabled);
            Assert.True(vm.CanIncremental);
            Assert.False(deploy.IsEnabled);
            vm.SelectedModel = new("onnx", "ONNX", fixture.File("export/best.onnx"), "", "", "", "");
            Assert.False(vm.CanIncremental);
            Assert.False(deploy.IsEnabled);
            Assert.False(test.IsEnabled);
            Assert.Equal(UiText.Current["AiDeployContract"], vm.DeploymentHint);
            fixture.File("export/deployment.json");
            session.AddNode("LogicNot");
            window.UpdateLayout();
            Assert.True(deploy.IsEnabled);
            Assert.Equal(UiText.Current["CreateYOLODetectionNode"], deploy.Content);
            session.AddNode("YoloInference");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(UiText.Current["ApplyToCurrentYOLONode"], deploy.Content);
            Assert.False(vm.CanRollbackNode);
            Assert.True(test.IsEnabled);
            Assert.True(deploy.IsEnabled);
            await vm.DisconnectAsync();
            Assert.False(test.IsEnabled);
            Assert.False(deploy.IsEnabled);
            Assert.True(fields.IsEnabled);
            Assert.DoesNotContain("deployment.inspect", client.Requests);
        }
        finally { await page.DisposeAsync(); window.Close(); }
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
                try { await body(); }
                catch (Exception ex) { failure = ex; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("vf-setup-").FullName;
        public AiServiceSettings Settings { get; }
        public Fixture()
        {
            File("core/inference/service.py");
            File("models/pretrained/yolo26n.pt");
            Settings = new()
            {
                YoloRoot = Root, PythonPath = File(".venv/Scripts/python.exe"), ServiceScript = File("tools/service.py"),
                DataHome = Path.Combine(Root, "data"), TransferRoot = Path.Combine(Root, "transfer"), RequestTimeoutMilliseconds = 78000
            };
        }
        public string File(string name)
        {
            var path = Path.GetFullPath(name, Root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, "fake file for path checking only");
            return path;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    private sealed class FakeClient : IAiWorkspaceClient
    {
        public bool IsRunning { get; set; }
        public AiServiceSettings Settings { get; private set; } = new();
        public event EventHandler<AiServiceEvent>? EventReceived { add { } remove { } }
        public Task Ready { get; init; } = Task.CompletedTask;
        public Task<JsonElement>? Delay { get; set; }
        public Task<JsonElement>? Inspection { get; set; }
        public string? HomeOverride { get; set; }
        public string? BusyMethod { get; set; }
        public string Id { get; set; } = "A";
        public List<string> Requests { get; } = [];
        public int Disconnects { get; private set; }

        public async Task StartAsync(AiServiceSettings settings, CancellationToken cancellationToken = default)
        {
            Settings = settings;
            await Ready;
            IsRunning = true;
        }
        public Task<JsonElement> CallAsync(string method, object? payload = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(method);
            if (method == "projects.list" && Delay is not null) return Delay;
            if (method == "deployment.inspect" && Inspection is not null) return Inspection;
            object response = method switch
            {
                "hello" => new { workspace_id = Id, data_home = HomeOverride ?? Settings.DataHome },
                "projects.list" => new { items = new[] { new { id = "p", name = Id } } },
                _ when method == BusyMethod => new { items = new[] { new { status = "running", project_id = "other" } } },
                _ => new { items = Array.Empty<object>() }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(response));
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            Disconnects++;
            IsRunning = false;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

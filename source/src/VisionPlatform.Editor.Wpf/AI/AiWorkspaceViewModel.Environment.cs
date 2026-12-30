using System.IO;
using System.Text.Json;
using VisionPlatform.AI;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed partial class AiWorkspaceViewModel
{
    private AiServiceSettings _configuration;
    private string? _activeHome;
    private long _connectionEpoch;
    private bool _stopping, _recovering;
    private IReadOnlyList<string> _localProblems = [];
    public string YoloRoot { get => _configuration.YoloRoot; set => UpdateSettings(_configuration with { YoloRoot = value.Trim() }); }
    public string PythonPath { get => _configuration.PythonPath; set => UpdateSettings(_configuration with { PythonPath = value.Trim() }); }
    public string DataHome { get => _configuration.DataHome; set => UpdateSettings(_configuration with { DataHome = value.Trim() }); }
    public string TransferRoot { get => _configuration.TransferRoot; set => UpdateSettings(_configuration with { TransferRoot = value.Trim() }); }
    public string ServiceScript { get => _configuration.ServiceScript; set => UpdateSettings(_configuration with { ServiceScript = value.Trim() }); }
    public bool CanEditEnvironment => !IsConnected && !IsBusy && !_recovering && !_client.IsRunning;
    public bool ConnectionIdle => !IsBusy && !_disposed;
    public bool HasRoot => AiServiceSettings.HasEngine(YoloRoot);
    public bool HasPython => AiServiceSettings.HasInterpreter(PythonPath);
    public string ConnectionAction => T(IsBusy ? "AiSetupWait" : IsConnected ? "AiSetupDisconnect" : "ConnectWorkspace");
    public string DiagnosticAction => T(IsConnected ? "EnvironmentDiagnostics" : "AiSetupCheck");
    public string DiagnosticHint => T(IsConnected ? "EnvironmentDiagnostics" : "AiSetupCheckHint");
    public string LocalProblem => string.Join(Environment.NewLine, _localProblems.Select(UiText.Get));
    public string EnvironmentSummary => IsConnected ? ProjectPrompt + "　" + (_activeHome ?? DataHome) :
        string.Format(T("AiSetupSummary"), T(HasRoot ? "AiSetupFound" : "AiSetupMissing"),
            T(HasPython ? "AiSetupFound" : "AiSetupMissing"),
            !IsNewTraining || !File.Exists(TrainingModel) ? T("AiSetupOptional") : TrainingModelName);
    private string ProjectPrompt => Projects.Count == 0 ? T("AiStartFirstProject") :
        string.Format(T(HasProject ? "AiProjectCountActive" : "AiChooseFromProjects"), Projects.Count);
    private void NotifyEnvironment()
    {
        Notify(nameof(CanOperate));
        Notify(nameof(CanEditEnvironment));
        Notify(nameof(ConnectionIdle));
        Notify(nameof(ConnectionAction));
        Notify(nameof(DiagnosticAction));
        Notify(nameof(DiagnosticHint));
        Notify(nameof(ConnectionDescription));
        Notify(nameof(EnvironmentSummary));
        Notify(nameof(LocalProblem));
        NotifyDeployment();
    }

    private void UpdateSettings(AiServiceSettings settings)
    {
        if (!CanEditEnvironment || settings == _configuration) return;
        var engineChanged = settings.YoloRoot != YoloRoot;
        _configuration = settings;
        if (engineChanged) SuggestLocalWeights();
        _localProblems = [];
        foreach (var name in new[] { nameof(YoloRoot), nameof(PythonPath), nameof(DataHome), nameof(ServiceScript),
                     nameof(TransferRoot), nameof(EnvironmentSummary), nameof(LocalProblem) }) Notify(name);
    }

    internal void ChooseSource(string path)
    {
        YoloRoot = path;
        if (!HasPython && CanEditEnvironment)
        {
            var python = Path.Combine(path, ".venv", "Scripts", "python.exe");
            if (AiServiceSettings.HasInterpreter(python)) PythonPath = python;
        }
    }

    internal async Task CheckLocalAsync(bool detect)
    {
        if (!CanEditEnvironment) return;
        var original = _configuration;
        var result = await Task.Run(() =>
        {
            var paths = detect ? original.DetectLocal(AiServiceSettings.Discover()) : original;
            return (paths, problems: paths.Validate());
        }, _lifetime.Token);
        if (_disposed || !CanEditEnvironment || original != _configuration) return;
        UpdateSettings(result.paths);
        SuggestLocalWeights();
        _localProblems = result.problems;
        Notify(nameof(LocalProblem));
        Notify(nameof(EnvironmentSummary));
        Diagnostic = _localProblems.Count == 0 ? T("AiSetupLocal") : LocalProblem;
        if (detect) Status = Diagnostic;
    }

    public async Task DiagnoseAsync()
    {
        if (!IsConnected) { await CheckLocalAsync(true); return; }
        var result = await Call("diagnostics", new { include_gpu = true });
        Diagnostic = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    }

    public Task ConnectAsync() => Work(async () =>
    {
        if (IsConnected || _client.IsRunning) throw new InvalidOperationException(T("AiSetupLocked"));
        var settings = _configuration;
        var recovering = _recovering;
        Interlocked.Increment(ref _connectionEpoch);
        try
        {
            await _client.StartAsync(settings, _lifetime.Token);
            var hello = await _client.CallAsync("hello", null, _lifetime.Token);
            var id = AiJson.Text(hello, "workspace_id");
            var home = AiJson.Text(hello, "data_home");
            if (string.IsNullOrWhiteSpace(id) || _client.Settings != settings || !_client.IsRunning ||
                (recovering && id != WorkspaceId) ||
                (home.Length != 0 && (!Path.IsPathFullyQualified(home) ||
                    !Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)).Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.DataHome)), StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException(T("AiSetupWrongWorkspace"));
            _activeHome = home.Length == 0 ? _client.Settings.DataHome : home;
            _supportsReview = AiJson.Items(hello, "capabilities").Any(c => AiJson.Text(c) == "review");
            _supportsIndustrial = AiJson.Items(hello, "capabilities").Any(c => AiJson.Text(c) == "industrial_evaluation_v2");
            _workspaceId = id;
            Notify(nameof(WorkspaceId));
            _recovering = false;
            _localProblems = [];
            IsConnected = true;
            _poll.Start();
            SuggestLocalWeights();
            Diagnostic = AiJson.Text(hello, "message", "description");
            if (Diagnostic.Length == 0) Diagnostic = hello.ToString();
            if (recovering)
            {
                if (HasProject) await Call("context.select", ProjectPayload());
                await FlushAnnotationsAsync();
            }
            await RefreshProjectsAsync();
            if (SaveSettingsAsync is not null) await SaveSettingsAsync(settings);
            Status = ProjectPrompt + " " + T("AiConnectionReady");
        }
        catch
        {
            // A failed handshake must not strand an unlinked process or release a draft to a different database.
            if (!IsConnected && _client.IsRunning) await _client.DisconnectAsync(_lifetime.Token);
            throw;
        }
    });

    public Task DisconnectAsync() => Work(async () =>
    {
        if (!IsConnected) return;
        if (ReviewEditing || AnnotationDraft.HasChanges) throw new InvalidOperationException(T("AiSetupPending"));
        await FlushAnnotationsAsync();
        if (_annotationDirty) throw new InvalidOperationException(T("AiSetupPending"));
        // The selected project's task grid alone cannot protect tasks in other projects.
        foreach (var method in new[] { "tasks.list", "training.list" })
        {
            var list = await Call(method);
            if (AiJson.Items(list, "items").Any(row => AiJson.Text(row, "status") is "running" or "waiting" or "starting" or "stopping"))
                throw new InvalidOperationException(T("AiSetupRunning"));
        }
        _stopping = true;
        _poll.Stop();
        try
        {
            await _client.DisconnectAsync(_lifetime.Token);
            ResetConnection();
            Status = T("AiSetupOffline");
        }
        catch
        {
            if (!_client.IsRunning) HandleConnectionLoss();
            else _poll.Start();
            throw;
        }
        finally { _stopping = false; }
    });

    private void HandleConnectionLoss()
    {
        if (!IsConnected) return;
        _recovering = ReviewEditing || _annotationDirty || AnnotationDraft.HasChanges;
        ResetConnection();
        Status = T(_recovering ? "AiSetupRecovery" : "AiSetupExited");
    }

    private void ResetConnection()
    {
        Interlocked.Increment(ref _connectionEpoch);
        _poll.Stop();
        _activeHome = null;
        IsConnected = false;
        Diagnostic = T("AiNotConnected");
        if (_recovering) return;
        _workspaceId = "";
        Notify(nameof(WorkspaceId));
        _supportsReview = _supportsIndustrial = false;
        if (SelectedProject == null) ClearProjectModels();
        else SelectedProject = null;
        Projects.Clear();
        _completed.Clear();
        TrainingDataset = "";
        TrainingModel = "";
        SuggestLocalWeights();
        DatasetOutput = ExportDirectory = "";
        Notify(nameof(DatasetOutput));
        Notify(nameof(ExportDirectory));
    }
}

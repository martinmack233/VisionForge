using System.ComponentModel;
using System.IO;
using System.Text.Json;
using VisionPlatform.AI.Deployment;
using VisionPlatform.Editor.Core.Session;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed partial class AiWorkspaceViewModel
{
    private int _deploymentBackend;
    public int DeploymentBackend
    {
        get => _deploymentBackend;
        set { if (value is 0 or 1 && Set(ref _deploymentBackend, value)) NotifyDeployment(); }
    }
    internal readonly record struct ModelInput(string Dtype, int? Size, int? Batch)
    {
        public static ModelInput From(JsonElement data)
        {
            var input = AiJson.Field(data, "input");
            var dynamic = AiJson.Boolean(input, "dynamic");
            return new(AiJson.Text(input, "dtype"), dynamic ? null : (int?)AiJson.Optional(input, "height"),
                dynamic ? null : (int?)AiJson.Optional(input, "batch"));
        }

        public static ModelInput Read(string path)
        {
            if (!HasContract(path)) return default;
            try
            {
                var file = new FileInfo(Path.Combine(Path.GetDirectoryName(path)!, "deployment.json"));
                if (file.Length > 262144) return default;
                using var json = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
                return From(json.RootElement);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return default; }
        }
        public bool Incompatible => Dtype == "tensor(float16)" || Batch is > 1;
    }
    private ModelInput _selectedInput, _testInput;
    private string BackendHint(ModelInput input)
    {
        var format = input.Dtype switch { "tensor(float)" => "FP32", "tensor(float16)" => "FP16", _ => "" };
        var summary = format == "" ? "" : $"{format} · {input.Size?.ToString() ?? T("AiAutoDimension")} px · Batch {input.Batch?.ToString() ?? T("AiAutoDimension")}\n";
        return summary + T(DeploymentBackend == 1 ? "AiExternalNeedsComponent" :
            input.Incompatible || TestTiled ? "AiBuiltInIncompatible" : "AiBuiltInReady");
    }
    public string TestBackendHint => BackendHint(_testInput);
    public string ModelBackendHint => BackendHint(_selectedInput);
    private void SessionPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(IEditorSession.SelectedNode) or nameof(IEditorSession.IsBusy)
            or nameof(IEditorSession.ProjectPath) or nameof(IEditorSession.ProjectName))
            NotifyDeployment();
    }

    private void NotifyDeployment()
    {
        Notify(nameof(DeploymentAction));
        Notify(nameof(DeploymentHint));
        Notify(nameof(CanPickModel));
        Notify(nameof(CanTestSelectedModel));
        Notify(nameof(CanIncremental));
        Notify(nameof(CanInspectModel));
        Notify(nameof(CanDeploySelection));
        Notify(nameof(CanDeployTestModel));
        Notify(nameof(CanRollbackNode));
        Notify(nameof(TestBackendHint));
        Notify(nameof(ModelBackendHint));
        Notify(nameof(ModelWarning));
        Notify(nameof(TestModelWarning));
    }

    private static bool HasContract(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetExtension(path).Equals(".onnx", StringComparison.OrdinalIgnoreCase) && File.Exists(path) &&
        File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "deployment.json"));

    internal bool HasYoloTarget => Session.SelectedNode?.TypeId == "YoloInference";
    public string DeploymentAction => T(HasYoloTarget ? "ApplyToCurrentYOLONode" : "CreateYOLODetectionNode");
    public bool CanPickModel => CanOperate && HasProject && SelectedModel is { Exists: true };
    public bool CanIncremental => CanPickModel && Path.GetExtension(SelectedModel!.Path).Equals(".pt", StringComparison.OrdinalIgnoreCase);
    public bool CanInspectModel => CanPickModel && HasContract(SelectedModel!.Path);
    public bool CanTestSelectedModel => CanIncremental || CanInspectModel;
    public bool CanDeploySelection => CanInspectModel && !Session.IsBusy && ApplyModelAsync is not null &&
        (DeploymentBackend == 1 || (!_selectedInput.Incompatible && !TestTiled));
    public bool CanDeployTestModel => CanOperate && HasProject && TestBackend == "onnx" && HasContract(TestModelPath) &&
                                      !Session.IsBusy && ApplyModelAsync is not null &&
                                      (DeploymentBackend == 1 || (!_testInput.Incompatible && !TestTiled));
    public bool CanRollbackNode => CanOperate && !Session.IsBusy && _activeHome is not null && DeploymentHistory.HasHistory(Session, _activeHome);
    internal Task DeployAsync(bool testContext) => Work(() => ApplyModelToNodeAsync(!HasYoloTarget, testContext));
    internal Task RollbackAsync() => Work(RestoreModelAsync);
    public string DeploymentHint => SelectedModel switch
    {
        null => T("AiDeploySelect"),
        { Exists: false } => T("AiModelMissing"),
        { Kind: not "ONNX" } => T("AiDeployPt"),
        _ when !HasContract(SelectedModel.Path) => T("AiDeployContract"),
        _ when HasYoloTarget => string.Format(T("AiDeployTarget"), Session.SelectedNode!.NodeId),
        _ => T("AiDeployLocation")
    };

    private void ClearProjectModels()
    {
        SelectedModel = SelectedTestModel = null;
        Models.Clear();
        Classes.Clear();
        SelectedClass = null;
        TrainingHistory.Clear();
        DatasetPaths.Clear();
        History.Clear();
        _verifiedDeployment = default;
        _annotationUndo.Clear();
        TestModelPath = TestInputsText = EvaluationDataset = CompareOnnxPath = ExportModelPath = OutputFolder = DeploymentInfo = "";
        foreach (var name in new[] { nameof(TestInputsText), nameof(EvaluationDataset), nameof(CompareOnnxPath),
                     nameof(ExportModelPath), nameof(OutputFolder), nameof(TestModelDescription) }) Notify(name);
    }
}

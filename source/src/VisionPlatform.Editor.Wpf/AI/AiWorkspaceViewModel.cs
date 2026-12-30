using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using VisionPlatform.AI;
using VisionPlatform.Editor.Core.Common;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.AI;

/// <summary>Presentation/orchestration only. All database, image preparation, training and inference business work is delegated to YOLOStudio services.</summary>
public sealed partial class AiWorkspaceViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IAiWorkspaceClient _client;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _poll;
    private CancellationTokenSource? _saveCancellation;
    private Task _saveTask = Task.CompletedTask;
    private bool _busy, _connected, _disposed, _polling, _loadingAnnotations, _annotationDirty;
    private bool _refreshingProjects;
    private string? _newProjectName, _className;
    private string _status = "配置已有 Python 环境后连接 AI 工作区；普通视觉功能可独立使用。", _error = "", _workspaceId = "", _annotationRevision = "";
    private AiProjectItem? _project;
    private AiImageItem? _image;
    private AiClassItem? _class;
    private AiBox? _box;
    private AiModelItem? _model;
    private AiTaskItem? _task;
    private AiDetectionItem? _detection;
    private AiInferenceImageItem? _inferenceImage;
    private int _resultPage, _resultTotal;
    private string _previewPath = "", _annotationState = "尚未选择图片", _log = "", _diagnostic = "尚未连接", _deploymentInfo = "", _testSummary = "";
    private int _imageWidth, _imageHeight, _page, _total;
    private long _imageRequest, _logOffset;
    private string? _trainingTaskId, _inferenceTaskId;
    private JsonElement _verifiedDeployment;
    private readonly Stack<AiBox[]> _annotationUndo = new();
    private readonly SemaphoreSlim _annotationSaveGate = new(1, 1);
    private AiImageItem? _loadedImage;
    private string? _loadedProjectId;
    private long _annotationEditSerial;
    private readonly SemaphoreSlim _tileGate = new(1, 1);
    private long _tileVersion;
    private readonly HashSet<string> _completed = [];

    public AiWorkspaceViewModel(IEditorSession session, IAiWorkspaceClient client, AiServiceSettings settings)
    {
        Session = session; _client = client; _dispatcher = Dispatcher.CurrentDispatcher;
        _configuration = settings;
        SuggestLocalWeights();
        session.PropertyChanged += SessionPropertyChanged;
        _client.EventReceived += ServiceEvent;
        _poll = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, async (_, _) => await PollAsync(), _dispatcher);
        _poll.Stop();
        InitializeAnnotationEditor();
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
    }
    public IEditorSession Session { get; }
    public Func<AiProjectSelection, Task>? LinkProjectAsync { get; set; }
    private Func<AiModelSelection, bool, Task>? _applyModelAsync;
    public Func<AiModelSelection, bool, Task>? ApplyModelAsync
    {
        get => _applyModelAsync;
        set { if (Set(ref _applyModelAsync, value)) NotifyDeployment(); }
    }
    public Func<AiServiceSettings, Task>? SaveSettingsAsync { get; set; }
    public ObservableCollection<AiProjectItem> Projects { get; } = [];
    public ObservableCollection<AiImageItem> Images { get; } = [];
    public ObservableCollection<AiClassItem> Classes { get; } = [];
    public ObservableCollection<AiBox> Boxes { get; } = [];
    public ObservableCollection<AiModelItem> Models { get; } = [];
    public ObservableCollection<AiTaskItem> Tasks { get; } = [];
    public ObservableCollection<AiTaskItem> TrainingHistory { get; } = [];
    public ObservableCollection<AiMetricPoint> Metrics { get; } = [];
    public ObservableCollection<AiDetectionItem> Detections { get; } = [];
    public ObservableCollection<AiBox> DetectionBoxes { get; } = [];
    public ObservableCollection<AiClassItem> DetectionClasses { get; } = [];
    public ObservableCollection<AiBox> SliceBoxes { get; } = [];
    public ObservableCollection<AiInferenceImageItem> InferenceImages { get; } = [];
    public ObservableCollection<string> History { get; } = [];
    public ObservableCollection<string> DatasetPaths { get; } = [];
    public string NewProjectName { get => _newProjectName ?? UiText.Current["AiProjectDefaultName"]; set => _newProjectName = value; }
    public string SearchText { get; set; } = "";
    public string ReviewFilter { get; set; } = "全部";
    public IReadOnlyList<string> ReviewFilters { get; } = ["全部", "未检查", "已检查", "正常样本", "有标注"];
    public string BatchName { get; set; } = "";
    public string ClassName { get => _className ?? UiText.Current["AiClassDefaultName"]; set => _className = value; }
    public string ClassColor { get; set; } = "#D94A53";
    private string _tileWidth = "1024", _tileHeight = "1024", _tileOverlap = "0.15";
    public string TileWidthText { get => _tileWidth; set { if (Set(ref _tileWidth, value)) Notify(nameof(TestImagePlan)); } }
    public string TileHeightText { get => _tileHeight; set { if (Set(ref _tileHeight, value)) Notify(nameof(TestImagePlan)); } }
    public string OverlapText { get => _tileOverlap; set { if (Set(ref _tileOverlap, value)) Notify(nameof(TestImagePlan)); } }
    public string BoundaryMode { get; set; } = "末端对齐 / 小图零填充";
    public IReadOnlyList<string> BoundaryModes { get; } = ["末端对齐 / 小图零填充"];
    public string TileIndexText { get; set; } = "-1";
    private string _grouping = "batch";
    public string Grouping
    {
        get => _grouping;
        set { if (value is "batch" or "image" && Set(ref _grouping, value)) Notify(nameof(StarterSplitLabel)); }
    }
    public bool DatasetTiled { get; set; } = true;
    public string DatasetOutput { get; set; } = "";
    public string GrayMapping { get; set; } = "percentile";
    public IReadOnlyList<string> GrayMappings { get; } = ["percentile", "range"];
    public string GrayLowText { get; set; } = "1";
    public string GrayHighText { get; set; } = "99";
    public string GrayFixedLowText { get; set; } = "0";
    public string GrayFixedHighText { get; set; } = "65535";
    public string GammaText { get; set; } = "1";
    public string TrainingDataset { get => _trainingDataset; set { if (Set(ref _trainingDataset, value)) ClearTrainingError("Dataset"); } }
    public string TrainingModel
    {
        get => _trainingModel;
        set
        {
            if (!Set(ref _trainingModel, value)) return;
            _suggestedModel = null;
            ParentDescription = "";
            ClearTrainingError("Model");
            Notify(nameof(TrainingModelName));
            Notify(nameof(EnvironmentSummary));
        }
    }
    public string Device { get => _device; set { if (Set(ref _device, value)) ClearTrainingError("Settings"); } }
    public string EpochsText { get => _epochs; set { if (Set(ref _epochs, value)) TrainingOptionsChanged(); } }
    public string BatchText { get => _batch; set { if (Set(ref _batch, value)) TrainingOptionsChanged(); } }
    public string InputSizeText { get => _inputSize; set { if (Set(ref _inputSize, value)) TrainingOptionsChanged(); } }
    public string LearningRateText { get => _learningRate; set { if (Set(ref _learningRate, value)) ClearTrainingError("Settings"); } }
    public string Optimizer { get => _optimizer; set { if (Set(ref _optimizer, value)) ClearTrainingError("Settings"); } }
    public IReadOnlyList<string> Optimizers { get; } = ["auto", "SGD", "Adam", "AdamW", "RMSProp", "RAdam", "NAdam", "Adamax", "MuSGD"];
    private bool _useAmp = true;
    public bool UseAmp { get => _useAmp; set => Set(ref _useAmp, value); }
    public IReadOnlyList<string> TestBackends { get; } = ["onnx", "pt"];
    public string ConfidenceText { get; set; } = "0.25";
    public string IouText { get; set; } = "0.45";
    public string MergeIouText { get; set; } = "0.5";
    private bool _testTiled;
    private string _classIds = "";
    public bool TestTiled { get => _testTiled; set { if (Set(ref _testTiled, value)) { NotifyEvaluationModes(); NotifyDeployment(); Notify(nameof(TestImagePlan)); } } }
    public string ClassIdsText { get => _classIds; set { if (Set(ref _classIds, value)) NotifyEvaluationModes(); } }
    public bool CompareAvailable => TestBackend == "pt" && string.IsNullOrWhiteSpace(ClassIdsText);
    public bool OfficialAvailable => CompareAvailable && !TestTiled;
    private void NotifyEvaluationModes() { Notify(nameof(CompareAvailable)); Notify(nameof(OfficialAvailable)); }
    private string _testInputsText = "";
    private YoloImagePlan.Batch? _batchPreview;
    private CancellationTokenSource? _scanCancellation;
    private Task _scanTask = Task.CompletedTask;
    private int _scanCount;
    public string TestInputsText
    {
        get => _testInputsText;
        set
        {
            if (!Set(ref _testInputsText, value)) return;
            _scanCancellation?.Cancel();
            _batchPreview = null;
            _scanCount = 0;
            _scanTask = value.Length == 0 ? Task.CompletedTask : InspectImageInputsAsync(value);
            Notify(nameof(TestImagePlan));
        }
    }
    public string TestImagePlan => _batchPreview?.Summary(TestTiled, TileWidthText, TileHeightText, OverlapText) ??
        (TestInputsText.Length == 0 ? T("AiSizeWorkspace") : string.Format(T("AiBatchScanning"), _scanCount));
    private async Task InspectImageInputsAsync(string paths)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scanCancellation = cancellation;
        var token = cancellation.Token;
        var progress = new Progress<int>(count =>
        {
            if (token.IsCancellationRequested || _scanCancellation != cancellation) return;
            _scanCount = count;
            Notify(nameof(TestImagePlan));
        });
        try
        {
            await Task.Delay(180, token);
            if (paths != TestInputsText) return;
            var result = await Task.Run(() => YoloImagePlan.Scan(paths, token, progress), token);
            if (token.IsCancellationRequested || TestInputsText != paths) return;
            _batchPreview = result;
            Notify(nameof(TestImagePlan));
        }
        catch (OperationCanceledException) { }
        finally { if (_scanCancellation == cancellation) _scanCancellation = null; }
    }
    public string EvaluationDataset { get; set; } = "";
    public string CompareOnnxPath { get; set; } = "";
    public string ExportDirectory { get; set; } = "";
    public string ExportModelPath { get; set; } = "";
    public string ExportOpsetText { get; set; } = "17";
    public bool ExportDynamic { get; set; }
    public bool ExportHalf { get; set; }
    public string OutputFolder { get; private set; } = "";
    public string TestPreviewPath { get; private set; } = "";
    public int TestImageWidth { get; private set; }
    public int TestImageHeight { get; private set; }
    public string SlicePreviewPath { get; private set; } = "";
    public int SliceImageWidth { get; private set; }
    public int SliceImageHeight { get; private set; }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) NotifyEnvironment(); } }
    public bool IsConnected { get => _connected; private set { if (Set(ref _connected, value)) { NotifyEnvironment(); Notify(nameof(HasProject)); Notify(nameof(AnalysisPrompt)); } } }
    public bool CanOperate => IsConnected && !IsBusy;
    public bool HasProject => SelectedProject is not null && IsConnected;
    public bool HasRunningTasks => Tasks.Any(t => t.Active) || TrainingHistory.Any(t => t.Active);
    public string ConnectionDescription => IsConnected ? "AI 工作区已连接" : "AI 工作区未连接 · 普通检测仍可使用";
    private (string Kind, string Id)? _submittedTask;
    public string Status
    {
        get => _submittedTask is { } task ? AiDisplay.Format("Submitted", AiDisplay.Token(task.Kind), task.Id) : _status;
        private set
        {
            var submitted = _submittedTask.HasValue;
            _submittedTask = null;
            if (!Set(ref _status, value) && submitted) Notify(nameof(Status));
        }
    }
    public string Error { get => _error; private set => Set(ref _error, value); }
    public string Diagnostic { get => _diagnostic; private set => Set(ref _diagnostic, value); }
    public string WorkspaceId => _workspaceId;
    public string PageDescription => string.Format(UiText.Current["AiDatasetPage"], _page + 1, _total, Images.Count);
    private Func<string>? _annotationMessage;
    public string AnnotationState
    {
        get => _annotationMessage?.Invoke() ?? _annotationState;
        private set { _annotationMessage = null; _annotationState = value; Notify(nameof(AnnotationState)); }
    }
    private void AnnotationMessage(string key, params object[] args)
    {
        _annotationMessage = () => AiDisplay.Format(key, args);
        Notify(nameof(AnnotationState));
    }
    public string PreviewPath { get => _previewPath; private set => Set(ref _previewPath, value); }
    public int ImageWidth { get => _imageWidth; private set => Set(ref _imageWidth, value); }
    public int ImageHeight { get => _imageHeight; private set => Set(ref _imageHeight, value); }
    public string LogText { get => _log; private set => Set(ref _log, value); }
    public string DeploymentInfo { get => _deploymentInfo; private set => Set(ref _deploymentInfo, value); }
    public string TestSummary => SelectedInferenceImage is { } image
        ? AiDisplay.Format("Summary", AiDisplay.Quality(image.Quality), Detections.Count, image.ElapsedMilliseconds, image.SourcePath,
            image.ModelHash, image.TaskId, image.FrameId, AiDisplay.Token(image.SourceKind))
        : _testSummary;
    public string AnalysisText { get; private set; } = "尚未计算实际标注统计。";
    public string ResultPageDescription => string.Format(UiText.Current["AiResultPage"], _resultPage + 1, _resultTotal);
    public AiProjectItem? SelectedProject { get => _project; set { if (!_refreshingProjects && Set(ref _project, value)) { Notify(nameof(HasProject)); Notify(nameof(EnvironmentSummary)); NotifyDeployment(); TrainingContextError = ""; _projectChangeTask = RunUiAsync(ChangeProjectAsync); } } }
    public AiImageItem? SelectedImage { get => _image; set { if (Set(ref _image, value)) { SelectedBox = null; NotifyAnnotationAvailability(); _ = RunUiAsync(LoadImageAsync); } } }
    private bool _restoringClass;
    public bool EmptyClassTemplate { get; set; }
    public string DrawingClassHint => SelectedClass is { } item
        ? string.Format(T("AiDrawingClass"), item.Id, item.Name)
        : T(Classes.Count == 0 ? "AiNeedNewClass" : "AiChooseDrawingClass");
    public AiClassItem? SelectedClass
    {
        get => _class;
        set
        {
            if (!Set(ref _class, value)) return;
            Notify(nameof(DrawingClassHint));
            if (value is null) return;
            ClassName = value.Name; ClassColor = value.Color;
            Notify(nameof(ClassName)); Notify(nameof(ClassColor));
            if (!_restoringClass && IsConnected && SelectedProject is { } project && Classes.Contains(value))
                _ = RunUiAsync(async () => { await Call("classes.select", new { project_id = project.Id, class_id = value.Id }); });
        }
    }
    public AiBox? SelectedBox { get => _box; set { if (Set(ref _box, value)) ReloadAnnotationDraft(); } }
    public AiModelItem? SelectedModel
    {
        get => _model;
        set
        {
            if (!Set(ref _model, value)) return;
            Notify(nameof(ModelEvidence));
            _selectedInput = value is null ? default : ModelInput.Read(value.Path);
            if (value is not null) { ExportModelPath = value.Path; Notify(nameof(ExportModelPath)); }
            DeploymentInfo = "";
            NotifyDeployment();
        }
    }
    public AiTaskItem? SelectedTask { get => _task; set { if (Set(ref _task, value) && value?.Kind == "training") { _trainingTaskId = value.Id; _logOffset = 0; LogText = ""; } } }
    public AiDetectionItem? SelectedDetection { get => _detection; set => Set(ref _detection, value); }
    public AiInferenceImageItem? SelectedInferenceImage { get => _inferenceImage; set { if (Set(ref _inferenceImage, value) && value is not null) DisplayInferenceImage(value); } }
    public Func<JsonElement, Task>? PresentNativeTileAsync { get; set; }

    public Task InitializeAsync() { Status = T("AiEnvironmentHint"); return CheckLocalAsync(false); }
    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        Notify(nameof(NewProjectName));
        Notify(nameof(ClassName));
        Notify(nameof(PageDescription));
        Notify(nameof(ResultPageDescription));
        Notify(nameof(StarterInstructions));
        Notify(nameof(AnnotationImageDescription));
        Notify(nameof(TestModelDescription));
        Notify(nameof(TrainingModelName));
        Notify(nameof(SplitError));
        Notify(nameof(StarterSplitLabel));
        Notify(nameof(TrainingSummary));
        Notify(nameof(TrainingCoverage));
        Notify(nameof(ModelEvidence));
        NotifyDeployment();
        Notify(nameof(TestImagePlan));
        Notify(nameof(DrawingClassHint));
        Notify(nameof(TestSummary));
        Notify(nameof(Status));
        Notify(nameof(AnnotationState));
        Notify(nameof(DataPreparationStatus));
        Notify(nameof(ThresholdContext));
        Notify(nameof(SweepChanges));
        if (_sweepData.ValueKind == JsonValueKind.Object) PresentSweep(_sweepData, false);
        if (VersionParents is [{ Id: "" }]) UpdateParents([]);
        Notify(nameof(TestContractMessage));
        if (_comparisonData is { } comparison) PresentStudy(comparison.Result, comparison.Rows);
        NotifyEnvironment();
        RelocalizeAnalysis();
    }
    public void ApplyTrainingMachineConfiguration(VisionPlatform.Contracts.Deployment.MachineConfiguration configuration)
    {
        if (!CanEditEnvironment) throw new InvalidOperationException(T("AiSetupLocked"));
        if (!configuration.TrainingEnabled) { Status = "可选训练工作区未启用；核心和独立AI检测可继续使用。已有数据和配置没有删除。"; return; }
        if (HasRoot && HasPython) { Status = T("AiSetupReviewConfig"); return; }
        UpdateSettings(_configuration.DetectLocal(new AiServiceSettings { YoloRoot = configuration.TrainingRoot, PythonPath = configuration.TrainingPython }));
        Status = "已带入本机训练环境；请显式连接。数据目录保持原值，未访问数据库或启动任务。";
    }
    public async Task RunUiAsync(Func<Task> operation)
    {
        var generation = _projectGeneration;
        try { Error = ""; await operation(); }
        catch (OperationCanceledException) { if (generation == _projectGeneration) Status = "操作已取消。"; }
        catch (Exception ex)
        {
            if (generation != _projectGeneration) return;
            Error = ex.GetBaseException().Message; Status = "操作未完成，请检查提示。";
        }
    }
    private async Task Work(Func<Task> operation)
    { if (IsBusy) return; IsBusy = true; try { await operation(); } finally { IsBusy = false; } }
    private object ProjectPayload() => new { project_id = RequireProject() };
    private string RequireProject() => SelectedProject?.Id ?? throw new InvalidOperationException("请先选择 AI 项目。");
    private async Task<JsonElement> Call(string method, object? payload = null, CancellationToken? cancellation = null)
    {
        if (!IsConnected || _stopping) throw new InvalidOperationException(T("AiUseConnection"));
        var epoch = _connectionEpoch;
        try
        {
            var result = await _client.CallAsync(method, payload, cancellation ?? _lifetime.Token);
            if (epoch != _connectionEpoch || !IsConnected || _stopping || _disposed) throw new OperationCanceledException();
            return result;
        }
        catch (Exception) when (epoch != _connectionEpoch || _disposed) { throw new OperationCanceledException(); }
    }
    public async Task RefreshProjectsAsync()
    {
        var result = await Call("projects.list"); var previous = SelectedProject?.Id;
        // Replacing the items temporarily clears the ComboBox selection. Only an
        // actual project change should reset the gallery and annotation context.
        _refreshingProjects = true;
        try
        {
            AiJson.Replace(Projects, AiJson.Items(result, "items").Select(p =>
                new AiProjectItem(AiJson.Text(p, "id"), AiJson.Text(p, "name"))));
        }
        finally { _refreshingProjects = false; }
        var retained = Projects.FirstOrDefault(p => p.Id == previous);
        Notify(nameof(EnvironmentSummary));
        if (retained is null) { SelectedProject = null; return; }
        _project = retained;
        Notify(nameof(SelectedProject));
    }
    public async Task CreateProjectAsync()
    { var response = await Call("projects.create", new { name = NewProjectName, empty_classes = EmptyClassTemplate }); await RefreshProjectsAsync(); SelectedProject = Projects.FirstOrDefault(p => p.Id == AiJson.Text(AiJson.Field(response, "project"), "id")); }
    internal event Action? ProjectContextLoaded;
    private async Task ChangeProjectAsync()
    {
        var generation = ++_projectGeneration;
        if (ReviewEditing) { _beforeReview=null; await EndReviewEditAsync(false); }
        if (IsIncremental) { TrainingModel=""; TrainingDataset=""; }
        TrainingMode=0; CandidateName=""; ParentDescription="";
        _starterSplit = false;
        ResetSplit();
        _writingReport?.Cancel(); ExportedWorkbook=null;
        ClearStudies();
        ProjectTaskId=null;
        Tasks.Clear(); SelectedTask = null; _modelSelectionRevision++; _testModelHash = "";
        _inferenceTaskId = _analysisTask = _analysisRun = null;
        _resultPage = 0; SelectedInferenceImage = null; DetectionClasses.Clear(); InferenceImages.Clear(); DetectionBoxes.Clear(); TestPreviewPath = ""; _testSummary = ""; Notify(nameof(TestSummary));
        Notify(nameof(TestPreviewPath)); ResetAnalysis();
        await FlushAnnotationsAsync();
        if (generation != _projectGeneration) return;
        ClearProjectModels();
        Interlocked.Increment(ref _imageRequest); Interlocked.Increment(ref _tileVersion);
        VersionParents=[]; VersionParent=null; Notify(nameof(VersionParents)); VersionState=""; OnlyNew=false;
        ResetPreparationContext(); _trainingTaskId = null; _logOffset = 0; Metrics.Clear(); LogText = "";
        var oldPreview = PreviewPath; var oldSlices = SlicePreviewPath; _loadedImage = null; _loadedProjectId = null; _image = null; SelectedBox = null; Notify(nameof(SelectedImage)); Boxes.Clear(); PreviewPath = ""; SlicePreviewPath = ""; Notify(nameof(SlicePreviewPath)); ImageWidth = ImageHeight = 0; Detections.Clear(); _page = 0;
        Images.Clear();
        _total = 0;
        Notify(nameof(PageDescription));
        await ReleaseTransferAsync(oldPreview, oldSlices);
        if (generation != _projectGeneration || SelectedProject is null || !IsConnected) return;
        var context = await Call("context.select", ProjectPayload());
        if (generation != _projectGeneration) return;
        LoadRules(AiJson.Field(AiJson.Field(context,"settings"),"acceptance"));
        var preprocessing = AiJson.Field(AiJson.Field(context, "settings"), "preprocess");
        if (preprocessing.ValueKind == JsonValueKind.Object && preprocessing.EnumerateObject().Any())
        {
            GrayMapping = AiJson.Text(preprocessing, "mode") == "fixed" ? "range" : "percentile";
            GrayFixedLowText = AiJson.Number(preprocessing, "low").ToString("G", CultureInfo.InvariantCulture); GrayFixedHighText = AiJson.Number(preprocessing, "high").ToString("G", CultureInfo.InvariantCulture);
            GrayLowText = AiJson.Number(preprocessing, "percentile_low").ToString("G", CultureInfo.InvariantCulture); GrayHighText = AiJson.Number(preprocessing, "percentile_high").ToString("G", CultureInfo.InvariantCulture); GammaText = AiJson.Number(preprocessing, "gamma").ToString("G", CultureInfo.InvariantCulture);
            foreach (var property in new[] { nameof(GrayMapping), nameof(GrayFixedLowText), nameof(GrayFixedHighText), nameof(GrayLowText), nameof(GrayHighText), nameof(GammaText) }) Notify(property);
        }
        await RefreshClassesAsync();
        if (generation != _projectGeneration) return;
        await RefreshImagesAsync();
        if (generation != _projectGeneration) return;
        await RefreshModelsAsync();
        if (generation != _projectGeneration) return;
        await RefreshHistoryAsync();
        if (generation != _projectGeneration) return;
        Status = "当前 AI 项目已切换；训练任务和独立检测工程不会被自动替换。";
        ProjectContextLoaded?.Invoke();
    }
    public async Task LinkProjectToInspectionAsync()
    {
        if (LinkProjectAsync is null) throw new InvalidOperationException("宿主尚未配置工程关联命令。");
        if (!CanOperate || !_client.IsRunning || _activeHome is null || _client.Settings != _configuration)
            throw new InvalidOperationException(T("AiUseConnection"));
        await LinkProjectAsync(new(RequireProject(), WorkspaceId, _activeHome, SelectedProject!.Name));
        Status = T("AiSetupLinked");
    }
    public async Task RefreshImagesAsync(int pageDelta = 0)
    {
        var project = RequireProject(); _page = Math.Max(0, _page + pageDelta);
        var generation = _projectGeneration;
        var result = await Call("images.list", new { project_id = project, page = _page, page_size = 60, search = SearchText, filter = ReviewFilter switch { "未检查" => "unreviewed", "已检查" => "reviewed", "正常样本" => "normal", "有标注" => "annotated", _ => "all" } });
        if (generation != _projectGeneration || project != SelectedProject?.Id) return;
        _total = (int)AiJson.Number(result, "total");
        AiJson.Replace(Images, AiJson.Items(result, "items").Select(p => new AiImageItem(AiJson.Text(p, "id"), AiJson.Text(p, "filename", "name"), AiJson.Text(p, "managed_absolute"), AiJson.Text(p, "thumbnail_absolute"), (int)AiJson.Number(p, "width"), (int)AiJson.Number(p, "height"), AiJson.Boolean(p, "reviewed"), AiJson.Text(p, "batch"), (int)AiJson.Number(p, "annotation_count", "box_count"))));
        Notify(nameof(PageDescription));
    }
    public async Task ImportAsync(IEnumerable<string> paths, bool recursive)
    { var result = await Call("images.import", new { project_id = RequireProject(), paths = paths.ToArray(), recursive }); RememberTask(result, "import"); }
    public async Task ReviewAsync(IEnumerable<AiImageItem> items, bool reviewed)
    { await Call("images.review", new { project_id = RequireProject(), image_ids = items.Select(i => i.Id).ToArray(), reviewed }); await RefreshImagesAsync(); }
    public async Task AssignBatchAsync(IEnumerable<AiImageItem> items)
    { await Call("images.batch", new { project_id = RequireProject(), image_ids = items.Select(i => i.Id).ToArray(), batch = BatchName }); await RefreshImagesAsync(); }
    public async Task DeleteImagesAsync(IEnumerable<AiImageItem> items)
    { await FlushAnnotationsAsync(); await Call("images.delete", new { project_id = RequireProject(), image_ids = items.Select(i => i.Id).ToArray(), confirmed = true }); SelectedImage = null; _loadedImage = null; Boxes.Clear(); PreviewPath = ""; await RefreshImagesAsync(); await RefreshClassesAsync(); }
    public async Task RenameProjectAsync()
    { await Call("projects.rename", new { project_id = RequireProject(), name = NewProjectName }); await RefreshProjectsAsync(); }
    public async Task DeleteProjectAsync()
    { var id = RequireProject(); await FlushAnnotationsAsync(); await Call("projects.delete", new { project_id = id, confirmed = true, confirm_project_id = id }); SelectedProject = null; await RefreshProjectsAsync(); }
    public async Task RefreshClassesAsync()
    {
        var generation = _projectGeneration;
        var result = await Call("classes.list", ProjectPayload());
        if (generation != _projectGeneration) return;
        var selected = SelectedClass?.Id ?? (int?)AiJson.Optional(result, "active_class_id");
        _restoringClass = true;
        try
        {
            AiJson.Replace(Classes, AiJson.Items(result, "items").Select((p, index) => new AiClassItem((int)AiJson.Number(p, "class_id"), AiJson.Text(p, "name"), AiJson.Text(p, "color"), (int)AiJson.Number(p, "annotation_count"), ClassShortcut(index))));
            SelectedClass = Classes.FirstOrDefault(c => c.Id == selected);
        }
        finally { _restoringClass = false; }
        Notify(nameof(TrainingCoverage));
        Notify(nameof(DrawingClassHint));
        RefreshAnnotationLabels();
    }
    public async Task SaveClassAsync(bool create)
    {
        if (!create && SelectedClass is null) throw new ArgumentException(T("AiChooseDrawingClass"));
        var generation = _projectGeneration;
        var saved = await Call("classes.save", new { project_id = RequireProject(), class_id = create ? (int?)null : SelectedClass?.Id, name = ClassName, color = ClassColor });
        if (generation != _projectGeneration) return;
        await RefreshClassesAsync();
        if (generation == _projectGeneration && create && AiJson.Optional(saved, "class_id") is { } id)
            SelectedClass = Classes.FirstOrDefault(c => c.Id == (int)id);
    }
    public async Task TransferLabelsAsync(string path, bool import)
    { await FlushAnnotationsAsync(); var result = await Call(import ? "labels.import" : "labels.export", new { project_id = RequireProject(), path }); RememberTask(result, import ? "labels.import" : "labels.export"); }
    public async Task AnalyzeAsync(string? exportPath = null)
    { var report = await Call("analysis", new { project_id = RequireProject(), export_path = exportPath }); AnalysisText = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }); Notify(nameof(AnalysisText)); Status = "已按真实标注计算尺寸统计；详情可复制或导出CSV。"; }
    private static string ClassShortcut(int index) => index < 40 ? ((index / 10) switch { 1 => "Ctrl+", 2 => "Alt+", 3 => "Ctrl+Alt+", _ => "" }) + (index % 10 == 9 ? "0" : (index % 10 + 1).ToString(CultureInfo.InvariantCulture)) : "Ctrl+K " + (index + 1).ToString(CultureInfo.InvariantCulture);
    public async Task NavigateImageAsync(int delta)
    {
        await FlushAnnotationsAsync(); if (Images.Count == 0) return;
        var current = Array.FindIndex(Images.ToArray(), image => image.Id == SelectedImage?.Id);
        var target = current + delta;
        if (target < 0 && _page > 0) { await RefreshImagesAsync(-1); SelectedImage = Images.LastOrDefault(); }
        else if (target >= Images.Count && (_page + 1) * 60 < _total) { await RefreshImagesAsync(1); SelectedImage = Images.FirstOrDefault(); }
        else if (target >= 0 && target < Images.Count) SelectedImage = Images[target];
    }
    private async Task LoadImageAsync()
    {
        await FlushAnnotationsAsync(); var image = SelectedImage; var project = SelectedProject; var request = Interlocked.Increment(ref _imageRequest); Interlocked.Increment(ref _tileVersion);
        if (image is null || project is null) return;
        var annotations = await Call("annotations.get", new { project_id = project.Id, image_id = image.Id });
        var preview = await Call("preview", new { project_id = project.Id, image_id = image.Id, max_edge = 2048 });
        if (request != _imageRequest || SelectedImage?.Id != image.Id) { await ReleaseTransferAsync(AiJson.Text(preview, "path")); return; }
        var previousPreview = PreviewPath;
        _loadingAnnotations = true;
        try
        {
            _annotationRevision = AiJson.Text(annotations, "revision");
            _loadedImage = image; _loadedProjectId = project.Id;
            AiJson.Replace(Boxes, AiJson.Items(annotations, "boxes").Select(ReadBox)); SelectedBox = null;
            _annotationUndo.Clear(); _annotationDirty = false;
            ImageWidth = (int)AiJson.Number(preview, "width", "original_width"); ImageHeight = (int)AiJson.Number(preview, "height", "original_height"); PreviewPath = AiJson.Text(preview, "path");
            AnnotationMessage("Annotation", image.Name, ImageWidth, ImageHeight, Boxes.Count);
        }
        finally { _loadingAnnotations = false; }
        RefreshAnnotationLabels(); ReloadAnnotationDraft();
        await ReleaseTransferAsync(previousPreview);
    }
    private static AiBox ReadBox(JsonElement p) => new() { Id = AiJson.Text(p, "id"), ClassId = (int)AiJson.Number(p, "class_id"), X = AiJson.Number(p, "x"), Y = AiJson.Number(p, "y"), Width = AiJson.Number(p, "w", "width"), Height = AiJson.Number(p, "h", "height") };
    public void BeginAnnotationEdit()
    { if (_loadingAnnotations || SelectedImage is null) return; _annotationUndo.Push(Boxes.Select(b => b.Copy()).ToArray()); while (_annotationUndo.Count > 100) { var keep = _annotationUndo.Take(100).Reverse().ToArray(); _annotationUndo.Clear(); foreach (var entry in keep) _annotationUndo.Push(entry); } }
    public void AnnotationEdited()
    {
        if (_loadingAnnotations || SelectedImage is null) return;
        RefreshAnnotationLabels(); if (!AnnotationDraft.HasChanges) AnnotationDraft.Load(SelectedBox);
        if (ReviewEditing) { AnnotationState = T("ReviewDraft"); return; }
        _annotationDirty = true; AnnotationMessage("Saving", SelectedImage.Name, Boxes.Count);
        _annotationEditSerial++;
        _saveCancellation?.Cancel(); _saveCancellation?.Dispose(); _saveCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); var token = _saveCancellation.Token;
        _saveTask = RunUiAsync(async () => { await Task.Delay(250, token); await SaveAnnotationsCoreAsync(); });
    }
    public async Task FlushAnnotationsAsync()
    { _saveCancellation?.Cancel(); await _saveTask; if (_annotationDirty) await SaveAnnotationsCoreAsync(); }
    internal async Task MarkCurrentNormalAsync()
    {
        var image = _loadedImage;
        if (!HasAnnotationImage || image is null || ReviewEditing || Boxes.Count != 0)
            throw new InvalidOperationException(T("AiNormalNeedsEmpty"));
        await FlushAnnotationsAsync();
        await SaveAnnotationsCoreAsync(image.Id);
        await RefreshImagesAsync();
    }
    private async Task SaveAnnotationsCoreAsync(string? confirmNormalId = null)
    {
        await _annotationSaveGate.WaitAsync(_lifetime.Token);
        try
        {
            var image = _loadedImage;
            var projectId = _loadedProjectId;
            if (confirmNormalId != null && (confirmNormalId != image?.Id || !HasAnnotationImage || ReviewEditing || Boxes.Count != 0))
                throw new InvalidOperationException(T("AnalysisStale"));
            if ((!_annotationDirty && confirmNormalId is null) || image is null || projectId is null) return;
            var serial = _annotationEditSerial; var payload = Boxes.Select(b => b.ToPayload()).ToArray(); var revision = _annotationRevision;
            // Undoing or deleting the final box is not human confirmation of a negative sample.
            bool reviewed = payload.Length != 0 || confirmNormalId != null;
            var response = await Call("annotations.save", new { project_id = projectId, image_id = image.Id, boxes = payload, reviewed, expected_revision = revision });
            if (_loadedImage?.Id != image.Id) return;
            _annotationRevision = AiJson.Text(response, "revision"); _annotationDirty = serial != _annotationEditSerial;
            AnnotationMessage(_annotationDirty ? "Pending" : !reviewed ? "EmptyReview" : confirmNormalId != null ? "NormalConfirmed" : "Saved", image.Name, Boxes.Count);
        }
        finally { _annotationSaveGate.Release(); }
    }
    public void UndoAnnotation()
    { if (_annotationUndo.Count == 0) return; AiJson.Replace(Boxes, _annotationUndo.Pop().Select(b => b.Copy())); SelectedBox = null; AnnotationEdited(); }
    public void DeleteAnnotation()
    { if (SelectedBox is not { } box) return; BeginAnnotationEdit(); Boxes.Remove(box); SelectedBox = null; AnnotationEdited(); }
    public async Task RequestNativeTileAsync(double x, double y, double width, double height)
    {
        if (ReviewEditing && _run != null && _row != null)
        {
            var args = new { project_id=RequireProject(), run_id=_run.Id, index=_row.Index, x=(int)x, y=(int)y,
                width=(int)Math.Ceiling(width), height=(int)Math.Ceiling(height) };
            try
            {
                var tile = await Call("analysis.tile",args);
                try { if (ReviewEditing && _run?.Id == args.run_id && _row?.Index == args.index && PresentNativeTileAsync != null) await PresentNativeTileAsync(tile); }
                finally { await ReleaseTransferAsync(AiJson.Text(tile,"path")); }
            }
            catch (Exception e) { if (ReviewEditing) Error=e.GetBaseException().Message; }
            return;
        }
        if (SelectedImage is not { } image || !IsConnected) return;
        var version = Interlocked.Increment(ref _tileVersion);
        await _tileGate.WaitAsync(_lifetime.Token);
        try
        {
            if (version != _tileVersion || SelectedImage?.Id != image.Id) return;
            var result = await Call("tile", new { project_id = RequireProject(), image_id = image.Id, x = Math.Max(0, (int)x), y = Math.Max(0, (int)y), width = Math.Clamp((int)Math.Ceiling(width), 1, 4096), height = Math.Clamp((int)Math.Ceiling(height), 1, 4096) });
            try { if (version == _tileVersion && SelectedImage?.Id == image.Id && PresentNativeTileAsync is { } present) await present(result); }
            finally { await ReleaseTransferAsync(AiJson.Text(result, "path")); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Error = "原像素局部查看失败：" + ex.GetBaseException().Message; }
        finally { _tileGate.Release(); }
    }
    private async Task ReleaseTransferAsync(params string[] paths)
    {
        var owned = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (owned.Length == 0 || !IsConnected || !_client.IsRunning) return;
        await Call("files.release", new { paths = owned });
    }
    private object Preprocess() => new { mode = GrayMapping == "range" ? "fixed" : "percentile", low = AiJson.Parse(GrayFixedLowText, "固定灰度下限", 0, 65535), high = AiJson.Parse(GrayFixedHighText, "固定灰度上限", 1, 65535), percentile_low = AiJson.Parse(GrayLowText, "灰度低分位", 0, 100), percentile_high = AiJson.Parse(GrayHighText, "灰度高分位", 0, 100), gamma = AiJson.Parse(GammaText, "Gamma", .1, 10) };
    private object DatasetOptions() => new { tiled = DatasetTiled, tile_width = AiJson.Integer(TileWidthText, "切片宽", 16, 8192), tile_height = AiJson.Integer(TileHeightText, "切片高", 16, 8192), overlap = AiJson.Parse(OverlapText, "重叠比例", 0, .99), grouping = Grouping,
        ratios = SplitRatios(), preprocess = Preprocess(), output_parent = DatasetOutput };
    public async Task PreviewSlicesAsync()
    {
        var tileIndex = AiJson.Integer(TileIndexText, "预览切片编号（-1为网格）", -1, int.MaxValue);
        var response = await Call("slices.preview", new { project_id = RequireProject(), image_id = SelectedImage?.Id ?? throw new InvalidOperationException("请先选择图片。"), options = DatasetOptions(), preprocess = Preprocess(), tile_index = tileIndex });
        var priorSlice = SlicePreviewPath;
        if (AiJson.Text(response, "path", "preview_path") is { Length: > 0 } path) { SlicePreviewPath = path; Notify(nameof(SlicePreviewPath)); }
        await ReleaseTransferAsync(priorSlice);
        var region = AiJson.Field(response, "region");
        SliceImageWidth = (int)(region.ValueKind == JsonValueKind.Object ? AiJson.Number(region, "width") : AiJson.Number(response, "width")); SliceImageHeight = (int)(region.ValueKind == JsonValueKind.Object ? AiJson.Number(region, "height") : AiJson.Number(response, "height")); Notify(nameof(SliceImageWidth)); Notify(nameof(SliceImageHeight));
        AiJson.Replace(SliceBoxes, tileIndex >= 0 ? AiJson.Items(response, "tile_boxes").Select(ReadBox) : AiJson.Items(response, "tiles").Select(t => new AiBox { Id = AiJson.Text(t, "index"), ClassId = -1, X = AiJson.Number(t, "x"), Y = AiJson.Number(t, "y"), Width = AiJson.Number(t, "width"), Height = AiJson.Number(t, "height"), Label = "切片 " + AiJson.Text(t, "index") }));
        Status = AiJson.Text(response, "message"); if (Status.Length == 0) Status = $"实际切片预览已生成，共 {AiJson.Number(response, "tile_count", "count")} 片。";
        DataPreparationStatus = "切片预览已生成；未执行切片任务、未生成训练数据集，也未开始训练。";
    }
    public async Task StartSlicesAsync(bool dataset)
    {
        var projectId = RequireProject();
        var result = await Call(dataset ? "dataset.build" : "slices.run", new { project_id = projectId, options = DatasetOptions() });
        _preparationTaskId = AiJson.Text(result, "task_id"); _preparationProjectId = projectId;
        if (dataset) { _preparedProjectId = null; PreparedDatasetPath = ""; }
        DataPreparationStatus = dataset ? "正在生成可训练数据集；完成后可带入训练页，不会自动训练。" : "正在执行切片任务；片数进度不是训练进度。";
        RememberTask(result, dataset ? "dataset" : "slices");
    }
    public async Task SavePreprocessingAsync() { await Call("preprocessing.save", new { project_id = RequireProject(), preprocess = Preprocess() }); Status = "实际预处理参数已保存至 AI 项目；后续数据准备保留独立快照，未修改原图。"; }
    public async Task RefreshHistoryAsync()
    {
        if (!HasProject) return;
        var generation = _projectGeneration;
        var response = await Call("history.list", ProjectPayload());
        if (generation != _projectGeneration) return;
        var items = AiJson.Items(response, "items");
        UpdateParents(items);
        AiJson.Replace(History, items.Select(p => $"{AiJson.Text(p, "kind")} · {AiJson.Text(p, "status")} · {AiJson.Text(p, "created_at")} · {AiJson.Text(p, "output_path")}"));
        AiJson.Replace(DatasetPaths, items.Where(p => AiJson.Text(p, "kind") == "dataset" && AiJson.Text(p, "status") == "completed").Select(p => Path.Combine(AiJson.Text(p, "output_path"), "data.yaml")));
        if (_preparationTaskId is null) { _preparedProjectId = SelectedProject?.Id; PreparedDatasetPath = DatasetPaths.FirstOrDefault(File.Exists) ?? ""; }
    }
    public async Task StopTrainingAsync()
    { await Call("training.stop", new { task_id = SelectedTask?.Kind == "training" ? SelectedTask.Id : _trainingTaskId ?? throw new InvalidOperationException("请选择训练任务。") }); Status = "已请求现有训练服务安全停止；正在等待检查点和进程状态。"; }
    public string NgClassesText { get; set; } = "";
    public string NgCountText { get; set; } = "1";
    public string MatchIouText { get; set; } = "0.5";
    public string EvaluationSplit { get; set; } = "test";
    public IReadOnlyList<string> EvaluationSplits { get; } = ["test", "val"];
    partial void ResetAnalysis();
    private bool _supportsReview;
    private bool _supportsIndustrial;
    private long _projectGeneration;
    private string? _analysisTask;
    private string? _analysisRun;
    private string _testModelHash = "";

    internal object DetectionConfig() => new
    {
        model = TestModelPath, backend = TestBackend, device = TestDevice,
        imgsz = AiJson.Integer(TestInputSizeText, "测试输入尺寸", 32, 4096),
        batch = AiJson.Integer(TestBatchText, "测试批大小", 1, 64),
        conf = AiJson.Parse(ConfidenceText, "置信度", 0, 1),
        iou = AiJson.Parse(IouText, "NMS IoU", 0, 1),
        merge_iou = AiJson.Parse(MergeIouText, "合并 IoU", 0, 1),
        tiled = TestTiled, tile_width = AiJson.Integer(TileWidthText, "切片宽", 16, 8192),
        tile_height = AiJson.Integer(TileHeightText, "切片高", 16, 8192),
        overlap = AiJson.Parse(OverlapText, "重叠比例", 0, .99),
        class_ids = ClassIdsText.Trim(), ng_classes = NgClassesText.Trim(),
        ng_min_count = AiJson.Integer(NgCountText, "NG 数量", 1, 100000),
        max_det = 300, preprocess = (object?)null
    };

    public async Task StartInferenceAsync()
    {
        if (!_supportsIndustrial && !string.IsNullOrWhiteSpace(ClassIdsText)) throw new InvalidOperationException(UiText.Current["AnalysisUpgrade"]);
        var generation = _projectGeneration;
        var scan = _scanTask;
        await scan;
        if (generation != _projectGeneration || scan != _scanTask || _disposed) throw new OperationCanceledException();
        await ValidateTestBeforeRequestAsync();
        if (generation != _projectGeneration) return;
        if (scan != _scanTask) throw new InvalidOperationException(T("AnalysisStale"));
        if (_batchPreview?.BlockingReason(TestTiled, TileWidthText, TileHeightText, OverlapText) is { Length: > 0 } reason)
            throw new ArgumentException(reason);
        var response = await Call("inference.start", new { project_id = RequireProject(), model_path = TestModelPath,
            model_sha256 = _testModelHash, config = DetectionConfig(), inputs = TestInputsText.Split(['\r','\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) });
        if (generation != _projectGeneration) return;
        _resultPage = 0;
        _analysisRun = null;
        _inferenceTaskId = _analysisTask = AiJson.Text(response, "task_id");
        RememberTask(response, "inference");
    }

    public async Task StartEvaluationAsync(bool compare, bool official = false)
    {
        if (!_supportsIndustrial) throw new InvalidOperationException(UiText.Current["AnalysisUpgrade"]);
        var generation = _projectGeneration;
        await ValidateTestBeforeRequestAsync();
        if (generation != _projectGeneration) return;
        if ((compare || official) && (TestBackend != "pt" || ClassIdsText.Trim().Length > 0 || official && TestTiled))
            throw new ArgumentException(UiText.Current["AiPtRestriction"]);
        if (!compare && !Path.IsPathFullyQualified(EvaluationDataset.Trim()))
            throw new ArgumentException(UiText.Current["AiDatasetRequired"]);
        var response = await Call(compare ? "comparison.start" : "evaluation.start", new
        {
            project_id = RequireProject(), model_path = TestModelPath, config = DetectionConfig(),
            options = new { split = EvaluationSplit, match_iou = AiJson.Parse(MatchIouText, "Match IoU", double.Epsilon, 1),
                mode = official ? "official" : "industrial", model_sha256 = _testModelHash },
            dataset = EvaluationDataset.Trim(), onnx_model = CompareOnnxPath,
            image = TestInputsText.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
        });
        if (generation != _projectGeneration) return;
        if (!compare) { _analysisTask = AiJson.Text(response, "task_id"); _analysisRun = null; }
        RememberTask(response, compare ? "comparison" : "evaluation");
    }
    public async Task RefreshInferenceResultsAsync(string? task = null, int pageDelta = 0)
    {
        if (task is not null && task != _inferenceTaskId) _resultPage = 0;
        _inferenceTaskId = task ?? _inferenceTaskId; _resultPage = Math.Max(0, _resultPage + pageDelta);
        var generation = _projectGeneration;
        var response = await Call("inference.results", new { project_id = RequireProject(), task_id = _inferenceTaskId ?? SelectedTask?.Id ?? throw new InvalidOperationException("请先选择一次检测任务。"), page = _resultPage, page_size = 20 });
        _resultTotal = (int)AiJson.Number(response, "total"); Notify(nameof(ResultPageDescription));
        if (generation != _projectGeneration) return;
        AiJson.Replace(InferenceImages, AiJson.Items(response, "items", "results").Select(image => new AiInferenceImageItem(AiJson.Text(image, "id", "image_id"), Path.GetFileName(AiJson.Text(image, "source", "source_path")), AiJson.Text(image, "source", "source_path"), AiJson.Text(image, "preview_path", "preview", "annotated_preview"), (int)AiJson.Number(image, "width"), (int)AiJson.Number(image, "height"), AiJson.Text(image, "quality"), AiJson.Number(image, "elapsed_ms"), AiJson.Text(image, "model_sha256"), AiJson.Text(image, "frame_id"), AiJson.Text(image, "source_kind"), AiJson.Text(image, "task_id"), AiJson.Field(image, "boxes").Clone())));
        SelectedInferenceImage = InferenceImages.FirstOrDefault(); if (SelectedInferenceImage is null) { Detections.Clear(); DetectionBoxes.Clear(); TestPreviewPath = ""; Notify(nameof(TestPreviewPath)); _testSummary = "当前检测尚无图像结果。"; Notify(nameof(TestSummary)); }
    }
    private void DisplayInferenceImage(AiInferenceImageItem image)
    {
        var boxes = AiJson.Items(image.Boxes);
        AiJson.Replace(Detections, boxes.Select(p => new AiDetectionItem((int)AiJson.Number(p, "class_id"), AiJson.Text(p, "class_name", "name"), AiJson.Number(p, "confidence"), AiJson.Number(p, "x"), AiJson.Number(p, "y"), AiJson.Number(p, "w"), AiJson.Number(p, "h"))));
        var palette = new[] { "#2C7BE5", "#D94A53", "#238B68", "#D99A21", "#8E62BE", "#19A7A0" };
        AiJson.Replace(DetectionClasses, Detections.GroupBy(d => d.ClassId).Select(g => new AiClassItem(g.Key, g.First().ClassName, Classes.FirstOrDefault(c => c.Id == g.Key && c.Name == g.First().ClassName)?.Color ?? palette[Math.Abs(g.Key) % palette.Length], g.Count())));
        AiJson.Replace(DetectionBoxes, boxes.Select(ReadBox));
        TestImageWidth = image.Width; TestImageHeight = image.Height; TestPreviewPath = image.PreviewPath;
        Notify(nameof(TestImageWidth)); Notify(nameof(TestImageHeight)); Notify(nameof(TestPreviewPath));
        Notify(nameof(TestSummary));
    }
    public async Task RefreshModelsAsync()
    {
        if (!HasProject) return;
        var generation = _projectGeneration;
        var response = await Call("models.list", new { project_id = RequireProject(), include_hashes = true });
        if (generation != _projectGeneration) return;
        var previous = SelectedModel?.Path;
        var models = AiJson.Items(response, "items").Select(p => new AiModelItem(AiJson.Text(p, "id"), AiJson.Text(p, "name"), AiJson.Text(p, "path", "model_path"), AiJson.Text(p, "run_id"), AiJson.Text(p, "created_at"), ModelDetails(p), AiJson.Text(p, "sha256", "model_sha256"))
            { Coverage = AiJson.Field(p, "coverage"), Evaluations = AiJson.Field(p, "evaluations") }).ToList();
        foreach (var export in AiJson.Items(response, "export_runs").Where(p => AiJson.Text(p, "status") == "completed"))
        {
            var summary = AiJson.Field(export, "summary"); var path = AiJson.Text(summary, "onnx");
            if (path.Length > 0) models.Add(new(AiJson.Text(export, "id"), "ONNX · " + Path.GetFileName(path), path, AiJson.Text(export, "id"), AiJson.Text(export, "created_at"), T("AiRuntimeChecked"), AiJson.Text(export, "model_sha256"))
                { Coverage = AiJson.Field(export, "coverage"), Evaluations = AiJson.Field(export, "evaluations") });
        }
        AiJson.Replace(Models, models);
        SelectedModel = Models.FirstOrDefault(m => m.Path == previous);
        NotifyDeployment();
    }
    public async Task ExportModelAsync()
    { var response = await Call("models.export", new { project_id = RequireProject(), model_path = ExportModelPath, options = new { output_dir = ExportDirectory, imgsz = AiJson.Integer(InputSizeText, "输入尺寸", 32, 4096), opset = AiJson.Integer(ExportOpsetText, "Opset", 12, 22), dynamic = ExportDynamic, precision = ExportHalf ? "FP16" : "FP32", device = Device } }); RememberTask(response, "export"); }
    public async Task InspectDeploymentAsync(string? modelPath = null)
    {
        var model = modelPath ?? SelectedModel?.Path ?? TestModelPath;
        var generation = _projectGeneration;
        var selected = SelectedModel;
        var input = ModelInput.Read(model);
        var verified = await Call("deployment.inspect", new { project_id = SelectedProject?.Id, model_path = model,
            image_size = input.Size ?? AiJson.Integer(TestInputSizeText, "测试输入尺寸", 32, 4096),
            batch = input.Batch ?? AiJson.Integer(TestBatchText, "Batch", 1, 64) });
        if (generation != _projectGeneration) return;
        if (modelPath is null && selected != SelectedModel) throw new InvalidOperationException(T("AnalysisStale"));
        _verifiedDeployment = verified;
        if (model == SelectedModel?.Path) _selectedInput = ModelInput.From(AiJson.Field(verified, "deployment"));
        NotifyDeployment();
        DeploymentInfo = JsonSerializer.Serialize(_verifiedDeployment, new JsonSerializerOptions { WriteIndented = true }); Status = "模型与部署契约验证完成。应用不会启动检测或替换正在运行的模型。";
    }
    public async Task ApplyModelToNodeAsync(bool create, bool testContext = false)
    {
        var model = testContext ? TestModelPath : SelectedModel?.Path ?? TestModelPath;
        var generation = _projectGeneration;
        var target = Session.SelectedNode;
        var inspection = Session.ProjectGeneration;
        if(_undo is { } tuning && tuning.Applied==ConfidenceText &&
           string.Equals(tuning.Path,model,StringComparison.OrdinalIgnoreCase) && (testContext || create || _live is not { } study ||
           AiJson.Text(study.Config,"model")!=model || AiJson.Number(study.Config,"conf")!=AiJson.Parse(ConfidenceText,"Confidence",0,1)))
            throw new InvalidOperationException(T("SweepVerify"));
        if(!testContext && !create && ApplyModelAsync!=null && _live is { } live && AiJson.Text(live.Config,"model")==model)
        {
            await ApplyLiveCandidateAsync();
            Notify(nameof(CanRollbackNode));
            return;
        }
        var inputs = (TestInputSizeText, TestBatchText, DeploymentBackend, TestTiled);
        await InspectDeploymentAsync(model);
        if (generation != _projectGeneration) return;
        if (!IsConnected || inspection != Session.ProjectGeneration || target != Session.SelectedNode ||
            model != (testContext ? TestModelPath : SelectedModel?.Path ?? TestModelPath) ||
            inputs != (TestInputSizeText, TestBatchText, DeploymentBackend, TestTiled)) throw new InvalidOperationException(UiText.Current["AnalysisStale"]);
        if (ApplyModelAsync is null) throw new InvalidOperationException("宿主尚未配置模型应用命令。");
        var actual = ModelInput.From(AiJson.Field(_verifiedDeployment, "deployment"));
        if (DeploymentBackend == 0 && (actual.Incompatible || TestTiled)) throw new ArgumentException(T("AiBuiltInIncompatible"));
        var size = actual.Size ?? AiJson.Integer(TestInputSizeText, "测试输入尺寸", 32, 4096);
        await ConfirmDeploymentAsync(new AiModelSelection(model, _verifiedDeployment, AiJson.Parse(ConfidenceText, "置信度", 0, 1), AiJson.Parse(IouText, "IoU", 0, 1), size, TestTiled, AiJson.Integer(TileWidthText, "切片宽", 16, 8192), AiJson.Integer(TileHeightText, "切片高", 16, 8192), AiJson.Parse(OverlapText, "重叠比例", 0, .99), AiJson.Parse(MergeIouText, "合并IoU", 0, 1), RequireProject(), WorkspaceId, Models.FirstOrDefault(m => string.Equals(m.Path, model, StringComparison.OrdinalIgnoreCase))?.Id)
            { ClassIds = ClassIdsText.Trim(), BuiltIn = DeploymentBackend == 0,
              BatchSize = actual.Batch ?? AiJson.Integer(TestBatchText, "Batch", 1, 64) }, create);
        Notify(nameof(CanRollbackNode));
        Status = "已修改检测工程节点参数；请保存工程。未执行检测或发送通信数据。";
    }
    public async Task CancelTaskAsync()
    { var id = (SelectedTask?.Active == true ? SelectedTask.Id : Tasks.FirstOrDefault(t => t.Active)?.Id) ?? throw new InvalidOperationException("没有可取消的任务。"); await Call("tasks.cancel", new { task_id = id }); Status = "已请求取消，已完成的数据保留。"; }
    private void RememberTask(JsonElement response, string kind)
    {
        var id = AiJson.Text(response, "task_id", "id");
        if (id.Length == 0) throw new InvalidDataException("业务服务未返回任务身份。");
        var item = new AiTaskItem(id, kind, AiJson.Text(response, "status") is { Length: > 0 } status ? status : "waiting", 0, 0, "等待业务服务实际进度", "");
        Tasks.Insert(0, item); SelectedTask = item; _submittedTask = (kind, id); Notify(nameof(Status)); Notify(nameof(HasRunningTasks));
    }
    public async Task PollAsync()
    {
        if (_disposed || !IsConnected || _polling || _stopping) return;
        if (!_client.IsRunning) { HandleConnectionLoss(); return; }
        var epoch = _connectionEpoch;
        _polling = true;
        try
        {
            var generation = _projectGeneration;
            if (!HasProject) return;
            var response = await Call("tasks.list", ProjectPayload());
            if (generation != _projectGeneration) return;
            var tasks = AiJson.Items(response, "items");
            var chosen = tasks.FirstOrDefault(t => AiJson.Text(t, "task_id") == _analysisTask);
            if (AiJson.Text(chosen, "status") == "completed")
                _analysisRun = AiJson.Text(AiJson.Field(chosen, "result"), "id");
            UpdatePreparationStatus(tasks);
            var selectedId = SelectedTask?.Id;
            AiJson.Replace(Tasks, tasks.Select(p => new AiTaskItem(AiJson.Text(p, "task_id", "id"), AiJson.Text(p, "kind"), AiJson.Text(p, "status"), (int)AiJson.Number(AiJson.Field(p, "progress"), "current"), (int)AiJson.Number(AiJson.Field(p, "progress"), "total"), AiJson.Text(AiJson.Field(p, "progress"), "message"), AiJson.Text(p, "error"))));
            _task = Tasks.FirstOrDefault(t => t.Id == selectedId) ?? Tasks.FirstOrDefault(); Notify(nameof(SelectedTask));
            // A preview may finish and enqueue its build while a refresh awaits the service.
            foreach (var task in Tasks.ToArray().Where(t => !t.Active && _completed.Add(t.Id)))
            {
                if (generation != _projectGeneration) return;
                if (task.Status == "failed") Error = task.Error;
                if (task.Kind == "inference" && task.Id == _inferenceTaskId && task.Status == "completed") { _inferenceTaskId = task.Id; await RefreshInferenceResultsAsync(task.Id); }
                if (generation != _projectGeneration) return;
                if (task.Kind.StartsWith("candidate.", StringComparison.Ordinal)) continue;
                if (task.Kind.StartsWith("versions.", StringComparison.Ordinal) || task.Kind is "review-csv" or "review-analysis" or "report.prepare" or "study.sweep" or "study.compare" or "study.live") continue;
                if (HasProject && task.Status == "completed")
                {
                    await RefreshImagesAsync();
                    if (generation != _projectGeneration) return;
                    await RefreshModelsAsync();
                    if (generation != _projectGeneration) return;
                    await RefreshHistoryAsync();
                    if (generation != _projectGeneration) return;
                }
            }
            if (HasProject)
            {
                var training = await Call("training.list", ProjectPayload());
                if (generation != _projectGeneration) return;
                if (AiJson.Items(training,"items").Any(t=>AiJson.Text(t,"id")==_trainingTaskId && AiJson.Text(t,"status") is "completed" or "failed" or "stopped" && _completed.Add("trained:"+_trainingTaskId)))
                    await RefreshModelsAsync();
                if (generation != _projectGeneration) return;
                AiJson.Replace(TrainingHistory, AiJson.Items(training, "items").Select(p => new AiTaskItem(AiJson.Text(p, "id", "task_id"), "training", AiJson.Text(p, "status"), (int)AiJson.Number(p, "final_epoch"), (int)AiJson.Number(AiJson.Field(p, "config"), "epochs"), AiJson.Text(p, "model_name"), AiJson.Text(p, "error"))));
            }
            if (_trainingTaskId is { Length: > 0 }) await PollTrainingAsync();
            Notify(nameof(HasRunningTasks));
        }
        catch (Exception ex)
        {
            if (_disposed || _stopping || epoch != _connectionEpoch) return;
            Error = ex.GetBaseException().Message;
            if (!_client.IsRunning) HandleConnectionLoss();
        }
        finally { _polling = false; }
    }
    private async Task PollTrainingAsync()
    {
        var generation = _projectGeneration;
        var response = await Call("training.poll", new { project_id = SelectedProject?.Id, task_id = _trainingTaskId, log_offset = _logOffset });
        if (generation != _projectGeneration) return;
        _logOffset = (long)AiJson.Number(response, "log_offset"); var text = AiJson.Text(response, "log_text");
        if (text.Length > 0) { var combined = LogText + text; LogText = combined.Length > 256000 ? combined[^256000..] : combined; }
        AiJson.Replace(Metrics, AiJson.Items(response, "metrics").Select(p => new AiMetricPoint(AiJson.Number(p, "epoch"), AiJson.Optional(p, "train/box_loss", "box_loss"), AiJson.Optional(p, "train/cls_loss", "cls_loss"), AiJson.Optional(p, "metrics/precision(B)", "precision"), AiJson.Optional(p, "metrics/recall(B)", "recall"), AiJson.Optional(p, "metrics/mAP50(B)", "map50"), AiJson.Optional(p, "metrics/mAP50-95(B)", "map5095", "map"))));
        var selected = AiJson.Field(response, "selected"); OutputFolder = AiJson.Text(selected, "output_dir"); Notify(nameof(OutputFolder));
    }
    private void ServiceEvent(object? sender, AiServiceEvent e)
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        var epoch = Volatile.Read(ref _connectionEpoch);
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _stopping || epoch != _connectionEpoch || !IsConnected) return;
            if (e.Kind == "error" && !_client.IsRunning) { HandleConnectionLoss(); return; }
            if (e.TaskId is not null && e.TaskId != _trainingTaskId && !Tasks.Any(t => t.Id == e.TaskId)) return;
            if (e.Kind == "log") { var message = AiJson.Text(e.Data, "message", "text"); if (message.Length > 0) { var combined = LogText + message + Environment.NewLine; LogText = combined.Length > 256000 ? combined[^256000..] : combined; } }
            if (e.Kind == "progress") Status = AiJson.Text(e.Data, "message", "text");
        });
    }
    public async Task<bool> PrepareCloseAsync(Func<string, Task<AiCloseChoice>> confirm)
    {
        await FlushAnnotationsAsync(); if (!IsConnected) return true; await PollAsync();
        if (!HasRunningTasks) return true;
        var choice = await confirm("AI 工作区仍有运行中的任务。停止并关闭会请求安全取消；继续后台训练会保留可恢复的训练记录，其他数据任务会先取消。");
        if (choice == AiCloseChoice.Cancel) return false;
        foreach (var task in Tasks.Where(t => t.Active && (choice == AiCloseChoice.StopTasks || t.Kind != "training")).ToArray()) await Call("tasks.cancel", new { task_id = task.Id });
        if (choice == AiCloseChoice.StopTasks)
            foreach (var task in TrainingHistory.Where(t => t.Active).ToArray()) await Call("training.stop", new { task_id = task.Id });
        await Call("shutdown", new { stop_training = choice == AiCloseChoice.StopTasks, detach_training = choice == AiCloseChoice.ContinueTraining });
        _poll.Stop(); IsConnected = false; return true;
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true; _poll.Stop(); _client.EventReceived -= ServiceEvent;
        Session.PropertyChanged -= SessionPropertyChanged;
        PropertyChangedEventManager.RemoveHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        _saveCancellation?.Cancel(); _lifetime.Cancel();
        await _scanTask;
        try { await _saveTask; } catch (OperationCanceledException) { }
        _saveCancellation?.Dispose(); _lifetime.Dispose();
        await _client.DisposeAsync();
    }
}

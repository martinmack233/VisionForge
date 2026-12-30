using VisionPlatform.Contracts.Collections;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Algorithms.Matching;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Algorithms.ROI;
using VisionPlatform.Algorithms.Transforms;
using VisionPlatform.Acquisition;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Core.Catalog;
using VisionPlatform.Editor.Core.Common;
using VisionPlatform.Editor.Core.Examples;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Plugins.Samples;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Core.Session;

/// <summary>Authoring/session ownership and scheduling. Every algorithm executes through RuntimeExecutor.</summary>
public sealed partial class EditorSession : ObservableObject, IEditorSession
{
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private RuntimeExecutor _executor;
    private RuntimeExecutionSession _executionSession = new();
    private readonly ProjectStore _store;
    private readonly Dictionary<string, string> _installedAlgorithms;
    private ProjectDocument _document = new();
    private ImageFrame? _sourceImage, _displayImage;
    private RunResult? _retainedRun;
    private readonly List<RunResult> _supportingRuns = [];
    private readonly Dictionary<string, IReadOnlyDictionary<string, object>> _outputs = new(StringComparer.Ordinal);
    private readonly Dictionary<(string NodeId, string Port), string> _englishGeneratedText = new();
    private CancellationTokenSource? _runCancellation;
    private EditorNode? _selectedNode;
    private OutputInspection? _selectedOutputInspection;
    private IReadOnlyList<OverlayItem> _overlays = [];
    private IReadOnlyList<MeasurementOverlay> _measurementOverlays = [];
    private IReadOnlyList<RecognitionOverlay> _recognitionOverlays = [];
    private RotatedRectRoi? _editedRoi;
    private string _projectName = "新建工程", _status = "就绪", _resourceRoot;
    private string? _projectPath;
    private string _savedProjectName = "新建工程";
    private bool _busy, _hasChanges, _blocking, _disposed;
    private long _revision, _requests, _projectGeneration;
    private bool _pendingRoiBinding;
    private readonly Dictionary<(string Node, string Port), Pose2D> _bindingPoses = [];
    private readonly Dictionary<(string Node, string Port), string> _bindingImageSpaces = [];

    private long _acquisitionRevision;
    public CameraSession CameraSession => VisionPlatform.Acquisition.CameraSession.For(_executionSession);
    public long AcquisitionRevision => _acquisitionRevision;
    public NodeRegistry Registry { get; }
    public NodeAuthoringCatalog Catalog { get; }
    public ObservableCollection<EditorNode> Nodes { get; } = [];
    public ObservableCollection<EditorConnection> Connections { get; } = [];
    public ObservableCollection<NodeResultRow> Results { get; } = [];
    public ObservableCollection<OutputValueRow> SelectedOutputs { get; } = [];
    public EditorNode? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (value is not null && !Nodes.Contains(value)) throw new ArgumentException("节点不属于当前工程。");
            var hadPreview = _resultPreviewNode is not null;
            _resultPreviewNode = null;
            _resultPreviewPort = null;
            if (!Set(ref _selectedNode, value) && !hadPreview) return;
            RefreshSelectedOutputs();
        }
    }
    public ImageFrame? DisplayImage => _displayImage;
    public InspectionReport? CurrentInspectionReport => SelectedOutputs.Select(o => o.Value).OfType<InspectionReport>().FirstOrDefault();
    public OutputInspection? SelectedOutputInspection => _selectedOutputInspection;
    public IReadOnlyList<OverlayItem> Overlays => _overlays;
    public IReadOnlyList<MeasurementOverlay> MeasurementOverlays => _measurementOverlays;
    public IReadOnlyList<RecognitionOverlay> RecognitionOverlays => _recognitionOverlays;
    /// <summary>A detached dictionary shape with borrowed values from the current execution only.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, object>> CurrentOutputs => new ReadOnlyDictionary<string, IReadOnlyDictionary<string, object>>(
        _outputs.ToDictionary(p => p.Key, p => (IReadOnlyDictionary<string, object>)new ReadOnlyDictionary<string, object>(p.Value.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal)), StringComparer.Ordinal));
    public RotatedRectRoi? EditedRoi => _editedRoi;
    public string ProjectName
    {
        get => _projectName;
        set
        {
            CheckAlive();
            if (_blocking || !Set(ref _projectName, value)) return;
            Notify(nameof(HasChanges));
            Invalidate("工程名称已修改。", markChanges: false);
        }
    }
    public string? ProjectPath => _projectPath;
    public StationProjectSettings? StationSettings { get; private set; }
    public bool InvalidStationSettings { get; private set; }

    public void SetStationSettings(StationProjectSettings settings)
    {
        if (settings.ProjectId != _document.ProjectId) throw new InvalidDataException("上位机配置与工程不匹配。");
        StationSettings = settings;
        InvalidStationSettings = false;
        Notify(nameof(StationSettings));
    }
    public string ResourceRoot => _resourceRoot;
    public string StatusMessage => _status;
    private string? _englishStatusMessage;
    public string? EnglishStatusMessage { get => _englishStatusMessage; private set => Set(ref _englishStatusMessage, value); }
    public bool IsBusy => _busy;
    public bool HasChanges => _hasChanges || _projectName != _savedProjectName;
    public long Revision => _revision;
    public long ProjectGeneration => _projectGeneration;
    public long ResultImageBudgetBytes { get; }
    private FrameHandle? SourceBuffer => _sourceImage is { IsDisposed: false } source ? source.BufferHandle : null;
    public long RetainedImageBytes => (SourceBuffer?.Length ?? 0) + RetainedResultImageBytes;
    public long RetainedResultImageBytes => ResultImageBytes(_retainedRun is { } run ? _supportingRuns.Append(run) : _supportingRuns);

    private long ResultImageBytes(IEnumerable<RunResult> runs)
    {
        var source = SourceBuffer;
        return runs.SelectMany(run => run.ImageBufferHandles).Distinct().Where(handle => handle != source).Sum(handle => handle.Length);
    }

    private void NotifyImageMemory()
    {
        Notify(nameof(RetainedImageBytes));
        Notify(nameof(RetainedResultImageBytes));
    }

    public EditorSession() : this(BuiltinRegistration.CreateRegistry()) { }
    public EditorSession(NodeRegistry registry, long resultImageBudgetBytes = 512L * 1024 * 1024)
    {
        if (resultImageBudgetBytes < 1) throw new ArgumentOutOfRangeException(nameof(resultImageBudgetBytes));
        Registry = registry; Catalog = new(registry); ResultImageBudgetBytes = resultImageBudgetBytes;
        _executor = new(registry, logger: null, services: _executionSession);
        var matcher = new CvInspectTemplateMatcher();
        _installedAlgorithms = new(StringComparer.Ordinal) { [matcher.AlgorithmId] = matcher.Version };
        _store = new(registry, _installedAlgorithms);
        _resourceRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VisionStudio", "Unsaved", Guid.NewGuid().ToString("N"));
        _savedState = CaptureEdit();
    }

    public void AddNode(string typeId, double x = 0, double y = 0)
    {
        CheckEditable();
        using var edit = BeginEdit("添加节点");
        var definition = Catalog.Get(typeId); var descriptor = Registry.Create(typeId).Descriptor;
        var id = typeId.ToLowerInvariant() + "-" + Guid.NewGuid().ToString("N")[..8];
        var parameters = typeId == "YoloInference"
            ? JsonDefaults.Element(new YoloInferenceOptions { ExecutionBackend = YoloExecutionBackends.BuiltInCpu })
            : definition.DefaultParameters;
        var node = new EditorNode(new(id, typeId, definition.DisplayName, parameters, descriptor.Version), descriptor, x, y);
        Nodes.Add(node); Invalidate("节点已添加，旧结果已失效。", preserveRoiDraft: KeepDrawnRegion(typeId)); SelectedNode = node;
        if (typeId == "TemplateMatching") foreach (var pair in _installedAlgorithms) _document.AlgorithmVersion[pair.Key] = pair.Value;
    }
    public void MoveNode(EditorNode node, double x, double y)
    {
        CheckAlive(); if (_blocking || !Nodes.Contains(node)) return;
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        using var edit = BeginEdit("移动节点");
        node.X = x; node.Y = y;
    }
    public void RemoveNode(EditorNode node)
    {
        CheckEditable(); if (!Nodes.Contains(node)) return;
        using var edit = BeginEdit("删除节点");
        foreach (var edge in Connections.Where(e => e.Source.Node == node || e.Target.Node == node).ToArray()) Connections.Remove(edge);
        Nodes.Remove(node); if (SelectedNode == node) SelectedNode = Nodes.FirstOrDefault();
        Invalidate("节点已删除，旧结果已失效。");
    }
    public bool TryConnect(EditorPort source, EditorPort target, out string? reason)
    {
        CheckEditable();
        if (!source.Node.IsEnabled || !target.Node.IsEnabled)
        { reason = "已禁用节点不能连接端口，请先启用节点并手动连线。"; return false; }
        if (source.IsInput || !target.IsInput || !Nodes.Contains(source.Node) || !Nodes.Contains(target.Node))
        { reason = "连接必须从当前工程的输出端口指向输入端口。"; return false; }
        if (!source.Node.AllOutputs.Contains(source) || !target.Node.AllInputs.Contains(target))
        { reason = "连接端口不存在。"; return false; }
        var edge = new EditorConnection(source, target);
        var candidate = new NodeGraph(Nodes.Select(n => n.Specification), Connections.Select(c => c.ToContract()).Append(edge.ToContract()));
        var errors = new GraphValidator(Registry).ValidateStructure(candidate, false).ToArray();
        if (errors.Length != 0)
        {
            var suggestion = source.Node.Outputs.FirstOrDefault(p => NodePorts.Compatible(p.Definition, target.Definition));
            var fix = !NodePorts.Compatible(source.Definition, target.Definition)
                ? $"端口类型不同。「{target.Node.Name}」的 {target.Name} 不能接收 {source.Name}。"
                    + (suggestion == null ? $"需要 {target.TypeName} 类型的输出。" : $"请从「{source.Node.Name}」的 {suggestion.Name} 拖到 {target.Name}。")
                : Connections.Any(c => c.Target == target) ? $"「{target.Node.Name}」的 {target.Name} 已接线。请先断开原连接。"
                : errors.Any(s => s.Contains("directed cycle")) ? "该连线会形成循环。请让数据从上游流向下游。"
                : "连线未建立。";
            reason = fix + " · " + errors[0];
            return false;
        }
        using var edit = BeginEdit("建立连接");
        Connections.Add(edge);
        var hint = target.Node.TypeId is "ResultDecision" or "MultiConditionDecision" || target.Name == NodePorts.Execute
            ? DecisionBranchHint(candidate) : null;
        Invalidate(hint ?? "连接已建立，旧结果已失效。", preserveRoiDraft: KeepDrawnRegion(target.Node.TypeId));
        reason = null; return true;
    }
    public void Disconnect(EditorConnection connection)
    {
        CheckEditable();
        using var edit = BeginEdit("断开连接");
        if (!Connections.Remove(connection)) return;
        var node = connection.Target.Node;
        var warning = (Registry.Create(node.TypeId) as IInputBindingValidator)?.ValidateBindings(node.Parameters,
            Connections.Where(c => c.Target.Node == node).Select(c => c.Target.Name).ToHashSet()).FirstOrDefault();
        Invalidate(warning == null ? "连接已断开，旧结果已失效。" : $"{node.Name} 已断开。{warning}");
    }
    public void CommitParameters(EditorNode node, JsonElement parameters)
    {
        CheckEditable(); if (!Nodes.Contains(node)) throw new ArgumentException("节点不属于当前工程。");
        var errors = Registry.Create(node.TypeId).ValidateParameters(parameters);
        if (errors.Count != 0) throw new ArgumentException(string.Join("; ", errors));
        if (node.TypeId == "VirtualCamera" &&
            node.Parameters.Deserialize<VirtualCameraParameters>(JsonDefaults.Options) is { FrameSequenceSha256.Length: > 0 } previous)
        {
            var next = parameters.Deserialize<VirtualCameraParameters>(JsonDefaults.Options)!;
            var sameFolder = !string.IsNullOrWhiteSpace(previous.FolderPath) && !string.IsNullOrWhiteSpace(next.FolderPath) &&
                Path.TrimEndingDirectorySeparator(ProjectStore.ResolveResourcePath(ResourceRoot, previous.FolderPath))
                    .Equals(Path.TrimEndingDirectorySeparator(ProjectStore.ResolveResourcePath(ResourceRoot, next.FolderPath)),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            var expected = sameFolder ? previous.FrameSequenceSha256 : null;
            if (next.FrameSequenceSha256 != expected)
                parameters = JsonDefaults.Element(next with { FrameSequenceSha256 = expected });
        }
        using var edit = BeginEdit("应用参数");
        node.ApplySpecification(node.Specification with { Parameters = parameters.Clone() });
        if (node.TypeId == "ROITransform")
        {
            var roi = parameters.Deserialize<ROITransformParameters>(JsonDefaults.Options)!.ReferenceROI;
            SetEditedRoi(roi); SetFormalRoi(roi);
        }
        else if (node.TypeId is "CropImage" or "RotatedCrop")
        {
            var roi = CropParameterRoi(node);
            // A downstream crop may use a generated local space. Its numeric parameters already
            // persist in the formal node; do not relabel them as an original-image editable ROI.
            if (_sourceImage is null || CropInputSpace(node) == _sourceImage.CoordinateSpace.Id)
            { SetEditedRoi(roi); SetFormalRoi(roi); }
        }
        if (node.TypeId == "ImageInput") ReleaseSource();
        Invalidate("参数已应用，旧结果已失效。");
        if (node.TypeId == "ImageInput") SetStatus("图像路径或格式已修改；请运行或重新导入以加载新输入，旧预览已清除。");
    }
    public void UpdateRoi(RotatedRectRoi roi)
    {
        RequireRoiEditing();
        CheckEditable(); roi.Validate();
        using var edit = BeginEdit("编辑 ROI");
        if (_sourceImage is not null && roi.CoordinateSpaceId != _sourceImage.CoordinateSpace.Id)
            throw new InvalidOperationException("ROI 编辑使用原始图像坐标；请先选择原图，再绘制和绑定。裁切图的局部坐标需通过 CoordinateTransform 显式映射。");
        if (_displayImage is not null) RoiTransformer.ValidateInImage(roi, _displayImage);
        if (_outputs.Count != 0)
        {
            _bindingPoses.Clear(); _bindingImageSpaces.Clear();
            foreach (var (id, outputs) in _outputs)
                foreach (var (port, value) in outputs)
                {
                    if (value is Pose2D pose) _bindingPoses[(id, port)] = pose;
                    if (value is TemplateMatchResult { Pose: { } matchPose }) _bindingPoses[(id, port)] = matchPose;
                    if (value is ImageFrame image) _bindingImageSpaces[(id, port)] = image.CoordinateSpace.Id;
                }
        }
        _pendingRoiBinding = true;
        SetEditedRoi(roi); SetFormalRoi(roi);
        if (SelectedNode is { TypeId: "ROITransform" } roiNode)
        {
            var p = roiNode.Parameters.Deserialize<ROITransformParameters>(JsonDefaults.Options)!;
            roiNode.ApplySpecification(roiNode.Specification with { Parameters = JsonDefaults.Element(p with { ReferenceROI = roi }) });
        }
        var preview = SelectedNode?.TypeId == "CropImage" && Math.Abs(roi.AngleDegrees) <= 1e-8
            ? SnapRectangle(roi) : null;
        Invalidate(preview is not null
            ? $"参考框尚未绑定。预计裁切 ({preview.X}, {preview.Y})，{preview.Width} × {preview.Height} px。点图像区右上角「ROI → 绑定 ROI 到节点」后生效。"
            : SelectedNode?.TypeId == "ROITransform" ? "已更新跟随参考框。请绑定当前模板姿态。"
            : "已绘制参考框。选择目标节点，再点「绑定 ROI 到节点」让它生效。", preserveRoiDraft: true);
    }
    public void BindRoiToSelectedNode()
    {
        RequireRoiEditing();
        CheckEditable();
        var node = SelectedNode ?? throw new InvalidOperationException("请先选择裁切、识别、ROI 跟随或模板匹配节点。");
        var roi = EditedRoi ?? throw new InvalidOperationException("请回到图像输入节点，在原图绘制 ROI，再选中要绑定的节点。");
        string? bound = null;
        using var edit = BeginEdit("绑定 ROI");
        if (node.TypeId == "ROITransform")
        {
            var p = node.Parameters.Deserialize<ROITransformParameters>(JsonDefaults.Options)!;
            var poseEdge = Connections.FirstOrDefault(e => e.Target.Node == node && e.Target.Name == "Pose2D");
            Pose2D? pose = null;
            if (poseEdge is not null)
            {
                if (_outputs.TryGetValue(poseEdge.Source.Node.NodeId, out var values) && values.TryGetValue(poseEdge.Source.Name, out var value) && value is Pose2D actual) pose = actual;
                else _bindingPoses.TryGetValue((poseEdge.Source.Node.NodeId, poseEdge.Source.Name), out pose);
            }
            if (pose is null) throw new InvalidOperationException("请先成功运行上游模板定位，再绘制并绑定当前 ROI；旧图像或失配姿态不能用作教学参考。");
            node.ApplySpecification(node.Specification with { Parameters = JsonDefaults.Element(p with { ReferenceROI = roi, ReferencePose = pose }) });
        }
        else if (node.TypeId == "TemplateMatching")
        {
            if (Math.Abs(roi.AngleDegrees) > 1e-8) throw new NotSupportedException("模板搜索窗口目前要求轴对齐矩形；旋转 ROI 可绑定到 ROI 跟随节点。");
            var p = node.Parameters.Deserialize<TemplateMatchingParameters>(JsonDefaults.Options)!;
            if (p.FollowSearchAnchor)
            {
                var anchorEdge = Connections.FirstOrDefault(e => e.Target.Node == node && e.Target.Name == "SearchAnchor");
                Pose2D? anchor = null;
                if (anchorEdge is not null)
                {
                    var key = (anchorEdge.Source.Node.NodeId, anchorEdge.Source.Name);
                    if (_outputs.TryGetValue(key.Item1, out var values) && values.TryGetValue(key.Item2, out var value)
                        && value is TemplateMatchResult match) anchor = match.Pose;
                    else _bindingPoses.TryGetValue(key, out anchor);
                }
                if (anchor is null || anchor.CoordinateSpaceId != roi.CoordinateSpaceId)
                    throw new InvalidOperationException("请在当前图像先运行基准标，再绘制和绑定跟随搜索区域。");
                p = p with { SearchAnchorX = anchor.CenterX, SearchAnchorY = anchor.CenterY };
            }
            node.ApplySpecification(node.Specification with { Parameters = JsonDefaults.Element(p with
            { Options = p.Options with { SearchRoi = new(roi.CenterX - roi.Width / 2, roi.CenterY - roi.Height / 2, roi.Width, roi.Height) } }) });
        }
        else if (node.TypeId == "CropImage")
        {
            RequireCropInputSpace(node, roi);
            if (Math.Abs(roi.AngleDegrees) > 1e-8) throw new NotSupportedException("普通裁切只接受轴对齐 ROI；旋转 ROI 请绑定 RotatedCrop。");
            if (Connections.Any(e => e.Target.Node == node && e.Target.Name == "CropRectangle"))
                throw new InvalidOperationException("CropRectangle 已由端口连接提供；请先断开连接再绑定参数 ROI。");
            var p = SnapRectangle(roi);
            roi = new RectRoi(p.X, p.Y, p.Width, p.Height).ToRotated(roi.CoordinateSpaceId);
            if (_sourceImage is not null) RoiTransformer.ValidateInImage(roi, _sourceImage);
            var parameters = JsonDefaults.Element(p);
            var errors = Registry.Create(node.TypeId).ValidateParameters(parameters);
            if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
            node.ApplySpecification(node.Specification with { Parameters = parameters });
            bound = $"已按整像素绑定裁切 ({p.X}, {p.Y})，{p.Width} × {p.Height} px。Ctrl+Z 可撤销。";
        }
        else if (node.TypeId == "RotatedCrop")
        {
            RequireCropInputSpace(node, roi);
            if (Connections.Any(e => e.Target.Node == node && e.Target.Name is "ROI" or "Pose2D"))
                throw new InvalidOperationException("旋转裁切几何已由 ROI/Pose2D 连接提供；请先断开连接再绑定参数 ROI。");
            var p = node.Parameters.Deserialize<RotatedCropOptions>(JsonDefaults.Options)!;
            var size = p with { CenterX = roi.CenterX - .5, CenterY = roi.CenterY - .5, Width = PixelSize(roi.Width),
                Height = PixelSize(roi.Height), Angle = roi.AngleDegrees };
            roi = roi with { Width = size.Width, Height = size.Height };
            if (_sourceImage is not null) RoiTransformer.ValidateInImage(roi, _sourceImage);
            var parameters = JsonDefaults.Element(size);
            var errors = Registry.Create(node.TypeId).ValidateParameters(parameters);
            if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
            node.ApplySpecification(node.Specification with { Parameters = parameters });
            bound = $"已按整像素绑定旋转裁切，{size.Width} × {size.Height} px。Ctrl+Z 可撤销。";
        }
        else if (node.TypeId is "OCR" or "BarcodeReader" or "QRCodeReader" or "YoloInference")
        {
            RequireCropInputSpace(node, roi);
            if (Math.Abs(Math.IEEERemainder(roi.AngleDegrees, 180)) > 1e-8)
                throw new NotSupportedException("识别节点仅直接接受轴对齐 ROI；旋转 ROI 请先使用 RotatedCrop。");
            if (Connections.Any(e => e.Target.Node == node && e.Target.Name == "ROI"))
                throw new InvalidOperationException("ROI 已由输入端口提供，请先断开连接再绑定参数 ROI。");
            var values = node.Parameters.Deserialize<Dictionary<string, JsonElement>>(JsonDefaults.Options)!;
            values["UseRoi"] = JsonDefaults.Element(true);
            values["RoiX"] = JsonDefaults.Element(roi.CenterX - roi.Width / 2);
            values["RoiY"] = JsonDefaults.Element(roi.CenterY - roi.Height / 2);
            values["RoiWidth"] = JsonDefaults.Element(roi.Width); values["RoiHeight"] = JsonDefaults.Element(roi.Height);
            var parameters = JsonDefaults.Element(values);
            var errors = Registry.Create(node.TypeId).ValidateParameters(parameters);
            if (errors.Count > 0) throw new ArgumentException(string.Join("; ", errors));
            node.ApplySpecification(node.Specification with { Parameters = parameters });
        }
        else throw new InvalidOperationException("请选择 ROI 跟随、模板匹配、裁切或识别节点进行绑定。");
        SetFormalRoi(roi); Invalidate(bound ?? $"ROI 已绑定到「{node.Name}」。Ctrl+Z 可撤销。");
    }
    public void SelectOutput(OutputValueRow output)
    {
        if (!SelectedOutputs.Any(row => ReferenceEquals(row, output))) return;
        if (_resultPreviewNode is not null)
        {
            _resultPreviewPort = output.PortName;
            ApplyResultPreview(output);
            ReportOutputSelection(output);
            return;
        }
        _selectedOutputInspection = OutputInspector.Describe(output); Notify(nameof(SelectedOutputInspection));
        if (output.Value is ImageFrame frame && !frame.IsDisposed) { SetDisplay(frame); RestoreEditableRoi(); BuildOverlays(); }
        if (output.Value is VisionCollection or CollectionDisplayResult) RefreshCollectionDisplay(output.Value);
        ReportOutputSelection(output);
    }
    private void ReportOutputSelection(OutputValueRow output)
    {
        SetStatus(output.Label);
        if (output.EnglishSummary is { } english) EnglishStatusMessage = $"{output.NodeId}.{output.PortName} — {english}";
    }
    public bool InspectOutput(string nodeId, string portName)
    {
        var node = Nodes.FirstOrDefault(n => n.NodeId == nodeId); if (node is null) return false;
        SelectedNode = node;
        BrowseResult(node, portName);
        if (ResultPreview?.Status == ResultPreviewStatus.Ready && SelectedOutputs.FirstOrDefault(o => o.PortName == portName) is { } output)
        {
            ReportOutputSelection(output);
            return true;
        }
        SetStatus($"{node.Name}.{portName} 没有本次有效数据（{node.Status}）。请运行节点；未选分支不会复用旧值。");
        return false;
    }
    public void SetStatus(string message) { EnglishStatusMessage = null; Set(ref _status, message, nameof(StatusMessage)); }
    public void Cancel()
    {
        _runCancellation?.Cancel();
        _imageLoadCancellation?.Cancel();
        if (IsBusy && !_disposed) SetStatus("正在取消，等待当前运算安全结束…");
    }

    public async Task NewAsync()
    {
        var request = BeginRequest(); await _operationGate.WaitAsync();
        try
        {
            CheckAlive(); SetBusy(true, true);
            if (request != _requests) return;
            await ResetExecutionServicesAsync();
            Invalidate("已创建新工程。"); ReleaseSource();
            _document = new(); _projectName = "新建工程"; _projectPath = null;
            StationSettings = null;
            InvalidStationSettings = false;
            _resourceRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionStudio", "Unsaved", Guid.NewGuid().ToString("N"));
            ReplaceGraph(_document, null); SetEditedRoi(null); MarkSavedState(); NotifyProjectProperties();
            ResetHistory();
        }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }
    public Task OpenAsync(string path) => OpenInternalAsync(path, true);
    public Task OpenConfigurationAsync(string path) => OpenInternalAsync(path, false);
    private async Task OpenInternalAsync(string path, bool loadImagePreview)
    {
        var request = BeginRequest(); await _operationGate.WaitAsync();
        try { CheckAlive(); SetBusy(true, true); await LoadCoreAsync(Path.GetFullPath(path), request, loadImagePreview); }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }
    private async Task LoadCoreAsync(string path, long request, bool loadImagePreview = true)
    {
        var document = await Task.Run(() => _store.LoadForEditingAsync(path));
        var root = Path.GetDirectoryName(path)!;
        var inputNode = document.Nodes.FirstOrDefault(n => n.NodeTypeId == "ImageInput" && n.IsEnabled);
        var input = inputNode?.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options);
        var suppliedInput = inputNode is not null && ProjectResourcePaths.HasConnectedImageInput(document, inputNode);
        string? missingPreview = null;
        ImageFrame? image = null; LargeFilePreview? preview = null;
        EditorLayout? layout = null; string? layoutError = null;
        StationProjectSettings? station = null;
        string? stationError = null;
        try
        {
            if (loadImagePreview && !suppliedInput && input is { Path.Length: > 0 })
            {
                var pathToImage = ProjectStore.ResolveResourcePath(root, input.Path);
                try
                {
                    var loaded = await ReadFilePreviewAsync(inputNode!.NodeId, pathToImage, input, request);
                    if (loaded is null) return;
                    (image, preview) = loaded.Value;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException)
                {
                    // A missing preview must not prevent repairing a moved project. Never substitute a cached frame.
                    missingPreview = pathToImage;
                }
            }
            try { layout = await EditorLayoutStore.LoadAsync(path, document.ProjectId); }
            catch (InvalidDataException ex) { layoutError = ex.Message; }
            try { station = await Task.Run(() => StationProjectSettings.Read(path, document.ProjectId)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { stationError = ex.Message; }
            if (_disposed || request != _requests) return;
            await ResetExecutionServicesAsync();
            Invalidate("工程已打开。"); ReleaseSource();
            _document = document; _projectName = document.ProjectName; _projectPath = path; _resourceRoot = root;
            StationSettings = station;
            InvalidStationSettings = stationError != null;
            _sourceImage = image; _largeFilePreview = preview; image = null; ReplaceGraph(document, layout);
            _previewInputId = _sourceImage == null ? null : inputNode?.NodeId;
            var overlappingLayout = layout is { PreservePlacement: false } && GraphLayout.NeedsSpacing(Nodes);
            if (layout is null || overlappingLayout)
            {
                var byId = Nodes.ToDictionary(node => node.NodeId, StringComparer.Ordinal);
                foreach (var position in GraphLayout.Arrange(Nodes, document.Connections))
                {
                    var node = byId[position.NodeId];
                    node.X = position.X; node.Y = position.Y;
                }
            }
            else if (layout.PreservePlacement)
            {
                // An assistant can append operators to a saved project without updating its sidecar.
                var known = layout.Nodes.Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
                var occupied = Nodes.Where(n => known.Contains(n.NodeId)).ToList();
                foreach (var node in Nodes.Where(n => !known.Contains(n.NodeId)))
                {
                    (node.X, node.Y) = GraphLayout.FindSlot(occupied, node.Descriptor, 32, 32);
                    occupied.Add(node);
                }
            }
            SetEditedRoi(document.ROI.FirstOrDefault()); SetDisplay(_sourceImage); MarkSavedState();
            NotifyProjectProperties(); BuildOverlays();
            ResetHistory();
            if (missingPreview is not null)
            {
                SelectedNode = Nodes.First(n => n.NodeId == inputNode!.NodeId);
                SetStatus($"缺少输入图，请重新选择原图，或从原电脑导出 .vspkg 工程包。找不到：{missingPreview}");
                EnglishStatusMessage = $"Input image missing. Select the original image or export a .vspkg on the source PC. Missing file: {missingPreview}";
                return;
            }
            if (stationError != null) { SetStatus(stationError); return; }
            var repair = new GraphValidator(Registry).Validate(document.ToGraph(), false).FirstOrDefault();
            if (repair != null) { SetStatus("请先修复接线。 " + repair); return; }
            SetStatus(layoutError is not null ? "工程已打开，布局已重置：" + layoutError : overlappingLayout
                ? "已整理重叠的节点位置。保存工程可保留新布局。" : "工程已打开；使用相同 Runtime 执行。");
        }
        finally { image?.Dispose(); }
    }
    public async Task SaveAsync(string? path = null)
    {
        Cancel(); await _operationGate.WaitAsync();
        try
        {
            CheckAlive(); SetBusy(true, true);
            var target = Path.GetFullPath(path ?? ProjectPath ?? throw new InvalidOperationException("请选择工程保存路径。"));
            var root = Path.GetDirectoryName(target)!;
            var snapshot = ProjectResourcePaths.Rebase(SnapshotProject(), ResourceRoot, root);
            ValidateFileReferences(snapshot, root);
            var layout = new EditorLayout(1, snapshot.ProjectId, Nodes.Select(n => new EditorNodeLayout(n.NodeId, n.X, n.Y)).ToArray())
            { PreservePlacement = true };
            var warning = await Task.Run(() => EditorLayoutStore.SaveAsAsync(ProjectPath, target, layout, () => _store.SaveAsync(target, snapshot)));
            _document = snapshot; _projectPath = target; _resourceRoot = root;
            foreach (var spec in snapshot.Nodes) Nodes.Single(n => n.NodeId == spec.NodeId).ApplySpecification(spec);
            MarkSavedState(); NotifyProjectProperties(); SetStatus(warning ?? "工程和编辑器布局已保存。");
        }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }
    public async Task RenameSavedProjectAsync(string path, string name)
    {
        var target = Path.GetFullPath(path);
        await _operationGate.WaitAsync();
        try
        {
            CheckAlive(); SetBusy(true, true);
            var isCurrent = string.Equals(ProjectPath, target, StringComparison.OrdinalIgnoreCase);
            await _store.RenameAsync(target, name, isCurrent ? _document.ProjectId : null);
            if (!isCurrent) return;
            _document = _document with { ProjectName = name };
            _savedProjectName = name;
            Set(ref _projectName, name, nameof(ProjectName));
            Notify(nameof(HasChanges));
            SetStatus("工程名称已修改。");
        }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }

    public Task ImportImageAsync(string path, PixelFormat? format = null)
    {
        var sources = Nodes.Where(n => n.TypeId == "ImageInput").ToArray();
        var node = SelectedNode is { TypeId: "ImageInput" } selected ? selected :
            sources.Length > 1 ? throw new InvalidOperationException("有多个图像输入，请先选中需要换图的输入节点。") :
            sources.FirstOrDefault();
        var previous = node?.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options) ?? new();
        return ChangeImageFileAsync(node, previous with { Path = Path.GetFullPath(path), PixelFormat = format ?? previous.PixelFormat });
    }
    public async Task CreateDemoAsync(string directory)
    {
        var request = BeginRequest(); await _operationGate.WaitAsync();
        try
        {
            CheckAlive(); if (request != _requests) return; SetBusy(true, true);
            var path = await Task.Run(async () =>
            {
                var root = ExampleCatalog.CreateProjectCopyDirectory(directory);
                DemoProjectFactory.CreateResources(root);
                var copy = Path.Combine(root, "flow-b.json");
                await _store.SaveAsync(copy, DemoProjectFactory.Create(true));
                return copy;
            });
            if (request == _requests) await LoadCoreAsync(path, request);
        }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }
    public async Task RunAsync(EditorRunMode mode = EditorRunMode.All)
    {
        var request = _requests;
        Cancel(); await _operationGate.WaitAsync();
        try
        {
            CheckAlive(); if (request != _requests) return; SetBusy(true, false);
            var project = SnapshotProject(); var selected = SelectedNode?.NodeId; var root = ResourceRoot;
            if (mode != EditorRunMode.All && selected is null) throw new InvalidOperationException("请选择需要运行的节点。");
            if (mode != EditorRunMode.All && SelectedNode is { IsEnabled: false }) throw new InvalidOperationException("已禁用节点不能运行，请先启用并手动恢复连线。");
            _bindingPoses.Clear(); _bindingImageSpaces.Clear();
            await WithPreparedInputAsync(() => ExecuteTrackedRunAsync(project.ProjectName, "正在后台执行…", async ct => mode switch
            {
                EditorRunMode.All => new SessionExecution(await _executor.ExecuteAsync(project.ToGraph(), root, ct), []),
                EditorRunMode.ToSelected => new SessionExecution(await _executor.ExecuteToAsync(DependencyGraph(project, selected!), selected!, root, ct), []),
                EditorRunMode.Single => await ExecuteSingleFreshAsync(project, selected!, root, ct),
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            }, mode: mode));
        }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }
    private async Task<SessionExecution> ExecuteSingleFreshAsync(ProjectDocument project, string selected, string root, CancellationToken ct)
    {
        // The projection must see the producing edges, which a dictionary of scalar inputs would lose.
        var type = project.Nodes.Single(n => n.NodeId == selected).NodeTypeId;
        if (ProjectionInputGuard.AppliesTo(type) || type == "ImageDisplay")
            return new SessionExecution(await _executor.ExecuteToAsync(DependencyGraph(project, selected), selected, root, ct), []);
        var snapshots = new List<RunResult>();
        try
        {
            var inputs = new Dictionary<string, object>(StringComparer.Ordinal);
            var incoming = project.Connections.Where(e => e.TargetNodeId == selected).ToArray();
            if (incoming.Length > 0)
            {
                var dependency = DependencyGraph(project, selected);
                var prefixGraph = new NodeGraph(dependency.Nodes.Where(n => n.NodeId != selected), dependency.Connections.Where(e => e.TargetNodeId != selected));
                var prefix = await _executor.ExecuteAsync(prefixGraph, root, ct); snapshots.Add(prefix);
                var descriptor = Registry.Create(project.Nodes.Single(n => n.NodeId == selected).NodeTypeId).Descriptor;
                var ports = NodePorts.Inputs(descriptor).ToDictionary(p => p.Name);
                object? Read(NodeConnection edge)
                {
                    var source = prefix.Nodes[edge.SourceNodeId];
                    if (source.Status != NodeExecutionStatus.Success) return null;
                    if (edge.SourcePort == NodePorts.Completed) return ControlSignal.Active;
                    return source.Outputs.GetValueOrDefault(edge.SourcePort);
                }
                var controlEdges = incoming.Where(e => ports[e.TargetPort].Kind == PortKind.Control).ToArray();
                foreach (var edge in controlEdges)
                    if (Read(edge) is ControlSignal signal) inputs[edge.TargetPort] = signal;
                    else if (prefix.Nodes[edge.SourceNodeId] is { Status: NodeExecutionStatus.Success } or { SkipReason: NodeSkipReason.InactiveBranch })
                        inputs[edge.TargetPort] = ControlSignal.Inactive;
                var closed = inputs.TryGetValue(NodePorts.Execute, out var gate) && gate is ControlSignal { IsActive: false };
                var merge = Registry.Create(project.Nodes.Single(n => n.NodeId == selected).NodeTypeId) as IExclusiveBranchMergeNode;
                foreach (var edge in incoming.Where(e => ports[e.TargetPort].Kind == PortKind.Data))
                {
                    if (closed) break;
                    if (merge?.Branches.FirstOrDefault(b => b.ValuePort == edge.TargetPort) is { } branch &&
                        inputs.GetValueOrDefault(branch.ControlPort) is ControlSignal { IsActive: false }) continue;
                    if (Read(edge) is { } value) inputs.Add(edge.TargetPort, value);
                    else if (prefix.Nodes[edge.SourceNodeId].SkipReason == NodeSkipReason.InactiveBranch)
                    { inputs[NodePorts.Execute] = ControlSignal.Inactive; closed = true; }
                    else throw new InvalidOperationException($"单节点输入 {edge.SourceNodeId}.{edge.SourcePort} 本次不可用：{prefix.Nodes[edge.SourceNodeId].ErrorMessage}");
                }
                if (!closed)
                    foreach (var edge in controlEdges.Where(e => !inputs.ContainsKey(e.TargetPort)))
                        throw new InvalidOperationException($"控制来源 {edge.SourceNodeId} 本次未成功：{prefix.Nodes[edge.SourceNodeId].ErrorMessage}");
            }
            var result = await _executor.ExecuteSingleAsync(project.Nodes.Single(n => n.NodeId == selected), inputs, root, ct);
            var execution = new SessionExecution(result, snapshots.ToArray()); snapshots.Clear(); return execution;
        }
        finally { foreach (var snapshot in snapshots) snapshot.Dispose(); }
    }
    public async Task TeachTemplateAsync()
    {
        RequireRoiEditing();
        using var edit = BeginEdit("教学模板");
        Cancel(); await _operationGate.WaitAsync();
        try
        {
            CheckAlive(); SetBusy(true, true);
            var node = SelectedNode is { TypeId: "TemplateMatching" } selected ? selected : throw new InvalidOperationException("请选择模板匹配节点。");
            var roi = EditedRoi ?? throw new InvalidOperationException("请先绘制模板区域。");
            if (Math.Abs(roi.AngleDegrees) > 1e-8) throw new NotSupportedException("第一轮模板教学要求轴对齐矩形；旋转 ROI 可用于检测跟随。");
            using var fallback = DisplayImage?.Share();
            var project = SnapshotProject(); var imageEdge = project.Connections.FirstOrDefault(e => e.TargetNodeId == node.NodeId && e.TargetPort == "Image");
            var templatePath = Path.Combine(ResourceRoot, "resources", "template-" + Guid.NewGuid().ToString("N") + ".json");
            var root = ResourceRoot;
            await WithPreparedInputAsync(() => Task.Run(async () =>
            {
                using var upstream = imageEdge is null ? null : await _executor.ExecuteToAsync(DependencyGraph(project, imageEdge.SourceNodeId), imageEdge.SourceNodeId, root);
                var image = imageEdge is null ? fallback ?? throw new InvalidOperationException("请先导入教学图像。")
                    : upstream!.Nodes[imageEdge.SourceNodeId].Output<ImageFrame>(imageEdge.SourcePort);
                if (image.PixelFormat.IsBayer()) throw new NotSupportedException("Bayer 教学图请先通过显式像素格式转换节点。");
                RoiTransformer.ValidateInImage(roi, image);
                var x = (int)Math.Floor(roi.CenterX - roi.Width / 2 - image.CoordinateSpace.OriginX);
                var y = (int)Math.Floor(roi.CenterY - roi.Height / 2 - image.CoordinateSpace.OriginY);
                var right = (int)Math.Ceiling(roi.CenterX + roi.Width / 2 - image.CoordinateSpace.OriginX);
                var bottom = (int)Math.Ceiling(roi.CenterY + roi.Height / 2 - image.CoordinateSpace.OriginY);
                if (right - x < 4 || bottom - y < 4) throw new ArgumentException("模板区域至少需要 4×4 像素。");
                using var crop = image.CreateView(x, y, right - x, bottom - y);
                using var model = new TemplateModel(crop, node.NodeId);
                TemplateResourceStore.Save(templatePath, model);
            }));
            var p = node.Parameters.Deserialize<TemplateMatchingParameters>(JsonDefaults.Options)!;
            node.ApplySpecification(node.Specification with { Parameters = JsonDefaults.Element(p with { TemplatePath = templatePath }) });
            _document.TemplateResources.RemoveAll(r => r.ResourceId == node.NodeId);
            _document.TemplateResources.Add(new(node.NodeId, templatePath));
            foreach (var pair in _installedAlgorithms) _document.AlgorithmVersion[pair.Key] = pair.Value;
            Invalidate("模板已在当前上游预处理域教学并写入正式工程资源。");
        }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }
    public async Task CloseAsync()
    {
        BeginRequest(); await _operationGate.WaitAsync();
        try { await ResetExecutionServicesAsync(); Invalidate("会话已关闭。", false); ReleaseSource(); }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }
    public ProjectDocument SnapshotProject() => _document with
    {
        ProjectName = ProjectName,
        Nodes = Nodes.Select(n => n.Specification with { Parameters = n.Parameters.Clone() }).ToList(),
        Connections = Connections.Select(c => c.ToContract()).ToList(), ROI = _document.ROI.ToList(),
        TemplateResources = _document.TemplateResources.ToList(), AlgorithmVersion = new(_document.AlgorithmVersion, StringComparer.Ordinal)
    };

    private void ReplaceGraph(ProjectDocument project, EditorLayout? layout)
    {
        _selectedNode = null; Notify(nameof(SelectedNode));
        if (!_restoringHistory)
        {
            _projectGeneration++;
            Notify(nameof(ProjectGeneration));
        }
        Connections.Clear(); Nodes.Clear();
        var positions = layout?.Nodes.ToLookup(n => n.NodeId, StringComparer.Ordinal);
        for (var i = 0; i < project.Nodes.Count; i++)
        {
            var spec = project.Nodes[i]; var location = positions?[spec.NodeId].FirstOrDefault();
            Nodes.Add(new(spec, Registry.Create(spec.NodeTypeId).Descriptor, location?.X ?? 0, location?.Y ?? 0));
        }
        var byId = Nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        foreach (var edge in project.Connections)
        {
            var source = byId[edge.SourceNodeId].AllOutputs.Single(p => p.Name == edge.SourcePort);
            var target = byId[edge.TargetNodeId].AllInputs.Single(p => p.Name == edge.TargetPort);
            Connections.Add(new(source, target));
        }
        SelectedNode = Nodes.FirstOrDefault();
    }
    private sealed record SessionExecution(RunResult Result, IReadOnlyList<RunResult> SupportingRuns) : IDisposable
    {
        public void Dispose() { Result.Dispose(); foreach (var support in SupportingRuns) support.Dispose(); }
    }
    private static NodeGraph DependencyGraph(ProjectDocument project, string target)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal); var queue = new Stack<string>(); queue.Push(target);
        while (queue.TryPop(out var node))
        {
            if (!selected.Add(node)) continue;
            foreach (var edge in project.Connections.Where(e => e.TargetNodeId == node)) queue.Push(edge.SourceNodeId);
        }
        return new(project.Nodes.Where(n => selected.Contains(n.NodeId)), project.Connections.Where(e => selected.Contains(e.SourceNodeId) && selected.Contains(e.TargetNodeId)));
    }
    private void Publish(SessionExecution execution)
    {
        var result = execution.Result;
        // Adopt the actual runtime input as the fallback preview. This removes the duplicate independently
        // decoded source after a run and prevents a changed ImageInput from reverting to an old image.
        var inputIds = Nodes.Where(n => n.TypeId is "ImageInput" or "VirtualCamera" or "CameraInput").Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
        var runtimeSource = execution.SupportingRuns.Append(result).SelectMany(r => r.Nodes.Values)
            .FirstOrDefault(n => inputIds.Contains(n.NodeId) && n.Outputs.GetValueOrDefault("Image") is ImageFrame);
        if (runtimeSource?.Outputs["Image"] is ImageFrame runtimeInput)
        {
            _previewInputId = runtimeSource.NodeId;
            var next = runtimeInput.Share(); var previous = _sourceImage;
            if (previous?.BufferHandle != next.BufferHandle) _largeFilePreview = null;
            _sourceImage = next; previous?.Dispose();
        }
        // The active source has its own import budget. Its views share an allocation and are free in the result budget.
        var largeSource = runtimeSource != null && ImageFile.IsLargeGrayFrame(_sourceImage) ? _sourceImage!.BufferHandle : null;
        var bytes = ResultImageBytes(execution.SupportingRuns.Append(result));
        var keepImages = bytes <= ResultImageBudgetBytes;
        RecordGeneratedText(execution);
        _hasPublishedResults = true;
        foreach (var (id, node) in result.Nodes)
        {
            var model = Nodes.FirstOrDefault(n => n.NodeId == id);
            if (model is not null)
            {
                model.Status = model.IsEnabled ? node.Status.ToString() : "已禁用"; model.ErrorMessage = node.ErrorMessage ?? ""; model.ExecutionMilliseconds = node.ExecutionTime.TotalMilliseconds;
                model.Summary = NodeSummary(node.Outputs);
                model.EnglishSummary = EnglishNodeSummary(node.Outputs, _englishGeneratedText.GetValueOrDefault((id, "Text")));
            }
            Results.Add(new(id, model?.Name ?? id, node.Status.ToString(), node.ExecutionTime.TotalMilliseconds, node.ErrorMessage ?? ""));
            var outputs = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (port, value) in node.Outputs)
            {
                if (keepImages || value is not IDisposable) outputs.Add(port, value);
                else if (value is ImageFrame sourceView && sourceView.BufferHandle == largeSource)
                {
                    var share = sourceView.Share();
                    _retainedSourceViews.Add(share);
                    outputs.Add(port, share);
                }
                else _discardedOutputs.Add((id, port));
            }
            _outputs[id] = outputs;
        }
        var succeeded = result.Success; var error = result.ErrorMessage; var total = result.ExecutionTime.TotalMilliseconds;
        if (!succeeded && result.Status == NodeExecutionStatus.Failed)
        {
            var failed = result.Nodes.Values.FirstOrDefault(n => n.Status == NodeExecutionStatus.Failed);
            var invalid = result.Nodes.Values.FirstOrDefault(n => n.Outputs.GetValueOrDefault("Valid") is false &&
                n.Outputs.GetValueOrDefault("ErrorReason") is string { Length: > 0 });
            var problem = failed ?? invalid;
            if (problem != null && Nodes.FirstOrDefault(n => n.NodeId == problem.NodeId) is { } source)
            {
                var detail = problem.ErrorMessage ?? problem.Outputs.GetValueOrDefault("ErrorReason");
                error = $"「{source.Name}」{detail}";
            }
        }
        if (keepImages) { _retainedRun = result; _supportingRuns.AddRange(execution.SupportingRuns); } else execution.Dispose();
        BuildOverlays(); RefreshSelectedOutputs(); NotifyImageMemory(); Notify(nameof(CurrentOutputs));
        var inactiveVerdict = Nodes.FirstOrDefault(n => n.TypeId is "ResultDecision" or "MultiConditionDecision" &&
            result.Nodes.TryGetValue(n.NodeId, out var state) && state.SkipReason == NodeSkipReason.InactiveBranch);
        if (succeeded && inactiveVerdict != null)
            error = $"「{inactiveVerdict.Name}」本帧判定未执行。请核对控制分支，必要时使用「编辑 → 补齐判定分支」。";
        if (succeeded && error == null && Nodes.FirstOrDefault(n => n.TypeId == "CircleEdgePoints" &&
            _outputs.TryGetValue(n.NodeId, out var row) && row.GetValueOrDefault("Valid") is false) is { } circle)
            error = $"「{circle.Name}」圆边缘不足。打开新手助手查看建议。{WorkflowCheck.CircleHint(circle, false, GuideInput(circle))}";
        if (succeeded && error == null && Nodes.FirstOrDefault(n => n.TypeId == "CircleFit" &&
            _outputs.TryGetValue(n.NodeId, out var row) && row.GetValueOrDefault("Valid") is false) is { } fit)
            error = $"「{fit.Name}」拟合失败。{WorkflowCheck.FitHint(this, fit, false)}";
        var prefix = IsPartialRun ? "局部调试 · 整体判定待 F5 全流程运行 · " : "";
        SetStatus(prefix + $"运行{(succeeded ? "完成" : "失败")} · {total:F2} ms" + (error is null ? "" : " · " + error)
            + (keepImages ? "" : " · 额外图像超过结果缓存上限。请使用较小 ROI 或减少中间图像。"));
    }
    private void RefreshSelectedOutputs()
    {
        _selectedOutputInspection = null; Notify(nameof(SelectedOutputInspection));
        SelectedOutputs.Clear();
        if (_resultPreviewNode is not null && !Nodes.Contains(_resultPreviewNode))
        {
            _resultPreviewNode = null;
            _resultPreviewPort = null;
        }
        if ((_resultPreviewNode ?? SelectedNode) is { } node && _outputs.TryGetValue(node.NodeId, out var outputs))
            foreach (var (port, value) in outputs)
            {
                var generatedText = _englishGeneratedText.GetValueOrDefault((node.NodeId, port));
                SelectedOutputs.Add(new(node.NodeId, port, Summarize(value), value)
                { EnglishSummary = EnglishOutputSummary(generatedText ?? value), GeneratedEnglishText = generatedText });
            }
        Notify(nameof(CurrentInspectionReport)); Notify(nameof(IterationTraces));
        if (_resultPreviewNode is not null)
        {
            var output = _resultPreviewPort is { } port
                ? SelectedOutputs.FirstOrDefault(o => o.PortName == port)
                : SelectedOutputs.Where(IsPreviewOutput).OrderBy(PreviewPriority).FirstOrDefault();
            ApplyResultPreview(output);
            return;
        }
        ResultPreview = null;
        Notify(nameof(ResultPreview));
        RefreshCollectionDisplay();
        var image = SelectedNode is { } selected ? FindDisplayImage(selected.NodeId, new()) : null;
        if (_pendingRoiBinding && _editedRoi is { } pending && image is not null && image.CoordinateSpace.Id != pending.CoordinateSpaceId &&
            _sourceImage?.CoordinateSpace.Id == pending.CoordinateSpaceId) image = _sourceImage;
        SetDisplay(image ?? _sourceImage);
        RestoreEditableRoi(); BuildOverlays();
    }
    private ImageFrame? FindDisplayImage(string id, HashSet<string> visited)
    {
        if (!visited.Add(id)) return null;
        if (_outputs.TryGetValue(id, out var values) && values.Values.OfType<ImageFrame>().FirstOrDefault() is { } image) return image;
        foreach (var edge in Connections.Where(c => c.Target.Node.NodeId == id))
            if (FindDisplayImage(edge.Source.Node.NodeId, visited) is { } parent) return parent;
        return null;
    }
    private void BuildOverlays()
    {
        var space = _displayImage?.CoordinateSpace.Id ?? _sourceImage?.CoordinateSpace.Id ?? "image";
        var failure = _outputs.Values.SelectMany(v => v.Values).OfType<TemplateMatchResult>().Any(m => !m.Success);
        _outputs.TryGetValue(SelectedNode?.NodeId ?? "", out var selectedValues);
        var explicitDisplay = SelectedNode?.TypeId == "ImageDisplay";
        var overlays = explicitDisplay ? new List<OverlayItem>() : _document.ROI.Where(r => r.CoordinateSpaceId == space)
            .Select(r => new OverlayItem("参考 ROI", r, OverlayKind.ReferenceRoi, !failure)).ToList();
        var values = explicitDisplay ? selectedValues?.Values ?? [] : _outputs.Values.SelectMany(v => v.Values);
        foreach (var value in values)
                switch (value)
                {
                    case TemplateMatchResult { Success: true, MatchedRegion: { } region } match when region.CoordinateSpaceId == space:
                        overlays.Add(new($"匹配 {match.Score:F3}", region, OverlayKind.Match)); break;
                    case RotatedRectRoi followed when !failure && followed.CoordinateSpaceId == space:
                        overlays.Add(new("跟随 ROI", followed, OverlayKind.FollowedRoi)); break;
                }
        var blobResults = selectedValues?.Values.OfType<BlobResults>().FirstOrDefault()
            ?? (explicitDisplay ? null : _outputs.Values.SelectMany(v => v.Values).OfType<BlobResults>().LastOrDefault(b => b.CoordinateSpaceId == space));
        if (blobResults is not null && blobResults.CoordinateSpaceId == space)
            overlays.AddRange(blobResults.Items.Select((blob, i) => new OverlayItem($"Blob {i + 1}", blob.Bounds.ToRotated(space), OverlayKind.Blob)));
        _overlays = overlays; Notify(nameof(Overlays));
        _measurementOverlays = _outputs.Values.SelectMany(v => v.Values).OfType<MeasurementResult>()
            .Where(r => r.Valid && r.CoordinateSpaceId == space).SelectMany(r => r.Overlays)
            .Where(o => o.CoordinateSpaceId == space).Distinct().Take(256).ToArray();
        Notify(nameof(MeasurementOverlays));
        _recognitionOverlays = values.SelectMany(value => value switch
        {
            OcrResult { Success: true } r => r.Overlays,
            CodeReadResult { Success: true } r => r.Overlays,
            YoloInferenceResult { Success: true } r => r.Overlays,
            _ => (IReadOnlyList<RecognitionOverlay>)[]
        }).Where(o => o.CoordinateSpaceId == space).Distinct().Take(256).ToArray();
        Notify(nameof(RecognitionOverlays));
    }
    private static string NodeSummary(IReadOnlyDictionary<string, object> values)
    {
        if (values.Values.OfType<IterationBatch>().FirstOrDefault() is { } batch)
            return $"已完成 {batch.CompletedCount}/{batch.Results.Count} · 异常 {batch.FailedCount}\n" + (batch.Cancelled ? "已取消 · 部分结果" : batch.Complete ? "遍历结束" : "未完成 · 请查看错误及未运行项");
        var display = values.Values.OfType<CollectionDisplayResult>().FirstOrDefault();
        if (display is not null) return display.Summary;
        var ocr = values.Values.OfType<OcrResult>().FirstOrDefault();
        if (ocr is not null) return $"识别：{ocr.Status} · {ocr.Confidence:P1}\n" + (ocr.Success ? BoundText(ocr.Text, 160) : BoundText(ocr.FailureReason ?? "未识别", 160));
        if (values.TryGetValue("Saved", out var saved) && saved is true &&
            values.TryGetValue("Path", out var path) && path is string outputPath)
            return "已保存 · " + Path.GetFileName(outputPath) +
                (values.TryGetValue("RowCount", out var count) && count is int rows ? $" · {rows} 行" : "");
        if (values.TryGetValue("Text", out var text) && text is string t) return t.Length == 0 ? "（空文本）" : BoundText(t, 240);
        var collection = values.Values.OfType<VisionCollection>().FirstOrDefault();
        return collection is null ? "" : $"{collection.Kind} · {collection.Count}项";
    }
    private static string BoundText(string text, int maximum) => text.Length <= maximum ? text : text[..maximum] + "…（详情查看完整内容）";
    private static string Summarize(object value) => value switch
    {
        LineFitOutput fit => Summarize(fit.Result),
        CircleFitOutput fit => Summarize(fit.Result),
        VisionCollection c => $"{c.Kind} · {c.Count}项（只读集合）",
        VisionItem i => $"{i.Kind} · {i.State} · {i.Origin.Key}",
        CollectionDisplayResult d => d.Summary,
        IterationBatch b => $"已完成{b.CompletedCount}/{b.Results.Count} · 完整={b.Complete} · 取消={b.Cancelled}" + b.Error,
        IterationTraceStore t => $"{t.Traces.Count}个调试迭代 · 图像{t.RetainedBytes:N0} B",
        CameraFrameInfo frame => $"采集 #{frame.Sequence} · {frame.Width}×{frame.Height} {frame.PixelFormat} · {frame.SourceName}",
        ImageFrame image => $"{image.Width}×{image.Height} {image.PixelFormat}",
        TemplateMatchResult m => $"{(m.Success ? "成功" : "失配")} 分数={m.Score:F5} 中心=({m.CenterX:F3},{m.CenterY:F3}) 角度={m.AngleDegrees:F3}° 尺度={m.Scale:F4}" + (m.FailureReason is null ? "" : " " + m.FailureReason),
        InspectionDecision d => d.Verdict + " " + d.Reason,
        InspectionReport r => $"{r.Verdict} · Blob={r.BlobCount?.ToString() ?? "—"} · Score={r.MatchScore?.ToString("F3", CultureInfo.InvariantCulture) ?? "—"}" + (r.Communication is null ? "" : " · " + r.Communication.State),
        CommunicationStatus c => $"{c.State} · {c.BytesTransferred} B · {c.Description}",
        MeasurementResult m => $"{m.Kind} · {(m.Valid ? "有效" : "无效")} · {m.Unit}" + (m.ErrorReason is null ? "" : " · " + m.ErrorReason),
        OcrResult r => $"OCR · {(r.Success ? "成功" : "未识别")} · {r.Confidence:P1} · {r.Words.Count}词" + (r.FailureReason is null ? "" : " · " + r.FailureReason),
        CodeReadResult r => $"{r.Format} · {(r.Success ? "成功" : "未识别")} · {r.Codes.Count}个" + (r.FailureReason is null ? "" : " · " + r.FailureReason),
        YoloInferenceResult r => $"YOLO · {(r.Success ? "成功" : "失败")} · {r.Detections.Count}个目标 · {r.ExecutionTime.TotalMilliseconds:F1} ms" + (r.FailureReason is null ? "" : " · " + r.FailureReason),
        EdgePointSet p => $"{p.Points.Count} 个测量点 · {p.CoordinateSpaceId}",
        BlobResults b => $"{b.Count} 个对象；" + string.Join("; ", b.Items.Take(5).Select(i => $"面积={i.Area}, 中心=({i.CenterX:F2},{i.CenterY:F2})")) + (b.Count > 5 ? " …（点击查看字段）" : ""),
        CoordinateTransform2D t => $"{t.SourceSpaceId} → {t.TargetSpaceId}（仿射坐标变换）",
        Array array => $"{array.GetType().GetElementType()?.Name}[{array.Length}]",
        string text => text.Length <= 512 ? text : text[..512] + $" …（共{text.Length}字符）",
        bool boolean => boolean ? "True" : "False",
        _ => JsonSerializer.Serialize(value, value.GetType(), JsonDefaults.Options)
    };
    private void SetDisplay(ImageFrame? frame)
    {
        if (frame is not null && _displayImage is not null && !frame.IsDisposed && !_displayImage.IsDisposed &&
            frame.BufferHandle == _displayImage.BufferHandle && frame.Width == _displayImage.Width && frame.Height == _displayImage.Height && frame.CoordinateSpace == _displayImage.CoordinateSpace) return;
        var next = frame?.Share(); var old = _displayImage; _displayImage = next; Notify(nameof(DisplayImage)); old?.Dispose();
        if (_resultPreviewNode is null && frame is not null && _editedRoi is not null && frame.CoordinateSpace.Id != _editedRoi.CoordinateSpaceId) SetEditedRoi(null);
    }
    private void ClearResults()
    {
        _selectedOutputInspection = null; Notify(nameof(SelectedOutputInspection));
        SelectedOutputs.Clear(); Results.Clear(); _outputs.Clear(); _englishGeneratedText.Clear();
        _discardedOutputs.Clear(); _hasPublishedResults = false; IsPartialRun = false;
        SetDisplay(_resultPreviewNode is null ? _sourceImage : null);
        RefreshCollectionDisplay(); Notify(nameof(IterationTraces));
        Notify(nameof(CurrentInspectionReport)); Notify(nameof(CurrentOutputs));
        var previous = _retainedRun; _retainedRun = null; previous?.Dispose();
        foreach (var view in _retainedSourceViews) view.Dispose(); _retainedSourceViews.Clear();
        foreach (var support in _supportingRuns) support.Dispose(); _supportingRuns.Clear();
        foreach (var node in Nodes) { node.Status = node.IsEnabled ? "未运行" : "已禁用"; node.ErrorMessage = ""; node.ExecutionMilliseconds = 0; node.Summary = ""; node.EnglishSummary = ""; }
        if (_resultPreviewNode is not null) RefreshSelectedOutputs();
        else { RestoreEditableRoi(); BuildOverlays(); }
        NotifyImageMemory();
    }
    private void Invalidate(string message, bool markChanges = true, bool preserveRoiDraft = false)
    {
        Cancel(); _revision++; Notify(nameof(Revision));
        if (!preserveRoiDraft) { _pendingRoiBinding = false; _bindingPoses.Clear(); _bindingImageSpaces.Clear(); }
        ClearResults();
        if (markChanges && _editDepth == 0) RefreshChanges(CaptureEdit());
        SetStatus(message);
    }
    private void ReleaseSource()
    { SetDisplay(null); var old = _sourceImage; _sourceImage = null; _previewInputId = null; _largeFilePreview = null; old?.Dispose(); NotifyImageMemory(); }
    private void RestoreEditableRoi()
    {
        if (_pendingRoiBinding) return;
        var roi = SelectedNode?.TypeId switch
        {
            "ROITransform" => SelectedNode.Parameters.Deserialize<ROITransformParameters>(JsonDefaults.Options)?.ReferenceROI,
            "TemplateMatching" => TemplateSearchRoi(SelectedNode) ?? _document.ROI.FirstOrDefault(),
            "CropImage" or "RotatedCrop" => CropInputSpace(SelectedNode) is not null ? CropParameterRoi(SelectedNode) : null,
            "OCR" or "BarcodeReader" or "QRCodeReader" or "YoloInference" =>
                (HasRegionWire(SelectedNode) ? null : RecognitionParameterRoi(SelectedNode)) ?? _document.ROI.FirstOrDefault(),
            _ => _document.ROI.FirstOrDefault()
        };
        SetEditedRoi(roi is not null && (_displayImage is null || roi.CoordinateSpaceId == _displayImage.CoordinateSpace.Id) ? roi : null);
    }
    private RotatedRectRoi? TemplateSearchRoi(EditorNode node)
    {
        if (CropInputSpace(node) is not { } space) return null;
        var options = node.Parameters.Deserialize<TemplateMatchingParameters>(JsonDefaults.Options);
        return options?.Options.SearchRoi?.ToRotated(space);
    }
    private RotatedRectRoi? RecognitionParameterRoi(EditorNode node)
    {
        var p = node.Parameters;
        if (!p.TryGetProperty("UseRoi", out var use) || use.ValueKind != JsonValueKind.True || CropInputSpace(node) is not { } space) return null;
        var defaults = Catalog.Get(node.TypeId).DefaultParameters;
        double Value(string name) => (p.TryGetProperty(name, out var v) ? v : defaults.GetProperty(name)).GetDouble();
        return new RectRoi(Value("RoiX"), Value("RoiY"), Value("RoiWidth"), Value("RoiHeight")).ToRotated(space);
    }
    private RotatedRectRoi CropParameterRoi(EditorNode node)
    {
        var space = CropInputSpace(node) ?? _sourceImage?.CoordinateSpace.Id ?? "image";
        if (node.TypeId == "CropImage")
        {
            var p = node.Parameters.Deserialize<CropImageOptions>(JsonDefaults.Options)!;
            return new RectRoi(p.X, p.Y, p.Width, p.Height).ToRotated(space);
        }
        var rotated = node.Parameters.Deserialize<RotatedCropOptions>(JsonDefaults.Options)!;
        return new(rotated.CenterX + .5, rotated.CenterY + .5, rotated.Width, rotated.Height, rotated.Angle, space);
    }
    private string? CropInputSpace(EditorNode node)
    {
        var edge = Connections.FirstOrDefault(e => e.Target.Node == node && e.Target.Name == "Image");
        if (edge is null) return _sourceImage?.CoordinateSpace.Id;
        if (_outputs.TryGetValue(edge.Source.Node.NodeId, out var outputs) && outputs.TryGetValue(edge.Source.Name, out var value) && value is ImageFrame image)
            return image.CoordinateSpace.Id;
        if (_bindingImageSpaces.TryGetValue((edge.Source.Node.NodeId, edge.Source.Name), out var space)) return space;
        // A new crop creates a different local space each execution. Never guess it from the root image.
        var visited = new HashSet<string>(StringComparer.Ordinal); var pending = new Stack<EditorNode>(); pending.Push(edge.Source.Node);
        while (pending.TryPop(out var parent))
        {
            if (!visited.Add(parent.NodeId)) continue;
            if (parent.TypeId is "CropImage" or "RotatedCrop") return null;
            foreach (var connection in Connections.Where(c => c.Target.Node == parent && c.Target.Name == "Image")) pending.Push(connection.Source.Node);
        }
        return _sourceImage?.CoordinateSpace.Id;
    }
    private void RequireCropInputSpace(EditorNode node, RotatedRectRoi roi)
    {
        var space = CropInputSpace(node);
        if (space is null || space != roi.CoordinateSpaceId)
            throw new InvalidOperationException("ROI 与裁切输入图像坐标空间不一致；请在原图中绘制，或通过已有 ROITransform/CoordinateTransform 显式传递坐标。");
    }
    public bool HasUnboundRegion => _pendingRoiBinding && _editedRoi != null && SelectedNode?.TypeId != "ROITransform";

    private bool HasRegionWire(EditorNode node) => Connections.Any(c => c.Target.Node == node &&
        c.Target.Name is "CropRectangle" or "ROI" or "Pose2D");

    public bool IsReferenceOnly => HasUnboundRegion || SelectedNode switch
    {
        { TypeId: "YoloInference" or "OCR" or "BarcodeReader" or "QRCodeReader" } n =>
            HasRegionWire(n) || RecognitionParameterRoi(n) is null,
        { TypeId: "CropImage" or "RotatedCrop" } n => HasRegionWire(n),
        { TypeId: "TemplateMatching" } n => TemplateSearchRoi(n) is null,
        { TypeId: "ROITransform" } => false,
        _ => true
    };

    private bool KeepDrawnRegion(string type)
    {
        if (!_pendingRoiBinding || type is not ("CropImage" or "RotatedCrop" or "OCR" or "BarcodeReader" or "QRCodeReader" or "YoloInference" or "TemplateMatching" or "CircleEdgePoints"))
            return false;
        // Preserve only the user's rectangle, never a previous run's teaching pose or image metadata.
        _bindingPoses.Clear();
        _bindingImageSpaces.Clear();
        return true;
    }

    private static int PixelSize(double value) => checked((int)Math.Max(1, Math.Round(value, MidpointRounding.AwayFromZero)));

    // Round edges outwards so the selected area stays covered. Remove arithmetic noise
    // close to exact pixel boundaries before rounding, especially at the image border.
    private static CropImageOptions SnapRectangle(RotatedRectRoi roi)
    {
        static double Clean(double v) => Math.Abs(v - Math.Round(v)) <= 1e-8 ? Math.Round(v) : v;
        var left = checked((int)Math.Floor(Clean(roi.CenterX - roi.Width / 2)));
        var top = checked((int)Math.Floor(Clean(roi.CenterY - roi.Height / 2)));
        var right = checked((int)Math.Ceiling(Clean(roi.CenterX + roi.Width / 2)));
        var bottom = checked((int)Math.Ceiling(Clean(roi.CenterY + roi.Height / 2)));
        return new() { X = left, Y = top, Width = checked(right - left), Height = checked(bottom - top) };
    }
    private void SetFormalRoi(RotatedRectRoi roi)
    { if (_document.ROI.Count == 0) _document.ROI.Add(roi); else _document.ROI[0] = roi; }
    private void SetEditedRoi(RotatedRectRoi? roi) { _editedRoi = roi; Notify(nameof(EditedRoi)); }
    private void SetBusy(bool value, bool blocking)
    { _blocking = blocking; Set(ref _busy, value, nameof(IsBusy)); }
    private void NotifyProjectProperties()
    { Notify(nameof(ProjectName)); Notify(nameof(ProjectPath)); Notify(nameof(ResourceRoot)); NotifyImageMemory(); }
    private long BeginRequest() { CheckAlive(); Cancel(); InvalidateAcquisition(); return ++_requests; }
    private void InvalidateAcquisition() { _acquisitionRevision++; Notify(nameof(AcquisitionRevision)); }
    private void CheckAlive() => ObjectDisposedException.ThrowIf(_disposed, this);
    private void CheckEditable() { CheckAlive(); if (_blocking) throw new InvalidOperationException("正在保存或切换工程，请等待当前操作完成。"); }
    private static void ValidateFileReferences(ProjectDocument document, string root)
    {
        foreach (var node in document.Nodes)
        {
            if (!node.IsEnabled) continue;
            if (node.NodeTypeId == "VirtualCamera")
            {
                var folder = node.Parameters.Deserialize<VirtualCameraParameters>(JsonDefaults.Options)!.FolderPath;
                if (!string.IsNullOrWhiteSpace(folder) && !Directory.Exists(ProjectStore.ResolveResourcePath(root, folder)))
                    throw new DirectoryNotFoundException($"节点 {node.Name} 的相机图像文件夹不存在：{folder}");
            }
            if (node.NodeTypeId == "ImageInput" && !ProjectResourcePaths.HasConnectedImageInput(document, node))
            {
                var path = node.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)!.Path;
                if (string.IsNullOrWhiteSpace(path))
                    throw new FileNotFoundException($"节点 {node.Name} 未连接 Image 或 FilePath，也未选择图像文件。请连接输入或选择文件。", path);
                if (!File.Exists(ProjectStore.ResolveResourcePath(root, path)))
                    throw new FileNotFoundException($"节点 {node.Name} 的图像文件不存在：{path}", path);
            }
            if (node.NodeTypeId == "TemplateMatching" && !document.Connections.Any(e => e.TargetNodeId == node.NodeId && e.TargetPort == "Template"))
            {
                var path = node.Parameters.Deserialize<TemplateMatchingParameters>(JsonDefaults.Options)!.TemplatePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(ProjectStore.ResolveResourcePath(root, path)))
                    throw new FileNotFoundException($"节点 {node.Name} 的模板资源不存在：{path}", path);
            }
        }
    }
    public void Dispose()
    {
        if (_disposed) return; InvalidateAcquisition(); _disposed = true; _requests++; Cancel();
        try { ClearResults(); ReleaseSource(); }
        finally { _executionSession.Dispose(); }
    }

    private async Task ResetExecutionServicesAsync()
    {
        var previous = _executionSession;
        await previous.DisposeAsync();
        _executionSession = new();
        _executor = new(Registry, logger: null, services: _executionSession);
    }
}

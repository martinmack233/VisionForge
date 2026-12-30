using System.Security.Cryptography;
using System.Text.Json;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.AI.Inspection;

public sealed record FrozenInput(string NodeId, string Path, string Hash, string EventId);
public sealed record ReplayRequest(ProjectDocument Project, string ProjectRoot, string FinalNode, string FinalPort,
    FrozenInput[] Inputs, string Python = "", string EngineRoot = "", string ExpectedGraphHash = "");

public sealed record ReplayBox(double X, double Y, double Width, double Height, string Label, string Space);
public sealed record ReplayStep(string NodeId, string Kind, string Status, string Evidence, ReplayBox[] Boxes, bool Truncated = false,
    string OriginalEvent = "", string OriginalHash = "");
public sealed record ReplayResult(Guid RunId, string GraphHash, Verdict Decision, ReplayStep[] Steps, string[] Excluded, string Error)
{
    public static ReplayResult Failed(string error) => new(Guid.Empty, "", Verdict.Unknown, [], [], error);
}

// The worker has no access to an EditorSession, a provider registry or an imported plugin assembly.
public static class OfflineReplay
{
    private static readonly HashSet<string> Sources = ["ImageInput", "VirtualCamera", "CameraInput"];
    private static readonly HashSet<string> Outputs = ["SaveImage","GenerateExcel","SerialOpen","SerialSend","SerialClose",
        "TcpConnect","TcpDisconnect","TcpSend","TcpServerSend"];
    public static string Fingerprint(ProjectDocument document) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(document, JsonDefaults.Options)));

    public static string[] InputNodes(ProjectDocument document) =>
        document.Nodes.Where(n => n.IsEnabled && Sources.Contains(n.NodeTypeId) &&
            !document.Connections.Any(e => e.TargetNodeId == n.NodeId && e.TargetPort == "Image")).Select(n => n.NodeId).ToArray();

    public static string[] DecisionNodes(ProjectDocument document) =>
        document.Nodes.Where(n => n.IsEnabled && StationPolicy.IsFinalDecision(n.NodeTypeId))
            .OrderByDescending(n => n.NodeTypeId == "ResultDisplay").Select(n => n.NodeId).ToArray();

    public static FrozenInput[] Bind(HistoryBatch batch, InspectionSummary summary, Observation row, ProjectDocument project, CancellationToken ct)
    {
        var names = InputNodes(project);
        if (names.Length == 0) throw new InvalidDataException("未找到可替换的图像源 / No replaceable image source.");
        if (row.State != EvidenceState.Ready) throw new InvalidDataException("该帧不可回放 / Frame not eligible.");
        var part = names.Length == 1 ? null : summary.Parts.FirstOrDefault(p => p.Key == row.Frame.Key);
        var inputs = names.Length == 1 ? new[] { row } :
            part is { Conflict: false } && row.Used ? part.Observations.Where(o => o.Used).ToArray() :
            throw new InvalidDataException("多源流程需要同轮次的有效视图 / Multiple sources need an unambiguous cycle.");
        if (names.Length > 1 && (inputs.Length != names.Length || inputs.Any(o => o.Frame.SourceNode.Length == 0) ||
            InspectionAggregation.Views(row.Frame.Required).Except(inputs.Select(o => o.Frame.ViewKey)).Any()))
            throw new InvalidDataException("多源流程需指定 source_node_id / Map every view to its source node.");
        return names.Select(name =>
        {
            ct.ThrowIfCancellationRequested();
            var matches = inputs.Where(o => o.Frame.SourceNode == name || names.Length == 1 && o.Frame.SourceNode.Length == 0).ToArray();
            if (matches.Length != 1) throw new InvalidDataException($"图像源缺失或重复 / Missing or duplicate input · {name}");
            var frame = matches[0].Frame;
            var file = InspectionImport.Image(batch, frame, ct);
            return new FrozenInput(name, file, frame.Sha256.Length > 0 ? frame.Sha256 : InspectionImport.Hash(file, ct), frame.EventId);
        }).ToArray();
    }

    // Register only reviewed, in-process calculations. Never call Discover/CreateRegistry here.
    private static NodeRegistry Registry(Dictionary<string, FrozenInput> images)
    {
        var r = new NodeRegistry();
        void Add<T>() where T : IExecutableNode, new() => r.Register(() => new T());
        Add<ImageInputNode>();
        r.Register(() => new FrozenCamera("CameraInput", images));
        r.Register(() => new FrozenCamera("VirtualCamera", images));
        Add<YoloInferenceNode>(); Add<YoloDetectionRoiNode>(); Add<BlobDetectionNode>(); Add<BlobFilterNode>();
        Add<CollectionAdapterNode>(); Add<CollectionFilterNode>(); Add<CollectionCountNode>(); Add<CollectionSelectNode>();
        Add<CollectionSliceNode>(); Add<CollectionSortNode>(); Add<CollectionToRoisNode>(); Add<CollectionDisplayNode>();
        Add<ForEachNode>(); Add<IterationInputNode>(); Add<IterationOutputNode>(); Add<ItemGeometryNode>();
        Add<ItemToRoiNode>(); Add<ItemValueNode>(); Add<RoiCollectionNode>();
        Add<ResultDecisionNode>(); Add<ResultDisplayNode>(); Add<ResultFormatterNode>(); Add<ImageDisplayNode>();
        Add<IfElseNode>(); Add<MergeNode>(); Add<LogicAndNode>(); Add<LogicOrNode>(); Add<LogicNotNode>();
        Add<BooleanOperationNode>(); Add<CompareNode>(); Add<CropImageNode>(); Add<RotatedCropNode>();
        Add<ROITransformNode>(); Add<ResizeImageNode>(); Add<RotateImageNode>(); Add<FlipImageNode>();
        Add<PixelFormatConvertNode>(); Add<GaussianBlurNode>(); Add<MedianBlurNode>(); Add<ThresholdNode>();
        Add<AdaptiveThresholdNode>(); Add<OtsuThresholdNode>(); Add<MorphologyNode>(); Add<InvertNode>();
        Add<CannyNode>(); Add<FindContoursNode>(); Add<ContourAnalysisNode>(); Add<ContourEnvelopeNode>();
        Add<RegionStatisticsNode>(); Add<LinearContrastNode>(); Add<GammaCorrectionNode>(); Add<ClaheNode>();
        Add<ColorChannelNode>(); Add<ColorInRangeNode>(); Add<ColorSpaceConvertNode>(); Add<ApplyMaskNode>();
        Add<EqualizeHistNode>(); Add<RangeStretchNode>(); Add<PercentileStretchNode>(); Add<NormalizeNode>();
        Add<TemplateMatchingNode>(); Add<TextDisplayNode>(); Add<BarcodeReaderNode>(); Add<QRCodeReaderNode>();
        Add<DistanceMeasureNode>(); Add<AngleMeasureNode>(); Add<CaliperNode>(); Add<CircleEdgePointsNode>();
        Add<RectangleSidesNode>(); Add<RectangleFromLinesNode>(); Add<MeasurementValidityNode>();
        Add<LineIntersectionNode>(); Add<PointLineProjectionNode>(); Add<PointSetSelectNode>(); Add<PointSetCombineNode>();
        Add<MultiConditionDecisionNode>(); Add<GeometryOverlayNode>();
        Add<LineFitNode>(); Add<CircleFitNode>(); Add<MatrixCreateNode>(); Add<MatrixMathNode>();
        Add<MatrixElementNode>(); Add<EstimateTransformNode>();
        Add<LoadCameraCalibrationNode>(); Add<LoadPlanarCalibrationNode>(); Add<LoadColorCalibrationNode>();
        Add<UndistortImageNode>(); Add<UndistortPointsNode>(); Add<ColorCorrectionNode>(); Add<PixelToCalibratedPlaneNode>();
        Add<TransformCreateNode>(); Add<MapGeometryNode>(); Add<WarpImageNode>(); Add<ImageFilterNode>();
        return r;
    }

    private sealed class FrozenCamera(string type, Dictionary<string, FrozenInput> inputs) : IExecutableNode
    {
        public NodeDescriptor Descriptor { get; } = new(type, "1.0.0", [],
            [new("Image", typeof(ImageFrame)), new("FrameInfo", typeof(CameraFrameInfo), false)]);
        public IReadOnlyList<string> ValidateParameters(JsonElement parameters) => [];
        public ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
        {
            var frame = ImageFile.LoadBounded(inputs[context.Spec.NodeId].Path, ct: ct);
            return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object> { { "Image", frame } }, [frame]));
        }
    }

    private static readonly HashSet<string> Resources = ["TemplateMatching", "LoadCameraCalibration", "LoadPlanarCalibration", "LoadColorCalibration"];

    private static void VerifyResource(NodeSpecification spec, ReplayRequest request, CancellationToken ct)
    {
        var template = spec.NodeTypeId == "TemplateMatching";
        var (path, expected) = spec.NodeTypeId switch
        {
            "LoadCameraCalibration" => Calibration(spec.Parameters.Deserialize<CameraCalibrationResourceOptions>(JsonDefaults.Options)!),
            "LoadPlanarCalibration" => Plane(spec.Parameters.Deserialize<PlanarCalibrationResourceOptions>(JsonDefaults.Options)!),
            "LoadColorCalibration" => Color(spec.Parameters.Deserialize<LoadColorCalibrationOptions>(JsonDefaults.Options)!),
            _ => Template(spec.Parameters.Deserialize<TemplateMatchingParameters>(JsonDefaults.Options)!)
        };
        var file = InspectionImport.Inside(request.ProjectRoot, path);
        if (string.IsNullOrWhiteSpace(expected) || !InspectionImport.Hash(file, ct).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"资源未固定或已改变 / Unpinned or changed resource · {spec.NodeId}");
        if (template)
        {
            if (new FileInfo(file).Length > 1_000_000) throw new InvalidDataException("Template manifest > 1 MB");
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(file));
            var asset = manifest.RootElement.GetProperty("ImagePath").GetString()!;
            InspectionImport.Inside(Path.GetDirectoryName(file)!, asset);
        }
        static (string, string?) Calibration(CameraCalibrationResourceOptions p) => (p.Path, p.ExpectedSha256);
        static (string, string?) Plane(PlanarCalibrationResourceOptions p) => (p.Path, p.ExpectedSha256);
        static (string, string?) Color(LoadColorCalibrationOptions p) => (p.Path, p.ExpectedSha256);
        (string, string?) Template(TemplateMatchingParameters p) => (p.TemplatePath,
            request.Project.TemplateResources.SingleOrDefault(t => t.Path == p.TemplatePath)?.Sha256);
    }

    private static NodeSpecification PinDetector(NodeSpecification spec, ReplayRequest request, CancellationToken ct)
    {
        var options = spec.Parameters.Deserialize<YoloInferenceOptions>(JsonDefaults.Options)!;
        string model = InspectionImport.Inside(request.ProjectRoot, options.ModelPath);
        if (!model.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) ||
            !InspectionImport.Hash(model, ct).Equals(options.ExpectedModelSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模型未固定或已改变 / Model hash missing or changed.");
        // Interpreter and engine are supplied by the local workspace, never by an imported graph.
        options = options with { ModelPath = model, PythonExecutable = "", YoloStudioRoot = "", Mode = YoloExecutionMode.PerRequest };
        if (options.ExecutionBackend == YoloExecutionBackends.ExternalCpu)
        {
            var deployment = InspectionImport.Inside(request.ProjectRoot, Path.Combine(Path.GetDirectoryName(model)!, "deployment.json"));
            if (!InspectionImport.Hash(deployment, ct).Equals(options.ExpectedDeploymentSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("部署指纹缺失或变化 / Deployment hash missing or changed.");
            if (string.IsNullOrWhiteSpace(request.Python) || string.IsNullOrWhiteSpace(request.EngineRoot))
                throw new InvalidDataException("请配置本地推理环境 / Configure a local YOLO runtime.");
            options = options with
            {
                PythonExecutable = InspectionImport.LocalPath(request.Python),
                YoloStudioRoot = InspectionImport.LocalPath(request.EngineRoot, false)
            };
        }
        return spec with { Parameters = JsonDefaults.Element(options) };
    }

    public static async Task<ReplayResult> ExecuteAsync(ReplayRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var doc = request.Project;
        var hash = Fingerprint(doc);
        if (request.ExpectedGraphHash.Length != 0 && !hash.Equals(request.ExpectedGraphHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("工程指纹不符 / Project fingerprint mismatch.");
        if (doc.SchemaVersion is < 1 or > ProjectDocument.CurrentSchemaVersion || doc.Nodes.Count is 0 or > 512
            || doc.Connections.Count > 4096 || doc.ProjectId == Guid.Empty || doc.Nodes.Any(n => !n.IsEnabled && doc.SchemaVersion == 1))
            throw new InvalidDataException("工程版本或规模不支持 / Unsupported project version or size.");
        if (doc.AlgorithmVersion.Count != 0)
            throw new InvalidDataException("工程依赖未核验的算法版本 / Unverified algorithm versions.");
        var inputs = request.Inputs.ToDictionary(i => i.NodeId, StringComparer.Ordinal);
        var registry = Registry(inputs);
        var all = doc.Nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in doc.Nodes)
        {
            ct.ThrowIfCancellationRequested();
            if (Outputs.Contains(node.NodeTypeId))
            {
                if (node.PluginVersion != "1.0.0") throw new InvalidDataException("Unsupported output version · " + node.NodeId);
                removed.Add(node.NodeId); continue;
            }
            if (registry.FindDescriptor(node.NodeTypeId) == null)
                throw new InvalidDataException($"未审核的节点 / Unsupported offline node · {node.NodeId} ({node.NodeTypeId})");
            if (node.NodeTypeId == "ForEach")
            {
                var body = new ForEachNode().GetSubflow(node);
                if (body.Nodes.Count > 128 || body.Nodes.Any(n => Sources.Contains(n.NodeTypeId) || Resources.Contains(n.NodeTypeId) ||
                    n.NodeTypeId is "YoloInference" or "ForEach" || registry.FindDescriptor(n.NodeTypeId) == null))
                    throw new InvalidDataException("子流程含外部操作或未知算子 / Unsafe subflow.");
            }
        }
        if (!all.TryGetValue(request.FinalNode, out var final) || !final.IsEnabled ||
            !StationPolicy.IsFinalDecision(final.NodeTypeId) ||
            request.FinalPort != "IsOk" && !(request.FinalPort == "Decision" && final.NodeTypeId is "ResultDecision" or "MultiConditionDecision") &&
            !(request.FinalPort == "Result" && final.NodeTypeId == "ResultDisplay"))
            throw new InvalidDataException("请指定明确的判定端口 / Select an explicit decision port.");
        foreach (var edge in doc.Connections)
        {
            if (!all.ContainsKey(edge.SourceNodeId) || !all.TryGetValue(edge.TargetNodeId, out var target))
                throw new InvalidDataException("连接无效 / Invalid connection.");
            if (removed.Contains(edge.SourceNodeId) && !removed.Contains(edge.TargetNodeId))
                throw new InvalidDataException($"流程依赖外部反馈，不能等价回放 / External feedback required · {edge.SourceNodeId}");
            if (target.NodeTypeId == "ResultDisplay" && edge.TargetPort == "IsOk" &&
                edge.SourcePort is "Success" or "Completed" or "Complete" or "Valid")
                throw new InvalidDataException("执行状态不能作为终判 / Execution status is not a verdict.");
            if (target.NodeTypeId == "ImageInput" && edge.TargetPort == "FilePath" ||
                edge.SourcePort == "FrameInfo" && !removed.Contains(edge.TargetNodeId))
                throw new InvalidDataException("无法离线还原动态路径或相机元数据 / Dynamic paths or frame metadata required.");
        }
        if (final.NodeTypeId == "ResultDisplay" && !doc.Connections.Any(e => e.TargetNodeId == final.NodeId && e.TargetPort is "Decision" or "IsOk"))
            throw new InvalidDataException("只有测量有效性，缺少产品判定 / Missing business decision.");
        var expected = InputNodes(doc);
        if (expected.Length == 0 || !inputs.Keys.ToHashSet().SetEquals(expected))
            throw new InvalidDataException("图像源与输入不匹配 / Input set mismatch.");
        void VerifyImages()
        {
            foreach (var input in inputs.Values)
            {
                var file = InspectionImport.LocalPath(input.Path);
                if (!InspectionImport.Hash(file, ct).Equals(input.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("回放图片已变化 / Input changed.");
            }
        }
        VerifyImages();
        var specs = new List<NodeSpecification>();
        foreach (var node in doc.Nodes.Where(n => !removed.Contains(n.NodeId)))
        {
            var spec = node;
            if (node.IsEnabled && node.NodeTypeId == "ImageInput")
            {
                var opts = node.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)!;
                var file = inputs.GetValueOrDefault(node.NodeId)?.Path ?? "";
                spec = node with { Parameters = JsonDefaults.Element(opts with { Path = file }) };
            }
            if (node.IsEnabled && node.NodeTypeId == "YoloInference") spec = PinDetector(node, request, ct);
            if (node.IsEnabled && Resources.Contains(node.NodeTypeId)) VerifyResource(node, request, ct);
            specs.Add(spec);
        }
        var graph = new NodeGraph(specs, doc.Connections.Where(e => !removed.Contains(e.TargetNodeId)).ToList());
        var errors = new GraphValidator(registry).Validate(graph);
        if (errors.Count != 0) throw new InvalidDataException(string.Join("\n", errors.Take(8)));
        var executor = new RuntimeExecutor(registry) { ImageBudgetBytes = 512L * 1024 * 1024 };
        using var run = await executor.ExecuteAsync(graph, request.ProjectRoot, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        VerifyImages();
        foreach (var node in doc.Nodes.Where(n => n.IsEnabled))
        {
            if (Resources.Contains(node.NodeTypeId)) VerifyResource(node, request, ct);
            if (node.NodeTypeId == "YoloInference") PinDetector(node, request, ct);
        }
        return ReplayEvidence.Summarize(run, graph, request, hash, removed.Select(id => id + " · " + all[id].NodeTypeId).ToArray());
    }
}

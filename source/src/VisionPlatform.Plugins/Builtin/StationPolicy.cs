using System.Text.Json;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Builtin;

/// <summary>A station is a calculation-only project. Hardware, storage and communication belong to the host.</summary>
public static class StationPolicy
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "ImageInput","VirtualCamera","ImageDisplay","TextDisplay","CollectionDisplay","ResultDecision","ResultDisplay",
        "MeasurementValidity","MultiConditionDecision","GeometryOverlay","LineIntersection","PointLineProjection","PointSetSelect","PointSetCombine",
        "ResultFormatter","TemplateMatching","CloseMarkerContour","MarkerRing","RoiCollection","MapGeometry",
        "CollectionAdapter","CollectionFilter","CollectionCount","CollectionSelect","CollectionSlice","CollectionSort",
        "CollectionToRois","ForEach","IterationInput","IterationOutput","ItemGeometry","ItemToRoi","ItemValue",
        "YoloInference","YoloDetectionRoi","BlobDetection","BlobFilter","IfElse","Merge","LogicAnd","LogicOr","LogicNot",
        "BooleanOperation","Compare","CropImage","RotatedCrop","ROITransform","ResizeImage","RotateImage","FlipImage",
        "PixelFormatConvert","GaussianBlur","MedianBlur","Threshold","AdaptiveThreshold","OtsuThreshold","Morphology",
        "Invert","Canny","FindContours","ContourAnalysis","ContourEnvelope","RegionStatistics","LinearContrast",
        "GammaCorrection","CLAHE","ColorChannel","ColorInRange","ColorSpaceConvert","ApplyMask","EqualizeHist",
        "RangeStretch","PercentileStretch","Normalize","BarcodeReader","QRCodeReader","DistanceMeasure","AngleMeasure",
        "Caliper","CircleEdgePoints","LineFit","CircleFit","MatrixCreate","MatrixMath","MatrixElement","EstimateTransform",
        "LoadCameraCalibration","LoadPlanarCalibration","LoadColorCalibration","UndistortImage","UndistortPoints",
        "ColorCorrection","PixelToCalibratedPlane","TransformCreate","WarpImage","ImageFilter","ImageArithmetic",
        "GradientMagnitudeDirection","HoughCircles","HoughLinesP","CameraPointToBase","PlaneReferences","RectangleSides","RectangleFromLines","FilmCablePose","FourCupFilm","PixelToBasePlane",
        "LoadEyeToHandCalibration","DetectCalibrationBoard","Sobel","GenerateImage"
    };

    public static void Validate(ProjectDocument project, string inputId, string? decisionId, string? overlayId)
    {
        var nodes = project.Nodes.Where(n => n.IsEnabled).ToDictionary(n => n.NodeId);
        if (!nodes.TryGetValue(inputId, out var input) || input.NodeTypeId != "ImageInput" ||
            project.Connections.Any(c => c.TargetNodeId == inputId))
            throw new InvalidDataException("请选择未接线的图像输入 / Select an unconnected ImageInput.");
        if (decisionId != null && (!nodes.TryGetValue(decisionId, out var decision) ||
            !IsFinalDecision(decision.NodeTypeId)))
            throw new InvalidDataException("判定节点无效 / Invalid final decision.");
        if (decisionId != null && nodes[decisionId].NodeTypeId == "ResultDisplay")
        {
            var inputs = project.Connections.Where(c => c.TargetNodeId == decisionId).ToArray();
            if (!inputs.Any(c => c.TargetPort is "Decision" or "IsOk") ||
                inputs.Any(c => c.TargetPort == "IsOk" && c.SourcePort is "Valid" or "Success" or "Complete" or "Completed"))
                throw new InvalidDataException("测量状态不能作为终判 / A measurement status is not a verdict.");
            if (!inputs.Any(c => c.TargetPort == "Decision") && inputs.Any(c => c.TargetPort == "IsOk" &&
                nodes.GetValueOrDefault(c.SourceNodeId)?.NodeTypeId == "MultiConditionDecision"))
                throw new InvalidDataException("请连接综合判定的 Decision 端口 / Connect Decision to preserve UNKNOWN.");
        }
        if (project.Connections.Any(c => c.SourcePort == "Valid" && c.TargetPort.StartsWith("Condition", StringComparison.Ordinal)
            && nodes.GetValueOrDefault(c.TargetNodeId)?.NodeTypeId == "MultiConditionDecision"))
            throw new InvalidDataException("有效性应接至 Valid / Route validity to Valid, not a business condition.");
        if (overlayId != null && (!nodes.TryGetValue(overlayId, out var display) || display.NodeTypeId != "CollectionDisplay"))
            throw new InvalidDataException("图形节点无效 / Select a collection display.");
        var reached = Reachable(project, inputId);
        if (decisionId != null && !reached.Contains(decisionId) || overlayId != null && !reached.Contains(overlayId))
            throw new InvalidDataException("输出未连接至所选输入 / Output must depend on the selected frame.");
        foreach (var node in nodes.Values) Review(node, false);

        void Review(NodeSpecification n, bool nested)
        {
            if (!n.IsEnabled) return;
            if (!Allowed.Contains(n.NodeTypeId) || nested && n.NodeTypeId is "ForEach" or "VirtualCamera" or "ImageInput" ||
                n.NodeTypeId == "ImageInput" && n.NodeId != inputId &&
                !project.Connections.Any(c => c.TargetNodeId == n.NodeId && c.TargetPort == "Image"))
                throw new InvalidDataException($"工位模式不支持该节点 / Unsupported station node: {n.Name} ({n.NodeTypeId})");
            if (n.NodeTypeId == "YoloInference" && n.Parameters.Deserialize<YoloInferenceOptions>(JsonDefaults.Options)
                is not { ExecutionBackend: YoloExecutionBackends.BuiltInCpu, Mode: YoloExecutionMode.Resident })
                throw new InvalidDataException("请选择常驻内置 ONNX / Select resident built-in ONNX.");
            if (n.NodeTypeId == "ForEach")
                foreach (var child in n.Parameters.Deserialize<ForEachOptions>(JsonDefaults.Options)!.Body.Nodes) Review(child, true);
        }
    }

    public static HashSet<string> Reachable(ProjectDocument project, string inputId)
    {
        var active = project.Nodes.Where(node => node.IsEnabled).Select(node => node.NodeId).ToHashSet();
        var reached = new HashSet<string>();
        if (!active.Contains(inputId)) return reached;
        reached.Add(inputId);
        var queue = new Queue<string>();
        queue.Enqueue(inputId);
        var edges = project.Connections.ToLookup(c => c.SourceNodeId);
        while (queue.TryDequeue(out var id))
            foreach (var edge in edges[id])
                if (active.Contains(edge.TargetNodeId) && reached.Add(edge.TargetNodeId))
                    queue.Enqueue(edge.TargetNodeId);
        return reached;
    }

    public static IEnumerable<NodeSpecification> DecisionNodes(ProjectDocument project, string? input = null)
    {
        var reached = input == null ? null : Reachable(project, input);
        var nodes = project.Nodes.Where(n => n.IsEnabled && IsFinalDecision(n.NodeTypeId) &&
            (reached == null || reached.Contains(n.NodeId)));
        var inputs = project.Connections.ToLookup(c => c.TargetNodeId);
        var displays = project.Nodes.Where(n => n.NodeTypeId == "ResultDisplay").Select(n => n.NodeId).ToHashSet();
        // A display copying another display's Boolean carries no new verdict. In particular
        // it must not turn a measurement-only report into a second product decision.
        return nodes.Where(n => n.NodeTypeId != "ResultDisplay" ||
            inputs[n.NodeId].Any(c => c.TargetPort is "Decision" or "IsOk" &&
                !displays.Contains(c.SourceNodeId) && c.SourcePort is not ("Valid" or "Success" or "Complete" or "Completed")));
    }

    public static bool IsFinalDecision(string typeId) => typeId is "ResultDecision" or "ResultDisplay" or "MultiConditionDecision";
}

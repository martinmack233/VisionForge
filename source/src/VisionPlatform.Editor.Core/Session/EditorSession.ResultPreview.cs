using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Runtime.Execution;

namespace VisionPlatform.Editor.Core.Session;

public enum ResultPreviewStatus { Ready, NotRun, NotExecuted, Skipped, Failed, Cancelled, Disabled, NotRetained, NoOutput }

public sealed record ResultPreview(EditorNode Node, string? Port, ResultPreviewStatus Status, string? Detail);

public sealed partial class EditorSession
{
    private EditorNode? _resultPreviewNode;
    private string? _resultPreviewPort;
    private bool _hasPublishedResults;
    private readonly HashSet<(string Node, string Port)> _discardedOutputs = [];
    public ResultPreview? ResultPreview { get; private set; }
    public IEnumerable<string> DiscardedResultPorts(EditorNode node) =>
        node.Outputs.Where(p => _discardedOutputs.Contains((node.NodeId, p.Name))).Select(p => p.Name);

    public void BrowseResult(EditorNode node, string? port = null)
    {
        if (!Nodes.Contains(node)) return;
        _resultPreviewNode = node;
        _resultPreviewPort = port;
        RefreshSelectedOutputs();
    }

    public void ReturnToEditing()
    {
        if (_resultPreviewNode is null) return;
        _resultPreviewNode = null;
        _resultPreviewPort = null;
        RefreshSelectedOutputs();
    }

    private void RequireRoiEditing()
    {
        if (_resultPreviewNode is not null) throw new InvalidOperationException("请先返回编辑，再操作 ROI 或教学模板。");
    }

    public static bool IsPreviewOutput(OutputValueRow row) => row.Value is not ControlSignal;
    private static int PreviewPriority(OutputValueRow row) => row.Value switch
    {
        ImageFrame => 0,
        CollectionDisplayResult or VisionCollection => 1,
        _ when VisualSource(row.Value) is not null => 1,
        _ => 2
    };

    private void ApplyResultPreview(OutputValueRow? output)
    {
        var node = _resultPreviewNode!;
        var port = output?.PortName ?? _resultPreviewPort;
        var discarded = port is null ? _discardedOutputs.Any(p => p.Node == node.NodeId) : _discardedOutputs.Contains((node.NodeId, port));
        var status = !node.IsEnabled ? ResultPreviewStatus.Disabled : node.Status switch
        {
            "Failed" => ResultPreviewStatus.Failed,
            "Skipped" => ResultPreviewStatus.Skipped,
            "Cancelled" => ResultPreviewStatus.Cancelled,
            "Success" when output is not null => ResultPreviewStatus.Ready,
            "Success" when discarded => ResultPreviewStatus.NotRetained,
            "Success" => ResultPreviewStatus.NoOutput,
            _ => _hasPublishedResults ? ResultPreviewStatus.NotExecuted : ResultPreviewStatus.NotRun
        };

        var value = status == ResultPreviewStatus.Ready ? output?.Value : null;
        _selectedOutputInspection = value is null ? null : OutputInspector.Describe(output!);
        Notify(nameof(SelectedOutputInspection));
        RefreshCollectionDisplay(value, useNodeOutputs: false);

        var source = value is null ? null : VisualSource(value);
        var image = value as ImageFrame ?? (source is { } key ? FindResultImage(node, key.Space, key.Frame) : null);
        SetDisplay(image);
        var space = image?.CoordinateSpace.Id;
        _overlays = value switch
        {
            TemplateMatchResult { Success: true, MatchedRegion: { } region } match when region.CoordinateSpaceId == space
                => [new($"匹配 {match.Score:F3}", region, OverlayKind.Match)],
            RotatedRectRoi roi when roi.CoordinateSpaceId == space => [new("跟随 ROI", roi, OverlayKind.FollowedRoi)],
            BlobResults blobs when blobs.CoordinateSpaceId == space
                => blobs.Items.Take(256).Select((b, i) => new OverlayItem($"Blob {i + 1}", b.Bounds.ToRotated(space!), OverlayKind.Blob)).ToArray(),
            _ => []
        };
        _measurementOverlays = value is MeasurementResult { Valid: true } measured && space is not null
            ? measured.Overlays.Where(o => o.CoordinateSpaceId == space).Take(256).ToArray() : [];
        _recognitionOverlays = (value switch
        {
            OcrResult { Success: true } r => r.Overlays,
            CodeReadResult { Success: true } r => r.Overlays,
            YoloInferenceResult { Success: true } r => r.Overlays,
            _ => (IReadOnlyList<RecognitionOverlay>)[]
        }).Where(o => o.CoordinateSpaceId == space).Take(256).ToArray();
        Notify(nameof(Overlays));
        Notify(nameof(MeasurementOverlays));
        Notify(nameof(RecognitionOverlays));

        ResultPreview = new(node, port, status, string.IsNullOrWhiteSpace(node.ErrorMessage) ? null : node.ErrorMessage);
        Notify(nameof(ResultPreview));
    }

    private static (string Space, Guid? Frame)? VisualSource(object value) => value switch
    {
        TemplateMatchResult { Success: true, MatchedRegion: { } region } => (region.CoordinateSpaceId, null),
        RotatedRectRoi roi => (roi.CoordinateSpaceId, null),
        BlobResults blobs => (blobs.CoordinateSpaceId, null),
        MeasurementResult { Valid: true } result => (result.CoordinateSpaceId, null),
        OcrResult { Success: true } result => (result.CoordinateSpaceId, null),
        CodeReadResult { Success: true } result => (result.CoordinateSpaceId, null),
        YoloInferenceResult { Success: true } result => (result.CoordinateSpaceId, result.FrameId == Guid.Empty ? null : result.FrameId),
        CollectionDisplayResult display => CollectionSource(display.Collection),
        VisionCollection collection => CollectionSource(collection),
        _ => null
    };

    private static (string Space, Guid? Frame)? CollectionSource(VisionCollection collection)
    {
        if (collection.Items.Count == 0) return null;
        var origin = collection.Items[0].Origin;
        return collection.Items.All(i => i.Origin.CoordinateSpaceId == origin.CoordinateSpaceId && i.Origin.FrameId == origin.FrameId)
            ? (origin.CoordinateSpaceId, origin.FrameId) : null;
    }

    private ImageFrame? FindResultImage(EditorNode node, string space, Guid? frameId)
    {
        object? FindValue(EditorPort port)
        {
            if (_outputs.TryGetValue(port.Node.NodeId, out var values) && values.TryGetValue(port.Name, out var value)) return value;
            foreach (var run in _supportingRuns)
                if (run.Nodes.TryGetValue(port.Node.NodeId, out var result) && result.Outputs.TryGetValue(port.Name, out value)) return value;
            return null;
        }

        var incoming = Connections.Where(c => !c.Source.IsControl).ToLookup(c => c.Target.Node, c => c.Source);
        var visited = new HashSet<EditorNode> { node };
        EditorNode[] level = [node];
        while (level.Length > 0)
        {
            var upstream = level.SelectMany(n => incoming[n]).Select(p => (Port: p, Value: FindValue(p))).Where(p => p.Value is not null).ToArray();
            var images = upstream.Select(p => p.Value).OfType<ImageFrame>()
                .Where(f => !f.IsDisposed && f.CoordinateSpace.Id == space && (frameId is null || f.FrameId == frameId))
                .DistinctBy(f => (f.FrameId, f.BufferHandle, f.CoordinateSpace, f.Width, f.Height)).Take(2).ToArray();
            if (images.Length != 0) return images.Length == 1 ? images[0] : null;
            level = upstream.Where(p => p.Value is not ImageFrame && visited.Add(p.Port.Node)).Select(p => p.Port.Node).ToArray();
        }
        return null;
    }
}

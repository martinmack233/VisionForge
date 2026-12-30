using System.Collections.ObjectModel;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Runtime.Execution;

public sealed record NodeExecutionResult(
    string NodeId,
    NodeExecutionStatus Status,
    TimeSpan ExecutionTime,
    string? ErrorMessage,
    IReadOnlyDictionary<string, object> Outputs)
{
    public NodeSkipReason SkipReason { get; init; }
    public T Output<T>(string portName) => Outputs.TryGetValue(portName, out var value) && value is T typed
        ? typed : throw new KeyNotFoundException($"Node '{NodeId}' has no '{portName}' output of type {typeof(T).Name}.");
}

/// <summary>Owns all explicitly returned resources, retained for output inspection until disposed.</summary>
public sealed class RunResult : IDisposable
{
    private readonly List<IDisposable> _ownedResources = [];
    private readonly HashSet<IDisposable> _knownResources = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, NodeExecutionResult> _nodes = new(StringComparer.Ordinal);
    private int _disposed;
    public Guid RunId { get; } = Guid.NewGuid();
    public IReadOnlyDictionary<string, NodeExecutionResult> Nodes { get; }
    public TimeSpan ExecutionTime { get; internal set; }
    public NodeExecutionStatus Status { get; internal set; } = NodeExecutionStatus.Pending;
    public bool Success => Status == NodeExecutionStatus.Success;
    public string? ErrorMessage { get; internal set; }
    /// <summary>Native allocations kept alive by this run and its retained subflow traces.</summary>
    public IEnumerable<FrameHandle> ImageBufferHandles => _ownedResources.Select(GetFrameHandle).OfType<FrameHandle>()
        .Concat(_ownedResources.OfType<IterationTraceStore>().SelectMany(trace => trace.ImageBufferHandles)).Distinct();

    internal long RetainedImageBytes => ImageBufferHandles.Sum(handle => handle.Length)
        + _nodes.Values.SelectMany(n => n.Outputs.Values).OfType<VisionPlatform.Contracts.Numerics.NumericMatrix>()
            .Distinct().Sum(m => (long)m.Rows * m.Columns * 8);

    internal static FrameHandle? GetFrameHandle(object value) => value switch
    {
        ImageFrame image => image.BufferHandle,
        ColorPlaneFrame color => color.BufferHandle,
        FloatPlaneFrame numeric => numeric.BufferHandle,
        TemplateModel template => template.Image.BufferHandle,
        _ => null
    };

    public RunResult() => Nodes = new ReadOnlyDictionary<string, NodeExecutionResult>(_nodes);
    internal void Add(NodeExecutionResult node) => _nodes.Add(node.NodeId, node);
    internal void Own(IEnumerable<IDisposable> resources)
    {
        foreach (var resource in resources)
            if (_knownResources.Add(resource)) _ownedResources.Add(resource);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        List<Exception>? errors = null;
        for (var i = _ownedResources.Count - 1; i >= 0; i--)
        {
            try { _ownedResources[i].Dispose(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        _ownedResources.Clear();
        _knownResources.Clear();
        if (errors is not null) throw new AggregateException("One or more node resources could not be released.", errors);
    }
}

using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using VisionForge.SDK;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.ConsoleApp;

[SupportedOSPlatform("windows")]
internal static class StationHost
{
    public static async Task<int> RunAsync(string projectPath, NodeRegistry registry, ProjectStore store, CancellationToken ct)
    {
        using var input = new StreamReader(System.Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(System.Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        System.Console.SetOut(System.Console.Error);
        Task Send(StationReply reply) => output.WriteLineAsync(JsonSerializer.Serialize(reply, StationProtocol.Json));
        await using var session = new RuntimeExecutionSession();
        try
        {
            async Task<StationRequest?> Next()
            {
                var line = await input.ReadLineAsync(ct);
                if (line is null) return null;
                if (line.Length > 131072) throw new InvalidDataException("Station command too large.");
                return JsonSerializer.Deserialize<StationRequest>(line, StationProtocol.Json)
                    ?? throw new InvalidDataException("Invalid station command.");
            }
            if (await Next() is not { Action: "load", Options: { } options })
                throw new InvalidDataException("Expected load request.");
            StationProtocol.Validate(options);
            var path = Path.GetFullPath(projectPath);
            var root = Path.GetDirectoryName(path)!;
            if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("Project exceeds 16 MiB.");
            var project = await store.LoadAsync(path, ct);
            var segments = SegmentMap.Applies(path, project.Nodes.Where(n => n.IsEnabled).Select(n => n.NodeId));
            if (segments && !options.SegmentInspection)
                throw new InvalidDataException("The segment map requires SegmentInspection.");
            StationPolicy.Validate(project, options.InputId, options.DecisionId, options.OverlayId);
            if (options.Outputs != null)
                StationPorts.Validate(project, registry, options.InputId, options.Outputs.Select(o => (o.NodeId,o.Port,o.Type,o.Unit)));
            var zones = options.SegmentInspection ? SegmentMap.Read(Path.Combine(root, "segments.csv")) : null;
            var runner = new RuntimeExecutor(registry, null, session);
            var execute = runner.PrepareImagePlan(project.ToGraph(), options.InputId, root);
            session.GetOrCreate(StationResources.Key, () => new StationResources());
            await Send(new(StationState.WarmingUp));
            var ready = false;
            (int, int, FrameFormat) expected = default;
            long? previous = null;
            while (await Next() is { } request)
            {
                if (ready ? request.Action is not ("inspect" or "test") : request.Action != "warm")
                    throw new InvalidDataException("Unexpected station state or command.");
                if (request.Options != null || request.Mapping is not { } name ||
                    !name.StartsWith("Local\\VFStation-", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(name["Local\\VFStation-".Length..], "N", out _))
                    throw new InvalidDataException("Invalid shared frame name.");
                StationProtocol.FrameBytes(request.Width, request.Height, request.Stride, request.Format);
                if (options.GuardFrames)
                {
                    var shape = (request.Width, request.Height, request.Format);
                    if (!ready) expected = shape;
                    else
                    {
                        StationProtocol.CheckFrameOrder(expected, shape, previous,
                            request.Action == "inspect" ? request.Sequence : null);
                        if (request.Action == "inspect") previous = request.Sequence;
                    }
                }
                if (zones != null && request.Format != FrameFormat.Mono8)
                    throw new InvalidDataException("Segment inspection requires Mono8.");
                using var image = ImageFrame.OpenSharedReadOnly(name, request.Width, request.Height, request.Stride,
                    Enum.Parse<PixelFormat>(request.Format.ToString()));
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(options.TimeoutMs);
                async Task<InspectionResult> Inspect(bool warm)
                {
                    using var run = await execute(image, deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    return StationProjection.Project(run, request.Sequence, image, options, zones, warm);
                }
                if (!ready)
                {
                    var times = new List<double>();
                    for (var i = 0; i < options.WarmUpCount + 3; i++)
                    {
                        var result = await Inspect(true);
                        if (!result.Success) throw new InvalidDataException(result.Error ?? "Warm-up failed.");
                        times.Add(result.EngineMs);
                        await Send(new(StationState.WarmingUp, Completed: times.Count));
                        if (times.Count < options.WarmUpCount) continue;
                        var recent = times.TakeLast(3).Order().ToArray();
                        if (recent[2] - recent[0] <= Math.Max(20, .35 * recent[1]))
                        {
                            ready = true;
                            break;
                        }
                    }
                    if (!ready)
                        throw new InvalidOperationException("预热耗时仍不稳定，请检查资源负载后重试 / Unstable warm-up. Check system load.");
                    await Send(new(StationState.Ready, WarmUp: new(times.ToArray(), true, null)));
                }
                else
                {
                    var result = await Inspect(false);
                    if (image.BufferHandle.ReferenceCount != 1)
                        throw new InvalidOperationException("Runtime retained a shared frame across executions.");
                    await Send(new(StationState.Ready, Result: result));
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            await Send(new(ex is OperationCanceledException && !ct.IsCancellationRequested ?
                StationState.Timeout : StationState.Faulted, ex.Message));
            return 1;
        }
    }
}

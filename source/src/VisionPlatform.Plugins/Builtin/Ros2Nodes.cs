using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using VisionPlatform.Communication.Ros2;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Plugins.Builtin;

public record Ros2SessionParameters
{
    [DisplayName("本流程机器人会话名")] public string SessionName { get; init; } = "ros2-robot";
    [DisplayName("ROS 2 网关与只读配置")] public Ros2RobotOptions Gateway { get; init; } = new();
}

public sealed record Ros2WaitParameters : Ros2SessionParameters
{
    [DisplayName("等待状态（ms）"), Range(0, 8000)] public int WaitMilliseconds { get; init; } = 1000;
}

public sealed record Ros2CandidateParameters : Ros2SessionParameters
{
    [DisplayName("明确启用模拟候选输出")] public bool PublishSimulationTarget { get; init; }
    [DisplayName("从采集开始的候选有效期（ms）"), Range(100, 10000)] public int ValidMilliseconds { get; init; } = 3000;
}

public sealed record Ros2DisconnectParameters
{
    [DisplayName("本流程机器人会话名")] public string SessionName { get; init; } = "ros2-robot";
}

public sealed class Ros2ReadStateNode : NodeBase<Ros2SessionParameters>
{
    public override NodeDescriptor Descriptor => Describe("Ros2ReadState", [], Ros2NodeSession.Outputs);
    protected override IReadOnlyList<string> Validate(Ros2SessionParameters parameters) => Ros2NodeSession.Validate(parameters);
    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct) =>
        Ros2NodeSession.ExecuteAsync(context, context.Parameters<Ros2SessionParameters>(), async (session, token) =>
            Ros2NodeSession.StateOutput(await session.ReadStateAsync(token).ConfigureAwait(false)), ct);
}

public sealed class Ros2WaitStateNode : NodeBase<Ros2WaitParameters>
{
    public override NodeDescriptor Descriptor => Describe("Ros2WaitState", [new("PreviousState", typeof(RobotState), false)], Ros2NodeSession.Outputs);
    protected override IReadOnlyList<string> Validate(Ros2WaitParameters parameters) => [..Ros2NodeSession.Validate(parameters),
        ..parameters.WaitMilliseconds is < 0 or > 8000 || parameters.WaitMilliseconds >= parameters.Gateway?.TimeoutMilliseconds
            ? new[] { "等待预算必须为 0..8000 ms 且小于请求超时。" } : Array.Empty<string>()];
    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
    {
        var parameters = context.Parameters<Ros2WaitParameters>();
        return Ros2NodeSession.ExecuteAsync(context, parameters, async (session, token) => Ros2NodeSession.StateOutput(
            await session.WaitStateAsync(context.TryInput<RobotState>("PreviousState", out var previous) ? previous : null,
                parameters.WaitMilliseconds, token).ConfigureAwait(false)), ct);
    }
}

public sealed class Ros2DisconnectNode : NodeBase<Ros2DisconnectParameters>
{
    public override NodeDescriptor Descriptor => Describe("Ros2Disconnect", [], [new("Closed", typeof(bool))]);
    protected override IReadOnlyList<string> Validate(Ros2DisconnectParameters parameters) => Ros2NodeSession.ValidateName(parameters.SessionName);
    public override async ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id = context.Parameters<Ros2DisconnectParameters>().SessionName;
        if (context.Services is { } scope) await scope.RemoveAsync(Ros2NodeSession.Key(id)).ConfigureAwait(false);
        return new(new Dictionary<string, object> { ["Closed"] = true });
    }
}

public sealed class Ros2SimulationCandidateNode : NodeBase<Ros2CandidateParameters>
{
    public override NodeDescriptor Descriptor => Describe("Ros2SimulationCandidate",
        [new("Image", typeof(ImageFrame)), new("TargetItem", typeof(VisionItem), false), new("MetricCandidate", typeof(RobotSimulationTarget), false)],
        [new("Candidate", typeof(RobotSimulationTarget)), new("Receipt", typeof(RobotSimulationReceipt)), new("Accepted", typeof(bool))]);

    protected override IReadOnlyList<string> Validate(Ros2CandidateParameters parameters) => [..Ros2NodeSession.Validate(parameters),
        ..parameters.ValidMilliseconds is < 100 or > 10000 ? new[] { "有效期必须为 100..10000 ms。" } : Array.Empty<string>(),
        ..parameters.PublishSimulationTarget && parameters.Gateway?.Simulation != true ? new[] { "只能在明确启用模拟的网关输出候选。" } : Array.Empty<string>()];

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken ct)
    {
        var parameters = context.Parameters<Ros2CandidateParameters>();
        if (!parameters.PublishSimulationTarget || parameters.Gateway?.Simulation != true)
            throw new InvalidOperationException("请明确启用模拟输出及模拟网关；本节点未建立连接。");
        ct.ThrowIfCancellationRequested();
        var source = RobotFrameReference.FromImage(context.Input<ImageFrame>("Image"));
        var hasItem = context.TryInput<VisionItem>("TargetItem", out var item);
        var hasMetric = context.TryInput<RobotSimulationTarget>("MetricCandidate", out var metric);
        if (hasItem == hasMetric) throw new ArgumentException("请仅连接当前图像的集合项或显式三维候选之一。");
        var cutoff = source.CapturedUtc.AddMilliseconds(parameters.ValidMilliseconds);
        RobotSimulationTarget target;
        if (hasItem)
        {
            if (item.Origin.RunId != context.RunId || item.Origin.FrameId != source.FrameId ||
                item.Origin.CoordinateSpaceId != source.CoordinateSpace || item.State != BusinessState.Ok ||
                item.Region is not { } region || region.CoordinateSpaceId != source.CoordinateSpace)
                throw new ArgumentException("目标项必须为本次执行、同一图像和坐标空间的有效区域。");
            target = new(context.RunId, source, cutoff, new(source.CoordinateSpace, region.CenterX, region.CenterY), null);
        }
        else
        {
            if (metric.RunId != context.RunId || metric.Source != source || metric.Pose is null || metric.Pixel is not null || metric.ExpiresUtc > cutoff)
                throw new ArgumentException("三维候选必须明确来自本次运行和同一图像，并满足节点有效期。");
            target = metric;
        }
        return Ros2NodeSession.ExecuteAsync(context, parameters, async (session, token) => new NodeOutput(new Dictionary<string, object>
        {
            ["Candidate"] = target,
            ["Receipt"] = await session.PublishSimulationCandidateAsync(target, token).ConfigureAwait(false),
            ["Accepted"] = true
        }), ct);
    }
}

internal static class Ros2NodeSession
{
    internal static PortDefinition[] Outputs => [new("State", typeof(RobotState)), new("JointState", typeof(RobotJointState)),
        new("ToolPose", typeof(RobotToolPose)), new("Available", typeof(bool))];

    internal static NodeOutput StateOutput(RobotState state) => new(new Dictionary<string, object>
    {
        ["State"] = state, ["JointState"] = state.JointState, ["ToolPose"] = state.ToolPose, ["Available"] = state.Available
    });

    internal static string Key(string name) => "ros2/" + name;

    internal static IReadOnlyList<string> ValidateName(string? name) => string.IsNullOrWhiteSpace(name) || name.Length > 100 ||
        name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ? ["会话名须由 1..100 个字母、数字或 -_. 组成。"] : [];

    internal static IReadOnlyList<string> Validate(Ros2SessionParameters parameters) =>
        [..ValidateName(parameters.SessionName), ..parameters.Gateway?.Validate() ?? ["需要 ROS 2 网关配置。"]];

    internal static async ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, Ros2SessionParameters parameters,
        Func<Ros2RobotSession, CancellationToken, Task<NodeOutput>> operation, CancellationToken cancellationToken)
    {
        var errors = Validate(parameters);
        if (errors.Count != 0) throw new ArgumentException(string.Join(" ", errors));
        var scope = context.Services;
        await using var owned = scope is null ? new Ros2RobotSession() : null;
        var session = owned ?? scope!.GetOrCreate(Key(parameters.SessionName), () => new Ros2RobotSession());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scope?.LifetimeCancellation ?? default);
        await session.ConnectAsync(parameters.Gateway, linked.Token).ConfigureAwait(false);
        return await operation(session, linked.Token).ConfigureAwait(false);
    }
}

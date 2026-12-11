using System.ComponentModel;
using System.Net;
using System.Text.RegularExpressions;
using VisionPlatform.Contracts.Images;

namespace VisionPlatform.Communication.Ros2;

public sealed record Ros2RobotOptions
{
    [DisplayName("网关本机地址")] public string Host { get; init; } = "127.0.0.1";
    [DisplayName("网关端口")] public int Port { get; init; } = 8765;
    [DisplayName("ROS 命名空间")] public string Namespace { get; init; } = "/";
    [DisplayName("关节状态话题")] public string JointTopic { get; init; } = "joint_states";
    [DisplayName("基座 frame")] public string BaseFrame { get; init; } = "base_link";
    [DisplayName("工具 frame")] public string ToolFrame { get; init; } = "tool0";
    [DisplayName("请求超时（ms）")] public int TimeoutMilliseconds { get; init; } = 3000;
    [DisplayName("确认连接模拟网关")] public bool Simulation { get; init; }

    public string ResolvedJointTopic => JointTopic.StartsWith('/') ? JointTopic : Namespace.TrimEnd('/') + "/" + JointTopic;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!IPAddress.TryParse(Host, out var address) || !IPAddress.IsLoopback(address))
            errors.Add("ROS 2 网关地址必须是本机数值环回地址。");
        if (Port is < 1 or > 65535) errors.Add("ROS 2 网关端口必须在 1..65535。");
        if (TimeoutMilliseconds is < 100 or > 10000) errors.Add("ROS 2 超时必须在 100..10000 ms。");
        if (!PathName(Namespace, absolute: true, rootAllowed: true) || !PathName(JointTopic, absolute: false, rootAllowed: false))
            errors.Add("使用有效的 ROS 命名空间和关节话题，每项最多 128 字符。");
        if (!FrameName(BaseFrame) || !FrameName(ToolFrame) || BaseFrame == ToolFrame)
            errors.Add("基座和工具 frame 应为不同的无前导斜线标识，每项最多 128 字符。");
        return errors;
    }

    private static bool PathName(string? value, bool absolute, bool rootAllowed) => value is { Length: > 0 and <= 128 } &&
        (rootAllowed && value == "/" || (!absolute || value[0] == '/') &&
        Regex.IsMatch(value, @"^/?[A-Za-z_][A-Za-z0-9_]*(/[A-Za-z_][A-Za-z0-9_]*)*$"));

    private static bool FrameName(string? value) => value is { Length: > 0 and <= 128 } &&
        Regex.IsMatch(value, @"^[A-Za-z_][A-Za-z0-9_.-]*(/[A-Za-z_][A-Za-z0-9_.-]*)*$");
}

public sealed record RobotSourceTime(long Seconds, int Nanoseconds, string Clock);
public sealed record RobotJoint(string Name, double? Position, double? Velocity, double? Effort, string PositionUnit,
    string VelocityUnit, string EffortUnit);
public sealed record RobotJointState(string Topic, RobotSourceTime? SourceTime, DateTimeOffset? ReceivedUtc,
    IReadOnlyList<RobotJoint> Joints, bool Valid, string Reason)
{
    public RobotJoint? FindJoint(string name) => Joints.FirstOrDefault(value => value.Name == name);
}

public sealed record RobotVector(double X, double Y, double Z);
public sealed record RobotQuaternion(double X, double Y, double Z, double W)
{
    internal bool IsUnit => Numbers.Finite(X, Y, Z, W) && Math.Abs(X * X + Y * Y + Z * Z + W * W - 1) <= 1e-4;
}
public sealed record RobotToolPose(string BaseFrame, string ToolFrame, RobotSourceTime? SourceTime, DateTimeOffset? ReceivedUtc,
    RobotVector? Position, RobotQuaternion? Rotation, bool Valid, string Reason);
public sealed record RobotState(Guid GatewayId, Guid SessionId, long Revision, string Mode, bool Available,
    bool WaitExpired, DateTimeOffset SnapshotUtc, RobotJointState JointState, RobotToolPose ToolPose);

public sealed record RobotFrameReference(Guid FrameId, string CoordinateSpace, DateTimeOffset CapturedUtc,
    double OriginX, double OriginY, int Width, int Height)
{
    public static RobotFrameReference FromImage(ImageFrame frame) => new(frame.FrameId, frame.CoordinateSpace.Id,
        frame.Timestamp, frame.CoordinateSpace.OriginX, frame.CoordinateSpace.OriginY, frame.Width, frame.Height);
}
public sealed record RobotPixelTarget(string CoordinateSpace, double X, double Y);
public sealed record RobotPoseTarget(string BaseFrame, string ToolFrame, RobotVector Position, RobotQuaternion Rotation);

/// <summary>Explicitly typed simulator feedback. Pixel data has no implied metric conversion.</summary>
public sealed record RobotSimulationTarget(Guid RunId, RobotFrameReference Source, DateTimeOffset ExpiresUtc,
    RobotPixelTarget? Pixel, RobotPoseTarget? Pose)
{
    internal void Validate(Ros2RobotOptions options)
    {
        var now = DateTimeOffset.UtcNow;
        if (RunId == Guid.Empty || Source is null || Source.FrameId == Guid.Empty || Source.Width <= 0 || Source.Height <= 0 ||
            string.IsNullOrWhiteSpace(Source.CoordinateSpace) || Source.CoordinateSpace.Length > 128 ||
            !Numbers.Finite(Source.OriginX, Source.OriginY, Source.OriginX + Source.Width, Source.OriginY + Source.Height))
            throw new ArgumentException("模拟候选缺少有效运行、原帧或坐标空间。");
        if (ExpiresUtc <= now || ExpiresUtc <= Source.CapturedUtc || ExpiresUtc - Source.CapturedUtc > TimeSpan.FromSeconds(10) ||
            Source.CapturedUtc > now.AddSeconds(2))
            throw new ArgumentException("模拟候选已过期或图像时间无效；候选须在采集后 10 秒内到期。");
        if ((Pixel is null) == (Pose is null)) throw new ArgumentException("明确提供像素或三维位姿之一。");
        if (Pixel is { } pixel && (pixel.CoordinateSpace != Source.CoordinateSpace || !Numbers.Finite(pixel.X, pixel.Y) ||
            pixel.X < Source.OriginX || pixel.Y < Source.OriginY || pixel.X >= Source.OriginX + Source.Width || pixel.Y >= Source.OriginY + Source.Height))
            throw new ArgumentException("候选像素与源帧坐标空间不同或已越界。");
        if (Pose is { } pose && (pose.BaseFrame != options.BaseFrame || pose.ToolFrame != options.ToolFrame ||
            pose.Position is null || !Numbers.Finite(pose.Position.X, pose.Position.Y, pose.Position.Z) || pose.Rotation is null || !pose.Rotation.IsUnit))
            throw new ArgumentException("候选位姿与基座/工具 frame 不匹配，或位置/四元数无效。");
    }
}
public sealed record RobotSimulationReceipt(Guid GatewayId, Guid SessionId, Guid CandidateId, Guid RunId,
    Guid FrameId, DateTimeOffset AcceptedUtc, string Kind, string Destination);

internal static class Numbers
{
    internal static bool Finite(params double[] values) => values.All(double.IsFinite);
}

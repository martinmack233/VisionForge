using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace VisionPlatform.Communication.Ros2;

public sealed class Ros2GatewayException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>A disposable, single-flight connection to a read-only ROS or simulation gateway.</summary>
public sealed class Ros2RobotSession : IAsyncDisposable
{
    public const int ProtocolVersion = 1;
    internal const int MaximumFrameBytes = 64 * 1024;
    private const string SimulationMode = "simulation";
    private const string ReadOnlyMode = "ros2-readonly";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _stateLock = new();
    private Connection? _connection;
    private bool _disposed;

    public bool IsConnected { get { lock (_stateLock) return _connection?.Hello is not null; } }

    public async Task ConnectAsync(Ros2RobotOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = options.Validate();
        if (errors.Count != 0) throw new ArgumentException(string.Join(" ", errors), nameof(options));
        using var reservation = await ReserveAsync(cancellationToken).ConfigureAwait(false);
        Connection connection;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is { } existing)
            {
                if (existing.Options == options && existing.Hello is not null) return;
                throw new InvalidOperationException("先断开当前 ROS 2 会话才能切换配置。");
            }
            var address = IPAddress.Parse(options.Host);
            connection = new(options, new TcpClient(address.AddressFamily) { NoDelay = true });
            _connection = connection;
        }

        try
        {
            using var timeout = CreateDeadline(connection, cancellationToken);
            await connection.Client.ConnectAsync(IPAddress.Parse(options.Host), options.Port, timeout.Token).ConfigureAwait(false);
            var data = await ExchangeAsync(connection, "hello", new
            {
                mode = options.Simulation ? SimulationMode : ReadOnlyMode,
                @namespace = options.Namespace,
                jointTopic = options.ResolvedJointTopic,
                options.BaseFrame,
                options.ToolFrame
            }, timeout.Token).ConfigureAwait(false);
            var hello = Deserialize<GatewayHello>(data);
            if (hello.GatewayId == Guid.Empty || hello.SessionId == Guid.Empty || hello.Mode != (options.Simulation ? SimulationMode : ReadOnlyMode) ||
                hello.Namespace != options.Namespace || hello.JointTopic != options.ResolvedJointTopic ||
                hello.BaseFrame != options.BaseFrame || hello.ToolFrame != options.ToolFrame)
                throw new InvalidDataException("ROS 2 网关握手配置、模式或身份不匹配。");
            lock (_stateLock)
            {
                EnsureLive(connection);
                connection.Hello = hello;
            }
        }
        catch (Exception ex)
        {
            var reported = Explain(ex, cancellationToken, connection);
            Discard(connection);
            throw reported;
        }
    }

    public Task<RobotState> ReadStateAsync(CancellationToken cancellationToken = default) =>
        WithConnectionAsync(async (connection, ct) => DecodeState(connection,
            await ExchangeAsync(connection, "state", new { }, ct).ConfigureAwait(false)), cancellationToken);

    public async Task<RobotJointState> ReadJointStateAsync(CancellationToken cancellationToken = default) =>
        (await ReadStateAsync(cancellationToken).ConfigureAwait(false)).JointState;

    public async Task<RobotToolPose> ReadToolPoseAsync(CancellationToken cancellationToken = default) =>
        (await ReadStateAsync(cancellationToken).ConfigureAwait(false)).ToolPose;

    public Task<RobotState> WaitStateAsync(RobotState? after, int waitMilliseconds,
        CancellationToken cancellationToken = default) => WithConnectionAsync(async (connection, ct) =>
    {
        if (waitMilliseconds < 0 || waitMilliseconds > 8000 || waitMilliseconds >= connection.Options.TimeoutMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(waitMilliseconds), "等待必须为 0..8000 ms 且小于请求超时。");
        var hello = connection.Hello!;
        if (after is not null && (after.GatewayId != hello.GatewayId || after.SessionId != hello.SessionId || after.Revision < 0))
            throw new ArgumentException("前次状态不属于当前 ROS 2 会话。", nameof(after));
        return DecodeState(connection, await ExchangeAsync(connection, "wait", new
        {
            afterRevision = after?.Revision ?? -1,
            waitMilliseconds
        }, ct).ConfigureAwait(false));
    }, cancellationToken);

    public Task<RobotSimulationReceipt> PublishSimulationCandidateAsync(RobotSimulationTarget target,
        CancellationToken cancellationToken = default) => WithConnectionAsync(async (connection, ct) =>
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!connection.Options.Simulation || connection.Hello!.Mode != SimulationMode)
            throw new InvalidOperationException("候选目标仅可提交到明确确认的模拟网关。");
        target.Validate(connection.Options);
        var receipt = Deserialize<RobotSimulationReceipt>(await ExchangeAsync(connection, "simulation.candidate", target, ct).ConfigureAwait(false));
        if (receipt.GatewayId != connection.Hello.GatewayId || receipt.SessionId != connection.Hello.SessionId ||
            receipt.CandidateId == Guid.Empty || receipt.FrameId != target.Source.FrameId || receipt.RunId != target.RunId ||
            receipt.Kind != (target.Pixel is null ? "pose3d" : "pixel2d") || receipt.Destination != "simulation-only" ||
            receipt.AcceptedUtc == default || receipt.AcceptedUtc >= target.ExpiresUtc)
            throw new InvalidDataException("模拟网关返回的候选回执身份或有效期不匹配。");
        return receipt;
    }, cancellationToken);

    public void Disconnect()
    {
        Connection? connection;
        lock (_stateLock) { connection = _connection; _connection = null; }
        connection?.Close();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock) _disposed = true;
        Disconnect();
        // A pending network operation observes socket closure and releases its reservation.
        await _operation.WaitAsync().ConfigureAwait(false);
        _operation.Release();
    }

    private async Task<T> WithConnectionAsync<T>(Func<Connection, CancellationToken, Task<T>> request,
        CancellationToken cancellationToken)
    {
        using var reservation = await ReserveAsync(cancellationToken).ConfigureAwait(false);
        Connection connection;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            connection = _connection is { Hello: not null } active ? active
                : throw new InvalidOperationException("ROS 2 会话未连接。");
        }
        try
        {
            using var timeout = CreateDeadline(connection, cancellationToken);
            var output = await request(connection, timeout.Token).ConfigureAwait(false);
            lock (_stateLock) EnsureLive(connection);
            return output;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or OperationCanceledException or JsonException or ObjectDisposedException)
        {
            var reported = Explain(ex, cancellationToken, connection);
            Discard(connection);
            throw reported;
        }
    }

    private async Task<Reservation> ReserveAsync(CancellationToken cancellationToken)
    {
        if (!await _operation.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("ROS 2 会话已有一项请求进行中；没有排队请求。");
        return new(_operation);
    }

    private static CancellationTokenSource CreateDeadline(Connection connection, CancellationToken cancellationToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(connection.Lifetime, cancellationToken);
        linked.CancelAfter(connection.Options.TimeoutMilliseconds);
        return linked;
    }

    private void EnsureLive(Connection connection)
    {
        if (_connection != connection || _disposed) throw new OperationCanceledException("ROS 2 会话已断开。");
    }

    private void Discard(Connection connection)
    {
        lock (_stateLock) { if (_connection == connection) _connection = null; }
        connection.Close();
    }

    private static Exception Explain(Exception error, CancellationToken callerToken, Connection connection)
    {
        if (callerToken.IsCancellationRequested || connection.Lifetime.IsCancellationRequested)
            return new OperationCanceledException("ROS 2 请求已取消或会话已断开。", error, callerToken);
        if (error is OperationCanceledException)
            return new TimeoutException("ROS 2 网关请求超时；已关闭连接，重新连接可继续。", error);
        if (error is SocketException or EndOfStreamException)
            return new IOException("ROS 2 网关不可达或已断开。", error);
        return error;
    }

    private static RobotState DecodeState(Connection connection, JsonElement data)
    {
        var state = Deserialize<RobotState>(data);
        var hello = connection.Hello!;
        if (state.GatewayId != hello.GatewayId || state.SessionId != hello.SessionId || state.Mode != hello.Mode ||
            state.Revision < 0 || state.Revision < connection.LastRevision || state.SnapshotUtc == default || state.JointState is not { Joints: not null } joints ||
            state.ToolPose is not { } pose || state.Available != (joints.Valid && pose.Valid) ||
            joints.Topic != hello.JointTopic || pose.BaseFrame != hello.BaseFrame || pose.ToolFrame != hello.ToolFrame ||
            joints.Joints.Count > 128 || joints.Joints.Any(joint => joint is null || string.IsNullOrWhiteSpace(joint.Name)) ||
            joints.Joints.Select(joint => joint.Name).Distinct(StringComparer.Ordinal).Count() != joints.Joints.Count ||
            (joints.Valid && (joints.SourceTime is null || joints.ReceivedUtc is null || joints.Joints.Count == 0)) ||
            (pose.Valid && (pose.SourceTime is null || pose.ReceivedUtc is null || pose.Position is null ||
             !Numbers.Finite(pose.Position.X, pose.Position.Y, pose.Position.Z) || pose.Rotation?.IsUnit != true)))
            throw new InvalidDataException("ROS 2 状态与当前网关、会话、话题或 frame 不一致。");
        connection.LastRevision = state.Revision;
        return state with { JointState = joints with { Joints = Array.AsReadOnly(joints.Joints.ToArray()) } };
    }

    private static T Deserialize<T>(JsonElement data) => data.Deserialize<T>(WireJson)
        ?? throw new InvalidDataException("ROS 2 网关未返回预期的结构化数据。");

    private static async Task<JsonElement> ExchangeAsync(Connection connection, string command, object payload, CancellationToken ct)
    {
        var id = ++connection.LastRequest;
        var session = connection.Hello?.SessionId;
        var request = JsonSerializer.SerializeToUtf8Bytes(new { version = ProtocolVersion, id, sessionId = session, command, payload }, WireJson);
        var stream = connection.Client.GetStream();
        await WriteFrameAsync(stream, request, ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(await ReadFrameAsync(stream, ct).ConfigureAwait(false), new() { MaxDepth = 16 });
        var reply = Deserialize<GatewayReply>(document.RootElement);
        if (reply.Version != ProtocolVersion || reply.Id != id || (session is { } expected && reply.SessionId != expected))
            throw new InvalidDataException("ROS 2 网关响应的协议、请求或会话标识不匹配。");
        if (!reply.Ok) throw new Ros2GatewayException(reply.Code ?? "gateway_error", reply.Message ?? "ROS 2 网关请求失败。");
        if (session is null && (reply.Data.ValueKind != JsonValueKind.Object || !reply.Data.TryGetProperty("sessionId", out var announced) ||
            announced.ValueKind != JsonValueKind.String || !announced.TryGetGuid(out var assigned) || assigned != reply.SessionId))
            throw new InvalidDataException("ROS 2 握手正文与响应头的会话标识不匹配。");
        return reply.Data.Clone();
    }

    internal static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is < 1 or > MaximumFrameBytes) throw new InvalidDataException("ROS 2 数据帧超出长度限制。");
        var body = new byte[size];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return body;
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length is < 1 or > MaximumFrameBytes) throw new InvalidDataException("ROS 2 请求超出长度限制。");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private sealed record GatewayReply(int Version, long Id, Guid? SessionId, bool Ok, string? Code, string? Message, JsonElement Data);
    private sealed record GatewayHello(Guid GatewayId, Guid SessionId, string Mode, string Namespace, string JointTopic,
        string BaseFrame, string ToolFrame);

    private sealed class Connection
    {
        private readonly CancellationTokenSource _lifetime = new();
        private int _closed;
        public Connection(Ros2RobotOptions options, TcpClient client) { Options = options; Client = client; Lifetime = _lifetime.Token; }
        public Ros2RobotOptions Options { get; }
        public TcpClient Client { get; }
        public CancellationToken Lifetime { get; }
        public GatewayHello? Hello { get; set; }
        public long LastRequest { get; set; }
        public long LastRevision { get; set; } = -1;
        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _lifetime.Cancel();
            Client.Dispose();
            _lifetime.Dispose();
        }
    }

    private sealed record Reservation(SemaphoreSlim Semaphore) : IDisposable
    {
        public void Dispose() => Semaphore.Release();
    }
}

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using VisionPlatform.Communication.Ros2;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class Ros2RobotSessionTests
{
    [Fact]
    public async Task TypedStateAndCandidateAreBoundToThisConnection()
    {
        await using var gateway = new Gateway();
        await using var session = new Ros2RobotSession();
        var options = gateway.Options;
        await session.ConnectAsync(options);
        var first = await session.ReadStateAsync();
        Assert.True(first.Available);
        Assert.Equal("simulation", first.Mode);
        Assert.Equal("m", first.JointState.FindJoint("slide")?.PositionUnit);
        Assert.Equal(0.25, first.JointState.FindJoint("shoulder")?.Position);
        Assert.Equal(options.BaseFrame, first.ToolPose.BaseFrame);
        Assert.Equal(options.ToolFrame, first.ToolPose.ToolFrame);
        Assert.Equal(1, first.ToolPose.Rotation?.W);
        var next = await session.WaitStateAsync(first, 100);
        Assert.True(next.Revision > first.Revision);
        await session.ConnectAsync(options);
        Assert.Equal(first.SessionId, (await session.ReadStateAsync()).SessionId);

        var stamp = DateTimeOffset.UtcNow;
        var frame = new RobotFrameReference(Guid.NewGuid(), "image", stamp, 5, 7, 15, 20);
        var target = new RobotSimulationTarget(Guid.NewGuid(), frame, stamp.AddSeconds(2), new("image", 8, 10), null);
        await Assert.ThrowsAsync<ArgumentException>(() => session.PublishSimulationCandidateAsync(target with { Pixel = new("other", 8, 10) }));
        await Assert.ThrowsAsync<ArgumentException>(() => session.PublishSimulationCandidateAsync(target with { ExpiresUtc = stamp }));
        await Assert.ThrowsAsync<ArgumentException>(() => session.PublishSimulationCandidateAsync(target with { Pixel = null,
            Pose = new(options.BaseFrame, "other", new(0.1, 0.2, 0.3), new(0, 0, 0, 1)) }));
        var receipt = await session.PublishSimulationCandidateAsync(target);
        Assert.Equal(target.RunId, receipt.RunId);
        Assert.Equal(target.Source.FrameId, receipt.FrameId);
        Assert.Equal(first.SessionId, receipt.SessionId);
        Assert.Equal("simulation-only", receipt.Destination);
        Assert.Equal("pixel2d", receipt.Kind);
        var metric = await session.PublishSimulationCandidateAsync(target with { Pixel = null,
            Pose = new(options.BaseFrame, options.ToolFrame, new(0.1, 0.2, 0.3), new(0, 0, 0, 1)) });
        Assert.Equal("pose3d", metric.Kind);
        Assert.Equal(2, gateway.CandidateCount);

        session.Disconnect();
        Assert.False(session.IsConnected);
        await session.ConnectAsync(options);
        var reconnected = await session.ReadStateAsync();
        Assert.NotEqual(first.SessionId, reconnected.SessionId);
        await Assert.ThrowsAsync<ArgumentException>(() => session.WaitStateAsync(first, 100));
        Assert.True(session.IsConnected);
    }

    [Fact]
    public async Task ReadOnlyModeCannotPublishEvenWithValidTarget()
    {
        await using var gateway = new Gateway(mode: "ros2-readonly");
        await using var session = new Ros2RobotSession();
        var mismatch = await Assert.ThrowsAsync<Ros2GatewayException>(() => session.ConnectAsync(gateway.Options));
        Assert.Equal("configuration_mismatch", mismatch.Code);
        Assert.False(session.IsConnected);
        await session.ConnectAsync(gateway.Options with { Simulation = false });
        var stamp = DateTimeOffset.UtcNow;
        var target = new RobotSimulationTarget(Guid.NewGuid(), new(Guid.NewGuid(), "image", stamp, 0, 0, 3, 3),
            stamp.AddSeconds(2), new("image", 1, 1), null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.PublishSimulationCandidateAsync(target));
        Assert.Equal(0, gateway.CandidateCount);
        Assert.True((await session.ReadStateAsync()).Available);
    }

    [Fact]
    public async Task CancellationDisconnectAndTimeoutDoNotQueueOrReuseResponses()
    {
        await using var gateway = new Gateway(holdWait: true);
        await using var session = new Ros2RobotSession();
        await session.ConnectAsync(gateway.Options);
        using var cancel = new CancellationTokenSource();
        var waiting = session.WaitStateAsync(null, 1000, cancel.Token);
        await gateway.WaitRequested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadStateAsync());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.False(session.IsConnected);

        await session.ConnectAsync(gateway.Options with { TimeoutMilliseconds = 200 });
        await Assert.ThrowsAsync<TimeoutException>(() => session.WaitStateAsync(null, 100));
        Assert.False(session.IsConnected);

        await session.ConnectAsync(gateway.Options);
        var second = session.WaitStateAsync(null, 1000);
        session.Disconnect();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.False(session.IsConnected);
        await session.ConnectAsync(gateway.Options);
        Assert.True((await session.ReadStateAsync()).Available);
    }

    [Fact]
    public async Task SpuriousReplyAndOversizedFrameInvalidateSession()
    {
        await using var gateway = new Gateway(badResponse: true);
        await using var session = new Ros2RobotSession();
        await session.ConnectAsync(gateway.Options);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ReadStateAsync());
        Assert.False(session.IsConnected);
        await using var oversize = new Gateway(oversizedResponse: true);
        await session.ConnectAsync(oversize.Options);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ReadStateAsync());
        Assert.False(session.IsConnected);
    }

    [Fact]
    public async Task CandidateOptInIsRequiredBeforeAnyConnection()
    {
        var node = new Ros2SimulationCandidateNode();
        var options = new Ros2CandidateParameters { Gateway = new() { Simulation = true } };
        var specification = new NodeSpecification("target", node.Descriptor.TypeId, "target", JsonDefaults.Element(options));
        var context = new NodeExecutionContext(specification, new Dictionary<string, object>(), ".");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => node.ExecuteAsync(context, default).AsTask());
        Assert.Contains("明确启用", error.Message);
    }

    private sealed class Gateway : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _clients = [];
        private readonly Guid _gatewayId = Guid.NewGuid();
        private readonly string _mode;
        private readonly bool _holdWait, _badResponse, _oversizedResponse;
        private readonly Task _accept;
        private int _candidateCount;

        public Gateway(string mode = "simulation", bool holdWait = false, bool badResponse = false, bool oversizedResponse = false)
        {
            _mode = mode; _holdWait = holdWait; _badResponse = badResponse; _oversizedResponse = oversizedResponse;
            _listener.Start(); _accept = AcceptAsync();
        }

        public Ros2RobotOptions Options => new() { Port = ((IPEndPoint)_listener.LocalEndpoint).Port, Simulation = true, Namespace = "/cell_a" };
        public int CandidateCount => Volatile.Read(ref _candidateCount);
        public TaskCompletionSource WaitRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                    _clients.Add(ClientAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
            catch (OperationCanceledException) { }
        }

        private async Task ClientAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var session = Guid.NewGuid();
                var revision = 0L;
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var request = await ReadAsync(stream, _stop.Token);
                        var id = request.GetProperty("id").GetInt64();
                        var command = request.GetProperty("command").GetString();
                        var payload = request.GetProperty("payload");
                        if (command == "hello")
                        {
                            if (payload.GetProperty("mode").GetString() != _mode)
                            {
                                await WriteAsync(stream, new { version = 1, id, ok = false, code = "configuration_mismatch", message = "Mode mismatch" }, _stop.Token);
                                return;
                            }
                            Assert.Equal("/cell_a/joint_states", payload.GetProperty("jointTopic").GetString());
                            var hello = new { gatewayId = _gatewayId, sessionId = session, mode = _mode, @namespace = "/cell_a", jointTopic = "/cell_a/joint_states", baseFrame = "base_link", toolFrame = "tool0" };
                            await WriteAsync(stream, new { version = 1, id, sessionId = session, ok = true, data = hello }, _stop.Token);
                            continue;
                        }
                        if (command == "wait" && _holdWait)
                        {
                            WaitRequested.TrySetResult();
                            await stream.ReadExactlyAsync(new byte[1], _stop.Token);
                            return;
                        }
                        if (_oversizedResponse)
                        {
                            var oversized = new byte[4];
                            BinaryPrimitives.WriteInt32BigEndian(oversized, 65537);
                            await stream.WriteAsync(oversized, _stop.Token);
                            return;
                        }
                        object data;
                        if (command == "simulation.candidate")
                        {
                            Interlocked.Increment(ref _candidateCount);
                            data = new RobotSimulationReceipt(_gatewayId, session, Guid.NewGuid(), payload.GetProperty("runId").GetGuid(),
                                payload.GetProperty("source").GetProperty("frameId").GetGuid(), DateTimeOffset.UtcNow,
                                payload.GetProperty("pixel").ValueKind == JsonValueKind.Object ? "pixel2d" : "pose3d", "simulation-only");
                        }
                        else
                        {
                            var now = DateTimeOffset.UtcNow;
                            var time = new RobotSourceTime(1, 1, "simulation");
                            var joints = new RobotJointState("/cell_a/joint_states", time, now,
                                [new("slide", 0.1, null, null, "m", "m/s", "N"), new("shoulder", 0.25, null, null, "rad", "rad/s", "N·m")], true, "test sample");
                            var pose = new RobotToolPose("base_link", "tool0", time, now, new(0.1, 0.2, 0.3), new(0, 0, 0, 1), true, "test pose");
                            data = new RobotState(_gatewayId, _badResponse ? Guid.NewGuid() : session, ++revision, _mode, true, false, now, joints, pose);
                        }
                        await WriteAsync(stream, new { version = 1, id, sessionId = session, ok = true, data }, _stop.Token);
                    }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _accept;
            _listener.Stop();
            await Task.WhenAll(_clients);
            _stop.Dispose();
        }

        private static async Task<JsonElement> ReadAsync(Stream stream, CancellationToken ct)
        {
            var header = new byte[4]; await stream.ReadExactlyAsync(header, ct);
            var body = new byte[BinaryPrimitives.ReadInt32BigEndian(header)]; await stream.ReadExactlyAsync(body, ct);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }

        private static async Task WriteAsync(Stream stream, object reply, CancellationToken ct)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(reply, Json);
            var header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
            await stream.WriteAsync(header.AsMemory(0, 2), ct);
            await stream.WriteAsync(header.AsMemory(2, 2), ct);
            await stream.WriteAsync(body, ct);
        }
    }
}

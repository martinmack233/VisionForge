using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisionPlatform.Plugins.Deployment;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class PanelReleaseIntegrationTests
{
    private sealed class PanelKitFactAttribute : FactAttribute
    {
        public PanelKitFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VF_RECIPE_KIT")))
                Skip = "Set VF_RECIPE_KIT to a local, freshly staged Windows test kit.";
        }
    }

    [PanelKitFact]
    public async Task PublishedThresholdChangesResultAndRollbackRestoresItOnSamePipe()
    {
        var kit = Path.GetFullPath(Environment.GetEnvironmentVariable("VF_RECIPE_KIT")!);
        var source = Path.Combine(kit, "后端", RecipeChannel.Panel);
        Assert.False(source.StartsWith(@"\\", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(source, "VF-Publish")), "Use a fresh staged kit for integration tests.");
        var temp = Directory.CreateTempSubdirectory("vf-panel-pipe-");
        try
        {
            var backend = Path.Combine(temp.FullName, RecipeChannel.Panel);
            CopyBackend(new DirectoryInfo(source), backend);
            var channel = new RecipeChannel(backend, RecipeChannel.Panel);
            var factory = channel.Load(RecipeChannel.Factory);
            var recipe = JsonNode.Parse(File.ReadAllText(channel.RecipePath))!.AsObject();
            recipe["waveforms"]!["dim-white"]!["minMeanV"] = 160;
            var draft = Path.Combine(temp.FullName, "panel-v1.json");
            File.WriteAllText(draft, recipe.ToJsonString());

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = deadline.Token;
            var name = "vf-panel-" + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var child = Process.Start(new ProcessStartInfo(Path.Combine(backend, "Runtime", "AlgorithmWorker.exe"))
            {
                WorkingDirectory = backend, UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "--pipe", name, "--protocol", "1.0" }
            }) ?? throw new InvalidOperationException("Worker did not start.");
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                var ready = await ReceiveAsync(pipe, ct);
                Assert.True((string?)ready["type"] == "ready", ready.ToJsonString());
                Assert.Equal("1.0", (string?)ready["protocolVersion"]);
                Assert.True(channel.WorkerRunning());

                const int width = 1001, height = 669, stride = width + 17;
                var pixels = new byte[stride * height];
                for (int y = 100; y < 500; y++) Array.Fill(pixels, (byte)150, y * stride + 100, 810);
                async Task InspectAsync(int requestId, string status, string? code = null)
                {
                    await SendAsync(pipe, new
                    {
                        type = "inspect", sessionId = name, requestId, screenModelId = "test",
                        waveformId = "dim-white", recipeId = "panel-v1", width, height, stride,
                        pixelFormat = "Mono8", bufferLength = pixels.Length, exposureUs = 1500, timeoutMs = 10000
                    }, pixels, ct);
                    var response = await ReceiveAsync(pipe, ct);
                    Assert.Equal("result", (string?)response["type"]);
                    Assert.Equal(name, (string?)response["sessionId"]);
                    Assert.Equal(requestId, (int)response["requestId"]!);
                    Assert.Equal("dim-white", (string?)response["waveformId"]);
                    Assert.Equal(channel.State().Active, (string?)response["activeRevision"]);
                    Assert.Equal(width, (int)response["width"]!);
                    Assert.Equal(height, (int)response["height"]!);
                    Assert.Equal(status, (string?)response["status"]);
                    Assert.Equal(code, (string?)response["errorCode"]);
                    Assert.Empty(response["defects"]!.AsArray());
                }

                await InspectAsync(1, "OK");
                var pending = await channel.PublishAsync(factory.Project, channel.State().Generation, draft, ct);
                Assert.Equal(RecipeChannel.Factory, pending.Active);
                var active = await channel.ConfirmPanelAsync(pending, ct);
                Assert.Equal(RecipeChannel.Factory, active.Previous);
                await InspectAsync(2, "SKIP_DARK", "LOW_LIGHT");
                var restored = await WaitForSwitchAsync(channel, channel.Rollback(active.Generation), ct);
                Assert.Equal(RecipeChannel.Factory, restored.Active);
                Assert.Equal(active.Active, restored.Previous);
                await InspectAsync(3, "OK");

                await SendAsync(pipe, new { type = "shutdown", sessionId = name, requestId = 4 }, [], ct);
                Assert.Equal("shutdownAck", (string?)(await ReceiveAsync(pipe, ct))["type"]);
                await child.WaitForExitAsync(ct);
                Assert.Equal(0, child.ExitCode);
                Assert.False(channel.WorkerRunning());

                // Verify restart selection and detect a stale companion DLL before staging.
                var offline = await channel.ConfirmPanelAsync(channel.Rollback(restored.Generation), ct);
                Assert.Equal(active.Active, new RecipeChannel(backend).State().Active);
                Assert.Null(offline.Pending);
                File.AppendAllText(Path.Combine(backend, "Runtime", "AlgorithmWorker.dll"), "stale");
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    channel.PublishAsync(factory.Project, offline.Generation, draft, ct));
                Assert.Equal(offline, channel.State());
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }
        finally
        {
            if (temp.Name.StartsWith("vf-panel-pipe-", StringComparison.Ordinal)
                && string.Equals(temp.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                    StringComparison.OrdinalIgnoreCase) && !temp.Attributes.HasFlag(FileAttributes.ReparsePoint))
                temp.Delete(recursive: true);
        }
    }

    private static void CopyBackend(DirectoryInfo source, string target)
    {
        Assert.False(source.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Directory.CreateDirectory(target);
        foreach (var file in source.EnumerateFiles())
        {
            Assert.False(file.Attributes.HasFlag(FileAttributes.ReparsePoint));
            file.CopyTo(Path.Combine(target, file.Name));
        }
        foreach (var directory in source.EnumerateDirectories())
            CopyBackend(directory, Path.Combine(target, directory.Name));
    }

    private static async Task<ChannelState> WaitForSwitchAsync(RecipeChannel channel, ChannelState queued, CancellationToken ct)
    {
        var request = Assert.IsType<ReleaseRequest>(queued.Pending);
        ChannelState state;
        do
        {
            await Task.Delay(100, ct);
            state = channel.State();
        } while (state.Pending != null);
        Assert.Null(state.Error);
        Assert.Equal(request.Revision, state.Active);
        return state;
    }

    // Independent protocol 1.0 client. Both lengths are little-endian, followed by JSON and raw bytes.
    private static async Task SendAsync(Stream pipe, object request, byte[] pixels, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(request);
        var header = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(header, json.Length);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(4), pixels.Length);
        await pipe.WriteAsync(header, ct);
        await pipe.WriteAsync(json, ct);
        if (pixels.Length != 0) await pipe.WriteAsync(pixels, ct);
        await pipe.FlushAsync(ct);
    }

    private static async Task<JsonObject> ReceiveAsync(Stream pipe, CancellationToken ct)
    {
        var header = new byte[12];
        await pipe.ReadExactlyAsync(header, ct);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        Assert.InRange(length, 2, 1048576);
        Assert.Equal(0L, BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(4)));
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, ct);
        return JsonNode.Parse(bytes)!.AsObject();
    }
}

using System.Diagnostics;
using System.Text.Json;

namespace VisionForge.SDK;

public sealed record BenchmarkReport(int Count, double FirstMs, double AverageMs, double MinMs, double MaxMs,
    double P95Ms, double P99Ms, int OverTarget, long PeakMemoryBytes, Dictionary<string,double> NodeAverageMs,
    double? TargetMs, double[] SamplesMs)
{
    public double AverageTransferMs { get; init; }
    public double AverageEngineMs { get; init; }
    public double AverageOtherMs { get; init; }
}

public sealed partial class StationClient
{
    public async Task<WarmUpReport> InitializePackageAsync(string directory, CameraFrame sample, CancellationToken ct = default)
    {
        var root = Path.GetFullPath(directory);
        var settings = await File.ReadAllTextAsync(Path.Combine(root, "station.json"), ct).ConfigureAwait(false);
        var options = JsonSerializer.Deserialize<StationOptions>(settings, StationProtocol.Json)
            ?? throw new InvalidDataException("Missing station settings.");
        return await InitializeAsync(Path.Combine(root, "CuttingWorker.exe"), Path.Combine(root, "Project", "project.json"),
            options, sample, ct).ConfigureAwait(false);
    }

    public async Task<BenchmarkReport> BenchmarkAsync(CameraFrame frame, int count,
        IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (count is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(count));
        var timings = new double[count];
        var nodes = new Dictionary<string,(double Sum, int N)>();
        double transfer = 0, engine = 0;
        long peak = 0;
        Process child;
        lock (_gate) child = _process ?? throw new InvalidOperationException("Load and warm up first.");
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Task<InspectionResult> pending;
            lock (_gate)
            {
                if (_process != child || _queued != 0) throw new InvalidOperationException("Station changed during the test.");
                pending = TestAsync(i + 1, frame, ct);
            }
            var result = await pending.ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException(result.Error ?? "Benchmark frame failed.");
            timings[i] = result.TotalMs;
            transfer += result.TransferMs; engine += result.EngineMs;
            foreach (var (id, ms) in result.NodeMs)
            {
                var previous = nodes.GetValueOrDefault(id);
                nodes[id] = (previous.Sum + ms, previous.N + 1);
            }
            child.Refresh();
            peak = Math.Max(peak, child.PeakWorkingSet64);
            progress?.Report(i + 1);
        }
        var sorted = timings.Order().ToArray();
        double Percentile(double q) => sorted[(int)Math.Ceiling(count * q) - 1];
        var target = _options.TargetMs;
        return new BenchmarkReport(count, timings[0], timings.Average(), sorted[0], sorted[^1], Percentile(.95),
            Percentile(.99), target is { } msTarget ? timings.Count(t => t > msTarget) : 0, peak,
            nodes.ToDictionary(n => n.Key, n => n.Value.Sum / n.Value.N), target, timings)
        {
            AverageTransferMs = transfer / count, AverageEngineMs = engine / count,
            AverageOtherMs = Math.Max(0, timings.Average() - (transfer + engine) / count)
        };
    }
}

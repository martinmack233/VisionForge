using System.IO;
using System.Text.Json;
using VisionForge.SDK;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Deployment;

/// <summary>Stages a host-callable SDK next to the requested folder. Publish only after all files verify.</summary>
internal static class StationExporter
{
    internal static Task ExportWithRuntimeAsync(StandaloneRuntime runtime, string projectPath, string destination,
        StationOptions options, bool confirmRights, IProgress<string>? progress, CancellationToken ct,
        string? samplePath = null, Guid? expectedProject = null) =>
        PublishAsync(runtime, projectPath, destination, options, confirmRights, progress, ct,
            samplePath, expectedProject, options.DecisionId != null ? true : null);

    internal static async Task<InspectionResult> PublishAsync(StandaloneRuntime runtime, string projectPath, string destination,
        StationOptions options, bool confirmRights, IProgress<string>? progress, CancellationToken ct,
        string? samplePath, Guid? expectedProject, bool? expectedOk)
    {
        ct.ThrowIfCancellationRequested();
        StationProtocol.Validate(options);
        var source = Path.GetFullPath(projectPath);
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var parent = Path.GetDirectoryName(target);
        if (Path.Exists(target)) throw new IOException(UiText.Current["StandaloneExists"]);
        if (parent is null || !Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        var scratch = Path.Combine(parent, ".vf-station-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            progress?.Report(UiText.Current["StandaloneCollecting"]);
            if (expectedProject != null)
            {
                await using var stream = File.OpenRead(source);
                using var saved = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (saved.RootElement.GetProperty("ProjectId").GetGuid() != expectedProject)
                    throw new InvalidDataException(UiText.Current["StationInvalidSettings"]);
            }
            options = await StageAsync(runtime, source, scratch, options, confirmRights, progress, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(samplePath)) throw new InvalidDataException(UiText.Current["StationPickHint"]);
            progress?.Report(UiText.Current["StationPreflight"]);
            var graph = JsonSerializer.Deserialize<ProjectDocument>(
                await File.ReadAllBytesAsync(Path.Combine(scratch, "Project", "project.json"), ct).ConfigureAwait(false),
                JsonDefaults.Options)!;
            var input = graph.Nodes.Single(n => n.NodeId == options.InputId).Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options);
            var frame = StationWindow.ReadFrame(samplePath, ct, input);
            InspectionResult result;
            await using (var worker = new StationClient())
            {
                await worker.InitializePackageAsync(scratch,frame,ct).ConfigureAwait(false);
                result = await worker.InspectAsync(1,frame,ct).ConfigureAwait(false);
                VerifyResult(options, result, expectedOk);
            }
            // The verified process has exited, but Windows can still briefly hold its files.
            // Retry only the rename. Never re-run inspection or replace an existing directory.
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try { Directory.Move(scratch, target); return result; }
                catch (IOException ex) when (attempt < 8 && !Path.Exists(target)
                    && (ex.HResult & 0xffff) is 5 or 32 or 33)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (Directory.Exists(scratch) && Path.GetDirectoryName(scratch) == parent &&
                Path.GetFileName(scratch).StartsWith(".vf-station-", StringComparison.Ordinal))
                Directory.Delete(scratch, recursive: true);
        }
    }

    // Staging only. A directory is published exclusively after the worker has completed preflight.
    internal static async Task<StationOptions> StageAsync(StandaloneRuntime runtime, string source, string scratch,
        StationOptions options, bool confirmRights, IProgress<string>? progress, CancellationToken ct)
    {
        var project = Path.Combine(scratch, "Project");
        await StandaloneProject.ExportAsync(source, project, confirmRights, ct, options).ConfigureAwait(false);
        options = await CopySegmentTableAsync(source, project, options, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(scratch, "station.json"),
            JsonSerializer.Serialize(options, StationProtocol.Json), ct).ConfigureAwait(false);
        progress?.Report(UiText.Current["StandaloneCopying"]);
        await runtime.CopyStationAsync(scratch, new ReportPercent(progress), ct).ConfigureAwait(false);
        return options;
    }

    internal static void VerifyResult(StationOptions options, InspectionResult result, bool? expectedOk)
    {
        if (!result.Success || options.Outputs != null && (result.Outputs == null ||
            options.Outputs.Any(field => !result.Outputs.TryGetValue(field.Name, out var value) ||
                field.Required && !value.Valid)))
            throw new InvalidDataException(result.Error ?? result.Reason ?? UiText.Current["StationCheckOutput"]);
        if ((options.DecisionId != null) != expectedOk.HasValue || result.IsOk != expectedOk)
            throw new InvalidDataException(string.Format(UiText.Current["StationExpectationFailed"],
                expectedOk == null ? UiText.Current["StationDataOnly"] : expectedOk.Value ? "OK" : "NG", result.Status));
    }

    private static async Task<StationOptions> CopySegmentTableAsync(string source, string project,
        StationOptions options, CancellationToken ct)
    {
        await using var json = File.OpenRead(Path.Combine(project, "project.json"));
        var exported = await JsonSerializer.DeserializeAsync<ProjectDocument>(json, JsonDefaults.Options, ct)
            .ConfigureAwait(false) ?? throw new InvalidDataException("project.json");
        if (!SegmentMap.Applies(source, exported.Nodes.Where(n => n.IsEnabled).Select(n => n.NodeId)))
        {
            if (options.SegmentInspection) throw new InvalidDataException("缺少匹配的分段表 / Missing matching segments.csv.");
            return options;
        }

        // The companion CSV is not part of the general project schema. Do not copy any sibling files.
        var directory = Path.GetDirectoryName(source)!;
        var path = Path.Combine(directory, "segments.csv");
        if ((File.GetAttributes(directory) | File.GetAttributes(path)).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("segments.csv");
        var target = Path.Combine(project, "segments.csv");
        await using (var input = File.OpenRead(path))
        {
            if (input.Length is < 1 or > 1048576) throw new InvalidDataException("segments.csv");
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        _ = SegmentMap.Read(target);
        return options with { SegmentInspection = true };
    }

    private sealed class ReportPercent(IProgress<string>? target) : IProgress<int>
    {
        public void Report(int percent) => target?.Report($"{UiText.Current["StandaloneCopying"]}  {percent}%");
    }
}

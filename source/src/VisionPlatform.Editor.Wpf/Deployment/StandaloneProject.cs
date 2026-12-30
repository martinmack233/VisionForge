using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using VisionForge.SDK;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Algorithms.ColorCalibration;
using VisionPlatform.Algorithms.Matching;
using VisionPlatform.Algorithms.Recognition;
using VisionPlatform.Algorithms.Utilities;
using VisionPlatform.Communication.Modbus;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Deployment;

/// <summary>Prepare a self-contained Runtime project. No editor state, model execution or device discovery.</summary>
internal static class StandaloneProject
{
    private static string T(string key, params object[] args) =>
        string.Format(UiText.Current["StandaloneProject" + key], args);

    private static TOptions Options<TOptions>(NodeSpecification node) where TOptions : class =>
        node.Parameters.Deserialize<TOptions>(JsonDefaults.Options) ?? throw new InvalidDataException(T("Parameters", node.Name));

    // Use the same one-level subflow boundary as ProjectPackageStore.
    private static IEnumerable<NodeSpecification> Flatten(IEnumerable<NodeSpecification> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            if (node.NodeTypeId != "ForEach") continue;
            foreach (var child in Options<ForEachOptions>(node).Body.Nodes)
                yield return child;
        }
    }

    private static bool NeedsRights(NodeSpecification node) => node.NodeTypeId switch
    {
        "YoloInference" => Options<YoloInferenceOptions>(node).ExecutionBackend == YoloExecutionBackends.BuiltInCpu,
        "OCR" => !string.IsNullOrWhiteSpace(Options<OcrOptions>(node).DataPath),
        _ => false
    };

    internal static bool NeedsAssetRights(IEditorSession session) =>
        Flatten(session.Nodes.Select(n => n.Specification)).Any(NeedsRights);

    internal static IReadOnlyList<string> GetMachineRequirements(ProjectDocument project)
    {
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in Flatten(project.Nodes))
        {
            if (!node.IsEnabled) continue;
            var type = node.NodeTypeId;
            var modbus = type == "ModbusCommunication" ? Options<ModbusCommunicationOptions>(node).Transport : (ModbusTransport?)null;
            if (type == "CameraInput") warnings.Add(T("Camera"));
            if (type.StartsWith("Tcp", StringComparison.Ordinal) || modbus == ModbusTransport.Tcp)
                warnings.Add(T("Network"));
            if (type.StartsWith("Serial", StringComparison.Ordinal) || modbus == ModbusTransport.Rtu)
                warnings.Add(T("Serial"));
            if (type.StartsWith("Ros2", StringComparison.Ordinal)) warnings.Add(T("Robot"));
        }
        return warnings.ToArray();
    }

    internal static async Task<PackageManifest> ExportAsync(string projectPath, string newDestination, bool confirmRights,
        CancellationToken ct, StationOptions? station = null)
    {
        ct.ThrowIfCancellationRequested();
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newDestination));
        if (Path.Exists(target)) throw new IOException(T("Exists"));
        var parent = Path.GetDirectoryName(target) ?? throw new IOException(T("Exists"));
        var work = Path.Combine(parent, ".vf-project-" + Guid.NewGuid().ToString("N"));
        var source = Path.GetFullPath(projectPath);
        if (new FileInfo(source).Length > 4_000_000) throw new InvalidDataException(T("Size"));

        var registry = BuiltinRegistration.CreateRegistry();
        var matcher = new CvInspectTemplateMatcher();
        var algorithms = new Dictionary<string, string> { [matcher.AlgorithmId] = matcher.Version };
        var projects = new ProjectStore(registry, algorithms);
        var packages = new ProjectPackageStore(registry, algorithms);
        var document = await projects.LoadAsync(source, ct).ConfigureAwait(false);
        if (station is not null)
        {
            StationProtocol.Validate(station);
            StationPolicy.Validate(document, station.InputId, station.DecisionId, station.OverlayId);
            if (station.Outputs != null)
                StationPorts.Validate(document, registry, station.InputId, station.Outputs.Select(o => (o.NodeId,o.Port,o.Type,o.Unit)));
            // Never resolve or copy the editor's last production frame. The host supplies it at run time.
            var index = document.Nodes.FindIndex(n => n.NodeId == station.InputId);
            var input = document.Nodes[index];
            document.Nodes[index] = input with
            {
                Parameters = JsonDefaults.Element(Options<ImageInputParameters>(input) with { Path = "" })
            };
        }
        // The editor can save a draft with disabled nodes. A delivery must still have all
        // required inputs of enabled operators connected, just as RuntimeExecutor requires.
        var errors = new GraphValidator(registry).Validate(document.ToGraph());
        if (errors.Count > 0) throw new ProjectValidationException(errors);
        var sourceRoot = Path.GetDirectoryName(source)!;
        CheckInputs(document, sourceRoot, ct, station?.InputId);
        var needsRights = Flatten(document.Nodes).Any(NeedsRights);
        if (needsRights && !confirmRights) throw new InvalidDataException(T("Rights"));

        Directory.CreateDirectory(work);
        try
        {
            // A separate, version-normalized source prevents the editor layout, recent paths or
            // independent AI workspace identity being included. Only this disposable snapshot is rebased.
            var snapshot = ProjectResourcePaths.Rebase(document with { AiProject = null }, sourceRoot, work, useAbsolutePaths: true);
            await StageLanguagesAsync(snapshot, work, ct).ConfigureAwait(false);
            var scratch = Path.Combine(work, "source.json");
            await projects.SaveAsync(scratch, snapshot, ct).ConfigureAwait(false);
            if (station == null && StationProjectSettings.Read(source, snapshot.ProjectId) is { } settings)
            {
                // Preserve the selected judgment and required fields without exposing release history.
                var current = settings with { Published = null, Options = settings.Options with { ReleaseId = null } };
                current.Save(scratch, null);
            }
            var options = new PackageExportOptions(needsRights, confirmRights) { IncludeVirtualImages = true };
            var plan = await packages.PrepareExportAsync(scratch, options, ct).ConfigureAwait(false);
            if (plan.PackageCount != 1) throw new InvalidDataException(T("SinglePackage", plan.ImageCount));
            var archive = Path.Combine(work, "transfer.vspkg");
            var manifest = await plan.WriteAsync(archive, ct).ConfigureAwait(false);
            if (manifest.Resources.Any(r => !r.Included)) throw new InvalidDataException(T("External"));

            var unpacked = Path.Combine(work, "verified");
            var path = await packages.ImportAsync(archive, new(unpacked), ct).ConfigureAwait(false);
            var imported = await projects.LoadAsync(path, ct).ConfigureAwait(false);
            CheckInputs(imported, unpacked, ct, station?.InputId);
            if (station is not null)
                StationPolicy.Validate(imported, station.InputId, station.DecisionId, station.OverlayId);
            var requirements = new HashSet<string>(GetMachineRequirements(imported), StringComparer.Ordinal);
            await VerifyResourcesAsync(manifest, imported, unpacked, requirements, ct).ConfigureAwait(false);

            // Import pins each virtual camera's frame sequence. Describe the actual file given to
            // the customer, whose bytes can differ from the temporary archive's project.json.
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(bytes);
            CheckMetadata(json.RootElement, "project.json", ct);
            var projectFile = new PackageFile("project.json", Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength);
            var result = manifest with
            {
                Files = manifest.Files.Select(f => f.Path == projectFile.Path ? projectFile : f).ToList(),
                MachineRequirements = requirements.ToList()
            };
            ct.ThrowIfCancellationRequested();
            Directory.Move(unpacked, target);
            return result;
        }
        finally
        {
            if (Directory.Exists(work) && Path.GetDirectoryName(work) == parent &&
                Path.GetFileName(work).StartsWith(".vf-project-", StringComparison.Ordinal))
                Directory.Delete(work, true);
        }
    }

    // ProjectPackageStore carries a custom OCR directory in full. Give it a purpose-built
    // directory per operator so unrelated models in the author's folder never get distributed.
    private static async Task StageLanguagesAsync(ProjectDocument snapshot, string work, CancellationToken ct)
    {
        long remaining = ProjectPackageStore.MaximumExpandedBytes;
        async Task<bool> Stage(List<NodeSpecification> nodes)
        {
            var changed = false;
            for (var i = 0; i < nodes.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var node = nodes[i];
                if (node.NodeTypeId == "ForEach")
                {
                    var each = Options<ForEachOptions>(node);
                    if (!await Stage(each.Body.Nodes).ConfigureAwait(false)) continue;
                    nodes[i] = node with { Parameters = JsonDefaults.Element(each) };
                }
                else if (node.NodeTypeId == "OCR" && NeedsRights(node))
                {
                    var ocr = Options<OcrOptions>(node);
                    var target = Directory.CreateDirectory(Path.Combine(work, Guid.NewGuid().ToString("N"))).FullName;
                    foreach (var language in ocr.Language.Split('+').Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var name = language + ".traineddata";
                        var path = Path.Combine(ocr.DataPath, name);
                        if ((File.GetAttributes(ocr.DataPath) | File.GetAttributes(path)).HasFlag(FileAttributes.ReparsePoint))
                            throw new InvalidDataException(T("Language", node.Name, language));
                        await using var input = File.OpenRead(path);
                        if (input.Length is < 4 or > 64_000_000 || (remaining -= input.Length) < 0)
                            throw new InvalidDataException(T("Language", node.Name, language));
                        await using var output = File.Create(Path.Combine(target, name));
                        await input.CopyToAsync(output, ct).ConfigureAwait(false);
                    }
                    nodes[i] = node with { Parameters = JsonDefaults.Element(ocr with { DataPath = target }) };
                }
                else continue;
                changed = true;
            }
            return changed;
        }
        await Stage(snapshot.Nodes).ConfigureAwait(false);
    }

    private static void CheckInputs(ProjectDocument project, string root, CancellationToken ct, string? stationInput)
    {
        if (project.Nodes.Count == 0 || !project.Nodes.Any(n => n.IsEnabled))
            throw new InvalidDataException(T("Empty"));
        foreach (var node in Flatten(project.Nodes))
        {
            ct.ThrowIfCancellationRequested();
            bool Connected(string port) => project.Connections.Any(c => c.TargetNodeId == node.NodeId && c.TargetPort == port);
            switch (node.NodeTypeId)
            {
                case "YoloInference":
                    var model = Options<YoloInferenceOptions>(node);
                    if (model.ExecutionBackend != YoloExecutionBackends.BuiltInCpu)
                        throw new InvalidDataException(T("Python", node.Name));
                    if (model.Tiled || model.BatchSize != 1) throw new InvalidDataException(T("Tiling", node.Name));
                    if (string.IsNullOrWhiteSpace(model.ModelPath)) throw new InvalidDataException(T("Model", node.Name));
                    break;
                case "OCR":
                    var ocr = Options<OcrOptions>(node);
                    var errors = TesseractOcrRecognizer.Validate(ocr);
                    if (errors.Count != 0) throw new InvalidDataException(string.Join(" ", errors.Select(UiText.Message)));
                    var folder = string.IsNullOrWhiteSpace(ocr.DataPath)
                        ? Path.Combine(AppContext.BaseDirectory, "tessdata") : ProjectStore.ResolveResourcePath(root, ocr.DataPath);
                    foreach (var language in ocr.Language.Split('+'))
                    {
                        var file = new FileInfo(Path.Combine(folder, language + ".traineddata"));
                        if (!file.Exists || file.Length is < 4 or > 64_000_000) throw new InvalidDataException(T("Language", node.Name, language));
                    }
                    break;
                case "CameraInput":
                    var camera = Options<CameraInputParameters>(node);
                    if (camera.ProviderId == "virtual-folder" || !string.IsNullOrWhiteSpace(camera.Options.FolderPath))
                        throw new InvalidDataException(T("FolderCamera", node.Name));
                    break;
                case "ImageInput":
                    // A disabled or already wired node can still hold an old file reference. The
                    // generic package collector would copy it even though it is not used at run time.
                    if (stationInput is not null && !string.IsNullOrEmpty(Options<ImageInputParameters>(node).Path))
                        throw new InvalidDataException(T("Private", node.Name));
                    // A directly connected SaveImage creates this file during the very same run.
                    // A path from arbitrary text or a device can refer to files not in the package.
                    if (project.Connections.Any(c => c.TargetNodeId == node.NodeId && c.TargetPort == "FilePath" &&
                        (c.SourcePort != "Path" || !project.Nodes.Any(n => n.NodeId == c.SourceNodeId && n.NodeTypeId == "SaveImage" && n.IsEnabled))))
                        throw new InvalidDataException(T("Dynamic", node.Name));
                    if (node.IsEnabled && node.NodeId != stationInput && !Connected("Image") && !Connected("FilePath") &&
                        string.IsNullOrWhiteSpace(Options<ImageInputParameters>(node).Path))
                        throw new InvalidDataException(T("Missing", node.Name));
                    break;
                case "TemplateMatching":
                    if (node.IsEnabled && !Connected("Template") && string.IsNullOrWhiteSpace(Options<TemplateMatchingParameters>(node).TemplatePath))
                        throw new InvalidDataException(T("Missing", node.Name));
                    break;
                case "VirtualCamera":
                    if (!node.IsEnabled && stationInput is null) break;
                    var reference = Options<VirtualCameraParameters>(node);
                    if (node.IsEnabled && string.IsNullOrWhiteSpace(reference.FolderPath))
                        throw new InvalidDataException(T("Missing", node.Name));
                    // Only the single pinned reference used by the station is part of the delivery.
                    if (stationInput is not null && !string.IsNullOrWhiteSpace(reference.FolderPath) && (!node.IsEnabled || !reference.Loop ||
                        VirtualCameraFiles.Read(ProjectStore.ResolveResourcePath(root, reference.FolderPath), ct).Length != 1))
                        throw new InvalidDataException("工位只支持单张循环参考图 / Station mode requires a single looping reference image.");
                    break;
                case "FileRead":
                    // Validate the original relative path before rebasing to an absolute reference.
                    _ = LocalFileReader.Resolve(Options<FileReadOptions>(node).Path, root);
                    break;
                case "SaveImage" or "GenerateExcel":
                    var directory = node.NodeTypeId == "SaveImage" ? Options<SaveImageOptions>(node).OutputDirectory
                        : Options<GenerateExcelOptions>(node).OutputDirectory;
                    if (!string.IsNullOrEmpty(directory)) throw new InvalidDataException(T("Output", node.Name));
                    break;
            }
        }
    }

    private static async Task VerifyResourcesAsync(PackageManifest manifest, ProjectDocument project, string root,
        HashSet<string> requirements, CancellationToken ct)
    {
        void CheckCoverage(double? angle)
        {
            if (CalibrationPoseCoverage.Warning(angle) is { } warning) requirements.Add(warning);
        }

        foreach (var resource in manifest.Resources)
        {
            ct.ThrowIfCancellationRequested();
            var path = ProjectStore.ResolveResourcePath(root, resource.PortablePath);
            if (resource.Kind == "Model" && (resource.Files.Count != 1 || resource.Files[0].Bytes is <= 0 or > 256L * 1024 * 1024))
                throw new InvalidDataException(T("Model", resource.Id));
            if (resource.Kind is "Image" or "VirtualFolder" && resource.Files.Any(f => f.Bytes == 0))
                throw new InvalidDataException(T("Missing", resource.Id));
            if (resource.Kind != "Template" && !resource.Kind.EndsWith("Calibration", StringComparison.Ordinal)) continue;
            await CheckJsonAsync(path, ct).ConfigureAwait(false);
            var expected = resource.Files[0].Sha256;
            switch (resource.Kind)
            {
                case "CameraCalibration": CheckCoverage(CameraCalibrationStore.Load(path, ct, expected).MaximumViewNormalAngle); break;
                case "EyeToHandCalibration": CheckCoverage(EyeToHandCalibration.Load(path, ct, expected).IntrinsicsMaximumViewNormalAngle); break;
                case "PlanarCalibration": CheckCoverage(PlanarCalibration.Load(path, ct, expected).IntrinsicsMaximumViewNormalAngle); break;
                case "ColorCalibration": await ColorCalibrationFiles.LoadAsync(path, ct, expected).ConfigureAwait(false); break;
                case "Template": using (TemplateResourceStore.Load(path)) { } break;
            }
        }
        foreach (var node in Flatten(project.Nodes))
        {
            ct.ThrowIfCancellationRequested();
            if (node.NodeTypeId == "ImageInput" && Options<ImageInputParameters>(node) is { Path.Length: > 0 } image)
            {
                using var frame = ImageFile.LoadBounded(ProjectStore.ResolveResourcePath(root, image.Path),
                    image.PixelFormat, image.MaximumPixels, ct);
            }
            if (node.NodeTypeId == "LoadFrameRobotPose")
                await CheckJsonAsync(ProjectStore.ResolveResourcePath(root, Options<FrameRobotPoseOptions>(node).Path), ct).ConfigureAwait(false);
            if (node.NodeTypeId == "FileRead")
            {
                var result = await LocalFileReader.ReadAsync(Options<FileReadOptions>(node), root, ct).ConfigureAwait(false);
                if (result.Json is { } json) CheckMetadata(json, node.Name, ct);
                else if (result.Text is { } text && ContainsMachinePath(text)) throw new InvalidDataException(T("Private", node.Name));
            }
        }
    }

    private static async Task CheckJsonAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        CheckMetadata(json.RootElement, Path.GetFileName(path), ct);
    }

    // Never rewrite signed resources or arbitrary text. Reject recognized machine paths and
    // sensitive configuration values in the final structured files and name only the offending field.
    private static bool ContainsMachinePath(string text) =>
        Regex.IsMatch(text, @"(?:^|[^\w])(?:[a-zA-Z]:[\\/]|\\\\[^\\/]+\\|file://)", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase);

    private static void CheckMetadata(JsonElement item, string field, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (item.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var child in item.EnumerateArray()) CheckMetadata(child, field, ct);
                break;
            case JsonValueKind.Object:
                foreach (var child in item.EnumerateObject())
                {
                    if (child.Name.ToLowerInvariant() is "apikey" or "api_key" or "password" or "secret" or "access_token" &&
                        child.Value.ValueKind != JsonValueKind.Null && child.Value.ToString().Length != 0)
                        throw new InvalidDataException(T("Private", child.Name));
                    CheckMetadata(child.Value, child.Name, ct);
                }
                break;
            case JsonValueKind.String:
                if (ContainsMachinePath(item.GetString()!)) throw new InvalidDataException(T("Private", field));
                break;
        }
    }
}

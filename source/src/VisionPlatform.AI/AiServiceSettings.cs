using System.Text.Json;

namespace VisionPlatform.AI;

/// <summary>Code, interpreter and user data are independent; startup never installs packages.</summary>
public sealed record AiServiceSettings
{
    public string YoloRoot { get; init; } = "";
    public string PythonPath { get; init; } = "";
    public string DataHome { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionStudio", "AIData");
    public string TransferRoot { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionStudio", "AITransfer");
    public string ServiceScript { get; init; } = Path.Combine(AppContext.BaseDirectory, "tools", "ai_workspace_service", "service.py");
    public int RequestTimeoutMilliseconds { get; init; } = 60000;

    public static AiServiceSettings Discover()
    {
        var settings = new AiServiceSettings();
        try
        {
            var machine = new VisionPlatform.Contracts.Deployment.MachineConfigurationStore().Load();
            if (machine.TrainingEnabled) settings = settings with { YoloRoot = machine.TrainingRoot, PythonPath = machine.TrainingPython };
        }
        catch (Exception) { /* Invalid optional machine configuration must not block core startup; the setup wizard diagnoses it. */ }
        if (Environment.GetEnvironmentVariable("YOLO_STUDIO_HOME") is { Length: > 0 } home)
            settings = settings with { DataHome = Path.GetFullPath(home) };
        return settings;
    }
    public static bool HasEngine(string? directory) => !string.IsNullOrWhiteSpace(directory) &&
        Path.IsPathFullyQualified(directory) && File.Exists(Path.Combine(directory, "core", "inference", "service.py"));
    public static bool HasInterpreter(string? path) => !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) && File.Exists(path) &&
        (!OperatingSystem.IsWindows() || Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase));
    private static bool IsFolderPath(string? path) => !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0;

    // Inspect only explicit paths and conventional neighbours. Never search the entire disk,
    // run a candidate interpreter or take another workspace's database location.
    public AiServiceSettings DetectLocal(AiServiceSettings defaults)
    {
        var root = YoloRoot;
        if (!HasEngine(root))
        {
            root = CandidateFolders(defaults.YoloRoot, AppContext.BaseDirectory).FirstOrDefault(HasEngine) ?? root;
        }
        var python = PythonPath;
        if (!HasInterpreter(python))
        {
            if (string.Equals(root, defaults.YoloRoot, StringComparison.OrdinalIgnoreCase) && HasInterpreter(defaults.PythonPath))
                python = defaults.PythonPath;
            else if (HasEngine(root))
            {
                var local = Path.Combine(root, ".venv", "Scripts", "python.exe");
                if (HasInterpreter(local)) python = local;
            }
        }
        return this with { YoloRoot = root, PythonPath = python,
            ServiceScript = !File.Exists(ServiceScript) && File.Exists(defaults.ServiceScript) ? defaults.ServiceScript : ServiceScript };
    }

    // A development build may live several levels below VisionPlatform/artifacts.
    // Only check conventional siblings under a known solution, never scan the drive.
    private static IEnumerable<string> CandidateFolders(string configured, string application)
    {
        yield return configured;
        var current = new DirectoryInfo(application);
        for (var depth = 0; current?.Parent != null && depth <= 7; depth++, current = current.Parent)
        {
            if (depth <= 1) yield return Path.Combine(current.FullName, "YOLOStudio");
            // Portable archive extracted alongside the solution and training tools.
            if (File.Exists(Path.Combine(current.FullName, "VisionPlatform", "VisionPlatform.sln")))
                yield return Path.Combine(current.FullName, "YOLOStudio");
            if (!File.Exists(Path.Combine(current.FullName, "VisionPlatform.sln"))) continue;
            yield return Path.Combine(current.Parent.FullName, "YOLOStudio");
            yield break;
        }
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!HasEngine(YoloRoot)) errors.Add("请选择现有 YOLOStudio 代码目录。");
        if (!HasInterpreter(PythonPath)) errors.Add("请选择现有 Python 环境中的 python.exe；不会自动安装或更换环境。");
        if (string.IsNullOrWhiteSpace(ServiceScript) || !Path.IsPathFullyQualified(ServiceScript) || !File.Exists(ServiceScript)) errors.Add("AI 业务服务脚本不存在。");
        if (!IsFolderPath(DataHome) || !IsFolderPath(TransferRoot)) errors.Add("数据目录与图像交换目录必须是绝对路径。");
        if (File.Exists(DataHome) || File.Exists(TransferRoot)) errors.Add("数据目录与图像交换目录必须指向文件夹。");
        if (IsFolderPath(DataHome))
        {
            var dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DataHome));
            var programRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            if (dataRoot.Equals(programRoot, StringComparison.OrdinalIgnoreCase) ||
                dataRoot.StartsWith(programRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                errors.Add("AI 用户数据不能保存在发布程序目录中。");
        }
        if (RequestTimeoutMilliseconds is < 1000 or > 600000) errors.Add("服务请求超时应为 1..600 秒。");
        return errors;
    }
}

public sealed class AiServiceSettingsStore(string? directory = null)
{
    private readonly string _path = Path.Combine(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionStudio"), "ai-workspace-v1.json");
    public async Task<AiServiceSettings> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path)) return AiServiceSettings.Discover();
        var saved = JsonSerializer.Deserialize<SettingsEnvelope>(await File.ReadAllTextAsync(_path, ct)) ?? throw new InvalidDataException("AI 工作区配置为空。");
        if (saved.Version != 1) throw new InvalidDataException("不支持的 AI 工作区配置版本。");
        if (saved.Settings is not { YoloRoot: not null, PythonPath: not null, DataHome: not null, TransferRoot: not null, ServiceScript: not null })
            throw new InvalidDataException("AI 工作区配置为空。");
        return saved.Settings;
    }
    public async Task SaveAsync(AiServiceSettings settings, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new SettingsEnvelope(1, settings), new JsonSerializerOptions { WriteIndented = true }), ct);
            ct.ThrowIfCancellationRequested();
            if (File.Exists(_path)) File.Replace(temporary, _path, null); else File.Move(temporary, _path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private sealed record SettingsEnvelope(int Version, AiServiceSettings Settings);
}

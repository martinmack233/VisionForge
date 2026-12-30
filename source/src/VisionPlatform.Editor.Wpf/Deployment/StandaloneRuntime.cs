using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using VisionPlatform.Contracts.Build;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Deployment;

/// <summary>Use the current release's verified runtime. Never mirror an installation or user profile.</summary>
internal sealed class StandaloneRuntime(string directory, string sourceIdentity)
{
    internal const string LanguageFile = "standalone-language.txt";
    private const string Host = "standalone-host.bin";
    private const string StationHost = "cutting-host.bin";
    private const string Kit = "StationKit/";
    private const string Inventory = "file-sha256.json";
    internal static readonly string[] CrtLibraries =
        ["vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll"];
    internal static readonly string[] Required =
    [
        Host, "component-manifest.json", "VisionStudio.dll", "VisionStudio.deps.json", "VisionStudio.runtimeconfig.json",
        "VisionPlatform.Contracts.dll", "VisionPlatform.Editor.Core.dll", "VisionPlatform.Runtime.dll",
        "VisionPlatform.Plugins.dll", "VisionPlatform.Algorithms.dll", "VisionPlatform.Imaging.dll",
        "VisionPlatform.BoqWorker.exe", "VisionPlatform.BoqWorker.dll", "VisionPlatform.BoqWorker.deps.json",
        "VisionPlatform.BoqWorker.runtimeconfig.json", "coreclr.dll", "clrjit.dll", "System.Private.CoreLib.dll",
        "hostfxr.dll", "hostpolicy.dll", "PresentationFramework.dll", "PresentationCore.dll", "WindowsBase.dll",
        "OpenCvSharpExtern.dll", "onnxruntime.dll", "Microsoft.ML.OnnxRuntime.dll",
        "tessdata/chi_sim.traineddata", "tessdata/eng.traineddata", "x64/tesseract50.dll", "x64/leptonica-1.82.0.dll",
        "licenses/dotnet10/LICENSE.txt", .. CrtLibraries
    ];

    internal static readonly string[] StationRequired =
    [
        .. Required.Where(p => p != Host),
        StationHost, "VisionPlatform.Console.exe", "VisionPlatform.Console.dll", "VisionPlatform.Console.deps.json",
        "station-test-host.bin", "VisionForge.StationTest.dll", "VisionForge.StationTest.deps.json",
        "VisionForge.StationTest.runtimeconfig.json",
        "VisionPlatform.Console.runtimeconfig.json", "VisionPlatform.Hosting.dll", "VisionForge.SDK.dll", "VisionForge.Viewer.dll",
        Kit + "README.md", Kit + "Examples/Wpf/Wpf.csproj", Kit + "Examples/Wpf/Program.cs",
        Kit + "Examples/Wpf/SampleStation.cs", Kit + "Examples/WinForms/WinForms.csproj", Kit + "Examples/WinForms/Program.cs"
    ];

    private sealed record Entry(string Path, long Bytes, string Sha256);

    internal static StandaloneRuntime Current => new(AppContext.BaseDirectory, ProductBuild.SourceHash);

    internal static bool IsCustomerHost(string baseDirectory, string? processPath)
    {
        if (File.Exists(Path.Combine(baseDirectory, LanguageFile))) return true;
        // Missing metadata must fail closed rather than opening a full editor.
        var runtime = new DirectoryInfo(baseDirectory);
        return processPath is not null && runtime.Name.Equals("Runtime", StringComparison.OrdinalIgnoreCase)
            && string.Equals(runtime.Parent?.FullName, Path.GetDirectoryName(processPath), StringComparison.OrdinalIgnoreCase);
    }

    internal static string LauncherName(string language) => language == "en-US" ? "Start inspection.exe" : "启动检测.exe";

    internal static bool IsRuntimeFile(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ')
            || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return false;
        if (parts.Length == 1)
            return relative is Host or "component-manifest.json" or "VisionStudio.deps.json" or "VisionStudio.runtimeconfig.json"
                or "VisionPlatform.BoqWorker.exe" or "VisionPlatform.BoqWorker.deps.json" or "VisionPlatform.BoqWorker.runtimeconfig.json"
                || relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && relative is not ("VisionPlatform.Console.dll" or "VisionPlatform.RuntimeHost.dll");
        if (parts[0] == "licenses") return Path.GetExtension(relative).ToLowerInvariant() is ".txt" or ".md" or "";
        if (parts.Length != 2) return false;
        return parts[0] switch
        {
            "x64" => relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase),
            "tessdata" => parts[1] is "eng.traineddata" or "chi_sim.traineddata" or "provenance.json",
            _ => parts[0].Length is >= 2 and <= 7 && parts[0].All(c => char.IsAsciiLetter(c) || c == '-')
                && relative.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase)
        };
    }

    internal static bool IsStationFile(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Any(p => string.IsNullOrWhiteSpace(p) || p.StartsWith('.') || p.EndsWith('.') || p.EndsWith(' ')
            || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return false;
        if (relative == Kit + "README.md" || relative is StationHost or "VisionPlatform.Console.exe"
            or "station-test-host.bin" or "VisionForge.StationTest.deps.json" or "VisionForge.StationTest.runtimeconfig.json"
            or "VisionPlatform.Console.dll" or "VisionPlatform.Console.deps.json" or "VisionPlatform.Console.runtimeconfig.json")
            return true;
        if (relative.StartsWith(Kit + "Examples/", StringComparison.Ordinal))
        {
            if (parts.Any(p => p.Equals("bin", StringComparison.OrdinalIgnoreCase) || p.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                return false;
            return relative == Kit + "Examples/Python/Station.py" ||
                Path.GetExtension(relative) is ".cs" or ".csproj" or ".cpp" or ".h" or ".hpp" or ".vcxproj" or ".md" or ".txt" or ".xaml";
        }
        return relative != Host && IsRuntimeFile(relative);
    }

    private static InvalidDataException Invalid(string item) =>
        new(string.Format(UiText.Current["StandaloneRuntimeInvalid"], item));

    private string Source(string relative)
    {
        var path = directory;
        foreach (var part in relative.Split('/'))
        {
            path = Path.Combine(path, part);
            if (!Path.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw Invalid(relative);
        }
        return path;
    }

    private async Task<Entry[]> ReadAsync(bool station, CancellationToken ct)
    {
        var file = new FileInfo(Path.Combine(directory, Inventory));
        if (!file.Exists || file.Length > 8 * 1024 * 1024)
            throw new InvalidOperationException(UiText.Current["StandaloneRuntimeRequired"]);
        await using var input = File.OpenRead(Source(Inventory));
        var manifest = await JsonSerializer.DeserializeAsync<List<Entry>>(input, JsonSerializerOptions.Web, ct)
            ?? throw Invalid(Inventory);
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(item?.Path)) throw Invalid(Inventory);
            if (!(station ? IsStationFile(item.Path) : IsRuntimeFile(item.Path))) continue;
            if (item.Bytes < 0 || item.Sha256 is not { Length: 64 } || !entries.TryAdd(item.Path, item))
                throw Invalid(item.Path);
        }
        foreach (var name in station ? StationRequired : Required)
            if (!entries.ContainsKey(name)) throw Invalid(name);
        return entries.Values.ToArray();
    }

    internal Task CopyAsync(string bundle, string language, IProgress<int>? progress, CancellationToken ct)
        => CopyVerifiedAsync(bundle, language, progress, ct, station: false);

    internal Task CopyStationAsync(string bundle, IProgress<int>? progress, CancellationToken ct)
        => CopyVerifiedAsync(bundle, "", progress, ct, station: true);

    private async Task CopyVerifiedAsync(string bundle, string language, IProgress<int>? progress, CancellationToken ct, bool station)
    {
        var entries = await ReadAsync(station, ct);
        var root = Path.Combine(bundle, "Runtime");
        Directory.CreateDirectory(root);
        var buffer = new byte[128 * 1024];
        var total = entries.Sum(e => e.Bytes);
        long current = 0;
        var last = -1;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var target = entry.Path switch
            {
                Host => Path.Combine(bundle, LauncherName(language)),
                StationHost => Path.Combine(bundle, "CuttingWorker.exe"),
                "station-test-host.bin" when station => Path.Combine(bundle, "StationTest.exe"),
                _ when station && entry.Path.StartsWith(Kit, StringComparison.Ordinal)
                    => Path.Combine(bundle, entry.Path[Kit.Length..]),
                _ => Path.Combine(root, entry.Path)
            };
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = File.OpenRead(Source(entry.Path));
            if (input.Length != entry.Bytes) throw Invalid(entry.Path);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) != 0)
            {
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                current += read;
                var percent = (int)(100d * current / Math.Max(1, total));
                if (percent != last) progress?.Report(last = percent);
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw Invalid(entry.Path);
        }
        using var component = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "component-manifest.json"), ct));
        if (!component.RootElement.TryGetProperty("source_identity", out var identity) || identity.GetString() != sourceIdentity ||
            !component.RootElement.TryGetProperty("product_version", out var version) || version.GetString() != ProductBuild.Version)
            throw Invalid("component-manifest.json");
        using var config = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "VisionStudio.runtimeconfig.json"), ct));
        if (!config.RootElement.GetProperty("runtimeOptions").TryGetProperty("includedFrameworks", out var frameworks)
            || !frameworks.EnumerateArray().Any(f => f.GetProperty("name").GetString() == "Microsoft.WindowsDesktop.App"))
            throw Invalid("VisionStudio.runtimeconfig.json");
        if (station)
        {
            File.Copy(Path.Combine(root, "VisionForge.Viewer.dll"), Path.Combine(bundle, "VisionForge.Viewer.dll"));
            using var console = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "VisionPlatform.Console.runtimeconfig.json"), ct));
            if (!console.RootElement.GetProperty("runtimeOptions").TryGetProperty("includedFrameworks", out var core) ||
                !core.EnumerateArray().Any(f => f.GetProperty("name").GetString() == "Microsoft.NETCore.App"))
                throw Invalid("VisionPlatform.Console.runtimeconfig.json");
            const string sdk = "VisionForge.SDK.dll";
            File.Copy(Path.Combine(root, sdk), Path.Combine(bundle, sdk));
        }
        else await File.WriteAllTextAsync(Path.Combine(root, LanguageFile), language, ct);
    }
}

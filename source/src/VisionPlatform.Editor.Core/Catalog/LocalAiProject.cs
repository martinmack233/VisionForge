using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Plugins.Builtin;

namespace VisionPlatform.Editor.Core.Catalog;

public enum LocalAiStatus { Created, Current, Refreshed, Skipped, SharedFolder, ExistingRules, ModifiedGuide }

/// <summary>Project-level discovery for local editors. This never reads the project or user resources.</summary>
public static class LocalAiProject
{
    private const string Rules = "AGENTS.md", Folder = "VF-AI", Stamp = ".vf-guide";
    private static readonly string[] Assets = ["VisionForge-AI.md", "NativeOperators.md", "NativeOperators.json", "Examples.zip"];
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly object Sync = new();

    public static Task<LocalAiStatus> EnableAsync(string projectPath, bool automatic = false) =>
        Task.Run(() => { lock (Sync) return Enable(Path.GetFullPath(projectPath), automatic); });

    private static LocalAiStatus Enable(string project, bool automatic)
    {
        if (!File.Exists(project)) throw new FileNotFoundException(null, project);
        var root = Path.GetDirectoryName(project)!;
        if (IsShared(root)) return LocalAiStatus.SharedFolder;
        if (automatic && Directory.EnumerateFileSystemEntries(root).Any(path =>
                !Paths.Equals(path, project) && !Paths.Equals(path, EditorLayoutStore.SidecarPath(project))))
            return LocalAiStatus.Skipped;

        var rules = Path.Combine(root, Rules);
        var folder = Path.Combine(root, Folder);
        var ruleBytes = ReadResource("ProjectInstructions.md");
        bool hasRules = Path.Exists(rules);
        if (Path.Exists(Path.Combine(root, "AGENTS.override.md")) || hasRules && !SameFile(rules, ruleBytes))
            return LocalAiStatus.ExistingRules;
        bool refresh = Path.Exists(folder);
        if (refresh && (!hasRules || !Managed(folder))) return LocalAiStatus.ModifiedGuide;

        var data = BuildGuide();
        if (refresh && data.All(kv => SameFile(Path.Combine(folder, kv.Key), kv.Value))) return LocalAiStatus.Current;

        // Publish complete files only. A pre-existing team policy is never replaced.
        string temporary = Path.Combine(root, ".vf-init-" + Guid.NewGuid().ToString("N"));
        var prepared = Path.Combine(temporary, Folder);
        var previous = Path.Combine(temporary, "old");
        Directory.CreateDirectory(prepared);
        try
        {
            foreach (var (name, bytes) in data) File.WriteAllBytes(Path.Combine(prepared, name), bytes);
            File.WriteAllText(Path.Combine(prepared, Stamp), Fingerprint(prepared));
            if (!hasRules) File.WriteAllBytes(Path.Combine(temporary, Rules), ruleBytes);
            if (refresh)
            {
                if (!Managed(folder) || !SameFile(rules, ruleBytes)) return LocalAiStatus.ModifiedGuide;
                Directory.Move(folder, previous);
            }
            try
            {
                Directory.Move(prepared, folder);
                if (!hasRules) File.Move(Path.Combine(temporary, Rules), rules);
            }
            catch
            {
                if (Directory.Exists(previous) && !Path.Exists(folder)) Directory.Move(previous, folder);
                else if (!hasRules && !Directory.Exists(prepared) && Managed(folder)) Directory.Move(folder, prepared);
                throw;
            }
            if (refresh && Managed(previous)) RemoveGenerated(previous);
            return refresh ? LocalAiStatus.Refreshed : LocalAiStatus.Created;
        }
        finally
        {
            if (Directory.Exists(prepared)) RemoveGenerated(prepared);
            File.Delete(Path.Combine(temporary, Rules));
            if (!Directory.EnumerateFileSystemEntries(temporary).Any()) Directory.Delete(temporary);
        }
    }

    private static bool IsShared(string root)
    {
        if (Path.GetPathRoot(root) == root || root.StartsWith(@"\\", StringComparison.Ordinal) ||
            File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) return true;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[] { home, Path.Combine(home, "Downloads"), Path.Combine(home, ".codex"), Path.Combine(home, ".cursor"),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.GetTempPath(), AppContext.BaseDirectory }
            .Any(p => Paths.Equals(Path.TrimEndingDirectorySeparator(p), root));
    }

    private static bool SameFile(string path, byte[] bytes) =>
        File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
            && new FileInfo(path).Length == bytes.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes);

    private static bool Managed(string folder)
    {
        if (!Directory.Exists(folder) || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) return false;
        var expected = new HashSet<string>(Assets, Paths) { Stamp };
        foreach (var file in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            if (!expected.Remove(file.Name) || file is not FileInfo f || f.Length > 8 * 1024 * 1024 ||
                f.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        return expected.Count == 0 && SameFile(Path.Combine(folder, Stamp), Encoding.UTF8.GetBytes(Fingerprint(folder)));
    }

    private static string Fingerprint(string folder) => string.Join("\n", Assets.Select(name =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, name))))));

    private static void RemoveGenerated(string folder)
    {
        foreach (var name in Assets.Append(Stamp)) File.Delete(Path.Combine(folder, name));
        Directory.Delete(folder);
    }

    private static byte[] ReadResource(string name)
    {
        using var input = typeof(LocalAiProject).Assembly.GetManifestResourceStream("VisionForge.Guide." + name)
            ?? throw new InvalidDataException(name);
        using var data = new MemoryStream();
        input.CopyTo(data);
        return data.ToArray();
    }

    private static Dictionary<string, byte[]> BuildGuide()
    {
        var guide = new NativeOperatorGuide(BuiltinRegistration.CreateRegistry());
        var json = guide.Export();
        using var document = JsonDocument.Parse(json);
        var entries = document.RootElement.GetProperty("Operators").EnumerateArray().ToArray();
        var index = new StringBuilder("# VisionForge · 原生算子\n\n按任务、别名或端口类型检索。参数及必接条件见 NativeOperators.json。\n");
        foreach (var node in entries.OrderBy(n => n.GetProperty("Category").GetString(), StringComparer.Ordinal))
        {
            string Ports(string key) => string.Join("、", node.GetProperty(key).EnumerateArray()
                .Select(p => p.GetProperty("Name") + " " + p.GetProperty("Type")));
            var aliases = node.TryGetProperty("Aliases", out var names) ? string.Join("、", names.EnumerateArray()) : "";
            index.AppendLine($"- {node.GetProperty("Category")} · {node.GetProperty("DisplayName")} `{node.GetProperty("NodeTypeId")}` {aliases} | {Ports("Inputs")} → {Ports("Outputs")}");
        }
        // One operator per line lets an agent retrieve individual contracts with a local text search.
        var list = document.RootElement.GetProperty("Operators").GetRawText();
        var rows = "[\n" + string.Join(",\n", entries.Select(e => e.GetRawText())) + "\n]";
        return new()
        {
            [Assets[0]] = ReadResource(Assets[0]),
            [Assets[1]] = Encoding.UTF8.GetBytes(index.ToString()),
            [Assets[2]] = Encoding.UTF8.GetBytes(json.Replace(list, rows, StringComparison.Ordinal)),
            [Assets[3]] = Examples()
        };
    }

    private static byte[] Examples()
    {
        // Keep synthetic frames outside the image files that a station might enumerate recursively.
        var assembly = typeof(LocalAiProject).Assembly;
        const string prefix = "VisionForge.Example.";
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                var entry = zip.CreateEntry(name[prefix.Length..]);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var input = assembly.GetManifestResourceStream(name)!;
                using var output = entry.Open();
                input.CopyTo(output);
            }
        return bytes.ToArray();
    }
}

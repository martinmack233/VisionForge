using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal sealed record StandaloneDelivery(string Destination, string Launcher, int Resources,
    IReadOnlyList<string> Requirements, byte[]? ArchiveHash)
{
    internal async Task<string> ExtractForTestAsync(string parent, CancellationToken ct)
    {
        if (ArchiveHash == null) return Destination;
        await using var zip = File.OpenRead(Destination);
        if (!(await SHA256.HashDataAsync(zip, ct)).SequenceEqual(ArchiveHash))
            throw new InvalidDataException(UiText.Current["DeliverFileChanged"]);
        zip.Position = 0;
        var scratch = Path.Combine(parent, ".vf-test-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(parent, Path.GetFileNameWithoutExtension(Destination) + "-Test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            await ZipFile.ExtractToDirectoryAsync(zip, scratch, ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(scratch, target);
            return target;
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }
}

internal sealed class StandaloneExporter(StandaloneRuntime runtime)
{
    internal static string SuggestedName(string projectName)
    {
        var name = new string(projectName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        if (name.Length > 64) name = name[..(char.IsHighSurrogate(name[63]) ? 63 : 64)];
        name = name.Trim(' ', '.');
        return (name.Length == 0 ? "VisionForge" : name) + "-" + UiText.Current["StandaloneSuffix"];
    }

    // A private staging directory beside the destination keeps the final rename on one volume.
    // Never overwrite an older customer delivery, including one created during this export.
    internal async Task<StandaloneDelivery> ExportAsync(string projectPath, string destination, bool zip,
        bool confirmRights, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var language = UiText.Current.Language;
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var parent = Path.GetDirectoryName(target);
        if (File.Exists(target) || Directory.Exists(target)) throw new IOException(UiText.Current["StandaloneExists"]);
        if (parent is null || !Directory.Exists(parent) || zip && !target.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.Current["StandaloneBadTarget"]);
        var scratch = Path.Combine(parent, ".vf-export-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(scratch, "bundle");
        var archive = Path.Combine(scratch, "bundle.zip");
        Directory.CreateDirectory(scratch);
        try
        {
            Directory.CreateDirectory(folder);
            progress?.Report(UiText.Current["StandaloneCollecting"]);
            var manifest = await StandaloneProject.ExportAsync(projectPath, Path.Combine(folder, "Project"), confirmRights, ct);
            ct.ThrowIfCancellationRequested();
            var launcher = StandaloneRuntime.LauncherName(language);
            progress?.Report(UiText.Current["StandaloneCopying"]);
            await runtime.CopyAsync(folder, language, new ReportPercent(progress), ct);
            var requirements = manifest.MachineRequirements.Distinct().ToArray();
            var guide = string.Format(UiText.Current["StandaloneReadme"], manifest.ProjectName, launcher);
            if (requirements.Length > 0)
                guide += Environment.NewLine + Environment.NewLine + UiText.Current["StandaloneDependencies"]
                    + Environment.NewLine + string.Join(Environment.NewLine, requirements);
            await File.WriteAllTextAsync(Path.Combine(folder, language == "en-US" ? "Read me.txt" : "使用说明.txt"), guide, ct);
            byte[]? archiveHash = null;
            if (zip)
            {
                progress?.Report(UiText.Current["StandaloneCompressing"]);
                await ZipFile.CreateFromDirectoryAsync(folder, archive, CompressionLevel.Fastest, false, ct);
                await using var stream = File.OpenRead(archive);
                archiveHash = await SHA256.HashDataAsync(stream, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (zip) File.Move(archive, target);
            else Directory.Move(folder, target);
            return new(target, launcher, manifest.Resources.Count, requirements, archiveHash);
        }
        finally
        {
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }

    private sealed class ReportPercent(IProgress<string>? target) : IProgress<int>
    {
        public void Report(int value) => target?.Report($"{UiText.Current["StandaloneCopying"]}  {value}%");
    }
}

using System.Security.Cryptography;
using VisionPlatform.Contracts.Acquisition;

namespace VisionPlatform.Runtime.Projects;

/// <summary>A read-only preview. A multi-part export requires separate, explicit consent.</summary>
public sealed class PackageExportPlan
{
    private readonly Func<string, bool, CancellationToken, Task<PackageManifest>> _write;
    public int ImageCount { get; }
    public long ImageBytes { get; }
    public int PackageCount { get; }
    public long UncompressedBytes { get; }

    internal PackageExportPlan(int imageCount, long imageBytes, int packageCount, long bytes,
        Func<string, bool, CancellationToken, Task<PackageManifest>> write)
    {
        ImageCount = imageCount;
        ImageBytes = imageBytes;
        PackageCount = packageCount;
        UncompressedBytes = bytes;
        _write = write;
    }

    public Task<PackageManifest> WriteAsync(string packagePath, CancellationToken ct = default) =>
        _write(Path.GetFullPath(packagePath), false, ct);

    /// <summary>Write every batch into a new directory. The returned manifest describes the first package only.</summary>
    public Task<PackageManifest> WriteBatchesAsync(string newDirectory, CancellationToken ct = default) =>
        _write(Path.TrimEndingDirectorySeparator(Path.GetFullPath(newDirectory)), true, ct);
}

public sealed partial class ProjectPackageStore
{
    private static PackageExportPlan PlanArchives(PackageManifest all, List<Content> contents,
        Dictionary<string, Content> images, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var folders = all.Resources.Where(r => r.Kind == "VirtualFolder").ToArray();
        var imageBytes = images.Values.Sum(c => c.Length);
        var parts = Partition(all, folders, images.Count, imageBytes, ct);
        var sources = contents.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var expanded = parts.Sum(m => m.Files.Sum(f => f.Bytes) + Bytes(m).LongLength);

        async Task<PackageManifest> WriteOne(PackageManifest part, string target, CancellationToken token)
        {
            var hashed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var frame in part.Resources.Where(r => r.Kind == "VirtualFolder").SelectMany(r => r.Files))
            {
                token.ThrowIfCancellationRequested();
                var photo = images[frame.Path];
                var file = new FileInfo(photo.Source!);
                if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    file.Length != photo.Length || file.LastWriteTimeUtc != photo.Modified)
                    throw new InvalidDataException("预检后虚拟相机图片有变化，请重新检查。");
                await using var stream = file.OpenRead();
                var digest = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
                hashed.Add(frame.Path, Convert.ToHexString(digest).ToLowerInvariant());
            }
            PackageFile Resolve(PackageFile file) => hashed.TryGetValue(file.Path, out var hash) ? file with { Sha256 = hash } : file;
            var actual = part with
            {
                Files = part.Files.Select(Resolve).ToList(),
                Resources = part.Resources.Select(r => r with { Files = r.Files.Select(Resolve).ToArray() }).ToList()
            };
            var files = actual.Files.Select(file => sources[file.Path] with { Hash = file.Sha256 });
            return await WriteArchiveAsync(target, actual, files, token).ConfigureAwait(false);
        }

        async Task<PackageManifest> Write(string target, bool batches, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (batches != (parts.Count > 1))
                throw new InvalidDataException($"共有 {images.Count} 张虚拟相机图片，需 {parts.Count} 个工程包。请在桌面端核对容量并选择对应的导出方式。");
            if (File.Exists(target) || Directory.Exists(target)) throw new IOException("目标已存在，请使用新名称，未覆盖。");
            foreach (var folder in folders)
            {
                var source = Path.GetDirectoryName(images[folder.Files[0].Path].Source!)!;
                if (!VirtualCameraFiles.Read(source, token).SequenceEqual(folder.Files.Select(f => images[f.Path].Source), StringComparer.Ordinal))
                    throw new InvalidDataException("预检后虚拟相机目录已变化，请重新检查。");
            }
            if (!batches) return await WriteOne(parts[0], target, token).ConfigureAwait(false);

            var parent = Path.GetDirectoryName(target) ?? throw new IOException("请选择新的批次目录。");
            var staging = Path.Combine(parent, ".vision-batch-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                PackageManifest? first = null;
                for (var i = 0; i < parts.Count; i++)
                {
                    var file = Path.Combine(staging, $"Replay-{i + 1:D4}-of-{parts.Count:D4}.vspkg");
                    var actual = await WriteOne(parts[i], file, token).ConfigureAwait(false);
                    first ??= actual;
                }
                token.ThrowIfCancellationRequested();
                Directory.Move(staging, target);
                return first!;
            }
            finally
            {
                if (Directory.Exists(staging) && Path.GetDirectoryName(staging) == parent &&
                    Path.GetFileName(staging).StartsWith(".vision-batch-", StringComparison.Ordinal))
                    Directory.Delete(staging, true);
            }
        }
        return new(images.Count, imageBytes, parts.Count, expanded, Write);
    }

    private static List<PackageManifest> Partition(PackageManifest all, PackageResource[] folders, int imageCount,
        long imageBytes, CancellationToken ct)
    {
        // Reserve headroom for ZIP headers and deflate overhead on already compressed images.
        var capacity = MaximumExpandedBytes - (folders.Length > 0 ? 4 * 1024 * 1024 : 0);
        bool Fits(int files, long payload, long metadata) =>
            files < MaximumEntries && metadata <= MaximumManifestBytes && payload + metadata <= capacity;
        if (Fits(all.Files.Count, all.Files.Sum(f => f.Bytes), Bytes(all).LongLength)) return [all];
        if (folders.Length == 0) throw new InvalidDataException("工程包超过文件数、清单或容量限制。");
        var summary = $"虚拟相机共 {imageCount} 张，{imageBytes / 1048576d:N1} MiB。";
        if (folders.Length > 1)
            throw new InvalidDataException(summary + "多路虚拟相机超出单包限制。请保留各路配对关系，按批次另存工程副本后导出。");
        var folder = folders[0];
        if (!folder.Included)
            throw new InvalidDataException(summary + "外部引用清单超过预算。请勾选随包携带并分批导出，或将图片分目录另存工程副本。");

        var common = all.Files.Where(f => !f.Path.StartsWith(folder.PortablePath + "/", StringComparison.Ordinal)).ToList();
        var baseBytes = common.Sum(f => f.Bytes);
        PackageManifest Part(List<PackageFile> frames) => all with
        {
            Files = [.. common, .. frames],
            Resources = all.Resources.Select(r => r.Id == folder.Id ? folder with { Files = frames } : r).ToList()
        };
        var baseJson = Bytes(Part([])).LongLength;
        var parts = new List<PackageManifest>();
        var current = new List<PackageFile>();
        long payload = baseBytes, metadata = baseJson;
        foreach (var frame in folder.Files)
        {
            ct.ThrowIfCancellationRequested();
            // Each frame appears in the file index and in its resource. Include both comma separators.
            var cost = 2 * (Bytes(frame).Length + 1);
            if (!Fits(common.Count + current.Count + 1, payload + frame.Bytes, metadata + cost))
            {
                if (!Fits(common.Count + 1, baseBytes + frame.Bytes, baseJson + cost))
                    throw new InvalidDataException(summary + "公共资源与单张图片已超过工程包限制。请将可选模型或字库改为外部引用。");
                parts.Add(Part(current));
                current = [];
                payload = baseBytes;
                metadata = baseJson;
            }
            current.Add(frame);
            payload += frame.Bytes;
            metadata += cost;
        }
        parts.Add(Part(current));
        return parts;
    }
}

using System.ComponentModel.DataAnnotations;

namespace VisionPlatform.Algorithms.Utilities;

public enum FileCollisionPolicy
{
    [Display(Name = "生成新名称")] Rename,
    [Display(Name = "同名时报错")] Fail,
    [Display(Name = "覆盖同名文件")] Overwrite
}

public static class AtomicOutputFile
{
    public static string FileName(string name, string extension, params string[] alternatives)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.IndexOfAny(['/', '\\', ':']) >= 0 || name.EndsWith('.') || name.EndsWith(' ') || IsDeviceName(name))
            throw new ArgumentException("请输入有效文件名，输出目录请单独设置。");
        var suffix = Path.GetExtension(name);
        if (suffix.Length == 0) return name + extension;
        if (!suffix.Equals(extension, StringComparison.OrdinalIgnoreCase) && !alternatives.Contains(suffix, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"文件扩展名必须与编码一致：{extension}。");
        return name;
    }

    public static string Write(string projectRoot, string directory, string fileName, FileCollisionPolicy collision,
        Action<Stream> write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(collision)) throw new ArgumentException("无效的同名文件处理方式。");
        var root = Path.GetFullPath(projectRoot);
        var configured = string.IsNullOrWhiteSpace(directory) ? "outputs" : directory;
        var full = Path.GetFullPath(configured, root);
        if ((!Path.IsPathFullyQualified(configured) &&
             !full.Equals(root, StringComparison.OrdinalIgnoreCase) &&
             !full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
            full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("输出目录须为工程内相对路径或明确的本地绝对路径。");
        for (var current = new DirectoryInfo(full); current != null; current = current.Parent)
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("输出目录不能经过链接或重解析点。");
        Directory.CreateDirectory(full);
        var original = Path.Combine(full, fileName);
        var temp = Path.Combine(full, $".visionforge-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            for (var index = 0; index <= 9999; index++)
            {
                ct.ThrowIfCancellationRequested();
                var target = index == 0 ? original
                    : Path.Combine(full, $"{Path.GetFileNameWithoutExtension(fileName)}-{index}{Path.GetExtension(fileName)}");
                if (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
                    throw new UnauthorizedAccessException("输出文件不能是链接。");
                try
                {
                    File.Move(temp, target, overwrite: collision == FileCollisionPolicy.Overwrite);
                    return target;
                }
                catch (IOException) when (collision == FileCollisionPolicy.Rename && File.Exists(target)) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { throw new IOException($"无法提交文件 {target}。若文件正在使用，请关闭后重试或更换文件名，并检查权限。", e); }
            }
            throw new IOException("已达到同名文件的序号上限，请更换文件名。");
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]);
    }
}

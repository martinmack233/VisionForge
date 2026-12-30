using System.Security.Cryptography;
using System.Text;

namespace VisionPlatform.Contracts.Acquisition;

/// <summary>One ordered file list for playback and portable projects. No device or decoder is initialized.</summary>
public static class VirtualCameraFiles
{
    public const int MaximumFiles = 10_000;
    public static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".png" or ".bmp" or ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".pgm";

    public static string[] Read(string folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Virtual-camera folder does not exist: " + folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException("Virtual-camera folders must not be symbolic links.");
        var files = new List<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(folder, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (!IsImage(file)) continue;
            files.Add(Path.GetFullPath(file));
            if (files.Count > MaximumFiles) throw new InvalidDataException("Virtual-camera directory exceeds the 10000-image budget.");
        }
        if (files.Count == 0) throw new InvalidDataException("Virtual-camera folder contains no supported images.");
        return files.Order(StringComparer.Ordinal).ToArray();
    }

    // Callers supply playback order. Paths are intentionally excluded so the folder can move.
    public static string SequenceHash(IEnumerable<string> orderedFiles) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', orderedFiles.Select(file => Path.GetFileName(file))))));

    public static void CheckSequence(IEnumerable<string> orderedFiles, string? expected)
    {
        if (!string.IsNullOrEmpty(expected) && !SequenceHash(orderedFiles).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("虚拟相机的图片名单与工程包不一致。请移出多余图片，恢复原文件名和缺失图片，或在设备页重新配置图像源。");
    }
}

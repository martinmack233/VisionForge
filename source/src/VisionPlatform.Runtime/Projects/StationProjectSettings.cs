using System.Text.Encodings.Web;
using System.Text.Json;
using VisionForge.SDK;

namespace VisionPlatform.Runtime.Projects;

/// <summary>Authoring settings for a single project, including the last published field contract.</summary>
public sealed record StationProjectSettings(Guid ProjectId, StationOptions Options, StationOptions? Published)
{
    public const string Suffix = ".station.json";
    public const int MaxBytes = 512 * 1024;
    private static readonly JsonSerializerOptions Format = new(StationProtocol.Json)
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static StationProjectSettings Parse(byte[] data, Guid projectId)
    {
        if (data.Length > MaxBytes) throw new InvalidDataException("上位机配置超过 512 KiB。");
        try
        {
            var settings = JsonSerializer.Deserialize<StationProjectSettings>(data, StationProtocol.Json);
            if (settings == null || settings.ProjectId != projectId || settings.Options == null)
                throw new InvalidDataException("上位机配置与工程不匹配。");
            StationProtocol.Validate(settings.Options);
            if (settings.Published != null) StationProtocol.Validate(settings.Published);
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("上位机配置无效。", ex);
        }
    }

    public static StationProjectSettings? Read(string projectPath, Guid projectId) => Read(projectPath, projectId, out _);

    public static StationProjectSettings? Read(string projectPath, Guid projectId, out byte[]? data)
    {
        var path = projectPath + Suffix;
        data = null;
        if (!File.Exists(path)) return null;
        var file = new FileInfo(path);
        if (file.Length > MaxBytes || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("上位机配置过大或为链接。");
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxBytes) throw new InvalidDataException("上位机配置超过 512 KiB。");
        data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        return Parse(data, projectId);
    }

    public byte[] Save(string projectPath, byte[]? expected)
    {
        var path = projectPath + Suffix;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, Format);
        Parse(bytes, ProjectId);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(bytes);
            if (expected != null)
            {
                Read(projectPath, ProjectId, out var current);
                if (current == null || !current.AsSpan().SequenceEqual(expected))
                    throw new IOException("上位机配置已被其他程序修改。请重新打开工程。");
            }
            File.Move(temp, path, expected != null);
            return bytes;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

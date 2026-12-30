using System.Text.Json;
using System.Text.Json.Serialization;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Core.Persistence;

public sealed record EditorNodeLayout(string NodeId, double X, double Y);
public sealed record EditorLayout(int SchemaVersion, Guid ProjectId, IReadOnlyList<EditorNodeLayout> Nodes)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreservePlacement { get; init; }
}

/// <summary>View state only. Algorithm parameters and ROI never enter this sidecar.</summary>
public static class EditorLayoutStore
{
    public static string SidecarPath(string projectPath) => projectPath + ".editor.json";
    public static async Task<EditorLayout?> LoadAsync(string projectPath, Guid projectId)
    {
        var path = SidecarPath(projectPath);
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            var value = await JsonSerializer.DeserializeAsync<EditorLayout>(stream, JsonDefaults.Options);
            if (value is null || value.SchemaVersion != 1 || value.ProjectId != projectId || value.Nodes is null ||
                value.Nodes.Any(n => n is null || !double.IsFinite(n.X) || !double.IsFinite(n.Y)))
                throw new InvalidDataException("编辑器布局版本或数据无效。");
            return value;
        }
        catch (JsonException ex) { throw new InvalidDataException("编辑器布局 JSON 无效。", ex); }
    }
    public static async Task SaveAsync(string projectPath, EditorLayout layout)
    {
        var path = Path.GetFullPath(SidecarPath(projectPath));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await WriteLayoutAsync(temporary, layout);
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // Stage the optional host settings first so layout and project failures also roll them back.
    internal static async Task<string?> SaveAsAsync(string? source, string target, EditorLayout layout, Func<Task> saveProject)
    {
        if (source == null || string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            return await SaveWithProjectAsync(target, layout, saveProject).ConfigureAwait(false);
        var station = StationProjectSettings.Read(source, layout.ProjectId);
        var path = target + StationProjectSettings.Suffix;
        if (Path.Exists(path))
        {
            var existing = StationProjectSettings.Read(target, layout.ProjectId);
            if (station == null || existing == null ||
                !JsonSerializer.SerializeToUtf8Bytes(existing).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(station)))
                throw new IOException("目标已有不同的上位机配置，请选择新的工程文件名。");
            return await SaveWithProjectAsync(target, layout, saveProject).ConfigureAwait(false);
        }
        if (station == null) return await SaveWithProjectAsync(target, layout, saveProject).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var written = station.Save(target, null);
        try { return await SaveWithProjectAsync(target, layout, saveProject).ConfigureAwait(false); }
        catch
        {
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(written)) File.Delete(path);
            throw;
        }
    }

    // Install the layout with a rollback copy before committing the atomic ProjectStore write.
    // A layout failure never reaches ProjectStore. If ProjectStore fails, restore the previous sidecar.
    internal static async Task<string?> SaveWithProjectAsync(string projectPath, EditorLayout layout, Func<Task> saveProject)
    {
        var path = Path.GetFullPath(SidecarPath(projectPath));
        if (Directory.Exists(path)) throw new IOException($"无法保存布局，目标是目录：{path}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string? backup = null;

        try
        {
            await WriteLayoutAsync(temporary, layout).ConfigureAwait(false);
            if (File.Exists(path))
            {
                backup = temporary + ".bak";
                File.Replace(temporary, path, backup);
            }
            else File.Move(temporary, path);
        }
        catch (Exception error)
        {
            var cleanupError = DeleteTemporary(temporary);
            var backupNote = File.Exists(backup) ? $" 原布局备份：{backup}。" : "";
            throw new IOException($"无法写入布局：{path}。工程 JSON 未提交。{backupNote} {error.Message}{cleanupError}", error);
        }

        try
        {
            await saveProject().ConfigureAwait(false);
        }
        catch (Exception saveError)
        {
            try
            {
                if (backup is null) File.Delete(path);
                else File.Replace(backup, path, null);
            }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
            {
                var note = backup is null ? "原来没有布局文件，本次布局可能仍在目标位置。" : $"原布局备份保留在：{backup}。";
                throw new IOException($"未确认工程保存：{projectPath}。布局回滚失败：{path}。{note} {restoreError.Message}",
                    new AggregateException(saveError, restoreError));
            }
            throw;
        }

        var cleanupWarning = backup is null ? null : DeleteTemporary(backup);
        return cleanupWarning is null ? null : "工程和编辑器布局已保存。" + cleanupWarning;
    }

    private static string? DeleteTemporary(string path)
    {
        try { File.Delete(path); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return $" 无法删除临时文件 {path}：{ex.Message}"; }
    }

    private static async Task WriteLayoutAsync(string path, EditorLayout layout)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await JsonSerializer.SerializeAsync(stream, layout, JsonDefaults.Options).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
        stream.Flush(true);
    }
}

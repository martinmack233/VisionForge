using System.Text.Json;

namespace VisionPlatform.Algorithms.CameraCalibration;

public enum CalibrationJsonKind { Unknown, Intrinsics, RobotPoses, Extrinsics, SavedTask }

public sealed record CalibrationDataset(string[] Images, string[] Intrinsics, string[] RobotPoses, string[] OtherJson, string[] Tasks)
{
    public static CalibrationDataset Scan(string directory, CancellationToken cancellationToken = default)
    {
        var images = new List<string>();
        var intrinsics = new List<string>();
        var robotPoses = new List<string>();
        var other = new List<string>();
        var tasks = new List<string>();
        // Only inspect the selected directory. Camera export folders may contain unrelated subdirectories.
        foreach (var path in Directory.EnumerateFiles(directory).Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".bmp": case ".png": case ".jpg": case ".jpeg": case ".tif": case ".tiff":
                    if (images.Count == 120) throw new InvalidDataException("一个标定批次最多包含 120 张图片。");
                    images.Add(path);
                    break;
                case ".json":
                    CalibrationJsonKind kind;
                    try { kind = InspectJson(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    { kind = CalibrationJsonKind.Unknown; }
                    (kind switch
                    {
                        CalibrationJsonKind.Intrinsics => intrinsics,
                        CalibrationJsonKind.RobotPoses => robotPoses,
                        CalibrationJsonKind.SavedTask => tasks,
                        _ => other
                    }).Add(path);
                    break;
            }
        }
        return new(images.ToArray(), intrinsics.ToArray(), robotPoses.ToArray(), other.ToArray(), tasks.ToArray());
    }

    public static CalibrationJsonKind InspectJson(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length is < 1 or > CameraCalibrationStore.MaximumResourceBytes) return CalibrationJsonKind.Unknown;
        using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 16 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return CalibrationJsonKind.Unknown;
        if (root.TryGetProperty("Mode", out _) && root.TryGetProperty("Samples", out _) &&
            root.TryGetProperty("Board", out _) && root.TryGetProperty("Version", out _)) return CalibrationJsonKind.SavedTask;
        if (root.TryGetProperty("Model", out var model) && model.ValueKind == JsonValueKind.String &&
            model.GetString() == CameraCalibrationResource.PinholeModel) return CalibrationJsonKind.Intrinsics;
        if (root.TryGetProperty("samples", out var poses) && poses.ValueKind == JsonValueKind.Array &&
            (root.TryGetProperty("matrix_direction", out _) || poses.EnumerateArray().Any(row =>
                row.ValueKind == JsonValueKind.Object && row.TryGetProperty("image", out _) && row.TryGetProperty("matrix", out _))))
            return CalibrationJsonKind.RobotPoses;
        return root.TryGetProperty("base_T_camera", out _) || root.TryGetProperty("end_T_camera", out _)
            ? CalibrationJsonKind.Extrinsics : CalibrationJsonKind.Unknown;
    }
}

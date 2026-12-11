using System.Security.Cryptography;
using System.Text.Json;

namespace VisionPlatform.Algorithms.ColorCalibration;

public sealed class ColorReference24
{
    public const int PatchCount = 24;
    public string Source { get; }
    public string Redistribution { get; }
    public IReadOnlyList<ColorLab> Lab { get; }
    public IReadOnlyList<ColorRgb?> Srgb { get; }

    public ColorReference24(string source, string redistribution, IEnumerable<ColorLab> lab,
        IEnumerable<ColorRgb?>? srgb = null)
    {
        Source = ColorCalibrationResource.ValidateText(source, nameof(source));
        Redistribution = ColorCalibrationResource.ValidateText(redistribution, nameof(redistribution));
        var samples = lab.ToArray();
        var rgbSamples = srgb?.ToArray() ?? new ColorRgb?[PatchCount];
        if (samples.Length != PatchCount || samples.Any(patch => !patch.IsValid) ||
            rgbSamples.Length != PatchCount || rgbSamples.Any(patch => patch is { IsSrgb: false }))
            throw new ArgumentException("参考表必须恰好有 24 个有效 Lab D65 或 sRGB 样本。");
        Srgb = Array.AsReadOnly(rgbSamples);
        Lab = Array.AsReadOnly(samples);
    }

    public static ColorReference24 FromSrgb(string source, string redistribution, IEnumerable<ColorRgb> colors)
    {
        var patches = colors.ToArray();
        return new ColorReference24(source, redistribution, patches.Select(ColorCcmMath.SrgbToLab),
            patches.Select(color => (ColorRgb?)color));
    }
}

/// <summary>Version 1 canonical matrix multiplies linear sRGB column vectors on the left.</summary>
public sealed class ColorCalibrationResource
{
    public const string Format = "visionforge.ccm";
    public const int SchemaVersion = 1;
    private readonly double[,] _matrix;
    public double this[int row, int column] => _matrix[row, column];
    public string ReferenceSource { get; }
    public string ReferenceRedistribution { get; }
    public bool? PreserveWhiteBalance { get; }
    public string? FileSha256 { get; }

    public ColorCalibrationResource(double[,] matrix, string referenceSource, string referenceRedistribution,
        bool? preserveWhiteBalance = null, string? fileSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        ReferenceSource = ValidateText(referenceSource, nameof(referenceSource));
        ReferenceRedistribution = ValidateText(referenceRedistribution, nameof(referenceRedistribution));
        PreserveWhiteBalance = preserveWhiteBalance;
        FileSha256 = fileSha256;
        if (matrix.GetLength(0) != 3 || matrix.GetLength(1) != 3 ||
            matrix.Cast<double>().Any(value => !double.IsFinite(value) || Math.Abs(value) > 64))
            throw new ArgumentException("CCM 必须是有限的 3×3 矩阵，系数绝对值不能超过 64。");
        var scale = matrix.Cast<double>().Max(Math.Abs);
        if (scale == 0 || Math.Abs(ColorCcmMath.Determinant(matrix)) <= Math.Pow(scale, 3) * 1e-10)
            throw new ArgumentException("CCM 矩阵退化。");
        if (preserveWhiteBalance == true && Enumerable.Range(0, 3)
            .Any(row => Math.Abs(matrix[row, 0] + matrix[row, 1] + matrix[row, 2] - 1) > 1e-6))
            throw new ArgumentException("已声明保留白平衡的 CCM 每行和必须为 1。");
        _matrix = (double[,])matrix.Clone();
    }

    internal double[,] CopyMatrix() => (double[,])_matrix.Clone();

    internal static string ValidateText(string? text, string field) =>
        string.IsNullOrWhiteSpace(text) || text.Length > 1000
            ? throw new ArgumentException("必须提供来源和再分发状态，长度不超过 1000 字符。", field)
            : text.Trim();
}

public static class ColorCalibrationFiles
{
    private const int MaximumDocumentBytes = 1024 * 1024;
    private const string CcmColumn = "ccm_3x3_linear_column_vector";
    private const string CcmRow = "ccm_3x3_imatest_display_row_vector";
    private const string XyzRow = "rgb_to_xyz_row_vector";
    private const string MatrixConvention = "linear-srgb-column-to-linear-srgb";

    public static async Task<ColorReference24> LoadReferenceAsync(string path, CancellationToken ct = default)
    {
        using var document = JsonDocument.Parse(await ReadBoundedAsync(path, ct).ConfigureAwait(false));
        var root = document.RootElement;
        if (root.GetProperty("schema_version").GetInt32() != 1)
            throw new InvalidDataException("不支持此 24 色参考表版本。");
        var source = root.GetProperty("source").GetString() ?? "";
        var redistribution = root.GetProperty("redistribution").GetString() ?? "";
        var patches = root.GetProperty("patches").EnumerateArray().Select(ReadTriplet).ToArray();
        return root.GetProperty("encoding").GetString() switch
        {
            "LabD65" => new(source, redistribution, patches.Select(patch => new ColorLab(patch[0], patch[1], patch[2]))),
            "sRGB8" => ColorReference24.FromSrgb(source, redistribution,
                patches.Select(patch => new ColorRgb(patch[0], patch[1], patch[2]))),
            _ => throw new InvalidDataException("参考表编码必须为 LabD65 或 sRGB8。")
        };
    }

    public static async Task<ColorCalibrationResource> LoadAsync(string path, CancellationToken ct = default, string? expectedSha256 = null)
    {
        var bytes = await ReadBoundedAsync(path, ct).ConfigureAwait(false);
        var input = bytes.AsMemory();
        if (input.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) input = input[3..];
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.IsNullOrWhiteSpace(expectedSha256) && !hash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("颜色校准文件 SHA-256 与工程不符。");
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        if (root.TryGetProperty("format", out var format))
        {
            if (format.GetString() != ColorCalibrationResource.Format ||
                root.GetProperty("schema_version").GetInt32() != ColorCalibrationResource.SchemaVersion ||
                root.GetProperty("matrix_convention").GetString() != MatrixConvention)
                throw new InvalidDataException("不支持此颜色校准资源版本或矩阵方向。");
            return new(ReadMatrix(root.GetProperty("matrix")),
                root.GetProperty("reference_source").GetString() ?? "",
                root.GetProperty("reference_redistribution").GetString() ?? "", ReadWhiteBalance(root), hash);
        }

        var column = root.TryGetProperty(CcmColumn, out var columnValue) ? ReadMatrix(columnValue) : null;
        var row = root.TryGetProperty(CcmRow, out var rowValue) ? ColorCcmMath.Transpose(ReadMatrix(rowValue)) : null;
        var xyz = root.TryGetProperty(XyzRow, out var xyzValue) ? ReadMatrix(xyzValue) : null;
        var canonical = column ?? row ?? (xyz is not null ? ColorCcmMath.RgbXyzRowToRgbColumn(xyz) : null)
            ?? throw new InvalidDataException("没有受支持的 ccm_cpp 矩阵字段，不能推断行列或色彩域。");
        if (row is not null && !Close(canonical, row, 4e-8) ||
            xyz is not null && (column is not null || row is not null) && !Close(ColorCcmMath.RgbColumnToXyzRow(canonical), xyz, 1e-6))
            throw new InvalidDataException("ccm_cpp 文件包含互相矛盾的 RGB/XYZ 或行列矩阵。");
        var source = root.TryGetProperty("reference", out var legacyReference)
            ? legacyReference.GetString() ?? "ccm_cpp legacy result" : "ccm_cpp legacy result";
        return new(canonical, source, "Legacy metadata; redistribution unverified", ReadWhiteBalance(root), hash);
    }

    public static async Task SaveAsync(ColorCalibrationResource resource, string path, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".color-calibration-{Guid.NewGuid():N}.tmp");
        var payload = new
        {
            format = ColorCalibrationResource.Format,
            schema_version = ColorCalibrationResource.SchemaVersion,
            matrix_convention = MatrixConvention,
            matrix = Enumerable.Range(0, 3).Select(r => Enumerable.Range(0, 3).Select(c => resource[r, c]).ToArray()).ToArray(),
            reference_source = resource.ReferenceSource,
            reference_redistribution = resource.ReferenceRedistribution,
            preserve_white_balance = resource.PreserveWhiteBalance
        };
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, FileOptions.Asynchronous);
        if (stream.Length is < 2 or > MaximumDocumentBytes) throw new InvalidDataException("颜色校准 JSON 为空或超过 1 MiB。");
        var data = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return data;
    }

    private static bool? ReadWhiteBalance(JsonElement root) =>
        root.TryGetProperty("preserve_white_balance", out var value) && value.ValueKind != JsonValueKind.Null ? value.GetBoolean() : null;

    private static double[] ReadTriplet(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw new InvalidDataException("每个颜色或矩阵行必须包含三个值。");
        var result = value.EnumerateArray().Select(item => item.GetDouble()).ToArray();
        if (result.Any(number => !double.IsFinite(number))) throw new InvalidDataException("颜色或矩阵分量不是有限数。");
        return result;
    }

    private static double[,] ReadMatrix(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw new InvalidDataException("CCM 文件要求 3×3 矩阵。");
        var rows = value.EnumerateArray().Select(ReadTriplet).ToArray();
        return new[,] { { rows[0][0], rows[0][1], rows[0][2] }, { rows[1][0], rows[1][1], rows[1][2] }, { rows[2][0], rows[2][1], rows[2][2] } };
    }

    private static bool Close(double[,] a, double[,] b, double tolerance) => a.Cast<double>()
        .Zip(b.Cast<double>(), (x, y) => Math.Abs(x - y)).All(difference => difference <= tolerance);
}

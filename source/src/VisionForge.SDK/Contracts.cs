using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionForge.SDK;

public enum StationState { Offline, Loading, WarmingUp, Ready, Running, Faulted, Timeout }
public enum FrameFormat { Mono8, BayerRG8, BayerGB8, RGB8, BGR8 }
public sealed record StationOutput(string NodeId, string Port, string Name, string Type, string? Unit = null)
{
    // Missing in 0.7.5. Omit the legacy default when writing so older clients can still load it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AffectsDecision { get; init; }
    [JsonIgnore]
    public bool Required => AffectsDecision != false;
}
public sealed record StationValue(string Type, bool Valid, JsonElement? Value, string? Unit = null,
    string? CoordinateSpace = null, string? Reason = null)
{
    /// <summary>Short operator-facing summary. Use Value for computation and full precision.</summary>
    public string FormatValue()
    {
        if (!Valid || Value is not { } value) return "—";
        string text = Type switch
        {
            "Number" => value.GetDouble().ToString("G8"),
            "Point" => $"({value.GetProperty("X").GetDouble():0.###}, {value.GetProperty("Y").GetDouble():0.###})",
            "Text" => value.GetString() ?? "",
            _ => value.GetRawText()
        };
        if (text.Length > 120) text = text[..120] + "…";
        return Unit == null ? text : $"{text} {Unit}";
    }
}

public sealed record StationOptions
{
    // Leave the VFStation1 wire format unchanged when named results are not requested.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationOutput[]? Outputs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReleaseId { get; init; }
    public string InputId { get; init; } = "input";
    public string? DecisionId { get; init; }
    public string? OverlayId { get; init; }
    public bool IncludeGraphics { get; init; } = true;
    public bool SegmentInspection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GuardFrames { get; init; }
    public int WarmUpCount { get; init; } = 5;
    public int TimeoutMs { get; init; } = 30000;
    public double? TargetMs { get; init; }
}
public sealed record CameraFrame(ReadOnlyMemory<byte> Pixels, int Width, int Height, int Stride, FrameFormat Format = FrameFormat.Mono8);
public sealed record GraphicPoint(double X, double Y);
public sealed record InspectionGraphic(string Label, string State, GraphicPoint[] Points, bool Closed = true);
public sealed record Segment(int Index, string Side, string Zone, bool Alarm,
    double X, double Y, double W, double H, double Angle);
public sealed record InspectionResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, StationValue>? Outputs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReleaseId { get; init; }
    public string Status => !Success ? "ERROR" : IsOk switch { true => "OK", false => "NG", null => "UNKNOWN" };
    public int? Count => DefectCount;
    public double Ms => EngineMs;
    public double? Rms { get; init; }
    public Segment[] Boxes { get; init; } = [];
    public long Sequence { get; init; }
    public Guid FrameId { get; init; }
    public Guid RunId { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Success { get; init; }
    public bool? IsOk { get; init; }
    public int? DefectCount { get; init; }
    public string? Reason { get; init; }
    public string? Error { get; init; }
    public double EngineMs { get; init; }
    public double TotalMs { get; init; }
    public double TransferMs { get; init; }
    public Dictionary<string, double> NodeMs { get; init; } = [];
    public InspectionGraphic[] Graphics { get; init; } = [];
    public bool GraphicsTruncated { get; init; }
}
public sealed record WarmUpReport(double[] TimesMs, bool Stable, string? Detail);
public sealed record StationRequest(string Action, StationOptions? Options = null, long Sequence = 0,
    string? Mapping = null, int Width = 0, int Height = 0, int Stride = 0, FrameFormat Format = FrameFormat.Mono8);
public sealed record StationReply(StationState State, string? Error = null, InspectionResult? Result = null,
    WarmUpReport? WarmUp = null, int Completed = 0, string Protocol = "VFStation1");
public static class StationProtocol
{
    /// <summary>Match the warm-up image, permitting stride padding. Test cycles have their own sequence.</summary>
    public static void CheckFrameOrder((int Width, int Height, FrameFormat Format) expected,
        (int Width, int Height, FrameFormat Format) incoming, long? previous, long? sequence)
    {
        if (expected != incoming)
            throw new ArgumentException($"图像尺寸或格式已变化，需重新预热 / Frame changed {expected} → {incoming}. Warm up again.");
        if (sequence <= previous)
            throw new ArgumentException($"重复或乱序帧 / Out-of-order frame {sequence}, previous {previous}.");
    }

    public static JsonSerializerOptions Json { get; } = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public static void Validate(StationOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.InputId) || o.WarmUpCount is < 3 or > 20 ||
            o.TimeoutMs is < 100 or > 600000 || o.TargetMs is { } ms && (!double.IsFinite(ms) || ms <= 0))
            throw new ArgumentException("Invalid input, warm-up count, timeout or target time.");
        if (o.ReleaseId != null && (o.Outputs == null || !Guid.TryParseExact(o.ReleaseId, "N", out _)))
            throw new ArgumentException("Invalid release ID.");
        if (o.Outputs is null) return;
        if (o.Outputs.Length is < 1 or > 64)
            throw new ArgumentException("请选择 1 至 64 个输出 / Select 1 to 64 outputs.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new HashSet<(string,string)>();
        foreach (var field in o.Outputs)
        {
            if (field is null || string.IsNullOrWhiteSpace(field.NodeId) || string.IsNullOrWhiteSpace(field.Port)
                || field.Type is not ("Text" or "Boolean" or "Integer" or "Number" or "Point" or "Rectangle" or "RotatedRectangle")
                || field.Name is not { Length: >= 1 and <= 64 }
                || !(char.IsLetter(field.Name[0]) || field.Name[0] == '_')
                || field.Name.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
                throw new ArgumentException("字段名限 1–64 个字母、汉字、数字或下划线，首字符不能是数字 / Invalid output name.");
            if (!names.Add(field.Name) || !sources.Add((field.NodeId,field.Port)))
                throw new ArgumentException($"字段名或端口重复 / Duplicate field or port: {field.Name}");
            if (field.Unit is { } unit && (field.Type is "Text" or "Boolean" || unit.Length > 24 ||
                unit.Any(char.IsControl) || string.IsNullOrWhiteSpace(unit)))
                throw new ArgumentException($"单位无效 / Invalid unit: {field.Name}");
        }
    }
    public static int FrameBytes(int width, int height, int stride, FrameFormat format)
    {
        if (!Enum.IsDefined(format) || width is < 1 or > 65536 || height is < 1 or > 65536 ||
            (long)width * height > (format == FrameFormat.Mono8 ? 1L << 30 : 100_000_000L) ||
            stride < width * (format is FrameFormat.RGB8 or FrameFormat.BGR8 ? 3 : 1) ||
            stride > 1048576 || (long)stride * height > 1L << 30)
            throw new ArgumentException("Invalid frame dimensions, stride or pixel format.");
        return stride * height;
    }
}

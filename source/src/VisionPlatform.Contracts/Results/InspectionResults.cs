using VisionPlatform.Contracts.Geometry;

namespace VisionPlatform.Contracts.Results;

/// <summary>A contiguous foreground run in the detector's input raster (local integer indices).</summary>
public readonly record struct BlobPixelRun(int X, int Y, int Length);

public sealed record BlobResult(int Label, int Area, double CenterX, double CenterY, RectRoi Bounds)
{
    // Additive measurement metadata: the original positional constructor and port type are preserved.
    public double? Perimeter { get; init; }
    public double? Circularity => Perimeter is > 0 ? 4 * Math.PI * Area / (Perimeter.Value * Perimeter.Value) : null;
    public IReadOnlyList<BlobPixelRun>? PixelRuns { get; init; }
}
public sealed record BlobResults(IReadOnlyList<BlobResult> Items, string CoordinateSpaceId = "image")
{
    public int Count => Items.Count;
    /// <summary>Pixel centers included in the detector's mask before threshold and area filtering.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? SamplePixelCount { get; init; }
    public int RasterWidth { get; init; }
    public int RasterHeight { get; init; }
    public double RasterOriginX { get; init; }
    public double RasterOriginY { get; init; }
}
public sealed record InspectionDecision(bool IsOk, string Reason)
{
    // Keep the original constructor and wire representation for existing two-state decisions.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsIndeterminate { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Verdict => IsIndeterminate ? "UNKNOWN" : IsOk ? "OK" : "NG";
}

using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;

namespace VisionPlatform.Algorithms.ColorCalibration;

public enum ChartPlacementKind { ManualCorners, ProjectionCandidate, EstimatedGrid }
public sealed record ChartPlacement(IReadOnlyList<Point2D> Centers, int SampleSize, ChartPlacementKind Kind);
public sealed record ColorPatchSample(int Number, ColorRgb? Measured, double? SaturatedFraction, string? InvalidReason)
{
    public bool IsValid => InvalidReason is null && Measured is not null;
}
public sealed record ColorPatchReport(int Number, ColorPatchSample Sample, ColorRgb? ReferenceRgb, ColorLab ReferenceLab,
    ColorRgb? Corrected, double? DeltaE94Before, double? DeltaE94After);
public sealed record ColorCalibrationFit(ColorCalibrationResource Calibration, IReadOnlyList<ColorPatchReport> Patches)
{
    public double MeanDeltaE94Before => Patches.Where(p => p.Sample.IsValid).Average(p => p.DeltaE94Before!.Value);
    public double MeanDeltaE94After => Patches.Where(p => p.Sample.IsValid).Average(p => p.DeltaE94After!.Value);
}

public static class ColorChartSampling
{
    public const int MinimumSampleSize = 4;
    public const int MaximumSampleSize = 512;

    // Matches ccm_cpp's row-major patch centers and bilinear four-corner placement.
    public static ChartPlacement FromCorners(IReadOnlyList<Point2D> corners, int width, int height, int sampleSize)
    {
        CheckSampleSize(sampleSize);
        if (corners.Count != 4 || corners.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                                                  p.X < 0 || p.Y < 0 || p.X >= width || p.Y >= height))
            throw new ArgumentException("请在原图内依次选取左上、右上、右下、左下四角。");
        for (var k = 0; k < 4; k++)
        {
            var a = corners[k]; var b = corners[(k + 1) % 4]; var c = corners[(k + 2) % 4];
            if ((b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X) <= 1e-6)
                throw new ArgumentException("色卡四角必须按顺时针形成凸四边形。");
        }
        var centers = new Point2D[24];
        for (var row = 0; row < 4; row++)
        {
            var t = (row + .5) / 4;
            for (var col = 0; col < 6; col++)
            {
                var s = (col + .5) / 6;
                centers[row * 6 + col] = Lerp(Lerp(corners[0], corners[1], s), Lerp(corners[3], corners[2], s), t);
            }
        }
        return new(Array.AsReadOnly(centers), sampleSize, ChartPlacementKind.ManualCorners);
    }

    public static ChartPlacement DetectCandidate(ImageFrame image, CancellationToken ct = default)
    {
        var channels = ColorCorrectionProcessor.ChannelOffsets(image.PixelFormat);
        using var lease = image.Lease();
        var columns = new double[image.Width];
        var rows = new double[image.Height];
        for (var y = 0; y < image.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var source = lease.GetRowSpan(y);
            for (var x = 0; x < image.Width; x++)
            {
                var offset = 3 * x;
                var luminance = .2126 * source[offset + channels.Red] + .7152 * source[offset + 1] + .0722 * source[offset + channels.Blue];
                rows[y] += luminance / image.Width;
                columns[x] += luminance / image.Height;
            }
        }
        var xGroups = Groups(columns, 6);
        var yGroups = Groups(rows, 4);
        var centers = new Point2D[24];
        if (xGroups.Count == 6 && yGroups.Count == 4)
        {
            for (var y = 0; y < 4; y++)
                for (var x = 0; x < 6; x++)
                    centers[y * 6 + x] = new((xGroups[x].Start + xGroups[x].End) / 2d, (yGroups[y].Start + yGroups[y].End) / 2d);
            var size = Math.Min(xGroups.Min(group => group.End - group.Start + 1), yGroups.Min(group => group.End - group.Start + 1)) * .55;
            return new(Array.AsReadOnly(centers), ClampSize(size), ChartPlacementKind.ProjectionCandidate);
        }
        for (var y = 0; y < 4; y++)
            for (var x = 0; x < 6; x++)
                centers[y * 6 + x] = new(image.Width * (.095 + .8 * x / 5), image.Height * (.16 + .725 * y / 3));
        return new(Array.AsReadOnly(centers), ClampSize(.75 * Math.Min(image.Width / 12d, image.Height / 8d)),
            ChartPlacementKind.EstimatedGrid);
    }

    public static IReadOnlyList<ColorPatchSample> Sample(ImageFrame image, ChartPlacement placement, bool confirmEstimated,
        double maximumSaturatedFraction = .02, CancellationToken ct = default)
    {
        if (placement.Kind == ChartPlacementKind.EstimatedGrid && !confirmEstimated)
            throw new InvalidOperationException("固定网格仅为估算，请确认取样位置或使用四角定位。");
        CheckSampleSize(placement.SampleSize);
        if (placement.Centers.Count != 24 || !double.IsFinite(maximumSaturatedFraction) || maximumSaturatedFraction is < 0 or > 1)
            throw new ArgumentException("需要 24 个固定编号样本及有效饱和比例。");
        var channels = ColorCorrectionProcessor.ChannelOffsets(image.PixelFormat);
        using var lease = image.Lease();
        var results = new ColorPatchSample[24];
        for (var i = 0; i < results.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var center = placement.Centers[i];
            var left = Math.Round(center.X) - placement.SampleSize / 2;
            var top = Math.Round(center.Y) - placement.SampleSize / 2;
            if (!double.IsFinite(left) || !double.IsFinite(top) || left < 0 || top < 0 ||
                left + placement.SampleSize > image.Width || top + placement.SampleSize > image.Height)
            {
                results[i] = new(i + 1, null, null, "采样框越界，无有效采样。");
                continue;
            }
            var right = (int)left + placement.SampleSize;
            var bottom = (int)top + placement.SampleSize;
            long sumR = 0, sumG = 0, sumB = 0, saturated = 0;
            for (var y = (int)top; y < bottom; y++)
            {
                ct.ThrowIfCancellationRequested();
                var row = lease.GetRowSpan(y);
                for (var x = (int)left; x < right; x++)
                {
                    var index = 3 * x;
                    var r = row[index + channels.Red]; var g = row[index + 1]; var b = row[index + channels.Blue];
                    sumR += r; sumG += g; sumB += b;
                    if (r is 0 or 255 || g is 0 or 255 || b is 0 or 255) saturated++;
                }
            }
            var count = (double)placement.SampleSize * placement.SampleSize;
            var saturatedFraction = saturated / count;
            results[i] = new(i + 1, new(sumR / count, sumG / count, sumB / count), saturatedFraction,
                saturatedFraction > maximumSaturatedFraction ? "通道饱和比例超过设定上限。" : null);
        }
        return Array.AsReadOnly(results);
    }

    public static ColorCalibrationFit Fit(IReadOnlyList<ColorPatchSample> samples, ColorReference24 reference,
        bool preserveWhiteBalance, CancellationToken ct = default)
    {
        ValidateSampleOrder(samples);
        var usable = samples.Where(sample => sample.IsValid).ToArray();
        var matrix = ColorCcmMath.SolveCcm(usable.Select(sample => sample.Measured!.Value).ToArray(),
            usable.Select(sample => reference.Lab[sample.Number - 1]).ToArray(), preserveWhiteBalance, ct);
        var resource = new ColorCalibrationResource(matrix, reference.Source, reference.Redistribution, preserveWhiteBalance);
        return new(resource, Evaluate(samples, reference, resource));
    }

    public static IReadOnlyList<ColorPatchReport> Evaluate(IReadOnlyList<ColorPatchSample> samples, ColorReference24 reference,
        ColorCalibrationResource calibration)
    {
        ValidateSampleOrder(samples);
        var matrix = calibration.CopyMatrix();
        var rows = samples.Select(sample =>
        {
            var index = sample.Number - 1;
            var lab = reference.Lab[index];
            if (!sample.IsValid) return new ColorPatchReport(sample.Number, sample, reference.Srgb[index], lab, null, null, null);
            var rgb = sample.Measured!.Value;
            var corrected = ColorCcmMath.ApplyCcm(matrix, rgb);
            return new(sample.Number, sample, reference.Srgb[index], lab, corrected,
                ColorCcmMath.DeltaE94(lab, ColorCcmMath.SrgbToLab(rgb)),
                ColorCcmMath.DeltaE94(lab, ColorCcmMath.SrgbToLab(corrected)));
        }).ToArray();
        return Array.AsReadOnly(rows);
    }

    private static void ValidateSampleOrder(IReadOnlyList<ColorPatchSample> samples)
    {
        if (samples.Count != 24 || samples.Where((sample, index) => sample.Number != index + 1).Any())
            throw new ArgumentException("色块必须以编号 1 到 24 的顺序保存。");
    }

    private static List<(int Start, int End)> Groups(double[] projection, int expected)
    {
        var window = Math.Max(5, projection.Length / 120) | 1;
        var prefix = new double[projection.Length + 1];
        for (var i = 0; i < projection.Length; i++) prefix[i + 1] = prefix[i] + projection[i];
        var smooth = new double[projection.Length];
        for (var i = 0; i < smooth.Length; i++)
        {
            var low = Math.Max(0, i - window / 2);
            var high = Math.Min(smooth.Length, i + window / 2 + 1);
            smooth[i] = (prefix[high] - prefix[low]) / (high - low);
        }
        var ordered = smooth.Order().ToArray();
        double Percentile(double value)
        {
            var index = (ordered.Length - 1) * value;
            var low = (int)Math.Floor(index);
            var fraction = index - low;
            return ordered[low] * (1 - fraction) + ordered[(int)Math.Ceiling(index)] * fraction;
        }
        List<(int Start, int End)> best = [];
        var minimum = Math.Max(4, projection.Length / (expected * 20));
        foreach (var cutoff in new[] { (Percentile(.30) + Percentile(.85)) / 2, Percentile(.55), Percentile(.50), Percentile(.45) })
        {
            var start = -1;
            var groups = new List<(int Start, int End)>();
            for (var i = 0; i <= smooth.Length; i++)
            {
                if (i < smooth.Length && smooth[i] > cutoff)
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0)
                {
                    if (i - start >= minimum) groups.Add((start, i - 1));
                    start = -1;
                }
            }
            if (groups.Count == expected) return groups;
            if (best.Count == 0 || Math.Abs(groups.Count - expected) < Math.Abs(best.Count - expected)) best = groups;
        }
        return best.OrderByDescending(group => group.End - group.Start).Take(expected).OrderBy(group => group.Start).ToList();
    }

    private static Point2D Lerp(Point2D a, Point2D b, double t) => new(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));
    private static int ClampSize(double value) => Math.Clamp((int)Math.Round(value), MinimumSampleSize, MaximumSampleSize);
    private static void CheckSampleSize(int size)
    {
        if (size is < MinimumSampleSize or > MaximumSampleSize) throw new ArgumentOutOfRangeException(nameof(size), "采样框边长必须是 4 到 512 像素。");
    }
}

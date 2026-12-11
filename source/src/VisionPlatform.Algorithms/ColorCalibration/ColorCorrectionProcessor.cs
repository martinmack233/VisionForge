using System.Runtime.CompilerServices;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;

namespace VisionPlatform.Algorithms.ColorCalibration;

public static class ColorCorrectionProcessor
{
    public const int MaximumPixels = 100_000_000;
    private static readonly double[] Decode = Enumerable.Range(0, 256).Select(i => ColorCcmMath.SrgbChannelToLinear(i)).ToArray();
    private static readonly byte[] Encode = Enumerable.Range(0, 65536)
        .Select(i => (byte)Math.Round(ColorCcmMath.LinearChannelToSrgb(i / 65535d))).ToArray();
    private static readonly double[] Thresholds = Enumerable.Range(0, 255)
        .Select(i => ColorCcmMath.SrgbChannelToLinear(i + .5)).ToArray();

    public static ImageFrame Apply(ImageFrame image, ColorCalibrationResource calibration, RotatedRectRoi? roi = null,
        int maximumPixels = MaximumPixels, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        if (maximumPixels is < 1 or > MaximumPixels || (long)image.Width * image.Height > maximumPixels)
            throw new ArgumentException("图像超过颜色校正像素预算。");
        var (red, blue) = ChannelOffsets(image.PixelFormat);
        var space = image.CoordinateSpace;
        (double Cosine, double Sine)? roiRotation = null;
        if (roi is not null)
        {
            roi.Validate();
            if (roi.CoordinateSpaceId != space.Id ||
                roi.Corners().Any(p => p.X < space.OriginX - 1e-8 || p.Y < space.OriginY - 1e-8 ||
                                       p.X > space.OriginX + image.Width + 1e-8 || p.Y > space.OriginY + image.Height + 1e-8))
                throw new ArgumentException("色彩校正 ROI 必须完整落在同一坐标空间的图像内。");
            var radians = roi.AngleDegrees * Math.PI / 180;
            roiRotation = (Math.Cos(radians), Math.Sin(radians));
        }
        ct.ThrowIfCancellationRequested();
        using var source = image.Lease();
        using var output = new ImageFrameBuilder(image.Width, image.Height, image.PixelFormat, coordinateSpace: space);
        // Hoist matrix getters out of the per-pixel processing loop.
        var rr = calibration[0, 0]; var rg = calibration[0, 1]; var rb = calibration[0, 2];
        var gr = calibration[1, 0]; var gg = calibration[1, 1]; var gb = calibration[1, 2];
        var br = calibration[2, 0]; var bg = calibration[2, 1]; var bb = calibration[2, 2];
        for (var y = 0; y < image.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var inputRow = source.GetRowSpan(y);
            var outputRow = output.GetRowSpan(y);
            if (roi is not null) inputRow.CopyTo(outputRow);
            for (var x = 0; x < image.Width; x++)
            {
                if (roi is not null && roiRotation is { } rotation)
                {
                    var dx = x + space.OriginX + .5 - roi.CenterX;
                    var dy = y + space.OriginY + .5 - roi.CenterY;
                    if (Math.Abs(dx * rotation.Cosine + dy * rotation.Sine) >= roi.Width / 2 ||
                        Math.Abs(-dx * rotation.Sine + dy * rotation.Cosine) >= roi.Height / 2) continue;
                }
                var index = 3 * x;
                var r = Decode[inputRow[index + red]];
                var g = Decode[inputRow[index + 1]];
                var b = Decode[inputRow[index + blue]];
                outputRow[index + red] = EncodeChannel(rr * r + rg * g + rb * b);
                outputRow[index + 1] = EncodeChannel(gr * r + gg * g + gb * b);
                outputRow[index + blue] = EncodeChannel(br * r + bg * g + bb * b);
            }
        }
        ct.ThrowIfCancellationRequested();
        return output.Build(image.FrameId, image.Timestamp);
    }

    internal static (int Red, int Blue) ChannelOffsets(PixelFormat format) => format switch
    {
        PixelFormat.RGB8 => (0, 2),
        PixelFormat.BGR8 => (2, 0),
        _ => throw new NotSupportedException("颜色校准和校正只接受 RGB8 或 BGR8。")
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte EncodeChannel(double linear)
    {
        if (linear <= 0) return 0;
        if (linear >= 1) return 255;
        var value = Encode[(int)(linear * 65535 + .5)];
        // The look-up approximation may cross one 8-bit rounding threshold.
        // Check against the analytically decoded half-code to preserve the original conversion.
        if (value > 0 && (linear < Thresholds[value - 1] || (linear == Thresholds[value - 1] && (value & 1) != 0)))
            return (byte)(value - 1);
        if (value < 255 && (linear > Thresholds[value] || (linear == Thresholds[value] && (value & 1) != 0)))
            return (byte)(value + 1);
        return value;
    }
}

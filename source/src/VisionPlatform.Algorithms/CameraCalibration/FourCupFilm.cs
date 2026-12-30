using OpenCvSharp;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Imaging;

namespace VisionPlatform.Algorithms.CameraCalibration;

/// <summary>1221 fixture. The tool extension follows flange -X. The main cups are centred on the axis.</summary>
public static class FourCupFilm
{
    public static ScaraProductPose? Locate(ImageFrame image, RotatedRectRoi roi, CameraCalibrationResource camera,
        EyeToHandCalibration extrinsics, double planeZmm, double offsetDegrees, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        roi.Validate();
        if (image.Width != 3072 || image.Height != 2048 || image.Width != camera.Width || image.Height != camera.Height ||
            image.CoordinateSpace != new ImageCoordinateSpace() || roi.CoordinateSpaceId != image.CoordinateSpace.Id)
            throw new ArgumentException("四吸盘定向需要 3072×2048 原图和同坐标系的膜主体矩形。");
        if (!double.IsFinite(planeZmm) || !double.IsFinite(offsetDegrees) || extrinsics.Mount != CameraMount.EyeToHand)
            throw new ArgumentException("请核实固定相机外参、工作面高度和夹具角度修正。");
        extrinsics.RequireMatchingIntrinsics(camera);

        var cableSide = CableSide(image, roi, ct);
        if (cableSide == null) return null;
        var angle = (roi.AngleDegrees + (roi.Width < roi.Height ? 90 : 0)) * (Math.PI / 180);
        var (sin, cos) = Math.SinCos(angle);
        Point2D Along(double u) => new(roi.CenterX + u * cos, roi.CenterY + u * sin);
        // Project a symmetric baseline, preserving the direction from the body towards the cable.
        var step = cableSide.Value * 32;
        var p = extrinsics.IntersectBasePlaneMetres(Along(-step), planeZmm / 1000);
        var q = extrinsics.IntersectBasePlaneMetres(Along(step), planeZmm / 1000);
        var dx = q.X - p.X;
        var dy = q.Y - p.Y;
        if (!double.IsFinite(dx) || !double.IsFinite(dy) || dx * dx + dy * dy < 1e-14) return null;
        var center = extrinsics.IntersectBasePlaneMetres(Along(0), planeZmm / 1000);
        return new(new(center.X * 1000, center.Y * 1000, planeZmm), ToolAngle(dx, dy, offsetDegrees));
    }

    public static double ToolAngle(double dx, double dy, double offsetDegrees)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy) || !double.IsFinite(offsetDegrees) || dx == 0 && dy == 0)
            throw new ArgumentException("排线方向和 R 修正必须有效，方向向量不能为零。");
        var r = (Math.Atan2(dy, dx) * 180 / Math.PI + 180 + offsetDegrees) % 360;
        if (r > 80) r -= 360;
        if (r < -280) r += 360;
        return r;

    }

    public static int? CableSide(ImageFrame image, RotatedRectRoi roi, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        roi.Validate();
        if (roi.SourceFrameId is { } measured && measured != image.FrameId)
            throw new ArgumentException("排线判向需要当前图像同一帧的矩形。");
        if (image.CoordinateSpace.Id != roi.CoordinateSpaceId || image.CoordinateSpace.OriginX != 0 ||
            image.CoordinateSpace.OriginY != 0) throw new ArgumentException("判向图像和矩形须同坐标系、原点为零。");
        // AngleDegrees follows the width axis. Accept equivalent rectangles differing by a quarter turn.
        var length = Math.Max(roi.Width, roi.Height);
        var width = Math.Min(roi.Width, roi.Height);
        if (length is < 1480 or > 1970 || width is < 690 or > 940 || length / width is < 1.85 or > 2.45 ||
            roi.CenterX < 0 || roi.CenterX >= image.Width || roi.CenterY < 0 || roi.CenterY >= image.Height) return null;
        var angle = (roi.AngleDegrees + (roi.Width < roi.Height ? 90 : 0)) * (Math.PI / 180);
        var (sin, cos) = Math.SinCos(angle);
        Point2D Along(double u) => new(roi.CenterX + u * cos, roi.CenterY + u * sin);

        // Sample the grayscale image before opening. Opening the mask to locate the body can erase the cable.
        using var gray = PixelFormatConverter.Convert(image, PixelFormat.Mono8);
        using var lease = new OpenCvImageLease(gray.Image);
        using var binary = new Mat();
        Cv2.Threshold(lease.Mat, binary, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
        var plus = Scan(1);
        var minus = Scan(-1);
        if (plus.Cable == minus.Cable || !(plus.Cable ? minus : plus).Clear) return null;

        return plus.Cable ? 1 : -1;
        (bool Cable, bool Clear) Scan(int side)
        {
            int joint = 0, visible = 0, detected = 0;
            // Seven sections cross the wide connector, the next 35 look for a narrow dark strip.
            for (var j = 0; j < 42; j++)
            {
                ct.ThrowIfCancellationRequested();
                var mid = Along(side * length * (j < 7 ? .561 + .008 * j : .650 + .0055 * (j - 7)));
                int dark = 0, run = 0, best = 0, gap = 0, count = 0;
                for (var k = -105; k <= 105; k++)
                {
                    var v = k * width / 180;
                    var x = (int)Math.Round(mid.X - v * sin);
                    var y = (int)Math.Round(mid.Y + v * cos);
                    if ((uint)x >= image.Width || (uint)y >= image.Height) { run = gap = 0; continue; }
                    count++;
                    if (binary.At<byte>(y, x) != 0)
                    {
                        dark++;
                        best = Math.Max(best, ++run);
                        gap = 0;
                    }
                    else if (++gap > 2) run = 0;
                }
                if (j < 7)
                {
                    if (dark >= 44) joint++;
                    continue;
                }
                if (count >= 183) visible++;
                if (best >= 6 && dark is >= 7 and <= 90) detected++;
            }
            return (visible >= 28 && detected >= 28 && joint >= 4, joint < 3 && detected < 12);
        }
    }
}

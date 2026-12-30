using OpenCvSharp;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Imaging;

namespace VisionPlatform.Algorithms.CameraCalibration;

public sealed record FilmPlaneFit(ScaraProductPose Pose, double LengthMm, double WidthMm,
    double MaxEdgeRmsMm, ImageFrame Preview);

public static class FilmPlaneEdges
{
    private sealed record Line(double M, double B, double Rms);

    // Work in a local metric frame with +X opposite the cable. The rough pose only
    // resolves the 180-degree ambiguity and seeds the four search strips.
    public static FilmPlaneFit? Fit(ImageFrame image, ImageFrame mask, CameraCalibrationResource camera,
        EyeToHandCalibration calibration, double planeZmm, double offset, CancellationToken ct, out string reason)
    {
        calibration.RequireMatchingIntrinsics(camera);
        if (mask.Width != image.Width || mask.Height != image.Height || mask.PixelFormat != PixelFormat.Mono8 ||
            mask.CoordinateSpace != image.CoordinateSpace || image.Width != camera.Width || image.Height != camera.Height ||
            calibration.Mount != CameraMount.EyeToHand)
            throw new ArgumentException("内框掩膜必须与标定原图同尺寸、同坐标系，使用固定相机和 Mono8 掩膜。");
        using var lease = new OpenCvImageLease(mask);
        Cv2.FindContours(lease.Mat, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        reason = "未找到单个完整内框，请检查掩膜和图像边界";
        if (contours.Length != 1 || contours[0].Length is < 3000 or > 10000 ||
            contours[0].Any(p => p.X <= 0 || p.Y <= 0 || p.X >= mask.Width - 1 || p.Y >= mask.Height - 1)) return null;

        var boundary = contours[0].Select(p => new Point2f(p.X, p.Y)).ToArray();
        var roi = ImageProcessing.ShapeProcessors.MinimumRectangle(boundary, new Point2D(0, 0), image.CoordinateSpace.Id);
        if (roi == null) return null;
        var rough = FourCupFilm.Locate(image, roi, camera, calibration, planeZmm, offset, ct);
        if (rough == null)
        {
            reason = "请检查膜尺寸和排线方向，确保排线完整入镜";
            return null;
        }
        reason = "四边拟合未通过，请检查内框分割和标定平面";
        var origin = rough.Position;
        var (s, c) = Math.SinCos((rough.AngleDegrees - offset) * Math.PI / 180);
        var transform = RigidCalibrationPose.Read(calibration.BaseFromCamera);
        var (ox, oy, oz) = transform.Map(0, 0, 0);
        using var pixels = Mat.FromArray(boundary);
        using var rays = new Mat();
        using var k = Mat.FromArray(camera.Matrix());
        using var d = Mat.FromArray(camera.Distortion.ToArray());
        Cv2.UndistortPoints(pixels, rays, k, d);
        var points = new Point2d[contours[0].Length];
        for (int i = 0; i < points.Length; i++)
        {
            if (i % 512 == 0) ct.ThrowIfCancellationRequested();
            var ray = rays.At<Vec2f>(i, 0);
            var (u, v, w) = transform.Map(ray.Item0, ray.Item1, 1);
            var t = (origin.Zmm / 1000 - oz) / (w - oz);
            if (!double.IsFinite(t) || t <= 0 || Math.Abs(w - oz) < 1e-9) return null;
            double x = 1000 * (ox + t * (u - ox)) - origin.Xmm, y = 1000 * (oy + t * (v - oy)) - origin.Ymm;
            points[i] = new(c * x + s * y, c * y - s * x);
        }

        double hx = points.Max(p => Math.Abs(p.X)), hy = points.Max(p => Math.Abs(p.Y));
        if (!(hx > 0 && hy > 0 && hx / hy is > 1.8 and < 2.5)) return null;
        var top = FitSide(points, hx, hy, -1);
        var bottom = FitSide(points, hx, hy, 1);
        var swapped = points.Select(p => new Point2d(p.Y, p.X)).ToArray();
        var left = FitSide(swapped, hy, hx, -1);
        var right = FitSide(swapped, hy, hx, 1);
        if (top == null || bottom == null || left == null || right == null) return null;
        if (Math.Abs(top.M - bottom.M) > .025 || Math.Abs(left.M - right.M) > .025 ||
            Math.Abs(top.M + bottom.M + left.M + right.M) > .06) return null;

        static Point2d Corner(Line horizontal, Line vertical)
        {
            var x = (vertical.B + vertical.M * horizontal.B) / (1 - vertical.M * horizontal.M);
            return new(x, horizontal.B + horizontal.M * x);
        }
        Point2d[] corners = [Corner(top, left), Corner(top, right), Corner(bottom, right), Corner(bottom, left)];
        var center = new Point2d(corners.Average(p => p.X), corners.Average(p => p.Y));
        Point3f World(Point2d p) => new((float)((origin.Xmm + c*p.X - s*p.Y)/1000),
            (float)((origin.Ymm + s*p.X + c*p.Y)/1000), (float)(origin.Zmm/1000));
        var r = rough.AngleDegrees + (Math.Atan(top.M) + Math.Atan(bottom.M)) * 90 / Math.PI;
        if (r > 80) r -= 360;
        if (r < -280) r += 360;
        var pose = new ScaraProductPose(new(origin.Xmm + c*center.X - s*center.Y,
            origin.Ymm + s*center.X + c*center.Y, origin.Zmm), r);
        double Side(int i) => corners[i].DistanceTo(corners[(i + 1) % 4]);

        // Sample each metric edge before projection so the overlay follows lens curvature.
        var model = new List<Point3f>();
        for (int i = 0; i < 4; i++)
        for (int j = 0; j < 64; j++)
            model.Add(World(corners[i] + (corners[(i + 1) % 4] - corners[i]) * (j / 64.0)));
        model.Add(World(center));
        var inv = transform.Inverse();
        var tr = inv.Translation;
        Cv2.ProjectPoints(model.ToArray(), inv.RotationVector(), [tr.Item0, tr.Item1, tr.Item2],
            camera.Matrix(), camera.Distortion.ToArray(), out Point2f[] projected, out _);
        var path = projected.Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
        using var color = PixelFormatConverter.Convert(image, PixelFormat.BGR8);
        using var src = new OpenCvImageLease(color.Image);
        using var builder = new ImageFrameBuilder(image.Width, image.Height, PixelFormat.BGR8, coordinateSpace: image.CoordinateSpace);
        using var dst = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC3, builder.DataPointer, builder.Stride);
        src.Mat.CopyTo(dst);
        Cv2.Polylines(dst, new[] { path[..^1] }, true, new Scalar(60, 245, 100), 3, LineTypes.AntiAlias);
        Cv2.DrawMarker(dst, path[^1], new Scalar(32, 32, 255), MarkerTypes.Cross, 90, 5, LineTypes.AntiAlias);
        reason = "";
        return new(pose, (Side(0)+Side(2))/2, (Side(1)+Side(3))/2,
            new[] { top, bottom, left, right }.Max(l => l.Rms), builder.Build(image.FrameId, image.Timestamp));
    }

    private static Line? FitSide(Point2d[] points, double halfLength, double halfWidth, int sign)
    {
        // Skip rounded corners. Reject isolated notches and require support across the edge.
        var strip = points.Where(p => Math.Abs(p.X) < .78 * halfLength && sign*p.Y > .85 * halfWidth).ToArray();
        if (strip.Length < 200) return null;
        var active = strip;
        for (int pass = 0; pass < 3; pass++)
        {
            if (active.Length < strip.Length * .75 || active.Min(p => p.X) > -.6*halfLength ||
                active.Max(p => p.X) < .6*halfLength) return null;
            var x = active.Average(p => p.X);
            var y = active.Average(p => p.Y);
            var m = active.Sum(p => (p.X-x)*(p.Y-y)) / active.Sum(p => (p.X-x)*(p.X-x));
            var b = y - m*x;
            double Error(Point2d p) => Math.Abs(p.Y - m*p.X - b);
            var rms = Math.Sqrt(active.Average(p => Error(p)*Error(p)) / (1+m*m));
            if (pass == 2) return Math.Abs(m) < .06 && rms <= .25 ? new(m, b, rms) : null;
            var limit = Math.Max(.12, 4 * active.Select(Error).Order().ElementAt(active.Length/2));
            active = strip.Where(p => Error(p) <= limit).ToArray();
        }
        return null;
    }
}

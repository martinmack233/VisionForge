using OpenCvSharp;
using VisionPlatform.Contracts.Geometry;

namespace VisionPlatform.Algorithms.CameraCalibration;

public sealed record ScaraContact(string Id, Point2D Center, Point2D Heading, Point2D BaseXY,
    double RobotAngleDegrees, CalibrationGroup Group);

public sealed record ScaraContactCheck(string Id, CalibrationGroup Group, PlaneProjection Position, double AngleDegrees,
    double ErrorMm, double ErrorDegrees);

public sealed record ScaraProductPose(PlaneProjection Position, double AngleDegrees);

public sealed record ScaraPlaneFit(RigidCalibrationPose BaseFromCamera, double PlaneZmm, double AngleOffsetDegrees,
    double BoardFitRmsPixels, double BoardValidationRmsPixels, IReadOnlyList<ScaraContactCheck> Contacts)
{
    public string IntrinsicsFingerprint { get; init; } = "";
}

/// <summary>Fits fixed-camera SCARA observations and uses product contacts to resolve height and the tool heading zero.</summary>
public static class ScaraPlaneCalibration
{
    // A matching score, not a calibrated probability or a guarantee of positioning accuracy.
    public const double RecommendedProductScore = .92;

    public static ScaraProductPose Project(ScaraPlaneFit fit, CameraCalibrationResource camera, Point2D center, Point2D heading,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (fit.IntrinsicsFingerprint != camera.GeometryId)
            throw new ArgumentException("当前内参与四轴试算不一致。请切回原始内参或重新求解。");
        if (!ValidPixel(center, camera) || !ValidPixel(heading, camera) || Distance(center, heading) < 2)
            throw new ArgumentException("请在原图中选择相距至少两个像素的产品中心和朝向点。");
        var rays = CameraUndistortion.NormalizeOriginalPixels(camera, [center, heading], ct);
        var origin = fit.BaseFromCamera.Translation;
        var height = fit.PlaneZmm - origin[2] * 1000;
        var points = rays.Select(ray =>
        {
            var direction = fit.BaseFromCamera.Map(ray.X, ray.Y, 1);
            var dz = direction.Z - origin[2];
            if (Math.Abs(dz) < 1e-8 || height / dz <= 0)
                throw new ArgumentException("点的视线无法在相机前方与工作平面相交。");
            return new Point2D(origin[0] * 1000 + height * (direction.X - origin[0]) / dz,
                origin[1] * 1000 + height * (direction.Y - origin[1]) / dz);
        }).ToArray();
        if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)) || Distance(points[0], points[1]) < 1e-9)
            throw new ArgumentException("中心与头部在工作平面上的投影无效。请重新选点并核对工作面高度。");
        var angle = Math.Atan2(points[1].Y - points[0].Y, points[1].X - points[0].X) * 180 / Math.PI;
        return new(new(points[0].X, points[0].Y, fit.PlaneZmm), Wrap(angle + fit.AngleOffsetDegrees));
    }

    public static ScaraPlaneFit Solve(IReadOnlyList<HandEyeSample> boards, IReadOnlyList<ScaraContact> contacts,
        CameraCalibrationResource camera, double planeZmm, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fitBoards = boards.Where(b => b.Group == CalibrationGroup.Fit).ToArray();
        var checkBoards = boards.Where(b => b.Group == CalibrationGroup.Validation).ToArray();
        var fitContacts = contacts.Select((contact, i) => (contact, i))
            .Where(row => row.contact.Group == CalibrationGroup.Fit).Select(row => row.i).ToArray();
        if (boards.Count > 120 || fitBoards.Length < 5 || checkBoards.Length < 1 ||
            fitBoards.Length + checkBoards.Length != boards.Count ||
            boards.Select(b => b.Image).Distinct(StringComparer.OrdinalIgnoreCase).Count() != boards.Count ||
            boards.Select(b => b.Observation.FrameId).Distinct().Count() != boards.Count ||
            boards.Any(b => string.IsNullOrWhiteSpace(b.Image) || !b.OrientationConfirmed ||
                b.Observation.Board != boards[0].Observation.Board))
            throw new ArgumentException("四轴手眼需要至少五组拟合棋盘格位姿及一组独立验证，且所有照片使用同一棋盘格与实体方向。");
        if (!double.IsFinite(planeZmm) || contacts.Count > 120 || fitContacts.Length < 2 ||
            !contacts.Any(c => c.Group == CalibrationGroup.Validation) ||
            contacts.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != contacts.Count ||
            contacts.Any(c => string.IsNullOrWhiteSpace(c.Id) || !Enum.IsDefined(c.Group) ||
                !ValidPixel(c.Center, camera) || !ValidPixel(c.Heading, camera) ||
                Distance(c.Center, c.Heading) < 2 || !double.IsFinite(c.BaseXY.X) || !double.IsFinite(c.BaseXY.Y) ||
                !double.IsFinite(c.RobotAngleDegrees)))
            throw new ArgumentException("请录入至少两个拟合接触点和一个独立验证点，包括原图中心、方向点及同一工作平面的基座 XY、R。");
        for (var i = 0; i < contacts.Count; i++)
        for (var j = 0; j < i; j++)
            if (Distance(contacts[i].Center, contacts[j].Center) < .5 &&
                Distance(contacts[i].Heading, contacts[j].Heading) < .5)
                throw new ArgumentException($"接触点 {contacts[i].Id} 与 {contacts[j].Id} 的中心及头部重复，请另取独立实测照片。");

        var pattern = boards[0].Observation.Board.ObjectPoints();
        var mx = pattern.Average(p => p.X);
        var my = pattern.Average(p => p.Y);
        var model = pattern.Select(p => new Point3f(p.X - mx, p.Y - my, 0)).ToArray();
        var fit = fitBoards.Select(b => ReadSample(b, camera, mx, my, ct)).ToArray();
        var check = checkBoards.Select(b => ReadSample(b, camera, mx, my, ct)).ToArray();
        var poses = fit.Concat(check).ToArray();
        if (poses.Any(p => Math.Abs(p.Tcp[0][2]) > 1e-5 || Math.Abs(p.Tcp[1][2]) > 1e-5 ||
                           Math.Abs(p.Tcp[2][2] - 1) > 1e-5))
            throw new ArgumentException("四轴手眼位姿须使用同一基座和 TCP，且只绕基座 Z 轴旋转。");

        var parameters = Refine(Initial(fit), fit, model, camera, ct);
        var cameraFromBase = RigidCalibrationPose.FromRodrigues(parameters[..3], [0, 0, 0]);
        var baseRotation = cameraFromBase.Inverse();
        var rays = CameraUndistortion.NormalizeOriginalPixels(camera, contacts.SelectMany(c => new[] { c.Center, c.Heading }).ToArray(), ct);
        var slopes = rays.Select(ray =>
        {
            var d = baseRotation.Map(ray.X, ray.Y, 1);
            if (Math.Abs(d.Z) < 1e-8) throw new InvalidOperationException("接触点的视线近似平行于工作平面。");
            return new Point2D(d.X / d.Z, d.Y / d.Z);
        }).ToArray();
        var denominator = fitContacts.Sum(i => Dot(slopes[2 * i], slopes[2 * i]));
        if (denominator < 1e-8 || fitContacts.All(i => Distance(contacts[i].Center, contacts[fitContacts[0]].Center) < 2))
            throw new ArgumentException("拟合接触点必须在图中分开，且离开相机光轴，以确定工作平面高度。");
        var origin = new Point2D(parameters[3], parameters[4]);
        var height = fitContacts.Sum(i => Dot(slopes[2 * i], Subtract(contacts[i].BaseXY, origin))) / denominator;
        if (!double.IsFinite(height) || rays.Any(ray => height * baseRotation.Map(ray.X, ray.Y, 1).Z <= 0))
            throw new InvalidOperationException("接触点把工作平面投到相机后方，请核对像素与基座坐标的配对。");
        var rawAngles = contacts.Select((_, i) =>
        {
            var direction = Subtract(slopes[2 * i + 1], slopes[2 * i]);
            return Math.Atan2(height * direction.Y, height * direction.X) * 180 / Math.PI;
        }).ToArray();
        var differences = fitContacts.Select(i => Wrap(contacts[i].RobotAngleDegrees - rawAngles[i]) * Math.PI / 180).ToArray();
        var sine = differences.Sum(Math.Sin);
        var cosine = differences.Sum(Math.Cos);
        if (Math.Sqrt(sine * sine + cosine * cosine) < .5 * differences.Length)
            throw new ArgumentException("拟合接触点的方向不一致，请核对中心到产品头部的选点和 R 角。");
        var offset = Math.Atan2(sine, cosine) * 180 / Math.PI;
        var rotation = baseRotation.Rows();
        rotation[0][3] = origin.X / 1000;
        rotation[1][3] = origin.Y / 1000;
        rotation[2][3] = (planeZmm - height) / 1000;
        var checks = contacts.Select((contact, i) =>
        {
            var xy = new Point2D(origin.X + height * slopes[2 * i].X, origin.Y + height * slopes[2 * i].Y);
            var heading = Wrap(rawAngles[i] + offset);
            return new ScaraContactCheck(contact.Id, contact.Group, new(xy.X, xy.Y, planeZmm), heading,
                Distance(xy, contact.BaseXY), Wrap(heading - contact.RobotAngleDegrees));
        }).ToArray();
        var trainingRms = Rms(Residuals(parameters, fit, model, camera, ct));
        var validationRms = Rms(Residuals(parameters, check, model, camera, ct));
        if (!double.IsFinite(trainingRms) || !double.IsFinite(validationRms) ||
            checks.Any(c => !double.IsFinite(c.ErrorMm) || !double.IsFinite(c.ErrorDegrees)))
            throw new ArgumentException("四轴试算误差无效，请核对位姿方向、接触点及工作平面。");
        return new(RigidCalibrationPose.Read(rotation), planeZmm, offset, trainingRms, validationRms, checks)
            { IntrinsicsFingerprint = camera.GeometryId };
    }

    private static Observation ReadSample(HandEyeSample sample, CameraCalibrationResource camera, double mx, double my, CancellationToken ct)
    {
        var pose = HandEyeCalibrationSolver.EstimateBoardPose(sample.Observation, sample.Orientation, camera, ct).CameraFromBoard;
        var center = pose.Map(mx / 1000, my / 1000, 0);
        var tcp = sample.BaseFromEnd.Rows();
        for (var row = 0; row < 3; row++) tcp[row][3] *= 1000;
        return new(tcp, pose, [center.X * 1000, center.Y * 1000, center.Z * 1000], sample.Observation.OrderedPoints(sample.Orientation));
    }

    private static double[] Initial(Observation[] samples)
    {
        var pairs = (from a in samples from b in samples
                     where Math.Abs(a.Tcp[0][0] - b.Tcp[0][0]) < 1e-6 && Math.Abs(a.Tcp[1][0] - b.Tcp[1][0]) < 1e-6
                     select (a, b)).ToArray();
        var cross = new double[3, 3];
        foreach (var (a, b) in pairs)
        for (var i = 0; i < 3; i++)
        for (var j = 0; j < 3; j++) cross[i, j] += (a.Tcp[i][3] - b.Tcp[i][3]) * (a.Center[j] - b.Center[j]);
        using var covariance = Mat.FromArray(cross);
        using var singular = new Mat();
        using var left = new Mat();
        using var right = new Mat();
        Cv2.SVDecomp(covariance, singular, left, right);
        if (singular.At<double>(1) < 1 || singular.At<double>(1) < 1e-4 * singular.At<double>(0) ||
            samples.Max(s => Distance(new(s.Tcp[0][0], s.Tcp[1][0]), new(samples[0].Tcp[0][0], samples[0].Tcp[1][0]))) < .08)
            throw new ArgumentException("棋盘格拟合组须包含相同转角的两个非平行平移方向，并包含不同 Z 轴转角的位姿。");
        using var uv = left * right;
        using var uvMat = uv.ToMat();
        using var sign = Mat.FromArray(new[,] { { 1d, 0, 0 }, { 0, 1d, 0 }, { 0, 0, Math.Sign(Cv2.Determinant(uvMat)) } });
        using var signed = left * sign;
        using var signedMatrix = signed.ToMat();
        using var product = signedMatrix * right;
        using var matrix = product.ToMat();
        using var zero = Mat.FromArray(new[] { 0d, 0d, 0d });
        var baseRotation = RigidCalibrationPose.FromOpenCv(matrix, zero);
        var design = new double[samples.Length * 3, 5];
        var values = new double[samples.Length * 3, 1];
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            var rotated = baseRotation.Map(sample.Center[0], sample.Center[1], sample.Center[2]);
            double[] components = [rotated.X, rotated.Y, rotated.Z];
            for (var j = 0; j < 3; j++)
            {
                var row = 3 * i + j;
                design[row, j] = 1;
                design[row, 3] = -sample.Tcp[j][0];
                design[row, 4] = -sample.Tcp[j][1];
                values[row, 0] = sample.Tcp[j][3] - components[j];
            }
        }
        using var aMat = Mat.FromArray(design);
        using var bMat = Mat.FromArray(values);
        using var estimate = new Mat();
        if (!Cv2.Solve(aMat, bMat, estimate, DecompTypes.SVD)) throw new InvalidOperationException("无法估计四轴位姿平移。");
        var p = Enumerable.Range(0, 5).Select(i => estimate.At<double>(i)).ToArray();
        var endFromBoard = RigidCalibrationPose.Read(samples[0].Tcp, .001).Inverse().Compose(baseRotation).Compose(samples[0].Board);
        return [.. baseRotation.Inverse().RotationVector(), .. p[..3], .. endFromBoard.RotationVector(), .. p[3..]];
    }

    // Damped Gauss–Newton on 11 parameters. The board-to-TCP Z is fixed until the contacts anchor the camera height.
    private static double[] Refine(double[] p, Observation[] fit, Point3f[] model, CameraCalibrationResource camera, CancellationToken ct)
    {
        var residuals = Residuals(p, fit, model, camera, ct);
        var rms = Rms(residuals);
        if (!double.IsFinite(rms)) throw new InvalidOperationException("四轴初始位姿无效，请核对棋盘格方向和位姿方向。");
        var damping = .001;
        for (var iteration = 0; iteration < 45; iteration++)
        {
            ct.ThrowIfCancellationRequested();
            var columns = new double[p.Length][];
            for (var j = 0; j < p.Length; j++)
            {
                var next = (double[])p.Clone();
                var step = j is < 3 or (>= 6 and < 9) ? 1e-5 : .01;
                next[j] += step;
                var changed = Residuals(next, fit, model, camera, ct);
                columns[j] = changed.Select((v, i) => (v - residuals[i]) / step).ToArray();
            }
            var system = new double[p.Length, p.Length];
            var rhs = new double[p.Length, 1];
            for (var j = 0; j < p.Length; j++)
            {
                for (var k = 0; k <= j; k++) system[j, k] = system[k, j] = Inner(columns[j], columns[k]);
                system[j, j] *= 1 + damping;
                rhs[j, 0] = -Inner(columns[j], residuals);
            }
            using var m = Mat.FromArray(system);
            using var b = Mat.FromArray(rhs);
            using var update = new Mat();
            if (!Cv2.Solve(m, b, update, DecompTypes.SVD)) break;
            var candidate = p.Select((v, j) => v + update.At<double>(j)).ToArray();
            var changedResiduals = Residuals(candidate, fit, model, camera, ct);
            var nextRms = Rms(changedResiduals);
            if (nextRms >= rms || !double.IsFinite(nextRms)) { damping *= 10; continue; }
            p = candidate;
            residuals = changedResiduals;
            if (rms - nextRms < 1e-6) break;
            rms = nextRms;
            damping = Math.Max(1e-8, damping / 3);
        }
        return p;
    }

    private static double[] Residuals(double[] p, Observation[] samples, Point3f[] model, CameraCalibrationResource camera, CancellationToken ct)
    {
        var baseRotation = RigidCalibrationPose.FromRodrigues(p[..3], [0, 0, 0]);
        var origin = baseRotation.Map(-p[3], -p[4], -p[5]);
        var cameraFromBase = RigidCalibrationPose.FromRodrigues(p[..3], [origin.X, origin.Y, origin.Z]);
        var endFromBoard = RigidCalibrationPose.FromRodrigues(p[6..9], [p[9], p[10], 0]);
        var residuals = new double[samples.Length * model.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pose = cameraFromBase.Compose(RigidCalibrationPose.Read(samples[i].Tcp)).Compose(endFromBoard);
            var t = pose.Translation;
            if (!double.IsFinite(t[2]) || t[2] <= 0) return Enumerable.Repeat(double.PositiveInfinity, residuals.Length).ToArray();
            Cv2.ProjectPoints(model, pose.RotationVector(), [t[0], t[1], t[2]], camera.Matrix(), camera.Distortion.ToArray(),
                out Point2f[] projected, out _);
            for (var j = 0; j < model.Length; j++)
            {
                var k = 2 * (i * model.Length + j);
                residuals[k] = projected[j].X - samples[i].Pixels[j].X;
                residuals[k + 1] = projected[j].Y - samples[i].Pixels[j].Y;
            }
        }
        return residuals;
    }

    private static bool ValidPixel(Point2D p, CameraCalibrationResource camera) => p.X >= 0 && p.X < camera.Width && p.Y >= 0 && p.Y < camera.Height;
    // The half-open interval removes the ±180 tie and preserves the taught turn.
    public static double Wrap(double angle, double reference = 0)
    {
        if (!double.IsFinite(angle) || !double.IsFinite(reference))
            throw new ArgumentException("R 角及参考值需要有限的度数。");
        var delta = (angle % 360 - reference % 360) % 360;
        if (delta >= 180) delta -= 360;
        if (delta < -180) delta += 360;
        return reference + delta;
    }
    private static Point2D Subtract(Point2D a, Point2D b) => new(a.X - b.X, a.Y - b.Y);
    private static double Dot(Point2D a, Point2D b) => a.X * b.X + a.Y * b.Y;
    private static double Distance(Point2D a, Point2D b) => Math.Sqrt(Dot(Subtract(a, b), Subtract(a, b)));
    private static double Inner(double[] a, double[] b) => a.Select((v, i) => v * b[i]).Sum();
    private static double Rms(double[] data) => Math.Sqrt(2 * Inner(data, data) / data.Length);
    private sealed record Observation(double[][] Tcp, RigidCalibrationPose Board, double[] Center, IReadOnlyList<Point2D> Pixels);
}

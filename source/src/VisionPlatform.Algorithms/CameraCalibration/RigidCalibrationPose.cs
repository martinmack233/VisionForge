using OpenCvSharp;

namespace VisionPlatform.Algorithms.CameraCalibration;

/// <summary>Proper rigid homogeneous transform acting on column vectors. Translation is in metres.</summary>
public sealed class RigidCalibrationPose
{
    private readonly double[,] _v;

    private RigidCalibrationPose(double[,] values) => _v = values;

    public static RigidCalibrationPose Read(double[][]? rows, double metresPerUnit = 1)
    {
        if (rows is null || rows.Length != 4 || rows.Any(row => row is null || row.Length != 4 || row.Any(x => !double.IsFinite(x))))
            throw new ArgumentException("位姿须为按行排列的有限数值 4×4 矩阵。");
        if (!double.IsFinite(metresPerUnit) || metresPerUnit <= 0)
            throw new ArgumentException("平移单位无效。");
        var m = new double[4, 4];
        for (var i = 0; i < 4; i++)
        for (var j = 0; j < 4; j++) m[i, j] = i < 3 && j == 3 ? rows[i][j] * metresPerUnit : rows[i][j];
        const double tolerance = 1e-5;
        if (Math.Abs(m[3, 0]) > tolerance || Math.Abs(m[3, 1]) > tolerance || Math.Abs(m[3, 2]) > tolerance || Math.Abs(m[3, 3] - 1) > tolerance
            || Enumerable.Range(0, 3).Any(i => !double.IsFinite(m[i, 3])))
            throw new ArgumentException("齐次矩阵末行须为 [0,0,0,1]，平移位于最后一列。");
        for (var i = 0; i < 3; i++)
        for (var j = i; j < 3; j++)
        {
            var dot = m[0, i] * m[0, j] + m[1, i] * m[1, j] + m[2, i] * m[2, j];
            if (!double.IsFinite(dot) || Math.Abs(dot - (i == j ? 1 : 0)) > tolerance)
                throw new ArgumentException("位姿旋转部分不正交。请导出完整精度的旋转矩阵。");
        }
        var determinant = m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
            - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0])
            + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);
        if (Math.Abs(determinant - 1) > tolerance)
            throw new ArgumentException("位姿旋转矩阵行列式须为 +1。");
        m[3, 0] = m[3, 1] = m[3, 2] = 0;
        m[3, 3] = 1;
        return new(m);
    }

    public double[][] Rows() => Enumerable.Range(0, 4).Select(i => Enumerable.Range(0, 4).Select(j => _v[i, j]).ToArray()).ToArray();

    public (double X, double Y, double Z) Map(double x, double y, double z) =>
        (_v[0, 0] * x + _v[0, 1] * y + _v[0, 2] * z + _v[0, 3],
         _v[1, 0] * x + _v[1, 1] * y + _v[1, 2] * z + _v[1, 3],
         _v[2, 0] * x + _v[2, 1] * y + _v[2, 2] * z + _v[2, 3]);

    public RigidCalibrationPose Inverse()
    {
        var m = new double[4, 4]; m[3, 3] = 1;
        for (var i = 0; i < 3; i++)
        for (var j = 0; j < 3; j++)
        {
            m[i, j] = _v[j, i];
            m[i, 3] -= _v[j, i] * _v[j, 3];
        }
        return new(m);
    }

    public RigidCalibrationPose Compose(RigidCalibrationPose right)
    {
        var m = new double[4, 4]; m[3, 3] = 1;
        for (var i = 0; i < 3; i++)
        for (var j = 0; j < 4; j++)
        for (var k = 0; k < 4; k++) m[i, j] += _v[i, k] * right._v[k, j];
        return new(m);
    }

    internal Vec3d Translation => new(_v[0, 3], _v[1, 3], _v[2, 3]);
    internal Mat RotationMat() => Mat.FromArray(new[,] {
        { _v[0, 0], _v[0, 1], _v[0, 2] }, { _v[1, 0], _v[1, 1], _v[1, 2] }, { _v[2, 0], _v[2, 1], _v[2, 2] } });
    internal Mat TranslationMat() => Mat.FromArray(new[,] {{ _v[0, 3] }, { _v[1, 3] }, { _v[2, 3] }});

    public double RotationDistanceDegrees(RigidCalibrationPose other)
    {
        var trace = 0d;
        for (var i = 0; i < 3; i++)
        for (var j = 0; j < 3; j++) trace += _v[i, j] * other._v[i, j];
        return Math.Acos(Math.Clamp((trace - 1) * 0.5, -1, 1)) * 180 / Math.PI;
    }

    public double TranslationDistanceMillimetres(RigidCalibrationPose other) =>
        1000 * Math.Sqrt(Math.Pow(_v[0, 3] - other._v[0, 3], 2) + Math.Pow(_v[1, 3] - other._v[1, 3], 2) + Math.Pow(_v[2, 3] - other._v[2, 3], 2));

    internal double[] RotationVector()
    {
        using var r = RotationMat();
        using var vector = new Mat();
        Cv2.Rodrigues(r, vector);
        return [vector.At<double>(0, 0), vector.At<double>(1, 0), vector.At<double>(2, 0)];
    }

    internal static RigidCalibrationPose FromRodrigues(double[] r, double[] t)
    {
        using var vector = Mat.FromArray(r);
        using var rotation = new Mat();
        Cv2.Rodrigues(vector, rotation);
        using var translation = Mat.FromArray(t);
        return FromOpenCv(rotation, translation);
    }

    internal static RigidCalibrationPose FromOpenCv(Mat rotation, Mat translation)
    {
        var t = translation.Reshape(1, 3);
        using (t)
            return Read([
                [rotation.At<double>(0, 0), rotation.At<double>(0, 1), rotation.At<double>(0, 2), t.At<double>(0, 0)],
                [rotation.At<double>(1, 0), rotation.At<double>(1, 1), rotation.At<double>(1, 2), t.At<double>(1, 0)],
                [rotation.At<double>(2, 0), rotation.At<double>(2, 1), rotation.At<double>(2, 2), t.At<double>(2, 0)],
                [0, 0, 0, 1]]);
    }
}

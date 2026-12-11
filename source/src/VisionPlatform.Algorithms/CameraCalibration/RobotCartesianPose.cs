namespace VisionPlatform.Algorithms.CameraCalibration;

public enum RobotPoseAngleUnit { Degrees, Radians }
public enum RobotPoseRotationMode { RotationVector, FixedAxes, MovingAxes }

public sealed record RobotCartesianPose(double X, double Y, double Z, double A, double B, double C,
    CalibrationLengthUnit LengthUnit, RobotPoseAngleUnit AngleUnit, RobotPoseRotationMode RotationMode, string? AxisOrder = null)
{
    public RigidCalibrationPose ToBaseFromEnd()
    {
        double[] position = [X, Y, Z];
        double[] angles = [A, B, C];
        if (!Enum.IsDefined(LengthUnit) || !Enum.IsDefined(AngleUnit) || !Enum.IsDefined(RotationMode) ||
            position.Any(v => !double.IsFinite(v)) || angles.Any(v => !double.IsFinite(v)))
            throw new ArgumentException("Invalid Cartesian pose values or units.");

        var lengthScale = LengthUnit == CalibrationLengthUnit.Millimetres ? .001 : 1;
        var angleScale = AngleUnit == RobotPoseAngleUnit.Degrees ? Math.PI / 180 : 1;
        var translation = position.Select(v => v * lengthScale).ToArray();
        var radians = angles.Select(v => v * angleScale).ToArray();
        if (RotationMode == RobotPoseRotationMode.RotationVector)
            return RigidCalibrationPose.FromRodrigues(radians, translation);

        if (AxisOrder is not { Length: 3 } order || order.Any(axis => axis is not ('X' or 'Y' or 'Z')) ||
            order[0] == order[1] || order[1] == order[2])
            throw new ArgumentException("Invalid Euler axis order.");

        double[] zero = [0, 0, 0];
        var rotation = RigidCalibrationPose.FromRodrigues(zero, zero);
        for (var i = 0; i < order.Length; i++)
        {
            double[] axis = [0, 0, 0];
            axis[order[i] - 'X'] = radians[i];
            var step = RigidCalibrationPose.FromRodrigues(axis, zero);
            rotation = RotationMode == RobotPoseRotationMode.FixedAxes ? step.Compose(rotation) : rotation.Compose(step);
        }

        var rows = rotation.Rows();
        for (var i = 0; i < translation.Length; i++) rows[i][3] = translation[i];
        return RigidCalibrationPose.Read(rows);
    }
}

using VisionPlatform.Algorithms.CameraCalibration;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class RobotCartesianPoseTests
{
    [Theory]
    [InlineData(RobotPoseRotationMode.FixedAxes, -.3, -.7)]
    [InlineData(RobotPoseRotationMode.MovingAxes, .7, .3)]
    public void ConvertsRadiansAndPreservesTheSelectedComposition(RobotPoseRotationMode mode, double expectedY, double expectedZ)
    {
        var pose = new RobotCartesianPose(.2, -.3, .3, Math.PI / 2, Math.PI / 2, 0,
            CalibrationLengthUnit.Metres, RobotPoseAngleUnit.Radians, mode, "XYZ");
        var (x, y, z) = pose.ToBaseFromEnd().Map(1, 0, 0);
        Assert.Equal(.2, x, 9);
        Assert.Equal(expectedY, y, 9);
        Assert.Equal(expectedZ, z, 9);
    }
}

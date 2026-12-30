using System.Text.Json;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class HandEyeCalibrationTests
{
    [Fact]
    public void VersionedPoseTemplateDocumentsAndEnforcesDirectionUnitsAndEndFrame()
    {
        var temp = Directory.CreateTempSubdirectory("vf-pose-template-");
        try
        {
            var path = Path.Combine(temp.FullName, "poses.json");
            var actual = new RobotPoseConvention(RobotMatrixDirection.EndFromBase, CalibrationLengthUnit.Millimetres,
                "base_fixture", RobotEndKind.FixedTcp, "fixed_tcp");
            RobotPoseFile.SaveTemplate(path, actual);
            Assert.Equal(actual, RobotPoseFile.Inspect(path).Convention);
            var conflicting = actual with
            {
                Unit = CalibrationLengthUnit.Metres, Direction = RobotMatrixDirection.BaseFromEnd,
                EndKind = RobotEndKind.Flange, EndFrame = "flange"
            };
            var error = Assert.Throws<InvalidDataException>(() => RobotPoseFile.Load(path, conflicting));
            Assert.Contains("matrix_direction", error.Message);
            Assert.Contains("translation_unit", error.Message);
            Assert.Contains("end_kind", error.Message);
            Assert.Contains("end_frame", error.Message);
            var point = RobotPoseFile.Load(path, actual)["photo-01.png"].BaseFromEnd!.Map(0,0,0);
            Assert.Equal(.410, point.X, 9);
            Assert.Equal(-.120, point.Y, 9);
            Assert.Equal(.530, point.Z, 9);
            var legacy = Path.Combine(temp.FullName, "legacy.json");
            File.WriteAllText(legacy, """{"samples":[{"image":"old.png","matrix":[[1,0,0,0.4],[0,1,0,0],[0,0,1,0],[0,0,0,1]]}]}""");
            Assert.True(RobotPoseFile.Inspect(legacy).IsLegacy);
            Assert.Equal(.4, RobotPoseFile.Load(legacy, conflicting)["old.png"].BaseFromEnd!.Map(0,0,0).X, 9);
            var partial = Path.Combine(temp.FullName, "partial.json");
            File.WriteAllText(partial, """
                {"format_version":1,"matrix_direction":"base_T_end","translation_unit":"mm",
                 "samples":[{"image":"partial.png","matrix":[[1,0,0,400],[0,1,0,0],[0,0,1,0],[0,0,0,1]]}]}
                """);
            Assert.Throws<InvalidDataException>(() => RobotPoseFile.Inspect(partial));
            var review = RobotPoseFile.Inspect(partial, conflicting);
            Assert.Contains("base_frame", review.MissingFields!);
            Assert.Equal(CalibrationLengthUnit.Millimetres, review.Convention!.Unit);
            Assert.Equal(.4, RobotPoseFile.Load(partial, review.Convention)["partial.png"].BaseFromEnd!.Map(0,0,0).X, 9);
        }
        finally { temp.Delete(recursive:true); }
    }

    [Theory]
    [InlineData("checker-11x8")]
    [InlineData("checker-9x6")]
    [InlineData("symmetric-7x5")]
    [InlineData("asymmetric-5x8")]
    public void RealImageDetectionIntrinsicAndExtrinsicRoundTrip(string pattern)
    {
        var (directory, views, intrinsics, convention, truth) = Load(pattern);
        var fit = CameraCalibrationSolver.Solve(views.Select(v => new CalibrationCapture(v.Image, v.Observation)).ToArray(), intrinsics.Conditions);
        Assert.InRange(fit.Calibration.ReprojectionRmsPixels!.Value, 0, .7);
        Assert.InRange(fit.Calibration.Fx / intrinsics.Fx, .97, 1.03);
        Assert.InRange(fit.Calibration.Fy / intrinsics.Fy, .97, 1.03);
        Assert.True(fit.Coverage.OccupiedCells >= 4);
        var result = HandEyeCalibrationSolver.Solve(views, intrinsics, new(1, 2, .8));
        Assert.True(result.Passed, string.Join(" | ", result.Views.Select(e => $"{e.Image}: {e.ReprojectionRmsPixels:F3}px {e.TranslationErrorMm:F3}mm {e.RotationErrorDegrees:F3}°")));
        Assert.Equal(4, result.Validation.Count);
        Assert.InRange(result.BaseFromCamera.TranslationDistanceMillimetres(truth), 0, 2);
        Assert.InRange(result.BaseFromCamera.RotationDistanceDegrees(truth), 0, .3);
        Assert.Equal(views[0].Observation.PointIds.Count, result.BoardPoses[views[0].Image].PixelErrors.Count);
        var temporary = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temporary.FullName, "外参.json");
            EyeToHandCalibration.Save(path, result, intrinsics, convention, views[0].Observation.Board, "Synthetic fixture", []);
            var restored = EyeToHandCalibration.Load(path);
            restored.RequireMatchingIntrinsics(CameraCalibrationStore.Load(Path.Combine(directory, "intrinsics.json")));
            Assert.Equal(convention.EndKind, restored.Evidence!.PoseConvention.EndKind);
            var expected = truth.Map(.05, -.03, .7);
            var actual = restored.CameraToBaseMetres(.05, -.03, .7);
            Assert.InRange(Math.Abs(actual.X - expected.X) + Math.Abs(actual.Y - expected.Y) + Math.Abs(actual.Z - expected.Z), 0, .004);
            Assert.Null(restored.IntrinsicsMaximumViewNormalAngle);
            var limited = new CameraCalibrationResource(1, intrinsics.Model, intrinsics.Width, intrinsics.Height,
                intrinsics.Fx, intrinsics.Fy, intrinsics.Cx, intrinsics.Cy, intrinsics.Distortion, intrinsics.Conditions)
                { MaximumViewNormalAngle = .618 };
            EyeToHandCalibration.Save(path, result, limited, convention, views[0].Observation.Board, "Synthetic fixture", []);
            var reviewed = EyeToHandCalibration.Load(path);
            Assert.Equal(.618, reviewed.IntrinsicsMaximumViewNormalAngle);
            Assert.Equal(actual, reviewed.CameraToBaseMetres(.05, -.03, .7));
            var loader = new LoadEyeToHandCalibrationNode();
            var strict = new NodeSpecification("load", "LoadEyeToHandCalibration", "load",
                JsonDefaults.Element(new EyeToHandResourceOptions { Path = path, RequirePoseCoverage = true }));
            Assert.Throws<InvalidDataException>(() => loader.ExecuteAsync(
                new(strict, new Dictionary<string, object>(), temporary.FullName), default));
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public void OrientationReviewHoldoutLimitsAndDuplicatePosesAreEnforced()
    {
        var (_, views, intrinsics, _, _) = Load("symmetric-7x5");
        Assert.Contains(views, v => v.Orientation == BoardOrientation.HalfTurn);
        Assert.Throws<ArgumentException>(() => HandEyeCalibrationSolver.Solve([views[0] with { OrientationConfirmed = false }, ..views.Skip(1)], intrinsics, new()));
        Assert.Throws<ArgumentException>(() => HandEyeCalibrationSolver.Solve([views[0] with { BaseFromEnd = views[1].BaseFromEnd }, ..views.Skip(1)], intrinsics, new()));
        Assert.Throws<ArgumentException>(() => HandEyeCalibrationSolver.Solve(views.Select((v,i) => v with
        {
            BaseFromEnd = RigidCalibrationPose.Read([[1,0,0,i*.01],[0,1,0,0],[0,0,1,0],[0,0,0,1]])
        }).ToArray(), intrinsics, new()));
        var correct = HandEyeCalibrationSolver.Solve(views, intrinsics, new());
        var changed = views.Select(v => v.Group == CalibrationGroup.Validation ? v with
        {
            BaseFromEnd = RigidCalibrationPose.Read([[1,0,0,.02],[0,1,0,0],[0,0,1,0],[0,0,0,1]]).Compose(v.BaseFromEnd)
        } : v).ToArray();
        var failed = HandEyeCalibrationSolver.Solve(changed, intrinsics, new());
        Assert.False(failed.Passed);
        Assert.True(failed.Validation.MaximumTranslationMm > 10);
        Assert.Equal(correct.BaseFromCamera.Rows().SelectMany(x=>x), failed.BaseFromCamera.Rows().SelectMany(x=>x));
        Assert.Throws<InvalidOperationException>(() => EyeToHandCalibration.Save(Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".json"),
            failed, intrinsics, new(RobotMatrixDirection.BaseFromEnd, CalibrationLengthUnit.Metres, "base", RobotEndKind.Flange, "flange"),
            views[0].Observation.Board, "same geometry", []));
        Assert.Throws<ArgumentException>(() => HandEyeCalibrationSolver.EstimateBoardPose(views[0].Observation with { Width = 500 }, views[0].Orientation, intrinsics));
    }

    [Fact]
    public void PoseImportSeparatesBadMatricesDuplicatesAndMissingNames()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string valid = "[[1,0,0,100],[0,1,0,20],[0,0,1,30],[0,0,0,1]]";
            File.WriteAllText(path, $$"""{"samples":[{"image":"one.png","matrix":{{valid}}},{"image":"two.png","matrix":{{valid}}},{"image":"TWO.png","matrix":{{valid}}},{"image":"three.png","matrix":[[2,0,0,0],[0,1,0,0],[0,0,1,0],[0,0,0,1]]}]}""");
            var entries = RobotPoseFile.Load(path, new(RobotMatrixDirection.EndFromBase, CalibrationLengthUnit.Millimetres, "base", RobotEndKind.FixedTcp, "tcp"));
            Assert.Equal(-.1, entries["one.png"].BaseFromEnd!.Map(0,0,0).X, 10);
            Assert.Null(entries["two.png"].BaseFromEnd);
            Assert.Contains("重复", entries["two.png"].Error);
            Assert.Contains("不正交", entries["three.png"].Error);
            Assert.False(entries.ContainsKey("four.png"));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(RobotMatrixDirection.BaseFromEnd, CalibrationLengthUnit.Metres, RobotEndKind.Flange)]
    [InlineData(RobotMatrixDirection.EndFromBase, CalibrationLengthUnit.Millimetres, RobotEndKind.FixedTcp)]
    public async Task EyeInHandUsesRealDetectedImagesAndFrameBoundRobotFeedback(RobotMatrixDirection direction,
        CalibrationLengthUnit unit, RobotEndKind end)
    {
        var (_, fixedCameraViews, intrinsics, _, baseFromOldCamera) = Load("checker-9x6");
        // These are the rendering transforms from generate-calibration-workbench-example.py.
        var oldEndFromBoard = Pose([.18, -.22, .14], [.042, .012, .089]);
        var expectedEndFromCamera = Pose([-.14, .26, -.16], [.033, .07, .12]);
        var expectedBaseFromBoard = Pose([.08, .13, -.16], [.31, .21, .41]);
        RigidCalibrationPose CameraFromBoard(HandEyeSample view) =>
            baseFromOldCamera.Inverse().Compose(view.BaseFromEnd).Compose(oldEndFromBoard);
        RigidCalibrationPose NewRobotPose(HandEyeSample view) =>
            expectedBaseFromBoard.Compose(CameraFromBoard(view).Inverse()).Compose(expectedEndFromCamera.Inverse());
        var endFrame = end == RobotEndKind.Flange ? "flange" : "tcp_station";
        var convention = new RobotPoseConvention(direction, unit, "base", end, endFrame);
        var root = Directory.CreateTempSubdirectory("vf-eye-in-hand-");
        try
        {
            var poses = Path.Combine(root.FullName, "feedback.json");
            File.WriteAllText(poses, JsonSerializer.Serialize(new
            {
                format_version = 1, pose_kind = "actual_feedback",
                matrix_direction = direction == RobotMatrixDirection.BaseFromEnd ? "base_T_end" : "end_T_base",
                translation_unit = unit == CalibrationLengthUnit.Metres ? "m" : "mm",
                base_frame = "base", end_kind = end == RobotEndKind.Flange ? "flange" : "fixed_tcp", end_frame = endFrame,
                matrix_layout = "row-major 4x4; translation in last column; last row [0,0,0,1]",
                samples = fixedCameraViews.Select(view =>
                {
                    var transform = NewRobotPose(view);
                    var matrix = (direction == RobotMatrixDirection.EndFromBase ? transform.Inverse() : transform).Rows();
                    if (unit == CalibrationLengthUnit.Millimetres) for (var i = 0; i < 3; i++) matrix[i][3] *= 1000;
                    return new { image = view.Image, matrix };
                })
            }));
            var feedback = RobotPoseFile.Load(poses, convention);
            Assert.All(feedback.Values, row => Assert.Equal(RobotPoseProvenance.ActualFeedback, row.Provenance));
            var views = fixedCameraViews.Select(v => v with { BaseFromEnd = feedback[v.Image].BaseFromEnd! }).ToArray();
            var solution = HandEyeCalibrationSolver.Solve(views, intrinsics, new(1, 2, .8), CameraMount.EyeInHand);
            Assert.Equal(4, solution.Validation.Count);
            Assert.True(solution.Passed, $"held-out: {solution.Validation}");
            Assert.InRange(solution.CameraTransform.TranslationDistanceMillimetres(expectedEndFromCamera), 0, 2);
            Assert.InRange(solution.CameraTransform.RotationDistanceDegrees(expectedEndFromCamera), 0, .3);
            Assert.InRange(solution.FixedBoard.TranslationDistanceMillimetres(expectedBaseFromBoard), 0, 2);
            var moved = views.Select(view => view.Group != CalibrationGroup.Validation ? view : view with
            { BaseFromEnd = Pose([0, 0, 0], [.02, 0, 0]).Compose(view.BaseFromEnd) }).ToArray();
            var failed = HandEyeCalibrationSolver.Solve(moved, intrinsics, new(1, 2, .8), CameraMount.EyeInHand);
            Assert.False(failed.Passed);
            Assert.Equal(solution.CameraTransform.Rows().SelectMany(row => row), failed.CameraTransform.Rows().SelectMany(row => row));
            var path = Path.Combine(root.FullName, "eye-in-hand.json");
            Assert.Throws<InvalidOperationException>(() => EyeToHandCalibration.Save(path, solution with { DiagnosticOnly = true },
                intrinsics, convention, views[0].Observation.Board, "", []));
            EyeToHandCalibration.Save(path, solution, intrinsics, convention, views[0].Observation.Board, "", []);
            var resource = EyeToHandCalibration.Load(path);
            Assert.Equal(CameraMount.EyeInHand, resource.Mount);
            Assert.Equal("end_T_camera", resource.MatrixDirection);
            Assert.Equal(intrinsics.GeometryId, resource.IntrinsicsFingerprint);
            Assert.Null(resource.BaseFromCamera);
            var fixedPoint = expectedBaseFromBoard.Map(.04, .03, 0);
            var node = new CameraPointToBaseNode();
            var poseNode = new LoadFrameRobotPoseNode();
            var poseSpec = new NodeSpecification("pose", "LoadFrameRobotPose", "pose", JsonDefaults.Element(new FrameRobotPoseOptions { Path = poses }));
            foreach (var view in views.Where(v => v.Group == CalibrationGroup.Validation).Take(2))
            {
                var point = view.BaseFromEnd.Compose(expectedEndFromCamera).Inverse().Map(fixedPoint.X, fixedPoint.Y, fixedPoint.Z);
                using var builder = new ImageFrameBuilder(16, 16, PixelFormat.Mono8);
                using var image = builder.Build();
                var output = await poseNode.ExecuteAsync(new NodeExecutionContext(poseSpec, new Dictionary<string, object>
                {
                    ["Source"] = new ImageSourceInfo("File", Path.Combine(root.FullName, view.Image), image.FrameId, image.Width, image.Height, image.PixelFormat)
                }, root.FullName), default);
                var feedbackForFrame = Assert.IsType<FrameRobotPose>(output.Values["BaseFromEnd"]);
                var input = new Dictionary<string, object> { ["Extrinsics"] = resource, ["CameraX"] = point.X,
                    ["CameraY"] = point.Y, ["CameraZ"] = point.Z, ["Image"] = image, ["BaseFromEnd"] = feedbackForFrame };
                var spec = new NodeSpecification("point", "CameraPointToBase", "point", JsonDefaults.Element(new CameraPointToBaseOptions()));
                var value = await node.ExecuteAsync(new NodeExecutionContext(spec, input, "."), default);
                Assert.InRange(Math.Abs((double)value.Values["BaseXmm"] - fixedPoint.X * 1000), 0, 2);
                Assert.InRange(Math.Abs((double)value.Values["BaseYmm"] - fixedPoint.Y * 1000), 0, 2);
                Assert.InRange(Math.Abs((double)value.Values["BaseZmm"] - fixedPoint.Z * 1000), 0, 2);
                input.Remove("BaseFromEnd");
                Assert.Throws<ArgumentException>(() => node.ExecuteAsync(new NodeExecutionContext(spec, input, "."), default));
                input["BaseFromEnd"] = feedbackForFrame with { FrameId = Guid.NewGuid() };
                Assert.Throws<ArgumentException>(() => node.ExecuteAsync(new NodeExecutionContext(spec, input, "."), default));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static RigidCalibrationPose Pose(double[] vector, double[] translation)
    {
        using var input = OpenCvSharp.Mat.FromArray(vector);
        using var rotation = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.Rodrigues(input, rotation);
        return RigidCalibrationPose.Read(Enumerable.Range(0, 4).Select(i => i == 3 ? new[] { 0d, 0, 0, 1 } :
            new[] { rotation.At<double>(i, 0), rotation.At<double>(i, 1), rotation.At<double>(i, 2), translation[i] }).ToArray());
    }

    private static (string Directory, HandEyeSample[] Views, CameraCalibrationResource Intrinsics, RobotPoseConvention Convention, RigidCalibrationPose Truth) Load(string pattern)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName,"Examples","calibration-workbench"))) root=root.Parent;
        Assert.NotNull(root);
        var directory = Path.Combine(root.FullName,"Examples","calibration-workbench",pattern);
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory,"review.json")));
        var record = json.RootElement;
        var board = record.GetProperty("board").Deserialize<BoardDetectionOptions>(JsonDefaults.Options)!;
        var intrinsics = CameraCalibrationStore.Load(Path.Combine(directory,"intrinsics.json"));
        var convention = new RobotPoseConvention(Enum.Parse<RobotMatrixDirection>(record.GetProperty("matrixDirection").GetString()!),
            Enum.Parse<CalibrationLengthUnit>(record.GetProperty("lengthUnit").GetString()!), "base",
            Enum.Parse<RobotEndKind>(record.GetProperty("endKind").GetString()!), "tool");
        var poses = RobotPoseFile.Load(Path.Combine(directory,"poses.json"),convention);
        var views = record.GetProperty("samples").EnumerateArray().Select(s =>
        {
            var name = s.GetProperty("image").GetString()!;
            using var image = ImageFile.Load(Path.Combine(directory,name));
            var observation = CameraCalibrationSolver.Detect(image, board);
            Assert.True(observation.Found, $"{pattern}/{name}: {observation.Diagnostic}");
            var position = s.GetProperty("origin");
            var origin = new Point2D(position[0].GetDouble(),position[1].GetDouble());
            var orientation = board.Orientations().MinBy(option =>
            {
                var point = observation.Corners.Points[board.DetectionIndex(0,option)];
                return Math.Pow(point.X-origin.X, 2)+Math.Pow(point.Y-origin.Y, 2);
            });
            var ordered = observation.OrderedPoints(orientation)[0];
            Assert.InRange(Math.Abs(ordered.X-origin.X)+Math.Abs(ordered.Y-origin.Y), 0, 3);
            return new HandEyeSample(name, observation, orientation, poses[name].BaseFromEnd!,
                Enum.Parse<CalibrationGroup>(s.GetProperty("group").GetString()!), true);
        }).ToArray();
        return (directory, views, intrinsics, convention, RigidCalibrationPose.Read(record.GetProperty("expectedBaseFromCamera").Deserialize<double[][]>()));
    }
}

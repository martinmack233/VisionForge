using System.Security.Cryptography;
using System.Text.Json.Nodes;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class PlanarCalibrationTests
{
    [Fact]
    public void TutorialBoardUsesAnIndependentFifthPoint()
    {
        // checker-9x6/view-03.png, 14 mm pitch, raw (distorted) image coordinates.
        var camera = new CameraCalibrationResource(1, CameraCalibrationResource.PinholeModel,
            960, 720, 1110, 1095, 478, 361, [-.064, .013, .0008, -.0004, 0],
            new("Synthetic pinhole", "Synthetic lens", "Tutorial"));
        PlaneCorrespondence[] points =
        [
            new("A", new(322.1, 396.2), new(0, 0), CalibrationGroup.Fit),
            new("B", new(537, 397.5), new(112, 0), CalibrationGroup.Fit),
            new("C", new(543.9, 548.7), new(112, 70), CalibrationGroup.Fit),
            new("D", new(331.2, 534.8), new(0, 70), CalibrationGroup.Fit),
            new("E", new(428, 455.1), new(56, 28), CalibrationGroup.Validation)
        ];
        var result = PlanarCalibration.Solve(camera, "SIM_TEST_ONLY", 0, points, 1);
        Assert.True(result.Passed);
        Assert.Single(result.Validation.Checks);
        Assert.InRange(result.Validation.MaxMm, 0, .25);
        points[4] = new("E", new(428, 455.1), new(56, 42), CalibrationGroup.Validation);
        Assert.False(PlanarCalibration.Solve(camera, "SIM_TEST_ONLY", 0, points, 1).Passed);
    }

    private static CameraCalibrationResource Camera(double radial = .19, double? angle = null) =>
        new(1, CameraCalibrationResource.PinholeModel, 960, 720, 870, 865, 480, 360,
            [radial, -.075, .004, -.003, .02], new("Synthetic", "Pinhole", "Uncropped capture"))
            { MaximumViewNormalAngle = angle };

    private static Point2D Observe(Point2D xy, CameraCalibrationResource camera)
    {
        // Camera looks obliquely at a plane; the work plane is not parallel to the image sensor.
        const double tilt = .33;
        var z = .74 + xy.Y * Math.Sin(tilt) / 1000;
        var x = (xy.X / 1000 + .027) / z;
        var y = (xy.Y * Math.Cos(tilt) / 1000 - .035) / z;
        var s = x * x + y * y;
        var k = camera.Distortion;
        var r = 1 + s * (k[0] + s * (k[1] + s * k[4]));
        return new(camera.Cx + camera.Fx * (x * r + 2 * k[2] * x * y + k[3] * (s + 2 * x * x)),
            camera.Cy + camera.Fy * (y * r + k[2] * (s + 2 * y * y) + 2 * k[3] * x * y));
    }

    private static PlaneCorrespondence[] NinePoints(CameraCalibrationResource camera)
    {
        Point2D[] positions = [new(-180, -135), new(180, -135), new(180, 135), new(-180, 135),
            new(0, -135), new(0, 135), new(-92, 42), new(0, 0), new(96, -62)];
        return positions.Select((xy, i) => new PlaneCorrespondence($"P{i + 1:00}", Observe(xy, camera), xy,
            i < 6 ? CalibrationGroup.Fit : CalibrationGroup.Validation)).ToArray();
    }

    [Fact]
    public async Task PassingPlaneValidationDoesNotEraseAWeakOrUnknownIntrinsicPoseRecord()
    {
        var temp = Directory.CreateTempSubdirectory("vf-pose-review-");
        try
        {
            var file = Path.Combine(temp.FullName, "plane.json");
            var intrinsicFile = Path.Combine(temp.FullName, "camera.json");
            using var builder = new ImageFrameBuilder(960, 720, PixelFormat.Mono8);
            using var image = builder.Build();
            foreach (var angle in new double?[] { null, .618, 4.9999, 5, 25 })
            {
                var camera = Camera(angle: angle);
                Assert.Equal(Camera().GeometryId, camera.GeometryId);
                CameraCalibrationStore.Save(intrinsicFile, camera);
                var points = NinePoints(camera);
                var fit = PlanarCalibration.Solve(camera, "base", 30, points, .02);
                Assert.True(fit.Passed);
                fit.Map.Save(file);
                async Task<NodeOutput> Load(IExecutableNode node, string path, bool strict)
                {
                    var args = JsonDefaults.Element(new { Path = path, RequirePoseCoverage = strict });
                    var spec = new NodeSpecification("load", node.Descriptor.TypeId, "load", args);
                    return await node.ExecuteAsync(new(spec, new Dictionary<string, object>(), temp.FullName), default);
                }
                var intrinsics = await Load(new LoadCameraCalibrationNode(), intrinsicFile, false);
                var plane = await Load(new LoadPlanarCalibrationNode(), file, false);
                var map = Assert.IsType<PlanarCalibration>(plane.Values["PlaneCalibration"]);
                Assert.Equal(angle, map.IntrinsicsMaximumViewNormalAngle);
                var target = points[7].Pixel;
                var inputs = new Dictionary<string, object>
                    { ["Image"] = image, ["PlaneCalibration"] = map, ["PixelU"] = target.X, ["PixelV"] = target.Y };
                var spec = new NodeSpecification("project", "PixelToCalibratedPlane", "project", JsonDefaults.Element(new { }));
                var output = await new PixelToCalibratedPlaneNode().ExecuteAsync(new(spec, inputs, temp.FullName), default);
                Assert.Equal(true, output.Values["Found"]);
                Assert.Equal(0, (double)output.Values["BaseXmm"], 3);
                var warnings = new[] { intrinsics, plane, output };
                if (angle is >= 5)
                {
                    Assert.All(warnings, x => Assert.False(x.Values.ContainsKey("CalibrationWarning")));
                    await Load(new LoadCameraCalibrationNode(), intrinsicFile, true);
                    await Load(new LoadPlanarCalibrationNode(), file, true);
                }
                else
                {
                    Assert.All(warnings, x => Assert.Contains(angle == null ? "未知" : "离线试算",
                        Assert.IsType<string>(x.Values["CalibrationWarning"])));
                    await Assert.ThrowsAsync<InvalidDataException>(() => Load(new LoadCameraCalibrationNode(), intrinsicFile, true));
                    await Assert.ThrowsAsync<InvalidDataException>(() => Load(new LoadPlanarCalibrationNode(), file, true));
                }
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task ObliqueDistortedPlaneUsesIndependentChecksAndTheSameRuntimePixelConvention()
    {
        var camera = Camera();
        var points = NinePoints(camera);
        var fit = PlanarCalibration.Solve(camera, "base", 121.25, points, .02);
        Assert.True(fit.Passed, $"Fit {fit.Fit.MaxMm:R} mm, held-out {fit.Validation.MaxMm:R} mm");
        Assert.Equal(6, fit.Fit.Checks.Count);
        Assert.Equal(3, fit.Validation.Checks.Count);
        Assert.InRange(fit.Validation.MaxMm, 0, .002);
        var expected = new Point2D(67, -39);
        var raw = Observe(expected, camera);
        Assert.True(fit.Map.TryProject(raw, out var actual));
        Assert.Equal(expected.X, actual.Xmm, 3);
        Assert.Equal(expected.Y, actual.Ymm, 3);
        var newHeight = fit.Map.WithOutputZ(-130);
        Assert.True(newHeight.TryProject(raw, out var adjusted));
        Assert.Equal(actual with { Zmm = -130 }, adjusted);
        Assert.True(newHeight.Verified);
        var wrongLens = PlanarCalibration.Solve(Camera(0), "base", 121.25, points, .02);
        Assert.False(wrongLens.Passed);
        Assert.False(fit.Map.TryProject(new(12, 15), out _));

        var temp = Directory.CreateTempSubdirectory("vf-plane-test-");
        try
        {
            var path = Path.Combine(temp.FullName, "四轴平面.json");
            fit.Map.Save(path);
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            Assert.Throws<InvalidDataException>(() => PlanarCalibration.Load(path, expectedSha256: new string('0', 64)));
            var map = PlanarCalibration.Load(path, expectedSha256: hash);
            Assert.Equal(camera.GeometryId, map.IntrinsicsFingerprint);
            Assert.True(map.TryProject(raw, out var restored));
            Assert.Equal(actual, restored);
            Assert.ThrowsAny<Exception>(() => EyeToHandCalibration.Load(path));

            using var builder = new ImageFrameBuilder(960, 720, PixelFormat.Mono8);
            using var image = builder.Build();
            using var wrongBuilder = new ImageFrameBuilder(960, 720, PixelFormat.Mono8, coordinateSpace: new("cropped", 0, 0));
            using var crop = wrongBuilder.Build();
            Assert.Throws<ArgumentException>(() => map.RequireOriginalImage(crop));
            using var smallBuilder = new ImageFrameBuilder(32, 32, PixelFormat.Mono8);
            using var small = smallBuilder.Build();
            Assert.Throws<ArgumentException>(() => map.RequireOriginalImage(small));

            var node = new PixelToCalibratedPlaneNode();
            var spec = new NodeSpecification("plane", "PixelToCalibratedPlane", "plane", JsonDefaults.Element(new PlanarProjectionOptions()));
            var inputs = new Dictionary<string, object>
                { ["Image"] = image, ["PlaneCalibration"] = map, ["PixelU"] = raw.X, ["PixelV"] = raw.Y };
            var output = await node.ExecuteAsync(new(spec, inputs, temp.FullName), default);
            Assert.Equal(actual.Xmm, output.Values["BaseXmm"]);
            Assert.Equal(actual.Ymm, output.Values["BaseYmm"]);
            Assert.Equal(121.25, output.Values["BaseZmm"]);
            inputs["PixelU"] = 0d;
            var outside = await node.ExecuteAsync(new(spec, inputs, temp.FullName), default);
            Assert.Equal(false, outside.Values["Found"]);
            Assert.False(outside.Values.ContainsKey("BaseXmm"));
            inputs.Remove("PixelV");
            await Assert.ThrowsAsync<ArgumentException>(() => node.ExecuteAsync(new(spec, inputs, temp.FullName), default).AsTask());
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void LoadingReplaysFitAndIndependentChecksAndChecksTheBoundaryOfOlderMaps()
    {
        var camera = Camera();
        var map = PlanarCalibration.Solve(camera, "base", -130, NinePoints(camera), .02).Map;
        var path = Path.GetTempFileName();
        try
        {
            map.Save(path);
            var original = JsonNode.Parse(File.ReadAllText(path))!;
            var changed = original.DeepClone();
            changed["Matrix"]![2] = 20;
            File.WriteAllText(path, changed.ToJsonString());
            Assert.Throws<InvalidDataException>(() => PlanarCalibration.Load(path));
            changed = original.DeepClone();
            changed["Validation"]!["Checks"]![0]!["SourcePixel"]!["X"] = 480;
            File.WriteAllText(path, changed.ToJsonString());
            Assert.Throws<InvalidDataException>(() => PlanarCalibration.Load(path));
            foreach (var key in new[] { "Fit", "Validation" })
                foreach (var point in original[key]!["Checks"]!.AsArray()) point!.AsObject().Remove("SourcePixel");
            File.WriteAllText(path, original.ToJsonString());
            Assert.True(PlanarCalibration.Load(path).Verified);
            original["Matrix"]![2] = 20;
            File.WriteAllText(path, original.ToJsonString());
            Assert.Throws<InvalidDataException>(() => PlanarCalibration.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(180, 0, -180)]
    [InlineData(540, 0, -180)]
    [InlineData(-180, 0, -180)]
    [InlineData(90, -270, -270)]
    [InlineData(-179, 179, 181)]
    [InlineData(179, -179, -181)]
    public void FourAxisOutputPreservesTheTaughtTurn(double angle, double reference, double expected) =>
        Assert.Equal(expected, ScaraPlaneCalibration.Wrap(angle, reference));

    [Fact]
    public void EccentricToolRotatesInBaseMillimetresThroughTenThousandDirectedPoses()
    {
        var camera = Camera();
        var map = PlanarCalibration.Solve(camera, "base", -130, NinePoints(camera), .02).Map;
        for (var i = 0; i < 10_000; i++)
        {
            var beta = i * 360d / 10_000;
            var a = beta * Math.PI / 180;
            var (sin, cos) = Math.SinCos(a);
            var center = new Point2D(30 + 9 * cos + 4 * sin, -20 + 9 * sin - 4 * cos);
            var head = new Point2D(center.X + 30 * sin, center.Y - 30 * cos);
            Assert.True(map.TryProjectHeading(Observe(center, camera), Observe(head, camera), out var product));
            Assert.True(map.TryLocateTool(product, 90, -210, new(9, -4), out var tool));
            Assert.Equal(30, tool.Position.Xmm, 3);
            Assert.Equal(-20, tool.Position.Ymm, 3);
            Assert.Equal(-130, tool.Position.Zmm);
            Assert.True(tool.AngleDegrees >= -390 && tool.AngleDegrees < -30);
            Assert.InRange(Math.Abs(ScaraPlaneCalibration.Wrap(tool.AngleDegrees - beta)), 0, .001);
        }
    }

    [Fact]
    public async Task FourAxisNodeRejectsStaleAndInvalidMatchesAndDoesNotDisplaceAHeadinglessPoint()
    {
        var camera = Camera();
        var map = PlanarCalibration.Solve(camera, "base", -130, NinePoints(camera), .02).Map;
        using var builder = new ImageFrameBuilder(960, 720, PixelFormat.Mono8);
        using var image = builder.Build();
        var center = Observe(new(40, 20), camera);
        var head = Observe(new(40, 60), camera);
        var match = new TemplateMatchResult(true, .92, center.X, center.Y, 0, 1,
            new(center.X, center.Y, 36, 24), TimeSpan.Zero) { FrameId = image.FrameId };
        var options = new PlanarProjectionOptions
        {
            ProductHeadingOffsetX = head.X - center.X, ProductHeadingOffsetY = head.Y - center.Y,
            RobotAngleReferenceDegrees = -270, AxisToCenterXmm = 5, AxisToCenterYmm = -3
        };
        var node = new PixelToCalibratedPlaneNode();
        var inputs = new Dictionary<string, object> { ["Image"] = image, ["PlaneCalibration"] = map, ["MatchResult"] = match };
        async Task<NodeOutput> Run(PlanarProjectionOptions o) => await node.ExecuteAsync(new(new("plane",
            "PixelToCalibratedPlane", "plane", JsonDefaults.Element(o)), inputs, "."), default);
        static void Missing(NodeOutput output)
        {
            Assert.False((bool)output.Values["Found"]);
            Assert.False(string.IsNullOrWhiteSpace((string)output.Values["Reason"]));
            Assert.DoesNotContain(output.Values.Keys, key => key.StartsWith("Base", StringComparison.Ordinal));
        }
        var success = await Run(options);
        Assert.Equal(-270, (double)success.Values["BaseRDegrees"], 3);
        Assert.Equal(37, (double)success.Values["BaseXmm"], 3);
        Assert.Equal(15, (double)success.Values["BaseYmm"], 3);
        Missing(await Run(options with { AxisToCenterXmm = 500 }));
        Missing(await Run(options with { ProductHeadingOffsetX = 0, ProductHeadingOffsetY = 1 }));
        inputs["MatchResult"] = match with { Score = .86 };
        var oldScore = await Run(options);
        Missing(oldScore);
        Assert.Contains("旧方案", (string)oldScore.Values["Reason"]);
        Assert.True((bool)(await Run(options with { MinimumProductScore = .85 })).Values["Found"]);
        inputs["MatchResult"] = match with { Scale = -1 };
        Missing(await Run(options));
        inputs["MatchResult"] = match with { Score = double.NaN };
        Missing(await Run(options));
        inputs["MatchResult"] = match with { MatchedRegion = match.MatchedRegion! with { SourceFrameId = Guid.NewGuid() } };
        await Assert.ThrowsAsync<ArgumentException>(() => Run(options));
        inputs.Remove("MatchResult");
        inputs["PixelU"] = center.X;
        inputs["PixelV"] = center.Y;
        Missing(await Run(options));
    }

    [Fact]
    public void BadCheckIdentifiesItsRowAndCannotAffectTheFit()
    {
        var camera = Camera();
        var points = NinePoints(camera);
        var valid = PlanarCalibration.Solve(camera, "base", 80, points, .15);
        var suspect = points[^1];
        points[^1] = suspect with { BaseXY = new(suspect.BaseXY.X + 23, suspect.BaseXY.Y) };
        var failed = PlanarCalibration.Solve(camera, "base", 80, points, .15);
        Assert.False(failed.Passed);
        Assert.Equal(valid.Fit.Checks, failed.Fit.Checks);
        var problem = Assert.Single(failed.Validation.Checks, row => row.ErrorMm > .15);
        Assert.Equal(suspect.Id, problem.Id);
        Assert.Equal(23, problem.ErrorMm, 3);
        Assert.Throws<InvalidOperationException>(() => failed.Map.Save("unused.json"));
        Assert.False(PlanarCalibration.Solve(camera, "base", 80, points[..6], .15).Passed);
        var duplicates = points[..];
        duplicates[8] = duplicates[8] with { Pixel = duplicates[0].Pixel };
        Assert.Contains("P01 和 P09", Assert.Throws<ArgumentException>(() =>
            PlanarCalibration.Solve(camera, "base", 80, duplicates, .15)).Message);
        var line = Enumerable.Range(0, 5).Select(i =>
        {
            var xy = new Point2D(i * 22, i * 11);
            return new PlaneCorrespondence($"line-{i}", Observe(xy, camera), xy, CalibrationGroup.Fit);
        }).ToArray();
        Assert.Contains("另一侧", Assert.Throws<ArgumentException>(() =>
            PlanarCalibration.Solve(camera, "base", 80, line, .15)).Message);
    }

    [Fact]
    public async Task FixtureProjectsMatchedProductCenterAndDirectedRobotAngleFromTheSameFrame()
    {
        var camera = Camera();
        var map = PlanarCalibration.Solve(camera, "base", -130, NinePoints(camera), .02).Map;
        using var builder = new ImageFrameBuilder(960, 720, PixelFormat.Mono8);
        using var image = builder.Build();
        var center = Observe(new(48, -32), camera);
        var head = Observe(new(20, 25), camera);
        var match = new TemplateMatchResult(true, .9, 550, 400, -127, 1.03,
            new(550, 400, 36, 24, -127), TimeSpan.Zero) { FrameId = image.FrameId };
        Point2D TemplateOffset(Point2D point)
        {
            var angle = match.AngleDegrees * Math.PI / 180;
            var x = (point.X - match.CenterX) / match.Scale;
            var y = (point.Y - match.CenterY) / match.Scale;
            return new(Math.Cos(angle) * x + Math.Sin(angle) * y, -Math.Sin(angle) * x + Math.Cos(angle) * y);
        }
        var centerOffset = TemplateOffset(center);
        var headOffset = TemplateOffset(head);
        var spec = new NodeSpecification("plane", "PixelToCalibratedPlane", "plane", JsonDefaults.Element(new PlanarProjectionOptions
        {
            ProductCenterOffsetX = centerOffset.X, ProductCenterOffsetY = centerOffset.Y,
            ProductHeadingOffsetX = headOffset.X, ProductHeadingOffsetY = headOffset.Y, RobotAngleOffsetDegrees = 95,
            MinimumProductScore = .9
        }));
        var inputs = new Dictionary<string, object> { ["Image"] = image, ["PlaneCalibration"] = map, ["MatchResult"] = match };
        var node = new PixelToCalibratedPlaneNode();
        var result = await node.ExecuteAsync(new(spec, inputs, "."), default);
        Assert.Equal(true, result.Values["Found"]);
        Assert.Equal(48, (double)result.Values["BaseXmm"], 3);
        Assert.Equal(-32, (double)result.Values["BaseYmm"], 3);
        Assert.Equal(-130d, result.Values["BaseZmm"]);
        var expected = Math.IEEERemainder(Math.Atan2(57, -28) * 180 / Math.PI + 95, 360);
        Assert.Equal(expected, (double)result.Values["BaseRDegrees"], 3);

        inputs["MatchResult"] = match with { FrameId = Guid.NewGuid() };
        await Assert.ThrowsAsync<ArgumentException>(() => node.ExecuteAsync(new(spec, inputs, "."), default).AsTask());
        inputs["MatchResult"] = match with { Success = false };
        var missing = await node.ExecuteAsync(new(spec, inputs, "."), default);
        Assert.Equal(false, missing.Values["Found"]);
        Assert.False(missing.Values.ContainsKey("BaseRDegrees"));
        inputs["MatchResult"] = match with { CenterX = 50, CenterY = 40 };
        var outside = await node.ExecuteAsync(new(spec, inputs, "."), default);
        Assert.Equal(false, outside.Values["Found"]);
    }

    [Fact]
    public void SingleAxisMotionCanSupplyPlanePointsButThreeDimensionalHandEyeStillRejectsIt()
    {
        var camera = Camera();
        var points = NinePoints(camera);
        var views = points.Select((p, i) =>
        {
            var a = i * .16;
            var c = Math.Cos(a);
            var s = Math.Sin(a);
            var pose = RigidCalibrationPose.Read([[c, -s, 0, p.BaseXY.X / 1000], [s, c, 0, p.BaseXY.Y / 1000],
                [0, 0, 1, .10], [0, 0, 0, 1]]);
            var observation = new BoardObservation(Guid.NewGuid(), camera.Width, camera.Height, new(), new([], "image"));
            return new HandEyeSample($"view-{p.Id}.png", observation, BoardOrientation.Detected, pose, p.Group, true);
        }).ToArray();
        Assert.False(HandEyeCalibrationSolver.HasDiverseRotation(views[..6].Select(v => v.BaseFromEnd).ToArray()));
        Assert.Contains("两个非平行旋转轴", Assert.Throws<ArgumentException>(() =>
            HandEyeCalibrationSolver.Solve(views, camera, new())).Message);
        var correspondences = views.Select((view, i) =>
        {
            var origin = view.BaseFromEnd.Map(0, 0, 0);
            return points[i] with { BaseXY = new(origin.X * 1000, origin.Y * 1000) };
        }).ToArray();
        Assert.True(PlanarCalibration.Solve(camera, "base", 100, correspondences, .02).Passed);
    }
}

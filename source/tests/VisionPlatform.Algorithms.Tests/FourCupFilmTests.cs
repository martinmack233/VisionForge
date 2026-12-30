using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Algorithms.Transforms;
using VisionPlatform.Plugins.Builtin;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class FourCupFilmTests
{
    private static readonly CameraCalibrationResource Camera = new(1, CameraCalibrationResource.PinholeModel,
        3072, 2048, 6000, 6000, 1536, 1024, [0, 0, 0, 0, 0], new("Camera", "Lens", "Test"));

    private static EyeToHandCalibration Extrinsics(double k1 = 0)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                {"schema_version":1,"validation_passed":true,"parent_frame":"base","child_frame":"camera_optical",
                 "translation_unit":"m","image_width":3072,"image_height":2048,"distortion":[0,0,0,0,0],
                 "base_T_camera":[[0,1,0,0.1],[1,0,0,-0.2],[0,0,-1,0.5],[0,0,0,1]],
                 "camera_matrix":[[6000,0,1536],[0,6000,1024],[0,0,1]]}
                """.Replace("[0,0,0,0,0]", FormattableString.Invariant($"[{k1:R},0,0,0,0]")));
            return EyeToHandCalibration.Load(file);
        }
        finally { File.Delete(file); }
    }

    private static ImageFrame Frame(bool left, bool right)
    {
        using var builder = new ImageFrameBuilder(3072, 2048, PixelFormat.Mono8);
        for (var y = 0; y < 2048; y++)
        {
            var row = builder.GetRowSpan(y);
            row.Fill(255);
            var distance = Math.Abs(y - 1024);
            if (distance <= 400) row.Slice(736, 1600).Clear();
            if (distance <= 125)
            {
                if (left) row.Slice(536, 150).Clear();
                if (right) row.Slice(2386, 150).Clear();
            }
            if (distance <= 25)
            {
                if (left) row.Slice(166, 370).Clear();
                if (right) row.Slice(2536, 370).Clear();
            }
        }
        return builder.Build();
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(true, false, -1)]
    [InlineData(false, true, 1)]
    public async Task ArrowFollowsCableIndependentOfToolAngle(bool left, bool right, int sign)
    {
        using var image = Frame(left, right);
        var pixels = new RotatedRectRoi(1536, 1024, 1600, 800).Corners();
        var values = new Dictionary<string, object> {
            ["Image"] = image, ["Corners"] = new EdgePointSet(pixels),
            ["BaseCorners"] = new EdgePointSet(new RotatedRectRoi(0, 0, 160, 80).Corners(), "mm:base")
        };
        foreach (var offset in new[] { 0d, 180d })
        {
            var spec = new NodeSpecification("base", "FilmCablePose", "base", JsonDefaults.Element(
                new FilmCablePoseOptions { ExpectedBaseFrame = "base", RobotROffsetDegrees = offset }));
            var result = await new FilmCablePoseNode().ExecuteAsync(new(spec, values, "."), default);
            var arrow = (EdgePointSet)result.Values["CableArrow"];
            Assert.Equal(sign != 0, result.Values["Found"]);
            if (sign == 0) { Assert.Empty(arrow.Points); continue; }
            Assert.Equal(2, arrow.Points.Count);
            Assert.Equal(sign, Math.Sign(arrow.Points[1].X - arrow.Points[0].X));
            Assert.Equal(1024d, arrow.Points[1].Y, 6);
        }
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, true, null)]
    [InlineData(true, false, -269.5)]
    [InlineData(false, true, -89.5)]
    public async Task OnlyOneCableAllowsBaseCoordinates(bool left, bool right, double? angle)
    {
        using var image = Frame(left, right);
        var node = new FourCupFilmNode();
        var spec = new NodeSpecification("base", "FourCupFilm", "base", JsonDefaults.Element(
            new FourCupFilmOptions { PlaneZMm = -100, RobotROffsetDegrees = .5, ExpectedBaseFrame = "base" }));
        var inputs = new Dictionary<string, object> { ["Image"] = image, ["Calibration"] = Camera, ["Extrinsics"] = Extrinsics() };
        var absent = await node.ExecuteAsync(new(spec, inputs, "."), default);
        Assert.Equal("not_found", absent.Values["Reason"]);
        foreach (var roi in new[] { new RotatedRectRoi(1536, 1024, 1600, 800), new RotatedRectRoi(1536, 1024, 800, 1600, 90) })
        {
            inputs["TargetRoi"] = roi;
            var output = await node.ExecuteAsync(new(spec, inputs, "."), default);
            Assert.Equal(angle.HasValue, output.Values["Found"]);
            if (angle.HasValue)
            {
                Assert.Equal(100d, output.Values["BaseXmm"]);
                Assert.Equal(-200d, output.Values["BaseYmm"]);
                Assert.Equal(angle.Value, (double)output.Values["BaseRDegrees"], 5);
            }
            else
            {
                Assert.Equal("direction_unknown", output.Values["Reason"]);
                Assert.DoesNotContain(output.Values.Keys, key => key.StartsWith("Base"));
            }
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-.39, true)]
    public async Task PlaneReferencesDriveNativeTransformsWithoutDoubleCorrection(double k1, bool crop)
    {
        using var image = Frame(true, false);
        var camera = new CameraCalibrationResource(1, CameraCalibrationResource.PinholeModel,
            3072, 2048, 6000, 6000, 1536, 1024, [k1, 0, 0, 0, 0], Camera.Conditions);
        var geometry = CameraUndistortion.GetGeometry(image, camera, new() { Alpha = .8, CropValidRegion = crop });
        var ext = Extrinsics(k1);
        var spec = new NodeSpecification("plane", "PlaneReferences", "plane", JsonDefaults.Element(
            new PlaneReferenceOptions { PlaneZMm = -100, PixelsPerMm = 11, ExpectedBaseFrame = "base" }));
        var inputs = new Dictionary<string, object> { ["Geometry"] = geometry, ["Extrinsics"] = ext };
        var result = await new PlaneReferencesNode().ExecuteAsync(new(spec, inputs, "."), default);
        var view = (EdgePointSet)result.Values["TopView"];
        var toView = MatrixGeometryProcessor.Estimate((EdgePointSet)result.Values["Corrected"], view,
            GeometricTransformKind.Perspective).Transform;
        var toBase = MatrixGeometryProcessor.Estimate(view, (EdgePointSet)result.Values["BaseMm"],
            GeometricTransformKind.Affine).Transform;
        foreach (var point in new[] { new Point2D(1536,1024), new Point2D(281,413), new Point2D(2241,886) })
        {
            var pixel = CameraUndistortion.Points(new EdgePointSet([point]), geometry).Points[0];
            var mapped = toBase.Map(toView.Map(pixel));
            var reference = ext.IntersectBasePlaneMetres(point, -.1);
            Assert.InRange(Math.Abs(mapped.X - reference.X*1000), 0, .0001);
            Assert.InRange(Math.Abs(mapped.Y - reference.Y*1000), 0, .0001);
        }
        Assert.Throws<InvalidOperationException>(() => ext.IntersectCorrectedPlaneMetres(geometry, new(0,0), .6));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FourNativeFitsHandleRotatedRectangleAndMissingSide(bool complete)
    {
        var expected = new RotatedRectRoi(810, 512, 640, 220, -37, "view");
        var corners = expected.Corners();
        var inputs = new Dictionary<string,object>();
        var names = new[] { "Top", "Right", "Bottom", "Left" };
        for (int i = 0; i < 4; i++)
        {
            var spec = new NodeSpecification(names[i], "LineFit", names[i], JsonDefaults.Element(new LineFitOptions()));
            var points = new EdgePointSet(!complete && i == 2 ? [] : [corners[i], corners[(i+1)%4]], "view");
            var fit = await new LineFitNode().ExecuteAsync(new(spec, new Dictionary<string,object> { ["Points"] = points }, "."), default);
            inputs[names[i]] = fit.Values["Fit"];
        }
        var box = new NodeSpecification("box", "RectangleFromLines", "box", JsonDefaults.Element(new RectangleLinesOptions()));
        var result = await new RectangleFromLinesNode().ExecuteAsync(new(box, inputs, "."), default);
        Assert.Equal(complete, result.Values["Found"]);
        if (!complete)
        {
            Assert.Empty(((EdgePointSet)result.Values["Corners"]).Points);
            Assert.False(result.Values.ContainsKey("ROI"));
            return;
        }
        var roi = (RotatedRectRoi)result.Values["ROI"];
        Assert.Equal(expected.CenterX, roi.CenterX, 4);
        Assert.Equal(expected.CenterY, roi.CenterY, 4);
        Assert.Equal(expected.AngleDegrees, roi.AngleDegrees, 4);
    }
    [Fact]
    public void RejectsMismatchedGeometryAndCalibration()
    {
        using var image = Frame(false, true);
        var ext = Extrinsics();
        var roi = new RotatedRectRoi(1536, 1024, 1600, 800);
        Assert.Throws<ArgumentException>(() => FourCupFilm.Locate(image, roi with { CoordinateSpaceId = "crop" }, Camera, ext, -100, 0));
        Assert.Throws<ArgumentException>(() => FourCupFilm.Locate(image, roi with { SourceFrameId = Guid.NewGuid() }, Camera, ext, -100, 0));
        Assert.Throws<ArgumentException>(() => FourCupFilm.ToolAngle(0, 0, 10));
        Assert.Throws<ArgumentException>(() => FourCupFilm.ToolAngle(1, 0, double.NaN));
        var different = new CameraCalibrationResource(1, CameraCalibrationResource.PinholeModel, 3072, 2048,
            5000, 5000, 1536, 1024, [0, 0, 0, 0, 0], Camera.Conditions);
        Assert.Throws<InvalidDataException>(() => FourCupFilm.Locate(image, roi, different, ext, -100, 0));
        Assert.Null(FourCupFilm.Locate(image, roi with { Width = 1200 }, Camera, ext, -100, 0));
    }
}

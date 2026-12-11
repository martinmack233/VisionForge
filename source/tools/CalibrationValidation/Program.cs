using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;

if (args.Length != 3) throw new ArgumentException("Usage: CalibrationValidation <source|published> <fixture-root-or-install-dir> <new-output-dir>");
var root = Path.GetFullPath(args[1]);
string? published = null;
if (args[0] == "published")
{
    published = root;
    var nativePath = Path.Combine(root, "OpenCvSharpExtern.dll");
    var native = NativeLibrary.Load(nativePath);
    Console.WriteLine("Native: " + nativePath);
    AssemblyLoadContext.Default.Resolving += (context, assembly) =>
    {
        var file = Path.Combine(root, assembly.Name + ".dll");
        return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
    };
}
else if (args[0] != "source") throw new ArgumentException("Mode must be source or published.");
var fixtures = published is null ? root : Path.Combine(root, "Examples", "calibration-workbench", "validation-066");
Acceptance.Run(fixtures, Path.GetFullPath(args[2]), published);

internal static class Acceptance
{
    private sealed record Photo(string Name, BoardObservation Observation, BoardOrientation Orientation, CalibrationGroup Group, JsonElement Reference);
    private sealed record Batch(BoardDetectionOptions Board, RobotPoseConvention Convention, Photo[] Photos, RigidCalibrationPose Truth);

    public static void Run(string fixture, string output, string? published)
    {
        if (Directory.Exists(output)) throw new IOException("Choose a new evidence folder.");
        Directory.CreateDirectory(output);
        var reports = new List<object>();
        var lines = new List<string>
        {
            "Pattern,Intrinsics,ARmsPx,TranslationTruthMm,RotationTruthDeg,XBiasMm,YBiasMm,ZBiasMm,XRmsMm,YRmsMm,ZRmsMm,DistanceRmsMm,DistanceMaxMm,CPoints"
        };
        var app = typeof(OpenCvSharp.Cv2).Assembly.Location;
        Console.WriteLine($"OpenCV {OpenCvSharp.Cv2.GetVersionString()} / {app}");
        if (published is not null && (Path.GetDirectoryName(app) != published || Path.GetDirectoryName(typeof(CameraPointToBaseNode).Assembly.Location) != published))
            throw new InvalidOperationException("Managed binaries loaded outside the publication directory.");
        foreach (var pattern in Directory.EnumerateDirectories(fixture).Order())
        {
            var tag = Path.GetFileName(pattern);
            var folder = Directory.CreateDirectory(Path.Combine(output, tag)).FullName;
            var a = Read(Path.Combine(pattern, "A"));
            var b = Read(Path.Combine(pattern, "B"));
            var c = Read(Path.Combine(pattern, "C"));
            var files = a.Photos.Concat(b.Photos).Concat(c.Photos).Select(p => p.Name).ToArray();
            if (files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length) throw new InvalidDataException("Validation batches overlap.");
            var known = CameraCalibrationStore.Load(Path.Combine(pattern, "A", "intrinsics.json"));
            var fitted = CameraCalibrationSolver.Solve(a.Photos.Select(p => new CalibrationCapture(p.Name, p.Observation)).ToArray(), known.Conditions);
            var stored = Path.Combine(folder, "A-intrinsics.json");
            CameraCalibrationStore.Save(stored, fitted.Calibration);
            var estimated = CameraCalibrationStore.Load(stored);
            var bDirectory = Path.Combine(pattern, "B");
            var bPoses = RobotPoseFile.Load(Path.Combine(bDirectory, "poses.json"), b.Convention);
            var views = b.Photos.Select(p => new HandEyeSample(p.Name, p.Observation, p.Orientation,
                bPoses[p.Name].BaseFromEnd!, p.Group, true)).ToArray();
            foreach (var (label, intrinsics) in new[] { ("known", known), ("estimated", estimated) })
            {
                var limit = new HandEyeLimits(1.0, 6.0, 1.5);
                var result = HandEyeCalibrationSolver.Solve(views, intrinsics, limit);
                if (!result.Passed || result.Validation.Count != 4) throw new InvalidOperationException(tag + " " + label + ": B verification failed.");
                var resourcePath = Path.Combine(folder, label + "-base_T_camera.json");
                EyeToHandCalibration.Save(resourcePath, result, intrinsics, b.Convention, b.Board, "Synthetic A/B/C dataset", []);
                var loaded = new LoadEyeToHandCalibrationNode().ExecuteAsync(
                    new NodeExecutionContext(new("load", "LoadEyeToHandCalibration", "Load", JsonDefaults.Element(new EyeToHandResourceOptions { Path = resourcePath })),
                        new Dictionary<string, object>(), folder), default).Result.Values["Extrinsics"];
                var errors = new List<Error>();
                var points = c.Board.ObjectPoints(.001);
                foreach (var photo in c.Photos)
                {
                    // Compute C's camera-space point from detected pixels and the selected camera matrix.
                    // The independent generated base coordinate is read only after the published node has run.
                    var camera = HandEyeCalibrationSolver.EstimateBoardPose(photo.Observation, photo.Orientation, intrinsics).CameraFromBoard;
                    foreach (var check in photo.Reference.GetProperty("points").EnumerateArray())
                    {
                        var id = check.GetProperty("id").GetInt32();
                        var model = points[id];
                        var xyz = camera.Map(model.X, model.Y, model.Z);
                        var inputs = new Dictionary<string, object> { ["Extrinsics"] = loaded,
                            ["CameraX"] = xyz.X, ["CameraY"] = xyz.Y, ["CameraZ"] = xyz.Z };
                        var mapped = new CameraPointToBaseNode().ExecuteAsync(new NodeExecutionContext(
                            new("map", "CameraPointToBase", "Map", JsonDefaults.Element(new CameraPointToBaseOptions { InputUnit = CameraPointUnit.Metres })),
                            inputs, folder), default).Result.Values;
                        var truth = check.GetProperty("baseMm");
                        var dx = (double)mapped["BaseXmm"] - truth[0].GetDouble();
                        var dy = (double)mapped["BaseYmm"] - truth[1].GetDouble();
                        var dz = (double)mapped["BaseZmm"] - truth[2].GetDouble();
                        errors.Add(new(photo.Name, id, dx, dy, dz, Math.Sqrt(dx*dx + dy*dy + dz*dz)));
                    }
                }
                var translation = result.BaseFromCamera.TranslationDistanceMillimetres(b.Truth);
                var rotation = result.BaseFromCamera.RotationDistanceDegrees(b.Truth);
                var maximum = errors.Max(row => row.DistanceMm);
                if (translation > 6 || rotation > 1.5 || maximum > 12 || fitted.Calibration.ReprojectionRmsPixels > .75)
                    throw new InvalidOperationException(FormattableString.Invariant($"{tag}/{label}: {translation:F3} mm, {rotation:F3}°, max C {maximum:F3} mm."));
                double? rmsA = label == "estimated" ? fitted.Calibration.ReprojectionRmsPixels : null;
                var values = new { Pattern = tag, Intrinsics = label, ARmsPx = rmsA, TruthTranslationMm = translation, TruthRotationDegrees = rotation,
                    XBiasMm = errors.Average(e => e.XMm), YBiasMm = errors.Average(e => e.YMm), ZBiasMm = errors.Average(e => e.ZMm),
                    XRmsMm = Rms(errors.Select(e => e.XMm)), YRmsMm = Rms(errors.Select(e => e.YMm)), ZRmsMm = Rms(errors.Select(e => e.ZMm)),
                    DistanceRmsMm = Rms(errors.Select(e => e.DistanceMm)), DistanceMaxMm = maximum, CPoints = errors.Count, result.Fit, result.Validation, Points = errors };
                reports.Add(values);
                var row = FormattableString.Invariant($"{tag},{label},{rmsA:F5},{translation:F5},{rotation:F5},{values.XBiasMm:F5},{values.YBiasMm:F5},{values.ZBiasMm:F5},{values.XRmsMm:F5},{values.YRmsMm:F5},{values.ZRmsMm:F5},{values.DistanceRmsMm:F5},{maximum:F5},{errors.Count}");
                lines.Add(row); Console.WriteLine(row);
            }
        }
        File.WriteAllText(Path.Combine(output, "errors.json"), JsonSerializer.Serialize(reports, JsonDefaults.Options));
        File.WriteAllLines(Path.Combine(output, "errors.csv"), lines);
    }

    private static double Rms(IEnumerable<double> values) => Math.Sqrt(values.Average(value => value * value));

    private static Batch Read(string directory)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "review.json")));
        var record = json.RootElement;
        var board = record.GetProperty("board").Deserialize<BoardDetectionOptions>(JsonDefaults.Options)!;
        var convention = new RobotPoseConvention(Enum.Parse<RobotMatrixDirection>(record.GetProperty("matrixDirection").GetString()!),
            Enum.Parse<CalibrationLengthUnit>(record.GetProperty("lengthUnit").GetString()!), "base",
            Enum.Parse<RobotEndKind>(record.GetProperty("endKind").GetString()!), "end");
        var views = record.GetProperty("samples").EnumerateArray().Select(row =>
        {
            var name = row.GetProperty("image").GetString()!;
            using var image = ImageFile.Load(Path.Combine(directory, name));
            var observation = CameraCalibrationSolver.Detect(image, board);
            if (!observation.Found) throw new InvalidOperationException($"{directory}/{name}: {observation.Diagnostic}");
            var origin = row.GetProperty("origin");
            var orientation = board.Orientations().MinBy(option =>
            {
                var p = observation.Corners.Points[board.DetectionIndex(0, option)];
                return Math.Pow(p.X - origin[0].GetDouble(), 2) + Math.Pow(p.Y - origin[1].GetDouble(), 2);
            });
            var leading = observation.OrderedPoints(orientation)[0];
            if (Math.Abs(leading.X - origin[0].GetDouble()) + Math.Abs(leading.Y - origin[1].GetDouble()) > 3)
                throw new InvalidOperationException($"{directory}/{name}: no matching physical orientation.");
            return new Photo(name, observation, orientation, Enum.Parse<CalibrationGroup>(row.GetProperty("group").GetString()!), row.Clone());
        }).ToArray();
        return new(board, convention, views, RigidCalibrationPose.Read(record.GetProperty("expectedBaseFromCamera").Deserialize<double[][]>()));
    }

    private sealed record Error(string Photo, int PointId, double XMm, double YMm, double ZMm, double DistanceMm);
}

using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Deployment;

namespace Ccd2;

internal static class FilmQualification
{
    public static async Task<(int Passed, int Total)> VerifyAsync(Func<string, string, Task<Result>> run, string root)
    {
        var tests = Files.Object(Files.Inside(root,"samples/reference.json"));
        int count = 0, passed = 0;
        foreach (var test in tests.GetProperty("cases").EnumerateArray())
        {
            var file = test.GetProperty("file").GetString()!;
            var result = await run(file, Files.Inside(root, "samples/" + file));
            count++;
            if (test.GetProperty("found").GetBoolean() ?
                result.Found && result.RobotBaseMm is XY xy && result.RobotBaseRDegrees is double r &&
                Math.Abs(xy.X-test.GetProperty("x").GetDouble()) <= tests.GetProperty("xyToleranceMm").GetDouble() &&
                Math.Abs(xy.Y-test.GetProperty("y").GetDouble()) <= tests.GetProperty("xyToleranceMm").GetDouble() &&
                Math.Abs(r-test.GetProperty("r").GetDouble()) <= tests.GetProperty("rToleranceDeg").GetDouble()
                : !result.Found && result.RobotBaseMm == null && result.RobotBaseRDegrees == null &&
                    result.Reason == test.GetProperty("reason").GetString()) passed++;
        }
        return (passed,count);
    }

    public static async Task VerifyDraftAsync(RecipeSnapshot snapshot, string root, CancellationToken ct)
    {
        var fixture = Calibration.Load(Path.Combine(root,"samples","test-calibration"), true);
        if (fixture.Mode != "test") throw new InvalidDataException("测试标定缺少隔离标志。");
        // No host buffers, outputs or actuators are reachable from qualification.
        await using (var test = new Engine(snapshot.Project, fixture))
        {
            var (passed,total) = await VerifyAsync(async (_, file) =>
            {
                ct.ThrowIfCancellationRequested();
                using var frame = ImageFile.LoadBounded(file, null, Files.Pixels);
                return await test.Process(frame, null, ct);
            }, root);
            if (total < 8 || passed != total)
                throw new InvalidDataException($"定位标样复验未通过 / Film reference check: {passed}/{total}");
        }
    }

    public static async Task<Engine> PrepareAsync(RecipeSnapshot snapshot, Calibration site, string root, CancellationToken ct)
    {
        await VerifyDraftAsync(snapshot, root, ct);
        var production = new Engine(snapshot.Project, site);
        try
        {
            using var blank = FrameFactory.CopyFrom(new byte[Files.Pixels], Files.Width, Files.Height,
                VisionPlatform.Contracts.Images.PixelFormat.Mono8, Files.Width);
            var warm = await production.Process(blank, null, ct);
            if (warm.Found || warm.Status != "not_found")
                throw new InvalidDataException("空图预热未通过 / Blank frame warm-up: " + warm.Reason);
            return production;
        }
        catch { await production.DisposeAsync(); throw; }
    }
}

"""Compare the user's original ColorMath source with the port using the same synthetic observations."""
import argparse
import hashlib
from pathlib import Path
import subprocess
import tempfile
from xml.sax.saxutils import quoteattr


PROBE = r'''
using System.Text.Json;
using ColorCheckerCcmCs;
using VisionPlatform.Algorithms.ColorCalibration;

var example = args[0];
var referencesPath = Path.Combine(example, "reference-fit.json");
using var referenceJson = JsonDocument.Parse(File.ReadAllBytes(referencesPath));
var targetRgb = referenceJson.RootElement.GetProperty("patches").EnumerateArray()
    .Select(p => new Vec3(p[0].GetDouble(), p[1].GetDouble(), p[2].GetDouble())).ToArray();
for (var i = 0; i < targetRgb.Length; i++)
{
    ColorMath.ReferenceSrgb[i] = targetRgb[i];
    ColorMath.ReferenceLab[i] = ColorMath.SrgbToLab(targetRgb[i]);
}
var captured = Enumerable.Range(0, 24).Select(i =>
    new Vec3(32 + (37 * i + 11) % 183, 32 + (71 * i + 83) % 183, 32 + (53 * i + 29) % 183)).ToList();
var newInput = captured.Select(p => new ColorRgb(p.R, p.G, p.B)).ToArray();
var reference = await ColorCalibrationFiles.LoadReferenceAsync(referencesPath);
foreach (var preserve in new[] { false, true })
{
    var original = ColorMath.SolveCcm(captured, preserve);
    var revised = ColorCcmMath.SolveCcm(newInput, reference.Lab, preserve, default);
    var matrixDelta = original.Cast<double>().Zip(revised.Cast<double>(), (a, b) => Math.Abs(a - b)).Max();
    var rgbDelta = 0d;
    var deltaE94Difference = 0d;
    for (var i = 0; i < 24; i++)
    {
        var originalColor = ColorMath.ApplyCcm(original, captured[i]);
        var revisedColor = ColorCcmMath.ApplyCcm(revised, newInput[i]);
        rgbDelta = Math.Max(rgbDelta, new[] { Math.Abs(originalColor.R - revisedColor.R),
            Math.Abs(originalColor.G - revisedColor.G), Math.Abs(originalColor.B - revisedColor.B) }.Max());
        var before = ColorMath.DeltaE94(ColorMath.ReferenceLab[i], ColorMath.SrgbToLab(originalColor));
        var after = ColorCcmMath.DeltaE94(reference.Lab[i], ColorCcmMath.SrgbToLab(revisedColor));
        deltaE94Difference = Math.Max(deltaE94Difference, Math.Abs(before - after));
    }
    Console.WriteLine($"PreserveWhiteBalance={preserve}, max(|CCM delta|)={matrixDelta:G10}, max(|sRGB delta|)={rgbDelta:G10}, max(|DeltaE94 delta|)={deltaE94Difference:G10}");
    if (!double.IsFinite(matrixDelta) || matrixDelta > 1e-10 || rgbDelta > 1e-8 || deltaE94Difference > 1e-8)
        Environment.ExitCode = 1;
}
'''


def compare(original, dotnet):
    root = Path(__file__).resolve().parents[2]
    raw = original.read_bytes()
    print(f"Program.cs SHA-256: {hashlib.sha256(raw).hexdigest()}", flush=True)
    source = raw.decode("utf-8-sig")
    types = source[source.index("    internal struct Vec3"):source.index("    internal sealed class CalcResult")]
    math = source[source.index("    internal static class ColorMath"):source.index("    internal static class ImageProcessor")]
    algorithm = root / "src/VisionPlatform.Algorithms/VisionPlatform.Algorithms.csproj"
    with tempfile.TemporaryDirectory(prefix="visionforge-ccm-parity-") as working_directory:
        work = Path(working_directory)
        (work / "Original.cs").write_text(
            "using System;\nusing System.Collections.Generic;\nusing System.Linq;\nnamespace ColorCheckerCcmCs\n{\n" + types + math + "\n}\n",
            encoding="utf-8",
        )
        (work / "Program.cs").write_text(PROBE, encoding="utf-8")
        project = work / "Parity.csproj"
        project.write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
            '<TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>'
            '<PlatformTarget>x64</PlatformTarget></PropertyGroup><ItemGroup>'
            f"<ProjectReference Include={quoteattr(str(algorithm))}/>"
            "</ItemGroup></Project>",
            encoding="utf-8",
        )
        subprocess.run([dotnet, "run", "--project", str(project), "-c", "Release", "-r", "win-x64",
                        "--", str(root / "Examples/calibration-color")], cwd=root, check=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("original_program_cs", type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    arguments = parser.parse_args()
    compare(arguments.original_program_cs, arguments.dotnet)

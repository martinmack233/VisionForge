using System.Globalization;

namespace VisionPlatform.Plugins.Builtin;

public static class SegmentMap
{
    public static bool Applies(string projectPath, IEnumerable<string> nodeIds) =>
        File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectPath))!, "segments.csv")) &&
        new[] { "reg", "scan", "quality", "count", "ng", "decision" }.All(nodeIds.ToHashSet(StringComparer.Ordinal).Contains);

    public static (string Side, string Zone)[] Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 1048576 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Invalid segment map.");
        var rows = File.ReadAllLines(path);
        if (rows.Length is < 2 or > 10001 || rows[0] != "index,limit,zone,x,y,width_px,height_px,angle_deg")
            throw new InvalidDataException("Unexpected segment table header or row count.");
        return rows.Skip(1).Select((line, i) =>
        {
            var c = line.Split(',');
            if (c.Length != 8 || c[0] != i.ToString(CultureInfo.InvariantCulture) ||
                c[1] is not ("OUT" or "IN") || c[2].Length is < 1 or > 32 ||
                c[2].Any(ch => !char.IsAsciiLetterUpper(ch) && !char.IsAsciiDigit(ch)) ||
                c.Skip(3).Any(s => s.Length is < 1 or > 32 || !s.All(char.IsAscii) ||
                    !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v)))
                throw new InvalidDataException($"Invalid segment row {i}.");
            return (c[1], c[2]);
        }).ToArray();
    }
}

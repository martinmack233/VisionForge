using System.Globalization;
using System.IO;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.AI;

internal static class YoloImagePlan
{
    private static string T(string key) => UiText.Current[key];
    internal sealed class Batch
    {
        private readonly Dictionary<(int Width, int Height), string> _sizes = new();
        internal (int Width, int Height)? Largest { get; private set; }
        internal int Count { get; private set; }
        internal int Oversize { get; private set; }
        internal int Unverified { get; private set; }
        private string _unverified = "";

        internal void Skip(string path)
        {
            if (Unverified++ == 0) _unverified = Path.GetFileName(path);
        }

        internal void Include((int Width, int Height) size, string path)
        {
            Count++;
            long pixels = (long)size.Width * size.Height;
            if (pixels > 25_000_000) Oversize++;
            if (Largest is not { } previous || pixels > (long)previous.Width * previous.Height)
                Largest = size;
            _sizes.TryAdd(size, Path.GetFileName(path));
        }

        // A narrow line scan can need more tiles than the image with the most pixels.
        internal string BlockingReason(bool tiled, string width, string height, string overlap)
        {
            if (Largest is not { } largest) return "";
            if ((long)largest.Width * largest.Height > 400_000_000)
                return string.Format(T("AiBatchTooLarge"), _sizes[largest]);
            if (!tiled) return Oversize == 0 ? "" : string.Format(T("AiBatchNeedTiles"), Oversize, _sizes[largest]);
            if (!TryTileOptions(width, height, overlap, out var options)) return T("AiSizeInvalid");
            foreach (var (size, file) in _sizes)
                if (TileCount(size.Width, size.Height, options.Width, options.Height, options.Overlap) > 250_000)
                    return file + " · " + T("AiSizeTileLimit");
            return "";
        }

        internal string Summary(bool tiled, string width, string height, string overlap)
        {
            var result = string.Format(T("AiBatchCount"), Count, Oversize);
            if (Unverified > 0) result += "\n" + string.Format(T("AiBatchSkipped"), Unverified, _unverified);
            if (Largest is not { } largest) return result + "\n" + T("AiBatchEmpty");
            var reason = BlockingReason(tiled, width, height, overlap);
            if (reason.Length > 0) result += "\n" + reason;
            return result + "\n" + _sizes[largest] + " · " + Describe(largest, true, tiled, width, height, overlap, workspace:true);
        }
    }

    internal static Batch Scan(string paths, CancellationToken token, IProgress<int>? progress = null)
    {
        var batch = new Batch();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        token.ThrowIfCancellationRequested();
        foreach (var path in paths.Split(['\r','\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal))
                {
                    batch.Skip(path);
                    continue;
                }
                bool directory = Directory.Exists(path);
                IEnumerable<string> files = directory ?
                    Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories=true,
                        AttributesToSkip=FileAttributes.ReparsePoint, IgnoreInaccessible=false }) : [path];
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    if (Path.GetExtension(file).ToLowerInvariant() is not (".bmp" or ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff"))
                    {
                        if (!directory) batch.Skip(file);
                        continue;
                    }
                    if (!seen.Add(Path.GetFullPath(file))) continue;
                    if (Read(file, token) is { } size) batch.Include(size, file);
                    else batch.Skip(file);
                    if (clock.ElapsedMilliseconds < 350) continue;
                    progress?.Report(seen.Count);
                    clock.Restart();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { batch.Skip(path); }
        }
        return batch;
    }

    internal static (int Width, int Height)? Read(string path, CancellationToken token = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path)) return ImageFile.ReadDimensions(path, token);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException) { }
        return null;
    }

    private static bool TryTileOptions(string width, string height, string overlap,
        out (int Width, int Height, double Overlap) options)
    {
        options = default;
        if (!int.TryParse(width, out var tw) || tw is < 16 or > 8192 ||
            !int.TryParse(height, out var th) || th is < 16 or > 8192 ||
            !double.TryParse(overlap, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio) ||
            !double.IsFinite(ratio) || ratio is < 0 or > .99) return false;
        options = (tw, th, ratio);
        return true;
    }

    internal static long TileCount(int w, int h, int tw, int th, double overlap)
    {
        // Match YOLOStudio axis_positions including the extra tile flush with the far edge.
        long Count(int length, int tile)
        {
            var stride = Math.Max(1, (int)Math.Round(tile * (1 - overlap)));
            return 1 + (Math.Max(0L, (long)length - tile) + stride - 1) / stride;
        }
        return Count(w, tw) * Count(h, th);
    }

    internal static string Describe((int Width, int Height)? size, bool external, bool tiled,
        string tileWidth, string tileHeight, string overlap, bool workspace = false, int maxDet = 300)
    {
        var limit = T(workspace ? "AiSizeWorkspace" : external ? "AiSizeExternal" : "AiSizeNative");
        if (size is not { } s) return limit;
        var (w, h) = s;
        var pixels = (long)w * h;
        var result = $"{w} × {h} · {pixels / 1_000_000d:0.##} MP · {limit}";
        if (workspace && pixels > 400_000_000) return result;
        if (!workspace && pixels > 100_000_000) return result + "\n" + T("AiSizeCrop");
        if (!external) return result;
        if (!tiled && pixels <= 25_000_000) return result + "\n" + T("AiSizeWhole");
        if (!TryTileOptions(tileWidth, tileHeight, overlap, out var options))
            return result + "\n" + T("AiSizeInvalid");
        var (tw, th, ratio) = options;
        var count = TileCount(w, h, tw, th, ratio);
        var overBudget = workspace ? count > 250000 : count > 4096 || count > 1_000_000 / Math.Clamp(maxDet, 1, 10000);
        return result + "\n" + string.Format(T(tiled ? "AiSizeTiles" : "AiSizeEnableTiles"), tw, th, ratio, count)
            + (overBudget ? "\n" + T("AiSizeTileLimit") : "");
    }
}

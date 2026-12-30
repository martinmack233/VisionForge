using System.Text;
using System.Text.Json;
using VisionPlatform.Algorithms.Blob;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.AI.Inspection;

// Synthetic product and independent expected verdicts for the five cases in the stage 09 review.
public static class InspectionDemo
{
    public static ProjectDocument Graph(int minimum = 100) => new()
    {
        ProjectName = "DEMO · A + B",
        ProjectId = new Guid("42415e44-e042-44a9-ae24-55554cda5f09"),
        Nodes = [
            new("input","ImageInput","Input",JsonDefaults.Element(new ImageInputParameters { Path = "P04-A.png" })),
            new("detect","BlobDetection","Bright regions",JsonDefaults.Element(new BlobOptions{Threshold=180,MinArea=1})),
            new("filter","BlobFilter","Area",JsonDefaults.Element(new BlobFilterOptions
                {Area=new(){Enabled=true,Minimum=minimum}})),
            new("judge","ResultDecision","No defects",JsonDefaults.Element(new ResultDecisionParameters
                {MinimumBlobCount=0,MaximumBlobCount=0})),
            new("report","ResultDisplay","Result",JsonDefaults.Element(new ResultDisplayParameters()))],
        Connections = [
            new("input","Image","detect","Image"),new("detect","BlobResults","filter","BlobResults"),
            new("filter","BlobCount","judge","BlobCount"),new("judge","Decision","report","Decision")]
    };

    // Brushed plate with chamfered edges and four countersunk holes.
    // The texture stays below the detector threshold and is identical on each replay.
    private static int Plate(int x, int y)
    {
        int u = Math.Abs(x - 240), v = Math.Abs(y - 128);
        double edge = Math.Min(Math.Min(208 - u, 103 - v), (297 - u - v) / Math.Sqrt(2));
        if (edge < 0) return 24 + (x * 7 + y * 11) % 5;
        if (edge < 3) return x < 35 || y < 28 || (u + v > 291 && y < 128) ? 166 : 63;
        int dx = u - 178, dy = v - 65;
        double r = Math.Sqrt(dx * dx + dy * dy);
        if (r < 18)
        {
            if (r < 9) return 20;
            if (r < 11) return (y < 128) == (dy > 0) ? 43 : 89;
            if (r < 16) return 113 + 3 * (y < 128 ? -dy : dy);
            return r < 17 ? 66 : 163;
        }
        double light = Math.Cos((x + y * .55) / 71) * 14 + 13 * Math.Sin((x + y * .55) / 164);
        int grain = ((x / 8 + y * 313) * 1201 % 31) / 3 + (y * 59 % 23) / 2 + (y * 73 + x * 53) % 7;
        return 94 + (int)light + grain;
    }

    public static ImageFrame CreatePlate(string kind)
    {
        using var builder = new ImageFrameBuilder(480, 256, PixelFormat.Mono8);
        for (int y = 0; y < 256; y++)
        {
            var row = builder.GetRowSpan(y);
            for (int x = 0; x < 480; x++)
            {
                int gray = Plate(x, y);
                // Hold the area above threshold 180 constant across the entire synthetic set.
                double shine = Math.Pow((x - 300) / 49.0, 2) + Math.Pow((y - 109) / 11.0, 2);
                if (kind == "glare" && shine < 1) gray = 252 - (int)(64 * shine);
                if (kind == "scratch" && x is >= 180 and < 250 && y == 90 + (x - 180) / 2) gray = 210 + x % 29;
                if (kind == "dent" && Math.Pow(x - 159, 2) + Math.Pow(y - 100, 2) < 225) gray = 225;
                row[x] = (byte)gray;
            }
        }
        return builder.Build();
    }

    public static string Create(string emptyDirectory, CancellationToken ct = default)
    {
        var root = InspectionImport.LocalPath(emptyDirectory, false);
        Directory.CreateDirectory(root);
        if (Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Expected an empty demo folder.");
        var csv = new StringBuilder("file,event_id,batch,part,cycle,view,required_views,truth,decision,part_truth,part_decision,reason,image_sha256,truth_revision,synthetic\r\n");
        void Sample(string part, string view, string kind, string truth, string predicted, string partTruth, string recorded)
        {
            ct.ThrowIfCancellationRequested();
            var name = $"{part}-{view}.png";
            var path = Path.Combine(root, name);
            using var image = CreatePlate(kind);
            using (var file = new FileStream(path, FileMode.CreateNew)) ImageFile.Save(image, file, ".png");
            csv.AppendLine($"{name},{part}-{view},DEMO,{part},1,{view},A|B,{truth},{predicted},{partTruth},{recorded},{kind},{InspectionImport.Hash(path, ct)},synthetic-v1,true");
        }
        Sample("P04", "A", "glare", "OK", "NG", "OK", "NG");
        Sample("P04", "B", "normal", "OK", "OK", "OK", "NG");
        Sample("P02", "B", "scratch", "NG", "OK", "NG", "OK");
        Sample("P02", "A", "normal", "OK", "OK", "NG", "OK");
        Sample("P01", "A", "dent", "NG", "NG", "NG", "NG");
        Sample("P01", "B", "scratch", "NG", "OK", "NG", "NG");
        Sample("P03", "A", "normal", "OK", "OK", "OK", "");
        Sample("P05", "A", "dent", "NG", "NG", "NG", "NG");
        var manifest = Path.Combine(root, "demo.csv");
        using (var f = new FileStream(manifest, FileMode.CreateNew))
        using (var writer = new StreamWriter(f, new UTF8Encoding(true))) writer.Write(csv);
        using (var f = new FileStream(Path.Combine(root, "demo.json"), FileMode.CreateNew))
            JsonSerializer.Serialize(f, Graph(), JsonDefaults.Options);
        return manifest;
    }
}

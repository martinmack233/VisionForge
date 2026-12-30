using System.IO;
using VisionPlatform.Editor.Wpf.AI;
using VisionPlatform.Editor.Wpf.Localization;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class AiBatchPlanTests
{
    [Fact]
    public void FullScanFindsLateImageAndCountsUnreadableFilesWithoutDuplicatingInputs()
    {
        var root = Directory.CreateTempSubdirectory("vf-plan-");
        try
        {
            var paths = new List<string>();
            for (int i = 0; i < 97; i++)
            {
                string path = Path.Combine(root.FullName, $"{i}.png");
                File.WriteAllBytes(path, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAA"));
                paths.Add(path);
            }
            var nested = root.CreateSubdirectory("子目录");
            var last = Path.Combine(nested.FullName, "大图.BMP");
            using (var writer = new BinaryWriter(File.Create(last)))
            {
                writer.Write("BM"u8); writer.Write(54 + 8000 * 8000 * 3); writer.Write(0); writer.Write(54);
                writer.Write(40); writer.Write(8000); writer.Write(8000); writer.Write((short)1); writer.Write((short)24);
                writer.Write(new byte[24]);
            }
            File.WriteAllText(Path.Combine(root.FullName, "broken.png"), "broken");
            File.WriteAllText(Path.Combine(root.FullName, "log.txt"), "unrelated");
            paths.Add(root.FullName);
            paths.Add(last);
            var result = YoloImagePlan.Scan(string.Join("\n", paths), default);
            Assert.Equal(98, result.Count);
            Assert.Equal((8000, 8000), result.Largest);
            Assert.Equal(1, result.Oversize);
            Assert.Equal(1, result.Unverified);
            Assert.Contains("大图.BMP", result.BlockingReason(false, "2048", "2048", ".15"));
            Assert.Empty(result.BlockingReason(true, "2048", "2048", ".15"));
            Assert.Contains("broken.png", result.Summary(true, "2048", "2048", ".15"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void NarrowImageMayReachTileLimitBeforeLargestImage()
    {
        var batch = new YoloImagePlan.Batch();
        batch.Include((8000, 8000), "square.png");
        batch.Include((8, 2_000_000), "line.png");
        Assert.Contains("line.png", batch.BlockingReason(true, "8192", "16", ".60"));
        Assert.Empty(batch.BlockingReason(true, "8192", "512", ".15"));
        batch.Include((20_001, 20_000), "over.png");
        Assert.Contains("over.png", batch.BlockingReason(true, "2048", "2048", ".15"));
        Assert.Contains("400 MP", batch.Summary(true, "2048", "2048", ".15"));
    }

    [Fact]
    public void CancelledScanDoesNotPublishPartialResults()
    {
        Assert.Throws<OperationCanceledException>(() => YoloImagePlan.Scan("", new CancellationToken(true)));
    }
}

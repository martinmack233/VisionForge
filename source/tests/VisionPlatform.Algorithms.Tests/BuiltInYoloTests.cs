using VisionPlatform.Algorithms.AI;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class BuiltInYoloTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("vision-onnx-").FullName;

    // Authored ONNX fixtures (opset 13). The raw graph scales its predictions by a red input pixel.
    // The end-to-end graph emits one box on the image and one box entirely in the letterbox padding.
    private const string RawModel = "CAg6ggMKFwoGaW1hZ2VzEgRmbGF0IgdGbGF0dGVuCiUKBGZsYXQKA2lkeBIDcmVkIgZHYXRoZXIqCwoEYXhpcxgBoAECChkKBWJveGVzCgNyZWQSBnJlc3VsdCIDTXVsEgNyYXcq0gEIAQgGCAgQASLAAQAAgEEAAIBBAACAQQAAAAAAAAAAAAAAAAAAAAAAAAAAAACAQQAAgEEAAIBBAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIBBAACAQQAAgEEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEEAAABBAAAAQQAAAAAAAAAAAAAAAAAAAAAAAAAAZmZmP83MTD8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAJqZWT8AAAAAAAAAAAAAAAAAAAAAAAAAAEIFYm94ZXMqCxAHOgKAAkIDaWR4WiAKBmltYWdlcxIWChQIARIQCgIIAQoCCAMKAgggCgIIIGIcCgZyZXN1bHQSEgoQCAESDAoCCAEKAggGCgIICEIECgAQDXIOCgR0YXNrEgZkZXRlY3RyIwoFbmFtZXMSGnswOiAn5YiS5LykJywgMTogJ+awlOazoSd9";
    private const string EndToEndModel = "CAg6owEKGQoFYm94ZXMSBnJlc3VsdCIISWRlbnRpdHkSA2VuZCpBCAEIAggGEAEiMAAAAEEAAEBBAADAQQAAoEHNzEw/AAAAAAAAgD8AAAAAAACgQAAAgEDNzMw+AACAP0IFYm94ZXNaIAoGaW1hZ2VzEhYKFAgBEhAKAggBCgIIAwoCCCAKAgggYhwKBnJlc3VsdBISChAIARIMCgIIAQoCCAIKAggGQgQKABANcg4KBHRhc2sSBmRldGVjdHIjCgVuYW1lcxIaezA6ICfliJLkvKQnLCAxOiAn5rCU5rOhJ30=";

    [Fact]
    public async Task FirstRunProbeChecksActualSizeNamesAndHashWithoutPython()
    {
        var path = Options(RawModel).ModelPath;
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        var deployment = new VerifiedYoloDeployment(path, digest, "", "", 32,
            new Dictionary<int, string> { [0] = "划伤", [1] = "气泡" }, default);
        Assert.Contains("32, 32", await BuiltInYoloInference.CheckInputAsync(deployment));
        await Assert.ThrowsAsync<InvalidDataException>(() => BuiltInYoloInference.CheckInputAsync(deployment with { InputSize = 640 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => BuiltInYoloInference.CheckInputAsync(deployment with { Names = new Dictionary<int, string>() }));
        await Assert.ThrowsAsync<InvalidDataException>(() => BuiltInYoloInference.CheckInputAsync(deployment with { ModelSha256 = new string('0', 64) }));
    }

    [Fact]
    public async Task NodeRunsRawModelWithoutSidecarAndMapsRoiCoordinates()
    {
        var pixels = new byte[32 * 16 * 3];
        for (var i = 2; i < pixels.Length; i += 3) pixels[i] = 255;
        using var image = FrameFactory.CopyFrom(pixels, 32, 16, PixelFormat.BGR8,
            coordinateSpace: new("camera", 100, 200));
        var options = Options(RawModel) with { UseRoi = true, RoiX = 104, RoiY = 203, RoiWidth = 24, RoiHeight = 12 };
        var node = new NodeSpecification("detect", "YoloInference", "YOLO", JsonDefaults.Element(options));
        using var run = await new RuntimeExecutor(BuiltinRegistration.CreateRegistry())
            .ExecuteSingleAsync(node, new Dictionary<string, object> { ["Image"] = image }, _directory);
        var execution = run.Nodes["detect"];
        Assert.True(execution.Status == NodeExecutionStatus.Success, execution.ErrorMessage);
        var output = execution.Output<YoloInferenceResult>("Result");
        Assert.Equal(image.FrameId, output.FrameId);
        Assert.Equal("camera", output.CoordinateSpaceId);
        Assert.Equal(new[] { "划伤", "气泡" }, output.Detections.Select(d => d.Label));
        Assert.All(output.Detections, item => Assert.Equal(new RectRoi(110, 206, 12, 6), item.Bounds));
        Assert.Equal(new Point2D(110, 206), output.Overlays[0].Points[0]);
    }

    [Fact]
    public async Task EndToEndDropsPaddingAndHonorsClassFilterAndModelHash()
    {
        using var image = FrameFactory.CopyFrom(new byte[24 * 12], 24, 12, PixelFormat.Mono8);
        await using var detector = new BuiltInYoloInference();
        var options = Options(EndToEndModel);
        var first = await detector.InferAsync(image, options);
        Assert.Equal(new RectRoi(6, 3, 12, 6), Assert.Single(first.Detections).Bounds);
        var filtered = await detector.InferAsync(image, options with { ClassIds = "1" });
        Assert.Empty(filtered.Detections);
        Assert.Equal("划伤", filtered.ClassNames[0]);
        Assert.Equal("气泡", filtered.ClassNames[1]);
        Assert.Equal(1, Assert.Single(filtered.RetainedClassIds));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            detector.InferAsync(image, options with { ClassIds = "998" }).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            detector.InferAsync(image, options with { ExpectedModelSha256 = new string('0', 64) }).AsTask());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            detector.InferAsync(image, options, cancellationToken: canceled.Token).AsTask());
    }

    private YoloInferenceOptions Options(string model)
    {
        var path = Path.Combine(_directory, "model.onnx");
        File.WriteAllBytes(path, Convert.FromBase64String(model));
        return new() { ModelPath = path, ExecutionBackend = YoloExecutionBackends.BuiltInCpu };
    }

    [Fact]
    public async Task EndToEndUsesStrictScoreAndBothClassAwareIouLimits()
    {
        // [1,3,6]: overlapping class-0 scores .75 and .5, plus a class-1 score of .5.
        const string model = "CAg6vwEKGQoFYm94ZXMSBnJlc3VsdCIISWRlbnRpdHkSB2VuZDJlbmQqWQgBCAMIBhABIkgAAIBAAACAQAAAoEEAAKBBAABAPwAAAAAAAKBAAACgQAAAqEEAAKhBAAAAPwAAAAAAAIBAAACAQAAAoEEAAKBBAAAAPwAAgD9CBWJveGVzWiAKBmltYWdlcxIWChQIARIQCgIIAQoCCAMKAgggCgIIIGIcCgZyZXN1bHQSEgoQCAESDAoCCAEKAggDCgIIBkIECgAQDXIOCgR0YXNrEgZkZXRlY3RyHQoFbmFtZXMSFHswOidwYXJ0JywxOidvdGhlcid9";
        using var image = FrameFactory.CopyFrom(new byte[32 * 32], 32, 32, PixelFormat.Mono8);
        await using var detector = new BuiltInYoloInference();
        var options = Options(model);
        async Task<int[]> Classes(YoloInferenceOptions p) =>
            (await detector.InferAsync(image,p)).Detections.Select(d => d.ClassId).ToArray();
        Assert.Equal(new[] { 0, 1 }, await Classes(options));
        Assert.Equal(new[] { 0, 1 }, await Classes(options with { Iou = .99 }));
        Assert.Equal(new[] { 0, 0, 1 }, await Classes(options with { Iou = .99, MergeIou = .99 }));
        Assert.Equal(new[] { 0 }, await Classes(options with { Confidence = .5 }));
        Assert.Empty(await Classes(options with { Confidence = .75 }));
        Assert.Equal(new[] { 1 }, await Classes(options with { MaxDetections = 1, ClassIds = "1" }));
        var limited = await detector.InferAsync(image, options with { MaxDetections = 1 });
        Assert.Contains(1, limited.TruncatedClassIds);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}

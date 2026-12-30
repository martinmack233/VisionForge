using VisionPlatform.Algorithms.Blob;
using VisionPlatform.Algorithms.ImageProcessing;
using VisionPlatform.Algorithms.Transforms;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class RoiSamplingTests
{
    [Theory]
    [InlineData(833, 831, 0, 25600, 25600)]
    [InlineData(833.4681396484375, 830.6390991210938, 0, 25600, 25921)]
    [InlineData(833.5, 830.5, 0, 25921, 25921)]
    [InlineData(833.4681396484375, 830.6390991210938, 36, 25601, 0)]
    public void SamplingCountMatchesActualMaskAndResamplingMatchesRotatedCrop(
        double x, double y, double angle, int centers, int envelope)
    {
        using var image = MakeImage();
        var region = new RotatedRectRoi(x, y, 160, 160, angle);
        var blobs = BlobDetector.Detect(image, region, new() { DarkForeground = true, Threshold = 255 });
        Assert.Equal(centers, blobs.SamplePixelCount);
        Assert.Equal(centers, Assert.Single(blobs.Items).Area);
        if (envelope != 0)
            Assert.Equal(envelope, InspectionProcessors.Statistics(image, null, region, default).PixelCount);
        else
            Assert.Contains("重采样", Assert.Throws<ArgumentException>(() =>
                InspectionProcessors.Statistics(image, null, region, default)).Message);

        using var cropped = RotatedCropProcessor.Process(image, new(), region).Image;
        var expected = InspectionProcessors.Statistics(cropped, null, null, default);
        var actual = InspectionProcessors.Statistics(image, null, region, new RegionStatisticsOptions { ResampleRoi = true }, default);
        Assert.Equal(25600, actual.PixelCount);
        Assert.Equal(expected.Mean, actual.Mean);
        Assert.Equal(expected.NonZeroCount, actual.NonZeroCount);
        Assert.Equal(image.FrameId, actual.FrameId);
    }

    [Fact]
    public void ResamplingKeepsBinaryMaskAndChecksPixelAndFrameLimits()
    {
        using var image = MakeImage();
        using var builder = new ImageFrameBuilder(image.Width, image.Height, PixelFormat.Mono8);
        for (var i = 0; i < image.Height; i++)
            builder.GetRowSpan(i).Fill(i < 830 ? (byte)255 : (byte)0);
        using var mask = builder.Build(image.FrameId);
        var region = new RotatedRectRoi(830, 830, 160, 160, 36);
        var options = new RegionStatisticsOptions { ResampleRoi = true };
        var actual = InspectionProcessors.Statistics(image, mask, region, options, default);
        Assert.Equal(12800, actual.PixelCount);
        Assert.Throws<ArgumentException>(() =>
            InspectionProcessors.Statistics(image, mask, region, options with { MaximumPixels = 25599 }, default));
        using var other = MakeImage();
        Assert.Throws<ArgumentException>(() => InspectionProcessors.Statistics(image, other, region, options, default));
    }

    private static ImageFrame MakeImage()
    {
        using var builder = new ImageFrameBuilder(1024, 1024, PixelFormat.Mono8);
        for (var i = 0; i < 1024; i++) builder.GetRowSpan(i).Fill((byte)(i % 128));
        return builder.Build();
    }
}

using VisionPlatform.Algorithms.ColorCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;
using Xunit;
using Xunit.Abstractions;

namespace VisionPlatform.Algorithms.Tests;

public sealed class ColorCalibrationTests(ITestOutputHelper output)
{
    private static readonly double[,] Identity = { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
    private static readonly double[,] Cycle = { { 0, 1, 0 }, { 0, 0, 1 }, { 1, 0, 0 } };
    private static ColorCalibrationResource Fixture(double[,] matrix) => new(matrix, "Synthetic", "CC0");

    [Theory]
    [InlineData(PixelFormat.RGB8, 30, 80, 150)]
    [InlineData(PixelFormat.BGR8, 150, 80, 30)]
    public void ApplicationKeepsFormatStrideViewCoordinatesAndSourceOwnership(PixelFormat format, byte a, byte b, byte c)
    {
        var timestamp = new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);
        using var builder = new ImageFrameBuilder(3, 2, format, 12, new ImageCoordinateSpace("sensor-a", 50, 20));
        Fill(builder);
        using var image = builder.Build(timestamp: timestamp);
        using var view = image.CreateView(1, 0, 2, 2);
        using var identity = ColorCorrectionProcessor.Apply(view, Fixture(Identity));
        using var color = ColorCorrectionProcessor.Apply(view, Fixture(Cycle),
            new RotatedRectRoi(51.5, 20.5, 1, 1, CoordinateSpaceId: "sensor-a"));
        using var raw = view.Lease();
        using var neutral = identity.Lease();
        using var corrected = color.Lease();
        Assert.Equal(raw.GetRowSpan(0).ToArray(), neutral.GetRowSpan(0).ToArray());
        Assert.Equal(format == PixelFormat.RGB8 ? new byte[] { b, c, a } : new byte[] { c, a, b },
            corrected.GetRowSpan(0)[..3].ToArray());
        Assert.Equal(new byte[] { a, b, c }, corrected.GetRowSpan(0)[3..].ToArray());
        Assert.Equal(new byte[] { a, b, c }, raw.GetRowSpan(0)[..3].ToArray());
        Assert.Equal(view.CoordinateSpace, color.CoordinateSpace);
        Assert.Equal(view.FrameId, color.FrameId);
        Assert.Equal(timestamp, color.Timestamp);
        Assert.Equal(format, color.PixelFormat);
        Assert.NotSame(view.BufferHandle, color.BufferHandle);
        Assert.Throws<ArgumentException>(() => ColorCorrectionProcessor.Apply(view, Fixture(Cycle),
            new RotatedRectRoi(51.5, 20.5, 1, 1, CoordinateSpaceId: "another-sensor")));

        void Fill(ImageFrameBuilder imageBuilder)
        {
            for (var y = 0; y < imageBuilder.Height; y++)
                for (var x = 0; x < imageBuilder.Width; x++)
                    new byte[] { a, b, c }.CopyTo(imageBuilder.GetRowSpan(y).Slice(x * 3, 3));
        }
    }

    [Fact]
    public async Task SolvesSyntheticReferencesAndKeepsIndependentValidationSeparate()
    {
        var sample = ExampleDirectory();
        using var fitImage = ImageFile.Load(Path.Combine(sample, "chart.png"));
        using var independentImage = ImageFile.Load(Path.Combine(sample, "chart-independent.png"));
        var reference = await ColorCalibrationFiles.LoadReferenceAsync(Path.Combine(sample, "reference-fit.json"));
        var independentReference = await ColorCalibrationFiles.LoadReferenceAsync(Path.Combine(sample, "reference-independent.json"));
        var expected = await ColorCalibrationFiles.LoadAsync(Path.Combine(sample, "calibration.ccm.json"));
        var placement = ColorChartSampling.FromCorners([new(1, 1), new(598, 1), new(598, 398), new(1, 398)], 600, 400, 24);
        var training = ColorChartSampling.Sample(fitImage, placement, false);
        var fit = ColorChartSampling.Fit(training, reference, true);
        for (var row = 0; row < 3; row++)
        {
            Assert.InRange(fit.Calibration[row, 0] + fit.Calibration[row, 1] + fit.Calibration[row, 2], 1 - 1e-12, 1 + 1e-12);
            for (var col = 0; col < 3; col++)
                Assert.InRange(Math.Abs(expected[row, col] - fit.Calibration[row, col]), 0, 1e-5);
        }
        var independent = ColorChartSampling.Evaluate(ColorChartSampling.Sample(independentImage, placement, false),
            independentReference, fit.Calibration);
        var observed = independent.Average(row => row.DeltaE94After!.Value);
        output.WriteLine($"Fitted samples: {fit.MeanDeltaE94Before:G10} -> {fit.MeanDeltaE94After:G10}; independent: {independent.Average(row => row.DeltaE94Before!.Value):G10} -> {observed:G10}.");
        Assert.All(training, patch => Assert.True(patch.IsValid, patch.InvalidReason));
        Assert.All(independent, patch => Assert.True(patch.Sample.IsValid, patch.Sample.InvalidReason));
        Assert.True(fit.MeanDeltaE94Before > 1);
        Assert.InRange(fit.MeanDeltaE94After, 0, 1e-3);
        Assert.InRange(observed, 0, 1e-3);
    }

    [Fact]
    public async Task CanonicalResourceAndCcmCppJsonLoadWithExplicitConventions()
    {
        var temporary = Directory.CreateTempSubdirectory("visionforge-ccm-");
        try
        {
            var original = Fixture(Cycle);
            var target = Path.Combine(temporary.FullName, "test.ccm.json");
            await ColorCalibrationFiles.SaveAsync(original, target);
            var loaded = await ColorCalibrationFiles.LoadAsync(target);
            Assert.Equal(1, loaded[0, 1]);
            Assert.Equal(0, loaded[1, 0]);
            Assert.Equal(64, loaded.FileSha256!.Length);
            await ColorCalibrationFiles.LoadAsync(target, expectedSha256: loaded.FileSha256.ToLowerInvariant());
            await Assert.ThrowsAsync<InvalidDataException>(() => ColorCalibrationFiles.LoadAsync(target, expectedSha256: new string('0', 64)));
            await File.WriteAllTextAsync(target, """
                {
                 "ccm_3x3_linear_column_vector":[[0,1,0],[0,0,1],[1,0,0]],
                 "ccm_3x3_imatest_display_row_vector":[[0,0,1],[1,0,0],[0,1,0]],
                 "rgb_to_xyz_row_vector":[[0.1804375,0.072175,0.9503041],[0.4124564,0.2126729,0.0193339],[0.3575761,0.7151522,0.119192]]
                }
                """);
            Assert.Equal(1, (await ColorCalibrationFiles.LoadAsync(target))[0, 1]);
            await File.WriteAllTextAsync(target, """{"ccm_3x3_imatest_display_row_vector":[[0,0,1],[1,0,0],[0,1,0]]}""");
            Assert.Equal(1, (await ColorCalibrationFiles.LoadAsync(target))[0, 1]);
            await File.WriteAllTextAsync(target, """{"rgb_to_xyz_row_vector":[[0.1804375,0.072175,0.9503041],[0.4124564,0.2126729,0.0193339],[0.3575761,0.7151522,0.119192]]}""");
            Assert.InRange((await ColorCalibrationFiles.LoadAsync(target))[0, 1], .99999, 1.00001);
            await File.WriteAllTextAsync(target, """{"ccm_3x3_linear_column_vector":[[0,1,0],[0,0,1],[1,0,0]],"ccm_3x3_imatest_display_row_vector":[[0,1,0],[0,0,1],[1,0,0]]}""");
            await Assert.ThrowsAsync<InvalidDataException>(() => ColorCalibrationFiles.LoadAsync(target));
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public void RejectsUnconfirmedGridSaturatedAndRankDeficientSamples()
    {
        using var builder = new ImageFrameBuilder(80, 60, PixelFormat.BGR8);
        using var image = builder.Build();
        var estimate = ColorChartSampling.DetectCandidate(image);
        Assert.Equal(ChartPlacementKind.EstimatedGrid, estimate.Kind);
        Assert.Throws<InvalidOperationException>(() => ColorChartSampling.Sample(image, estimate, false));
        var result = ColorChartSampling.Sample(image, estimate, true);
        Assert.All(result, patch => Assert.False(patch.IsValid));
        Assert.Throws<ArgumentException>(() => ColorChartSampling.FromCorners([new(0, 0), new(1, 1), new(2, 2), new(3, 3)], 80, 60, 16));
        var flat = Enumerable.Repeat(new ColorRgb(70, 70, 70), 24).ToArray();
        Assert.Throws<InvalidOperationException>(() => ColorCcmMath.SolveCcm(flat, flat.Select(ColorCcmMath.SrgbToLab).ToArray(), false, default));
        using var greyBuilder = new ImageFrameBuilder(3, 3, PixelFormat.Mono8);
        using var grey = greyBuilder.Build();
        Assert.Throws<NotSupportedException>(() => ColorCorrectionProcessor.Apply(grey, Fixture(Identity)));
    }

    [Fact]
    public void LargeFrameHasOneIndependentOutputAndReleasesBothBuffers()
    {
        using var builder = new ImageFrameBuilder(8192, 10000, PixelFormat.BGR8);
        for (var row = 0; row < builder.Height; row++)
            builder.GetRowSpan(row).Fill(96);
        var frame = builder.Build();
        var inputHandle = frame.BufferHandle;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using (frame)
        using (var corrected = ColorCorrectionProcessor.Apply(frame, Fixture(Cycle)))
        {
            var outputHandle = corrected.BufferHandle;
            Assert.Equal(245_760_000L, outputHandle.Length);
            Assert.Equal(1, outputHandle.ReferenceCount);
            Assert.Equal(1, inputHandle.ReferenceCount);
            Assert.NotSame(inputHandle, outputHandle);
            corrected.Dispose();
            Assert.Equal(0, outputHandle.ReferenceCount);
        }
        Assert.Equal(0, inputHandle.ReferenceCount);
        output.WriteLine($"8192×10000 BGR8 full-frame application and output disposal: {clock.Elapsed.TotalSeconds:F3}s.");
    }

    [Fact]
    public async Task ExampleExecutesThroughRuntimeWithOwnNodeRegistrations()
    {
        var registry = new NodeRegistry();
        registry.Register("ImageInput", () => new ImageInputNode());
        registry.Register("ImageDisplay", () => new ImageDisplayNode());
        registry.Register("LoadColorCalibration", () => new LoadColorCalibrationNode());
        registry.Register("ColorCorrection", () => new ColorCorrectionNode());
        var root = ExampleDirectory();
        var project = await new ProjectStore(registry).LoadAsync(Path.Combine(root, "project.json"));
        var executor = new RuntimeExecutor(registry);
        using var result = await executor.ExecuteAsync(project.ToGraph(), root);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.Nodes["apply"].Outputs.TryGetValue("CorrectedImage", out var corrected));
        var outputImage = Assert.IsType<ImageFrame>(corrected);
        Assert.Equal(600, outputImage.Width);
        Assert.Equal(400, outputImage.Height);
    }

    private static string ExampleDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var test = Path.Combine(directory.FullName, "Examples", "calibration-color");
            if (File.Exists(Path.Combine(test, "manifest.json"))) return test;
        }
        throw new DirectoryNotFoundException("Examples/calibration-color");
    }
}

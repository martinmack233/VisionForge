using System.IO.Compression;
using System.Xml.Linq;
using OpenCvSharp;
using VisionPlatform.Algorithms.Recognition;
using VisionPlatform.Algorithms.Utilities;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class FileManagementNodeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("VisionForge-文件验收-").FullName;
    private readonly RuntimeExecutor _runtime = new(BuiltinRegistration.CreateRegistry());
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Theory]
    [InlineData(ImageSaveFormat.Png, true)]
    [InlineData(ImageSaveFormat.Bmp, true)]
    [InlineData(ImageSaveFormat.Jpeg, false)]
    public async Task ImageRoundtripUsesUnicodePathsAndPreservesDimensions(ImageSaveFormat format, bool exact)
    {
        using var image = FrameFactory.CopyFrom(Enumerable.Repeat(new byte[] { 210, 75, 36 }, 48 * 32).SelectMany(p => p).ToArray(), 48, 32, PixelFormat.RGB8);
        var options = new SaveImageOptions { Format = format, FileName = "彩色源" };
        var save = Spec("SaveImage", options);
        using var written = await _runtime.ExecuteSingleAsync(save, Data("Image", image), _root);
        Assert.True(written.Success, written.ErrorMessage);
        var file = written.Nodes["node"].Output<string>("Path");
        using var read = await _runtime.ExecuteSingleAsync(Spec("ImageInput", new ImageInputParameters
        { Path = Path.GetRelativePath(_root, file), PixelFormat = PixelFormat.RGB8 }), new Dictionary<string, object>(), _root);
        Assert.True(read.Success, read.ErrorMessage);
        var result = read.Nodes["node"];
        Assert.Equal(file, result.Output<ImageSourceInfo>("Source").Path);
        Assert.Equal(48, result.Output<int>("Width"));
        using var pixels = result.Output<ImageFrame>("Image").Lease();
        var row = pixels.GetRowSpan(4).ToArray();
        Assert.InRange(Math.Abs(row[0] - 210), 0, exact ? 0 : 3);
        Assert.InRange(Math.Abs(row[2] - 36), 0, exact ? 0 : 3);
        using var repeated = await _runtime.ExecuteSingleAsync(save, Data("Image", image), _root);
        Assert.True(repeated.Success, repeated.ErrorMessage);
        Assert.NotEqual(file, repeated.Nodes["node"].Output<string>("Path"));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void TiffAndUnsupportedDepthAreCheckedByTheActualDecoder()
    {
        var path = Path.Combine(_root, "样品.tiff");
        foreach (var type in new[] { MatType.CV_8UC1, MatType.CV_8UC3 })
        {
            using var image = new Mat(11, 19, type, new Scalar(31, 73, 189));
            Assert.True(Cv2.ImEncode(".tiff", image, out var encoded));
            File.WriteAllBytes(path, encoded);
            using var read = ImageFile.LoadBounded(path);
            Assert.Equal(19, read.Width); Assert.Equal(11, read.Height);
            Assert.Equal(type == MatType.CV_8UC1 ? PixelFormat.Mono8 : PixelFormat.BGR8, read.PixelFormat);
            using var pixels = read.Lease();
            Assert.Equal(31, pixels.GetRowSpan(5)[0]);
            Assert.Throws<InvalidDataException>(() => ImageFile.LoadBounded(path, maximumPixels: 200));
        }
        using var unsupported = new Mat(8, 8, MatType.CV_16UC1, Scalar.All(1000));
        Assert.True(Cv2.ImEncode(".png", unsupported, out var invalidDepth));
        var png = Path.Combine(_root, "too-deep.png");
        File.WriteAllBytes(png, invalidDepth);
        Assert.Throws<NotSupportedException>(() => ImageFile.LoadBounded(png));
        File.WriteAllText(png, "a broken file");
        Assert.Throws<InvalidDataException>(() => ImageFile.LoadBounded(png));
        Assert.Throws<FileNotFoundException>(() => ImageFile.LoadBounded(Path.Combine(_root, "absent.png")));
        var other = Path.Combine(_root, "unsupported.bin");
        File.WriteAllText(other, "unrecognized bytes");
        Assert.Throws<NotSupportedException>(() => ImageFile.LoadBounded(other));
    }

    [Fact]
    public async Task GenerateIsDeterministicAndInputPortTakesPriority()
    {
        var generator = Spec("GenerateImage", new GenerateImageOptions { Width = 13, Height = 9, Pattern = GeneratedImagePattern.Noise, Seed = 4321 });
        using var first = await _runtime.ExecuteSingleAsync(generator, new Dictionary<string, object>(), _root);
        using var second = await _runtime.ExecuteSingleAsync(generator, new Dictionary<string, object>(), _root);
        Assert.True(first.Success); Assert.True(second.Success);
        var image = first.Nodes["node"].Output<ImageFrame>("Image");
        using var a = image.Lease();
        using var b = second.Nodes["node"].Output<ImageFrame>("Image").Lease();
        for (var y = 0; y < image.Height; y++) Assert.Equal(a.GetRowSpan(y).ToArray(), b.GetRowSpan(y).ToArray());
        var inputs = new Dictionary<string, object> { ["Image"] = image, ["FilePath"] = "nonexistent.png" };
        using var read = await _runtime.ExecuteSingleAsync(Spec("ImageInput", new ImageInputParameters { MaximumPixels = 1 }), inputs, _root);
        Assert.True(read.Success, read.ErrorMessage);
        Assert.Same(image.BufferHandle, read.Nodes["node"].Output<ImageFrame>("Image").BufferHandle);
        using var huge = await _runtime.ExecuteSingleAsync(Spec("GenerateImage", new GenerateImageOptions { Width = 32768, Height = 32768 }),
            new Dictionary<string, object>(), _root);
        Assert.False(huge.Success);
        Assert.False(Directory.Exists(Path.Combine(_root, "outputs")));
    }

    [Fact]
    public async Task ExcelUsesTypedCellsAndLockedOverwriteKeepsTheOriginal()
    {
        var input = new Dictionary<string, object> { ["Text"] = "=产品编号", ["Identifier"] = "00019", ["IsOk"] = true };
        var spec = Spec("GenerateExcel", new GenerateExcelOptions { FileName = "结果", Fields = "Identifier,Text,IsOk,Decision,Confidence",
            Collision = FileCollisionPolicy.Overwrite, SheetName = "质检结果", Headers = new() { Identifier = "自定义编号" } });
        using var export = await _runtime.ExecuteSingleAsync(spec, input, _root);
        Assert.True(export.Success, export.ErrorMessage);
        var node = export.Nodes["node"];
        var file = node.Output<string>("Path");
        Assert.Equal("Confidence", node.Output<string>("MissingFields"));
        var original = await File.ReadAllBytesAsync(file);
        using (var workbook = ZipFile.OpenRead(file))
        {
            var xml = XDocument.Load(workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var title = XDocument.Load(workbook.GetEntry("xl/workbook.xml")!.Open());
            Assert.Equal("质检结果", (string?)title.Descendants(Sheet + "sheet").Single().Attribute("name"));
            var cells = xml.Descendants(Sheet + "c").ToDictionary(c => (string)c.Attribute("r")!);
            Assert.Equal("自定义编号", cells["A1"].Value);
            Assert.Equal("00019", cells["A2"].Value);
            Assert.Equal("inlineStr", (string?)cells["A2"].Attribute("t"));
            Assert.Equal("=产品编号", cells["B2"].Value);
            Assert.Empty(cells["B2"].Descendants(Sheet + "f"));
            Assert.Equal("b", (string?)cells["C2"].Attribute("t"));
            Assert.Equal("1", cells["C2"].Value);
            Assert.Equal("OK", cells["D2"].Value);
            Assert.False(cells.ContainsKey("E2"));
        }
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using var failed = await _runtime.ExecuteSingleAsync(spec, Data("Text", "新结果"), _root);
            Assert.False(failed.Success);
            Assert.Contains("关闭", failed.Nodes["node"].ErrorMessage);
        }
        Assert.Equal(original, await File.ReadAllBytesAsync(file));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!));
    }

    [Fact]
    public async Task ExcelCollectionProducesOneRowPerItemWithoutChangingOrder()
    {
        var image = Path.Combine(_root, "sample.png");
        var collection = new VisionCollection(VisionItemKind.Text, new[] { "甲", "乙" }.Select((s, i) =>
            new TextItem(new(Guid.Empty, "fixture", 9 - i, null, "image", s), new(s, 0.7 + i / 10d, new(0, 0, 3, 4)))));
        var args = new Dictionary<string, object> { ["Collection"] = collection, ["ImagePath"] = image };
        using var export = await _runtime.ExecuteSingleAsync(Spec("GenerateExcel", new GenerateExcelOptions { Fields = "Text,Confidence,Index,ImagePath" }), args, _root);
        Assert.True(export.Success, export.ErrorMessage);
        Assert.Equal(2, export.Nodes["node"].Output<int>("RowCount"));
        using var zip = ZipFile.OpenRead(export.Nodes["node"].Output<string>("Path"));
        var xml = XDocument.Load(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var rows = xml.Descendants(Sheet + "row").Skip(1).ToArray();
        Assert.Equal(new[] { "甲", "乙" }, rows.Select(r => r.Elements().First().Value));
        Assert.Equal("9", rows[0].Elements().ElementAt(2).Value);
        Assert.Equal(image, rows[0].Elements().Last().Value);
    }

    [Fact]
    public void MissingOrInvalidChineseModelNamesTheSelectedFile()
    {
        using var image = FrameFactory.CopyFrom(Enumerable.Range(0, 64).Select(i => (byte)i).ToArray(), 8, 8, PixelFormat.Mono8);
        var modelPath = Path.Combine(_root, "chi_sim.traineddata");
        var options = new OcrOptions { Language = "chi_sim", DataPath = _root };
        var recognizer = new TesseractOcrRecognizer();
        var missing = recognizer.Recognize(image, options);
        Assert.Equal(OcrStatus.MissingLanguageModel, missing.Status);
        Assert.Contains(modelPath, missing.FailureReason);
        File.WriteAllText(modelPath, "not a language model");
        var invalid = recognizer.Recognize(image, options);
        Assert.False(invalid.Success);
        Assert.Equal(OcrStatus.EngineError, invalid.Status);
        Assert.Contains(modelPath, invalid.FailureReason);
        Assert.NotEmpty(TesseractOcrRecognizer.Validate(options with { CharacterWhitelist = "ABC0123" }));
    }

    private static Dictionary<string, object> Data(string key, object value) => new() { [key] = value };
    private static NodeSpecification Spec(string type, object p) => new("node", type, type, JsonDefaults.Element(p));
    public void Dispose() => Directory.Delete(_root, recursive: true);
}

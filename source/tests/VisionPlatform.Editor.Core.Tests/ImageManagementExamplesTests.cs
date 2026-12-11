using System.IO.Compression;
using System.Xml.Linq;
using VisionPlatform.Algorithms.Recognition;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Core.Examples;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Core.Tests;

public sealed class ImageManagementExamplesTests
{
    [Fact]
    public async Task SaveAsAndReopenHonorTheConnectedDynamicImagePath()
    {
        var scratch = Directory.CreateTempSubdirectory("VisionForge-dynamic-path-");
        try
        {
            using var session = new EditorSession();
            var catalog = new ExampleCatalog(WorkspaceSettings.FindExamples(), new ProjectStore(session.Registry));
            var example = (await catalog.LoadAsync()).Single(entry => entry.Manifest.Id == "image-management-roundtrip");
            var copy = await catalog.CopyAsync(example, scratch.FullName);
            var before = await File.ReadAllBytesAsync(copy);
            var destination = Path.Combine(scratch.FullName, "save-as", "project.json");
            await session.OpenAsync(copy);
            await session.SaveAsync(destination);
            await session.CloseAsync();
            await session.OpenAsync(destination);
            Assert.Null(session.DisplayImage);
            await session.RunAsync();
            Assert.All(session.Results, row => Assert.Equal("Success", row.Status));
            var output = Assert.IsType<string>(session.CurrentOutputs["save"]["Path"]);
            Assert.Equal(output, session.CurrentOutputs["read"]["SourcePath"]);
            Assert.True(File.Exists(output));
            Assert.StartsWith(Path.GetDirectoryName(destination)! + Path.DirectorySeparatorChar, output, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await File.ReadAllBytesAsync(copy));

            var incoming = session.Connections.Single(c => c.Target.Node.NodeId == "read" && c.Target.Name == "FilePath");
            session.Disconnect(incoming);
            var missingInput = await Assert.ThrowsAsync<FileNotFoundException>(() => session.SaveAsync());
            Assert.Contains("Image 或 FilePath", missingInput.Message);
            session.CommitParameters(incoming.Target.Node, VisionPlatform.Contracts.Nodes.JsonDefaults.Element(new ImageInputParameters { Path = "missing.png" }));
            var missingFile = await Assert.ThrowsAsync<FileNotFoundException>(() => session.SaveAsync());
            Assert.Contains("missing.png", missingFile.Message);
            var generated = session.Nodes.Single(node => node.NodeId == "generate");
            Assert.True(session.TryConnect(generated.Outputs.Single(port => port.Name == "Image"), incoming.Target.Node.Inputs.Single(port => port.Name == "Image"), out var error), error);
            await session.SaveAsync();
            await session.OpenAsync(destination);
            await session.RunAsync();
            Assert.All(session.Results, row => Assert.Equal("Success", row.Status));
            Assert.False(session.CurrentOutputs["read"].ContainsKey("SourcePath"));
            Assert.Equal(before, await File.ReadAllBytesAsync(copy));
        }
        finally { scratch.Delete(recursive: true); }
    }

    [Fact]
    public async Task ExamplesReopenAndRelocateBeforeExecution()
    {
        var scratch = Directory.CreateTempSubdirectory("VisionForge-065-搬移-");
        try
        {
            var registry = BuiltinRegistration.CreateRegistry();
            var store = new ProjectStore(registry);
            var packages = new ProjectPackageStore(registry);
            var catalog = new ExampleCatalog(WorkspaceSettings.FindExamples(), store);
            var entries = await catalog.LoadAsync();
            foreach (var slug in new[] { "image-management-roundtrip", "ocr-chinese-excel" })
            {
                var entry = entries.Single(e => e.Manifest.Id == slug);
                var original = await catalog.CopyAsync(entry, scratch.FullName);
                await store.SaveAsync(original, await store.LoadAsync(original));
                var package = Path.Combine(scratch.FullName, slug + ".vspkg");
                await packages.ExportAsync(original, package, new());
                var relocated = await packages.ImportAsync(package, new(Path.Combine(scratch.FullName, slug)));
                var root = Path.GetDirectoryName(relocated)!;
                Assert.False(Directory.Exists(Path.Combine(root, "outputs")));
                using var run = await new RuntimeExecutor(registry).ExecuteAsync((await store.LoadAsync(relocated)).ToGraph(), root);
                var verified = ExampleVerifier.Verify(entry.Manifest, run);
                Assert.True(verified.Passed, verified.Summary);
                if (slug == "image-management-roundtrip")
                {
                    var image = run.Nodes["generate"].Output<ImageFrame>("Image");
                    var loaded = run.Nodes["read"].Output<ImageFrame>("Image");
                    using var a = image.Lease();
                    using var b = loaded.Lease();
                    for (var y = 0; y < a.Height; y++) Assert.Equal(a.GetRowSpan(y).ToArray(), b.GetRowSpan(y).ToArray());
                }
                else
                {
                    var recognition = run.Nodes["ocr"].Output<OcrResult>("Result");
                    Assert.Equal("产品编号 A0123", recognition.Text);
                    Assert.Equal(recognition.Text, run.Nodes["text"].Output<string>("Text"));
                    Assert.NotEmpty(recognition.Words);
                    foreach (var (ocr, display, expected, top) in new[]
                    {
                        ("ocr", "text", "产品编号 A0123", 12),
                        ("ocr-zh", "text-zh", "产品编号", 227),
                        ("ocr-en", "text-en", "VISION 12345", 442)
                    })
                    {
                        var result = run.Nodes[ocr].Output<OcrResult>("Result");
                        Assert.True(result.Success, result.FailureReason);
                        Assert.Equal(expected, run.Nodes[display].Output<string>("Text"));
                        Assert.Equal(expected, result.Text);
                        Assert.NotEmpty(result.Words);
                        Assert.All(result.Words, word =>
                        {
                            Assert.True(word.Bounds.Y >= top);
                            Assert.True(word.Bounds.Y + word.Bounds.Height <= top + 188);
                        });
                    }
                    var input = run.Nodes["read"].Output<ImageFrame>("Image");
                    var chineseOnly = new TesseractOcrRecognizer().Recognize(input, new OcrOptions
                    {
                        Language = "chi_sim", UseRoi = true, RoiX = 25, RoiY = 12, RoiWidth = 493, RoiHeight = 188
                    });
                    Assert.True(chineseOnly.Success, chineseOnly.FailureReason);
                    Assert.Equal("产品编号", chineseOnly.Text.Replace(" ", "", StringComparison.Ordinal));
                    using var archive = ZipFile.OpenRead(run.Nodes["excel"].Output<string>("Path"));
                    var sheet = XDocument.Load(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
                    XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                    var cells = sheet.Descendants(ns + "row").Last().Elements(ns + "c").ToArray();
                    Assert.Equal(recognition.Text, cells[1].Value);
                    Assert.Equal(recognition.Confidence, double.Parse(cells[2].Value, System.Globalization.CultureInfo.InvariantCulture));
                    Assert.EndsWith("产品编号.png", cells[3].Value);
                }
                Assert.Empty(await catalog.ValidateAsync(entry));
            }
        }
        finally { scratch.Delete(recursive: true); }
    }
}

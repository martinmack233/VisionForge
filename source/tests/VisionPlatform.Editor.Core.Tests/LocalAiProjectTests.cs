using System.IO.Compression;
using System.Text.Json;
using VisionPlatform.Editor.Core.Catalog;
using VisionPlatform.Editor.Core.Persistence;
using VisionPlatform.Plugins.Builtin;
using Xunit;

namespace VisionPlatform.Editor.Core.Tests;

public sealed class LocalAiProjectTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("vf-local-ai-");
    private string FileIn(params string[] parts) => Path.Combine(_dir.FullName, Path.Combine(parts));
    private string Project => FileIn("检测 01.json");
    private string Rules => FileIn("AGENTS.md");
    public LocalAiProjectTests() => File.WriteAllText(Project, """{"ProjectName":"PRIVATE_TEST_VALUE"}""");
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public async Task FirstSavePublishesTheLiveCatalogAndOnlySyntheticExamples()
    {
        var original = File.ReadAllBytes(Project);
        File.WriteAllText(EditorLayoutStore.SidecarPath(Project), "{}");
        Assert.Equal(LocalAiStatus.Created, await LocalAiProject.EnableAsync(Project, automatic: true));
        var rules = await File.ReadAllTextAsync(Rules);
        Assert.Contains("MultiConditionDecision.Valid", rules);
        Assert.Contains("check-project", rules);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(rules) < 8192);
        Assert.DoesNotContain("PRIVATE_TEST_VALUE", rules);
        Assert.DoesNotContain(_dir.FullName, rules);
        foreach (var file in new[] { "NativeOperators.md", "NativeOperators.json", "VisionForge-AI.md", "Examples.zip" })
        {
            Assert.Contains("VF-AI/" + file, rules);
            Assert.True(File.Exists(FileIn("VF-AI", file)));
        }
        var native = new NativeOperatorGuide(BuiltinRegistration.CreateRegistry());
        using var runtime = JsonDocument.Parse(native.Export());
        var list = FileIn("VF-AI","NativeOperators.json");
        using var saved = JsonDocument.Parse(await File.ReadAllBytesAsync(list));
        Assert.True(JsonElement.DeepEquals(runtime.RootElement, saved.RootElement));
        Assert.Equal(runtime.RootElement.GetProperty("Count").GetInt32(),
            File.ReadLines(list).Count(l => l.StartsWith("{\"NodeTypeId\"", StringComparison.Ordinal)));
        Assert.Contains("LineIntersection", File.ReadAllText(FileIn("VF-AI","NativeOperators.md")));
        Assert.Contains("PointLineProjection", File.ReadAllText(FileIn("VF-AI","VisionForge-AI.md")));
        Assert.Empty(_dir.EnumerateFiles("*.png", SearchOption.AllDirectories));
        using (var zip = ZipFile.OpenRead(FileIn("VF-AI","Examples.zip")))
        {
            Assert.Equal(9, zip.Entries.Count);
            foreach (var name in new[] { "demo", "rectangle", "measurement" })
            {
                using var reader = new StreamReader(zip.GetEntry(name + "/project.json")!.Open());
                Assert.True(native.Check(await reader.ReadToEndAsync()).Passed);
            }
        }
        Assert.Equal(LocalAiStatus.Current, await LocalAiProject.EnableAsync(Project));
        Assert.Equal(original, File.ReadAllBytes(Project));
    }

    [Theory]
    [InlineData("AGENTS.md")]
    [InlineData("AGENTS.override.md")]
    public async Task ExistingTeamRulesAreNeverOverwritten(string name)
    {
        File.WriteAllText(FileIn(name), "team");
        Assert.Equal(LocalAiStatus.Skipped, await LocalAiProject.EnableAsync(Project, true));
        Assert.Equal(LocalAiStatus.ExistingRules, await LocalAiProject.EnableAsync(Project));
        Assert.Equal("team", File.ReadAllText(FileIn(name)));
        Assert.False(Directory.Exists(FileIn("VF-AI")));
    }

    [Fact]
    public async Task ExistingFoldersRequireExplicitSetupAndEditedGuidesArePreserved()
    {
        File.WriteAllText(FileIn("anything.txt"), "not owned");
        Assert.Equal(LocalAiStatus.Skipped, await LocalAiProject.EnableAsync(Project, true));
        Assert.False(File.Exists(Rules));
        Assert.Equal(LocalAiStatus.Created, await LocalAiProject.EnableAsync(Project));
        File.WriteAllText(FileIn("VF-AI", "NativeOperators.json"), "custom");
        Assert.Equal(LocalAiStatus.ModifiedGuide, await LocalAiProject.EnableAsync(Project));
        Assert.Equal("custom", File.ReadAllText(FileIn("VF-AI", "NativeOperators.json")));
        Assert.Equal("not owned", File.ReadAllText(FileIn("anything.txt")));
    }

    [Fact]
    public async Task ParallelInitializationIsIdempotentAndUnmanagedFoldersAreUntouched()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => LocalAiProject.EnableAsync(Project)));
        Assert.Single(results, r => r == LocalAiStatus.Created);
        Assert.Equal(2, results.Count(r => r == LocalAiStatus.Current));
        Assert.Empty(_dir.EnumerateDirectories(".vf-init-*"));
        File.WriteAllText(FileIn("VF-AI", "my-note.txt"), "team");
        Assert.Equal(LocalAiStatus.ModifiedGuide, await LocalAiProject.EnableAsync(Project));
        Assert.Equal("team", File.ReadAllText(FileIn("VF-AI", "my-note.txt")));
    }
}

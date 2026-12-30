using System.IO.MemoryMappedFiles;
using System.Text.Json;
using Ccd2;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Deployment;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class FilmReleaseIntegrationTests
{
    private sealed class FilmKitFactAttribute : FactAttribute
    {
        public FilmKitFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VF_RECIPE_KIT")))
                Skip = "Set VF_RECIPE_KIT to a locally staged offline kit.";
        }
    }

    [FilmKitFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task MemoryFrameKeepsCoordinatesAndDemoCalibrationNeverEntersRevision()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string kit = Environment.GetEnvironmentVariable("VF_RECIPE_KIT")!;
        string source = Path.Combine(kit,"后端",RecipeChannel.Film);
        var temp = Directory.CreateTempSubdirectory("vf-film-integration-");
        try
        {
            var root = temp.FullName;
            foreach (var file in Directory.EnumerateFiles(Path.Combine(source,"samples"),"*",SearchOption.AllDirectories)
                .Concat([Path.Combine(source,RecipeChannel.Marker),Path.Combine(source,Files.Project)]))
            {
                string destination = Path.Combine(root,Path.GetRelativePath(source,file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file,destination);
            }
            var channel = new RecipeChannel(root,RecipeChannel.Film);
            var calibration = Path.Combine(root,"samples","test-calibration");
            var fixture = Calibration.Load(calibration,true);
            Assert.Equal("test",fixture.Mode);
            Assert.Throws<InvalidDataException>(()=>Calibration.Load(calibration,false));
            var draft = JsonSerializer.Deserialize<ProjectDocument>(
                File.ReadAllBytes(Path.Combine(kit,"调试",RecipeChannel.Film,"offline.project.json")),JsonDefaults.Options)!;
            var pending = await channel.PublishAsync(draft,0);
            string digest = pending.Pending!.Revision;
            var version = File.ReadAllText(Path.Combine(root,"VF-Publish",digest+".json"));
            Assert.DoesNotContain("test-calibration",version);
            Assert.DoesNotContain(".bmp",version);
            var nodes = channel.Load(digest).Project.Nodes;
            Assert.Equal(JsonValueKind.Null,nodes.Single(n=>n.NodeId=="plane").Parameters.GetProperty("PlaneZMm").ValueKind);
            Assert.Equal(JsonValueKind.Null,nodes.Single(n=>n.NodeId=="base").Parameters.GetProperty("RobotROffsetDegrees").ValueKind);
            var reference = Files.Object(Path.Combine(root,"samples","reference.json")).GetProperty("cases")[0];
            using var image = ImageFile.LoadBounded(Files.Inside(root,"samples/"+reference.GetProperty("file").GetString()),null,Files.Pixels);
            var name = "VF-local-test-" + Guid.NewGuid().ToString("N");
            using var map = MemoryMappedFile.CreateNew(name,4L*Files.Pixels);
            using var host = map.CreateViewAccessor();
            using var shared = new SharedFrames(name,null,null);
            using (var pixels = image.Lease())
            {
                var row = new byte[Files.Width];
                for (int y=0; y<Files.Height; y++)
                {
                    pixels.GetRowSpan(y).CopyTo(row);
                    host.WriteArray(y*Files.Width,row,0,row.Length);
                }
            }
            // Test process only. No production CLI, environment variables, calibration or equipment.
            await using var worker = await LiveWorker<Engine>.StartAsync(channel,
                (s,t)=>FilmQualification.PrepareAsync(s,fixture,root,t));
            Assert.Null(channel.State().Error);
            Assert.Equal(digest,worker.Revision);
            async Task Inspect()
            {
                using var frame = shared.Capture();
                var result = await worker.UseAsync(engine=>engine.Process(frame,shared.SetOverlay));
                Assert.True(result.Found,result.Detail);
                Assert.Equal("test",result.CalibrationMode);
                Assert.Equal(reference.GetProperty("x").GetDouble(),result.RobotBaseMm!.X,2);
                Assert.Equal(reference.GetProperty("y").GetDouble(),result.RobotBaseMm!.Y,2);
                Assert.Equal(reference.GetProperty("r").GetDouble(),result.RobotBaseRDegrees!.Value,2);
                var overlay = new byte[3*Files.Pixels];
                host.ReadArray(Files.Pixels,overlay,0,overlay.Length);
                Assert.Contains(overlay,v=>v!=0);
                shared.SetOverlay(null);
            }
            await Inspect();
            var bad = draft with { Nodes = draft.Nodes.Select(n=>n.NodeId=="binary"
                ? n with { Parameters=JsonDefaults.Element(new { ThresholdValue=0, MaxValue=255, ThresholdType="BinaryInv" }) }
                : n).ToList() };
            await Assert.ThrowsAsync<InvalidDataException>(()=>channel.PublishAsync(bad,channel.State().Generation));
            Assert.Null(channel.State().Pending);
            Assert.Equal(digest,channel.State().Active);
            channel.Rollback(channel.State().Generation);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while(channel.State().Pending!=null) await Task.Delay(50,deadline.Token);
            Assert.Equal("factory",channel.State().Active);
            await Inspect();
            File.AppendAllText(Path.Combine(root,"samples","reference.json")," ");
            Assert.Throws<InvalidDataException>(()=>channel.Load("factory"));
        }
        finally { temp.Delete(true); }
    }
}

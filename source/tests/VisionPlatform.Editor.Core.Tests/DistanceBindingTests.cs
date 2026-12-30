using System.Text.Json;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Core.Tests;

public sealed class DistanceBindingTests
{
    [Fact]
    public async Task SingleRunNeverUsesAnUnconfirmedConstant()
    {
        var executor = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        var upper = new Point2D(0, 0);
        var lower = new Point2D(0, 7);
        var node = new NodeSpecification("pitch", "DistanceMeasure", "pitch", JsonDefaults.Element(new { }));
        using var missing = await executor.ExecuteSingleAsync(node, new Dictionary<string, object> { ["PointA"] = upper });
        Assert.False(missing.Success);
        Assert.Contains("CircleFitB", missing.Nodes["pitch"].ErrorMessage);
        var fixedPoint = node with { Parameters = JsonDefaults.Element(new { UseFixedPointB = true, PointB = lower }) };
        using var normal = await executor.ExecuteSingleAsync(fixedPoint, new Dictionary<string, object> { ["PointA"] = upper });
        Assert.Equal(7, normal.Nodes["pitch"].Output<double>("Distance"));
        using var conflict = await executor.ExecuteSingleAsync(fixedPoint, new Dictionary<string, object> { ["PointA"] = upper, ["PointB"] = upper });
        Assert.False(conflict.Success);
    }

    [Fact]
    public async Task AmbiguousLegacyGraphOpensForRepairButCannotBeRunOrReleased()
    {
        var registry = BuiltinRegistration.CreateRegistry();
        var project = new ProjectDocument
        {
            Nodes = [new("img", "GenerateImage", "图", JsonDefaults.Element(new { })),
                new("edge", "CircleEdgePoints", "边", JsonDefaults.Element(new { })),
                new("circle", "CircleFit", "圆", JsonDefaults.Element(new { })),
                new("pitch", "DistanceMeasure", "孔距", JsonDefaults.Element(new { }))],
            Connections = [new("img","Image","edge","Image"), new("edge","Points","circle","Points"),
                new("circle","Fit","pitch","CircleFitA")]
        };
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(project));
            var store = new ProjectStore(registry);
            var ex = await Assert.ThrowsAsync<ProjectValidationException>(() => store.LoadAsync(path));
            Assert.Contains("CircleFitB", ex.Message);
            var disabled = project.Nodes[0] with { NodeId = "parked", IsEnabled = false };
            var inactiveSibling = project with { Nodes = [.. project.Nodes, disabled] };
            Assert.Contains(store.Validate(inactiveSibling, Path.GetTempPath()), issue => issue.Contains("CircleFitB"));
            using var session = new EditorSession();
            await session.OpenAsync(path);
            Assert.Contains("CircleFitB", session.StatusMessage);
            Assert.True(session.TryConnect(session.Nodes[2].Outputs.Single(p => p.Name == "Fit"),
                session.Nodes[3].Inputs.Single(p => p.Name == "CircleFitB"), out _));
            var validator = new GraphValidator(registry);
            IReadOnlyList<string> Check() => validator.Validate(new NodeGraph(session.Nodes.Select(n => n.Specification),
                session.Connections.Select(c => c.ToContract())));
            Assert.Empty(Check());
            session.Disconnect(session.Connections.Last());
            Assert.Contains("CircleFitB", session.StatusMessage);
            Assert.Contains(Check(), s => s.Contains("CircleFitB"));
            session.Undo();
            Assert.Empty(Check());
            session.Redo();
            Assert.Contains(Check(), s => s.Contains("CircleFitB"));
        }
        finally { File.Delete(path); }
    }
}

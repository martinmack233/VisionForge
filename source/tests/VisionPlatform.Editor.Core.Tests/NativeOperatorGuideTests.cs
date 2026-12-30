using System.Text.Json;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Catalog;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Parameters;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Core.Tests;

public sealed class NativeOperatorGuideTests
{
    private readonly NativeOperatorGuide _guide = new(BuiltinRegistration.CreateRegistry());
    private static NodeSpecification Node(string id, string type, object? options = null) =>
        new(id, type, id, JsonDefaults.Element(options ?? new { }));

    [Fact]
    public void SearchUsesRealDescriptorsAndIncludesConditionalPortsAndEditorSettings()
    {
        var registry = BuiltinRegistration.CreateRegistry();
        using var json = JsonDocument.Parse(_guide.Export());
        var entries = json.RootElement.GetProperty("Operators").EnumerateArray()
            .ToDictionary(n => n.GetProperty("NodeTypeId").GetString()!);
        Assert.Equal(registry.RegisteredTypeIds.Order(), entries.Keys.Order());
        foreach (var (id, n) in entries)
        {
            var descriptor = registry.FindDescriptor(id)!;
            Check("Inputs", descriptor.InputPorts);
            Check("Outputs", descriptor.OutputPorts);
            void Check(string name, IReadOnlyList<PortDefinition> ports)
            {
                Assert.Equal(ports.Select(p => (p.Name, p.DataType.Name, p.Required)),
                    n.GetProperty(name).EnumerateArray().Select(p => (p.GetProperty("Name").GetString()!,
                        p.GetProperty("Type").GetString()!, p.GetProperty("Required").GetBoolean())));
            }
        }
        Assert.Contains("PointLineProjection", _guide.Export("垂足"));
        Assert.Contains("CircleFitOutput", _guide.Export("缺圆"));
        Assert.Contains("MultiConditionDecision", _guide.Export("多条件"));
        Assert.Contains("LineIntersection", _guide.Export("交点"));
        Assert.Equal(3, entries["MultiConditionDecision"].GetProperty("Sections").GetArrayLength());
        Assert.Contains("RectangleFromLines", _guide.Export("交点"));
        Assert.Contains("LineFitOutput", _guide.Export("缺线"));
        Assert.Contains("MarkRoiCenter", _guide.Export("中心十字"));
        Assert.Contains("Morphology", _guide.Export("闭运算"));
        Assert.False(entries["ImageDisplay"].GetProperty("DefaultParameters").GetProperty("MarkRoiCenter").GetBoolean());
    }

    [Fact]
    public void ToleranceCanBeEnabledConfiguredAndClearedInTheEditor()
    {
        var catalog = new NodeAuthoringCatalog(BuiltinRegistration.CreateRegistry());
        var def = catalog.Get("MultiConditionDecision");
        var draft = new ParameterDraft(def, def.DefaultParameters);
        var group = draft.Sections.Single(s => s.Descriptor.Path == "MeasurementA");
        Assert.False(group.Enabled);
        group.Enabled = true;
        foreach (var (field, text) in new[] { ("Key", "Distance"), ("Minimum", "215"), ("Maximum", "225"), ("Unit", "px") })
        {
            var value = draft.Fields.Single(f => f.Descriptor.Path == "MeasurementA." + field);
            value.UseValue = true;
            value.Text = text;
        }
        Assert.True(draft.TryBuild(out var json, out _));
        var options = json.Deserialize<MultiConditionDecisionOptions>(JsonDefaults.Options)!;
        Assert.Equal(new MeasurementTolerance { Key = "Distance", Minimum = 215, Maximum = 225, Unit = "px" }, options.MeasurementA);
        Assert.Null(options.MeasurementB);
        group.Enabled = false;
        Assert.True(draft.TryBuild(out json, out _));
        Assert.Null(json.Deserialize<MultiConditionDecisionOptions>(JsonDefaults.Options)!.MeasurementA);
    }

    [Fact]
    public void GeometryAndDecisionContractsAreCheckedBeforeRunning()
    {
        var graph = new ProjectDocument
        {
            Nodes = [Node("input","ImageInput"), Node("points","Caliper"), Node("fit","LineFit"),
                Node("cross","LineIntersection"), Node("judge","MultiConditionDecision"), Node("show","ResultDisplay")],
            Connections = [new("input","Image","points","Image"), new("points","Points","fit","Points"),
                new("fit","Fit","cross","FitA"), new("fit","Line","cross","LineA"),
                new("cross","Valid","judge","ConditionA"), new("cross","Result","judge","MeasurementA"),
                new("judge","IsOk","show","IsOk")]
        };
        var bad = Check(graph);
        Assert.Contains(bad.Errors, e => e.Contains("FitA"));
        Assert.Contains(bad.Errors, e => e.Contains("FitB"));
        Assert.Contains(bad.Errors, e => e.Contains("MeasurementA"));
        Assert.Contains(bad.Warnings, e => e.Contains("Valid"));
        Assert.Contains(bad.Warnings, e => e.Contains("UNKNOWN"));
        graph.Nodes[4] = Node("judge","MultiConditionDecision", new { MeasurementA = new { Key="Angle", Minimum=89, Unit="deg" } });
        graph.Connections[3] = new("fit","Fit","cross","FitB");
        graph.Connections[4] = new("cross","Valid","judge","Valid");
        graph.Connections[6] = new("judge","Decision","show","Decision");
        var good = Check(graph);
        Assert.True(good.Passed, good.ToJson());
        Assert.Empty(good.Warnings);
    }

    [Fact]
    public void DistanceAcceptsFittedCircleButNotTwoSourcesForOneEnd()
    {
        var graph = new ProjectDocument
        {
            Nodes = [Node("image", "ImageInput"), Node("edge", "CircleEdgePoints"), Node("circle", "CircleFit"),
                Node("distance", "DistanceMeasure")],
            Connections = [new("image", "Image", "edge", "Image"), new("edge", "Points", "circle", "Points"),
                new("circle", "Fit", "distance", "CircleFitB")]
        };
        Assert.Contains(Check(graph).Errors, error => error.Contains("CircleFitA"));
        graph.Nodes[3] = Node("distance", "DistanceMeasure", new DistanceMeasureOptions { UseFixedPointA = true });
        var valid = Check(graph);
        Assert.True(valid.Passed, valid.ToJson());
        Assert.Empty(valid.Warnings);
        graph.Connections.Add(new("circle", "Center", "distance", "PointB"));
        Assert.Contains(Check(graph).Errors, error => error.Contains("CircleFitB"));
        graph.Connections.RemoveAt(3);
        graph.Nodes[3] = Node("distance", "DistanceMeasure", new DistanceMeasureOptions { Mode = DistanceMeasureMode.PointToLine });
        Assert.False(Check(graph).Passed);
    }

    private NativeOperatorGuide.GraphCheck Check(ProjectDocument project) =>
        _guide.Check(JsonSerializer.Serialize(project, JsonDefaults.Options));

    [Fact]
    public void NativeCheckGuardsAgainstGuessedOperatorsParametersAndMismatchedPorts()
    {
        var project = new ProjectDocument
        {
            Nodes = [Node("image","ImageInput"), Node("caliper","Caliper"), Node("edge","LineFit"), Node("box","RectangleFromLines")],
            Connections = [new("image","Image","caliper","Image"), new("caliper","Points","edge","Points"),
                new("edge","Line","box","Top"), new("edge","Fit","box","Left"),
                new("edge","Fit","box","Bottom"), new("edge","Fit","box","Right")]
        };
        var error = Check(project);
        Assert.False(error.Passed);
        Assert.Contains(error.Warnings, warning => warning.Contains("edge.Fit"));
        project.Connections[2] = project.Connections[2] with { SourcePort = "Fit" };
        Assert.True(Check(project).Passed);
        project.Nodes.Add(Node("unknown","DoesNotExist"));
        Assert.False(Check(project).Passed);
        project.Nodes[^1] = Node("show","ImageDisplay",new { MarkROIcentre = true });
        project.Connections.Add(new("image","Image","show","Image"));
        Assert.Contains(Check(project).Errors, e => e.Contains("MarkROIcentre"));
        project.Nodes[^1] = Node("show","ImageDisplay");
        project.Connections.Add(new("box","Corners","show","Corners"));
        Assert.Contains(Check(project).Warnings, w => w.Contains("MarkRoiCenter"));
        project.Nodes[^1] = Node("show","ImageDisplay",new { MarkRoiCenter = true });
        project.Connections.Add(new("box","ROI","show","ROI"));
        Assert.False(Check(project).Passed);
    }

    [Fact]
    public void StaticCheckDoesNotReadImagesOrWriteOutputsAndReportsConditionalLine()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        var graph = new ProjectDocument
        {
            Nodes = [Node("input","ImageInput",new { Path = path }), Node("save","SaveImage",
                    new { OutputDirectory = Path.GetDirectoryName(path), FileName = Path.GetFileNameWithoutExtension(path) }),
                Node("point","Caliper"), Node("fit","LineFit"), Node("angle","AngleMeasure")],
            Connections = [new("input","Image","save","Image"), new("input","Image","point","Image"),
                new("point","Points","fit","Points"), new("fit","Line","angle","LineA")]
        };
        var result = Check(graph);
        Assert.True(result.Passed, result.ToJson());
        Assert.Contains(result.Warnings, w => w.Contains("fit.Line"));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void MissingFitShowsReasonAndNoInventedGeometry()
    {
        var fit = LineFitProcessor.Process(new EdgePointSet([]), new());
        var detail = OutputInspector.Describe(new("fit", "Fit", "invalid", fit));
        Assert.Equal("几何测量", OutputInspector.Category(fit));
        Assert.Contains(detail.Fields, f => f.Name == "错误原因" && f.Value == fit.Result.ErrorReason);
        Assert.DoesNotContain(detail.Fields, f => f.Name == "原点 X");
    }
}

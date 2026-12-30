using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class ProjectionOriginTests
{
    private static NodeSpecification N(string id, string type, object? p = null) =>
        new(id, type, id, JsonDefaults.Element(p ?? new { }));

    [Theory]
    [InlineData("CropImage", "CroppedImage")]
    [InlineData("ResizeImage", "ResizedImage")]
    [InlineData("UndistortImage", "CorrectedImage")]
    public void RejectsUnmappedCoordinatesButAllowsExplicitMappingAndRepair(string type, string port)
    {
        var validator = new GraphValidator(BuiltinRegistration.CreateRegistry());
        List<NodeSpecification> nodes = [N("in", "ImageInput"), N("pre",type), N("detect","DetectCalibrationBoard"),
            N("select","PointSetSelect"), N("plane","LoadPlanarCalibration"), N("project","PixelToCalibratedPlane")];
        List<NodeConnection> edges = [new("in","Image","pre","Image"),new("pre",port,"detect","Image"),
            new("detect","Corners","select","Points"),new("select","X","project","PixelU"),
            new("select","Y","project","PixelV"),new("in","Image","project","Image"),
            new("plane","PlaneCalibration","project","PlaneCalibration")];
        if (type == "UndistortImage")
        {
            nodes.Add(N("cal","LoadCameraCalibration"));
            edges.Add(new("cal","Calibration","pre","Calibration"));
        }
        Assert.Empty(validator.ValidateStructure(new(nodes, edges), false));
        Assert.Contains(validator.Validate(new(nodes,edges),false), s => s.Contains("映回原图"));
        if (type == "UndistortImage") return;
        nodes.AddRange([N("transform","TransformCreate"),N("mapped","MapGeometry")]);
        edges.RemoveAt(2);
        edges.AddRange([new("pre","CoordinateTransform","transform","Affine"),new("transform","Transform","mapped","Transform"),
            new("detect","Corners","mapped","Points"),new("mapped","MappedPoints","select","Points")]);
        Assert.Empty(validator.Validate(new(nodes,edges),false));
        edges[2]=new("select","Y","project","PixelU");
        Assert.Contains(validator.Validate(new(nodes,edges),false), s=>s.Contains("轴向接反"));
    }

    [Fact]
    public void RejectsCrossCameraDetectionEvenAfterMappingButAllowsReferenceWindow()
    {
        var validator = new GraphValidator(BuiltinRegistration.CreateRegistry());
        List<NodeSpecification> nodes=[N("a","ImageInput"),N("b","ImageInput"),N("blobs","BlobDetection"),
            N("adapt","CollectionAdapter"),N("pick","CollectionSelect"),N("roi","ItemToRoi"),N("plane","LoadPlanarCalibration"),
            N("project","PixelToCalibratedPlane")];
        List<NodeConnection> edges=[new("a","Image","blobs","Image"),new("blobs","BlobResults","adapt","Blobs"),
            new("adapt","Collection","pick","Collection"),new("pick","Item","roi","Item"),new("roi","ROI","project","TargetRoi"),
            new("b","Image","project","Image"),new("plane","PlaneCalibration","project","PlaneCalibration")];
        Assert.Contains(validator.Validate(new(nodes,edges),false),s=>s.Contains("同一帧"));
        edges.Add(new("b","Image","roi","TargetImage"));
        Assert.Contains(validator.Validate(new(nodes,edges),false),s=>s.Contains("同一帧"));
        nodes.Add(N("reference","RoiCollection"));
        edges[2]=new("reference","Collection","pick","Collection");
        edges.Add(new("a","Image","reference","Image"));
        Assert.Empty(validator.Validate(new(nodes,edges),false));
    }

    [Fact]
    public async Task TargetPointAndDynamicRoiRetainMeasuredFrameAcrossSingleNodeSnapshots()
    {
        var camera = new CameraCalibrationResource(1,CameraCalibrationResource.PinholeModel,100,100,100,100,50,50,
            [0,0,0,0,0],new("test","lens","original"));
        Point2D[] xy=[new(10,10),new(90,10),new(90,90),new(10,90),new(50,50)];
        var pairs=xy.Select((p,i)=>new PlaneCorrespondence($"P{i}",p,p,i<4 ? CalibrationGroup.Fit : CalibrationGroup.Validation)).ToArray();
        var map = PlanarCalibration.Solve(camera,"base",0,pairs,.01).Map;
        using var a = new ImageFrameBuilder(100,100,PixelFormat.Mono8).Build();
        using var b = new ImageFrameBuilder(100,100,PixelFormat.Mono8).Build();
        var executor = new RuntimeExecutor(BuiltinRegistration.CreateRegistry());
        var spec=N("project","PixelToCalibratedPlane");
        var set=new EdgePointSet([new(50,50)]) { SourceFrameId=a.FrameId };
        var point=NativeGeometry.Select(set,0).Points;
        Assert.Equal(a.FrameId,point.SourceFrameId);
        var input=new Dictionary<string,object>{{"Image",a},{"PlaneCalibration",map},{"TargetPoints",point}};
        using (var ok=await executor.ExecuteSingleAsync(spec,input)) Assert.True(ok.Nodes["project"].Output<bool>("Found"));
        input["Image"]=b;
        using (var wrong=await executor.ExecuteSingleAsync(spec,input)) { Assert.False(wrong.Success); Assert.Empty(wrong.Nodes["project"].Outputs); }
        input["TargetPoints"]=new EdgePointSet([]);
        using (var empty=await executor.ExecuteSingleAsync(spec,input)) Assert.False(empty.Nodes["project"].Output<bool>("Found"));
        input["TargetPoints"]=new EdgePointSet(xy);
        using (var many=await executor.ExecuteSingleAsync(spec,input)) Assert.False(many.Success);
        input.Remove("TargetPoints");
        var item=new DetectionItem(new(Guid.NewGuid(),"det",0,a.FrameId,"image","d"),new(1,"part",.99,new(40,40,20,20)));
        using var detection=await executor.ExecuteSingleAsync(N("box","ItemToRoi"),new Dictionary<string,object>{{"Item",item}});
        var roi=detection.Nodes["box"].Output<RotatedRectRoi>("ROI");
        Assert.Equal(a.FrameId,roi.SourceFrameId);
        input["TargetRoi"]=roi;
        using (var wrong=await executor.ExecuteSingleAsync(spec,input)) Assert.False(wrong.Success);
        input["Image"]=a;
        using (var ok=await executor.ExecuteSingleAsync(spec,input)) Assert.True(ok.Nodes["project"].Output<bool>("Found"));
    }
}

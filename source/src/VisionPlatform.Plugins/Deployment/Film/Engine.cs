using System.Text.Json;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace Ccd2;

// Keep the existing VF port contracts but return only the validated station snapshot.
// No algorithm-package calibration paths are used at runtime.
internal sealed class SnapshotNode(NodeDescriptor descriptor, string port, object value) : IExecutableNode
{
    public NodeDescriptor Descriptor => descriptor;
    public IReadOnlyList<string> ValidateParameters(JsonElement p) => [];
    public ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string,object>{{port,value}}));
    }
}

internal record XY(double X, double Y);
internal record Result(string Status, bool Found, string CalibrationMode, string RobotBaseFrame,
    XY? RobotBaseMm, double? RobotBaseRDegrees, string? Detail, string? Reason)
{
    public static Result Fail(string mode, string reason, string detail, string status="processing_error")
        => new(status,false,mode,"robot_base",null,null,detail,reason);
}

internal sealed class Engine : IAsyncDisposable
{
    private readonly RuntimeExecutionSession session = new();
    private readonly Func<ImageFrame,CancellationToken,Task<RunResult>> run;
    private readonly string mode;
    private static readonly Dictionary<string,string> Required = new()
    {
        ["input"]="ImageInput", ["intrinsics"]="LoadCameraCalibration", ["extrinsics"]="LoadEyeToHandCalibration",
        ["plane"]="PlaneReferences", ["base"]="FilmCablePose", ["display"]="ImageDisplay"
    };

    public Engine(ProjectDocument project, Calibration site)
    {
        mode = site.Mode;
        var catalog = BuiltinRegistration.CreateRegistry();
        var registry = new NodeRegistry();
        foreach(var (id,type) in Required)
        {
            var n = project.Nodes.SingleOrDefault(n=>n.NodeId==id);
            if (n==null || !n.IsEnabled || n.NodeTypeId!=type || project.Nodes.Count(x=>x.IsEnabled && x.NodeTypeId==type)!=1)
                throw new InvalidDataException($"缺少或重复的接口节点 {id}/{type}");
        }
        StationPolicy.Validate(project,"input",null,null);
        if(!project.Connections.Any(c=>c.SourceNodeId=="base" && c.SourcePort=="CableArrow" &&
            c.TargetNodeId=="display" && c.TargetPort=="Arrow")) throw new InvalidDataException("缺少排线箭头连接");
        foreach (var type in project.Nodes.Select(n=>n.NodeTypeId).Distinct())
        {
            var d = catalog.FindDescriptor(type) ?? throw new InvalidDataException($"未安装算子 {type}");
            if (type=="LoadCameraCalibration") registry.Register(type,()=>new SnapshotNode(d,"Calibration",site.Camera));
            else if (type=="LoadEyeToHandCalibration") registry.Register(type,()=>new SnapshotNode(d,"Extrinsics",site.Pose));
            else registry.Register(type,()=>catalog.Create(type));
        }
        var nodes = project.Nodes.Select(n=>n.NodeId switch
        {
            "plane" => n with { Parameters = JsonDefaults.Element(
                n.Parameters.Deserialize<PlaneReferenceOptions>(JsonDefaults.Options)! with { PlaneZMm=site.Z }) },
            "base" => n with { Parameters = JsonDefaults.Element(
                n.Parameters.Deserialize<FilmCablePoseOptions>(JsonDefaults.Options)! with { RobotROffsetDegrees=site.Offset }) },
            _ => n
        }).ToList();
        project = project with { Nodes=nodes };
        var errors = new ProjectStore(registry).Validate(project,Files.Root);
        if (errors.Count!=0) throw new InvalidDataException(string.Join(" / ",errors));
        run=new RuntimeExecutor(registry,null,session).PrepareImagePlan(project.ToGraph(),"input",Files.Root);
    }

    public async Task<Result> Process(ImageFrame frame, Action<ImageFrame>? annotate, CancellationToken token = default)
    {
        if(frame.Width!=Files.Width || frame.Height!=Files.Height || frame.PixelFormat!=PixelFormat.Mono8)
            return Result.Fail(mode,"invalid_image","要求原始 3072×2048 Mono8 图像。");
        using var output=await run(frame,token);
        token.ThrowIfCancellationRequested();
        if(!output.Success)
        {
            var err=output.Nodes.Values.FirstOrDefault(n=>n.ErrorMessage!=null);
            return Result.Fail(mode,"execution_error",err==null ? "算法执行异常" : $"{err.NodeId} {err.ErrorMessage}");
        }
        var node=output.Nodes["base"];
        if(!node.Output<bool>("Found"))
        {
            var detail=node.Outputs.GetValueOrDefault("Reason") as string ?? "未获得有效定位";
            if(output.Nodes.TryGetValue("split",out var split) && split.Outputs.GetValueOrDefault("Found") is false)
            {
                var missing=output.Nodes.TryGetValue("contour",out var contour) && contour.Outputs.GetValueOrDefault("Count") is 0;
                return Result.Fail(mode,missing?"no_film":"invalid_outline",
                    missing?"未找到符合面积条件的膜片内框。":split.Outputs.GetValueOrDefault("Reason") as string ?? detail,"not_found");
            }
            if(output.Nodes.TryGetValue("box",out var box) && box.Outputs.GetValueOrDefault("Found") is false)
                return Result.Fail(mode,"fit_failed",box.Outputs.GetValueOrDefault("Reason") as string ?? detail,"not_found");
            return Result.Fail(mode,detail.Contains("排线")?"direction_unknown":"invalid_geometry",detail,"not_found");
        }
        var x=node.Output<double>("BaseXmm");
        var y=node.Output<double>("BaseYmm");
        var angle=node.Output<double>("BaseRDegrees");
        if(!double.IsFinite(x) || !double.IsFinite(y) || !(angle is >=-280 and <=80))
            return Result.Fail(mode,"invalid_coordinates","基座坐标无效或 R 超出约定范围。");
        var image=output.Nodes["display"].Output<ImageFrame>("Image");
        if (image.Width!=Files.Width || image.Height!=Files.Height || image.PixelFormat!=PixelFormat.BGR8)
            return Result.Fail(mode,"bad_overlay","标注图不符合 3072×2048 BGR8。");
        annotate?.Invoke(image);
        return new Result("ok",true,mode,"robot_base",new XY(x,y),angle,null,null);
    }

    public ValueTask DisposeAsync()=>session.DisposeAsync();
}

using System.Text.Json;
using VisionPlatform.Plugins.Deployment;
using System.Text.Json.Serialization;
using OpenCvSharp;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Imaging;
using VisionPlatform.Algorithms.Blob;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Execution;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Deployment.Panel;

public sealed record Wave(double MinMeanV,double MaxMeanV,int BrightDelta,int SmallBlackDelta);
record Recipe(string RecipeId,string RecipeVersion,int LocalWindow,int[] BrightArea,int[] SmallBlackArea,Dictionary<string,Wave> Waveforms,
    int[]? Roi=null,PanelOptions? Panel=null,AnomalyOptions? Anomaly=null);
record Box(int X,int Y,int Width,int Height);
record Defect(string Type,double CenterX,double CenterY,Box Box,int AreaPx);
record Report(string Status,string? ErrorCode,string Message,List<Defect> Defects,double? MeanV=null,double[]? MeanRgb=null,Box? ScreenBox=null,Box? CameraBox=null)
{
    public static Report Invalid(string code,string message)=>new("INVALID_INPUT",code,message,[]);
}
sealed class Detector : IAsyncDisposable
{
    public static readonly string[] Waveforms = ["white","half-white","dim-white","half-black","red","green","blue"];
    private RuntimeExecutionSession Session { get; init; } = null!;
    public ValueTask DisposeAsync() => Session.DisposeAsync();
    public required Recipe Recipe {get;init;}
    public required Func<ImageFrame,CancellationToken,Task<RunResult>> Run { get;init; }
    internal static Recipe ParseRecipe(JsonElement element)
    {
        var recipe=element.Deserialize<Recipe>(new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { AllowDuplicateProperties=false, PropertyNameCaseInsensitive=false,
              UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })!;
        bool Area(int[] a)=>a.Length==2 && a[0]>0 && a[0]<=a[1] && a[1]<100000;
        bool validGeometry = recipe.RecipeVersion switch
        {
            "1.1.0" => recipe.Panel is { Valid:true } && recipe.Anomaly is { Valid:true } && recipe.Roi == null,
            "1.0.0" => recipe.Panel == null && recipe.Anomaly == null &&
                recipe.Roi is [>=0,>=0,<3072,<2048] && recipe.Roi[0]<recipe.Roi[2] && recipe.Roi[1]<recipe.Roi[3],
            _ => false
        };
        if(recipe.RecipeId!="panel-v1"||!validGeometry||
           !Area(recipe.BrightArea)||!Area(recipe.SmallBlackArea)||recipe.LocalWindow is <3 or >255||recipe.LocalWindow%2==0||
           !recipe.Waveforms.Keys.ToHashSet().SetEquals(Waveforms)||
           recipe.Waveforms.Values.Any(w=>w.MinMeanV<30||w.MaxMeanV>255||w.MinMeanV>=w.MaxMeanV||
               w.BrightDelta is <1 or >254||w.SmallBlackDelta is <1 or >254))
            throw new InvalidDataException("配方参数或版本无效");
        return recipe;
    }

    public static async Task<Detector> PrepareAsync(RecipeSnapshot snapshot, string root, CancellationToken token, bool qualify = true)
    {
        string dir=Path.Combine(root,"Recipes");
        var recipe=ParseRecipe(snapshot.Recipe!.Value);
        var registry=BuiltinRegistration.CreateRegistry();
        var graph=snapshot.Project;
        var errors=new ProjectStore(registry).Validate(graph, dir);
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" / ",errors));
        StationPolicy.Validate(graph,"image","judge",null);
        var session=new RuntimeExecutionSession();
        try
        {
            var det=new Detector{Recipe=recipe,Session=session,Run=new RuntimeExecutor(registry,null,session)
                .PrepareImagePlan(graph.ToGraph(),"image",dir)};
            const int width=1536, height=1024;
            var warm=new byte[width*height*3];
            if (recipe.Panel == null) Array.Fill(warm,(byte)150);
            else for(int y=150;y<690;y++)Array.Fill(warm,(byte)150,(y*width+130)*3,1180*3);
            var result=await det.Inspect(warm,width,height,width*3,"RGB8","white",token);
            if(result.Status!="OK")throw new InvalidDataException("预热自检失败 "+result.Status);
            if (qualify) await PanelQualification.QualifyAsync(det, root, token);
            return det;
        }
        catch { await session.DisposeAsync(); throw; }
    }

    public async Task<Report> Inspect(byte[] data,int width,int height,int stride,string format,string wave,CancellationToken ct)
    {
        var param=Recipe.Waveforms[wave];
        // The original VF graph converts RGB8/Mono8 to BGR8 before HSV.
        using var frame=FrameFactory.CopyFrom(data,width,height,format=="RGB8"?PixelFormat.RGB8:PixelFormat.Mono8,stride);
        using var run=await Run(frame,ct);
        ct.ThrowIfCancellationRequested();
        if(!run.Success)throw new InvalidOperationException(run.ErrorMessage??"VF 执行失败");
        var mean=Math.Round(run.Nodes["light"].Output<double>("Mean"),5);
        if(mean<param.MinMeanV || !run.Nodes["bright"].Output<bool>("Result"))
            return new("SKIP_DARK","LOW_LIGHT","亮度不足，请复测",[],mean);
        if(mean>param.MaxMeanV)return new("INVALID_INPUT","OVEREXPOSED","图像亮度超出配方上限",[],mean);
        double[]? rgb=null;
        using var bgr = format == "RGB8" ? new OpenCvImageLease(run.Nodes["bgr"].Output<ImageFrame>("ConvertedImage")) : null;
        if(bgr != null){
            if (bgr.Mat.Cols!=width || bgr.Mat.Rows!=height || bgr.Mat.Type()!=MatType.CV_8UC3)
                throw new InvalidDataException("BGR 图像必须保持原图尺寸和格式");
            var m=Cv2.Mean(bgr.Mat);
            rgb=[Math.Round(m.Val2,3),Math.Round(m.Val1,3),Math.Round(m.Val0,3)];
        }
        using var value=new OpenCvImageLease(run.Nodes["value"].Output<ImageFrame>("ChannelImage"));
        if (value.Mat.Cols!=width || value.Mat.Rows!=height || value.Mat.Type()!=MatType.CV_8UC1)
            throw new InvalidDataException("亮度通道必须保持原图尺寸和格式");
        var hits=new List<Defect>();
        PanelRegion? panel=null;
        var solids=run.Nodes["solids"].Output<BlobResults>("FilteredBlobs").Items.ToList();
        if (Recipe.Panel != null)
        {
            using var binary=new OpenCvImageLease(run.Nodes["otsu"].Output<ImageFrame>("BinaryImage"));
            if (binary.Mat.Cols!=width || binary.Mat.Rows!=height || binary.Mat.Type()!=MatType.CV_8UC1)
                throw new InvalidDataException("二值图必须保持原图尺寸和格式");
            panel=PanelRegion.Locate(binary.Mat,Recipe.Panel);
            if(panel==null)return new("INVALID_INPUT","SCREEN_NOT_FOUND","未定位到完整屏幕，请检查摆放和曝光",[],mean,rgb);
            solids.RemoveAll(b => b.Bounds.Width >= panel.Bounds.Width || b.Bounds.Height >= panel.Bounds.Height);
            // At reduced magnification the camera can be smaller than the VF opening kernel.
            // Recover these candidates from the original Otsu mask, before morphology.
            if (panel.NeedsReview)
            {
                var options = new BlobOptions { Threshold = 127, MinArea = panel.MinimumArea };
                using var clipped = panel.InteriorDarkMask(binary.Mat);
                using var clippedFrame = FrameFactory.CopyFromMat(clipped,PixelFormat.Mono8);
                var raw = BlobDetector.Detect(clippedFrame, null, options, ct);
                foreach (var blob in raw.Items)
                {
                    if (!panel.IsPanelSolid(blob)) continue;
                    if (solids.Any(s => s.Bounds.X <= blob.CenterX && s.Bounds.Y <= blob.CenterY &&
                        s.Bounds.X + s.Bounds.Width > blob.CenterX && s.Bounds.Y + s.Bounds.Height > blob.CenterY)) continue;
                    solids.Add(blob);
                }
            }
            panel.FindCamera(solids);
        }
        bool Inside(BlobResult blob)
        {
            if (panel != null) return panel.Accept(blob);
            // Legacy ROI coordinates were calibrated on the original sensor.
            var roi=Recipe.Roi!;
            double x=blob.CenterX*3072/width, y=blob.CenterY*2048/height;
            return x>=roi[0] && x<=roi[2] && y>=roi[1] && y<=roi[3];
        }
        ct.ThrowIfCancellationRequested();
        void Add(string kind,BlobResult b){
            if(hits.Count>=2000)throw new InvalidDataException("候选过多，结果未截断为合格");
            var z=b.Bounds;
            if (z.X < 0 || z.Y < 0 || z.X+z.Width > width || z.Y+z.Height > height)
                throw new InvalidDataException("缺陷坐标超出原图");
            hits.Add(new(kind,Math.Round(b.CenterX,3),Math.Round(b.CenterY,3),
                new((int)z.X,(int)z.Y,(int)z.Width,(int)z.Height),b.Area));
        }
        foreach (var blob in solids)
            if (Inside(blob)) Add("black_spot",blob);
        foreach (var blob in run.Nodes["rings"].Output<BlobResults>("FilteredBlobs").Items)
            if (Inside(blob)) Add("bubble",blob);
        using var avg=new Mat();
        int window=Recipe.LocalWindow;
        Cv2.Blur(value.Mat,avg,new Size(window,window));
        ct.ThrowIfCancellationRequested();
        // Small spots: test local contrast, shape and intensity against a surrounding annulus.
        foreach(bool positive in new[]{true,false}){
            var range=positive?Recipe.BrightArea:Recipe.SmallBlackArea;
            int delta=positive?param.BrightDelta:param.SmallBlackDelta;
            using var residual=new Mat();
            if(positive)Cv2.Subtract(value.Mat,avg,residual);else Cv2.Subtract(avg,value.Mat,residual);
            using var residualFrame=FrameFactory.CopyFromMat(residual,PixelFormat.Mono8);
            var candidates=BlobDetector.Detect(residualFrame,null,new BlobOptions{
                Threshold=(byte)delta,MinArea=range[0],MaxArea=range[1]},ct);
            if(candidates.Count>10000)throw new InvalidDataException("噪声过多，请检查画面");
            foreach(var b in candidates.Items){
                ct.ThrowIfCancellationRequested();
                var q=b.Bounds;
                if(!Inside(b)||b.Circularity is null||b.Circularity<(positive?.38:.48)||
                    b.Area<.54*q.Width*q.Height||q.Width/q.Height is <.60 or >1.67)continue;
                bool Covers(Defect d)=>b.CenterX>=d.Box.X-2 && b.CenterX<d.Box.X+d.Box.Width+2 &&
                    b.CenterY>=d.Box.Y-2 && b.CenterY<d.Box.Y+d.Box.Height+2;
                if(hits.Any(d=>Covers(d) && (!positive || d.Type!="bubble")))continue;
                int cx=(int)Math.Round(b.CenterX),cy=(int)Math.Round(b.CenterY);
                int radius=(int)Math.Ceiling(Math.Max(q.Width,q.Height)*.75)+2;
                var bg=new List<byte>(100);
                for(int i=0;i<64;i++){
                    double angle=i*Math.PI/32;
                    int x=cx+(int)Math.Round(radius*Math.Cos(angle)),y=cy+(int)Math.Round(radius*Math.Sin(angle));
                    if(x>=0&&x<width&&y>=0&&y<height)bg.Add(value.Mat.At<byte>(y,x));
                }
                if(bg.Count==0)continue;
                bg.Sort();
                int center=value.Mat.At<byte>(cy,cx);
                if(positive ? center-bg[bg.Count*4/5]<delta : bg[bg.Count/5]-center<delta)continue;
                if(positive)hits.RemoveAll(d=>d.Type=="bubble"&&Covers(d));
                Add(positive?"bright_spot":"black_spot",b);
            }
        }
        if (panel != null) AnomalyDetector.Append(value.Mat, bgr?.Mat, panel, hits, Recipe.Anomaly!, ct);
        return new(hits.Count>0?"NG":"OK",null,hits.Count>0?"检出缺陷":"未检出缺陷",hits,mean,rgb,panel?.Bounds,panel?.Camera);
    }
}

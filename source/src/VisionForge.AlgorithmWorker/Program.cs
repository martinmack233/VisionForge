using System.Buffers.Binary;
using System.Diagnostics;
using VisionPlatform.Plugins.Deployment;
using VisionPlatform.Plugins.Deployment.Panel;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Principal;

static class Wire
{
    public const string Version="1.1.1",Protocol="1.0";
    public static readonly JsonSerializerOptions Options=new(JsonSerializerDefaults.Web);
    public static readonly string Root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,".."));
    public static string RecipeVersion { get; set; } = "";
    public static JsonObject Manifest()=>JsonNode.Parse(File.ReadAllBytes(Path.Combine(Root,"algorithm-package.json")))!.AsObject();
    public static string Str(JsonObject obj,string name)=>obj[name] is JsonValue j&&j.TryGetValue<string>(out var s)?s:"";
    public static int Int(JsonObject obj,string name)=>obj[name] is JsonValue j&&j.TryGetValue<int>(out var i)?i:-1;
    public static bool Id(JsonNode? id)=>id is JsonValue v&&((v.TryGetValue<string>(out var s)&&!string.IsNullOrWhiteSpace(s)&&s.Length<=128)||v.TryGetValue<long>(out _));
    public static async Task<(JsonObject json,int bytes)> Read(Stream pipe,CancellationToken token=default)
    {
        byte[] header=new byte[12];
        await pipe.ReadExactlyAsync(header,token);
        uint n=BinaryPrimitives.ReadUInt32LittleEndian(header);
        ulong pixels=BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(4));
        if(n is <2 or >1048576||pixels>134217728)throw new InvalidDataException("消息长度超限");
        byte[] meta=new byte[n];
        await pipe.ReadExactlyAsync(meta,token);
        if(JsonNode.Parse(meta) is not JsonObject obj)throw new InvalidDataException("需要 JSON 对象");
        _=obj.Count;
        return (obj,(int)pixels);
    }
    public static async Task Write(Stream pipe,object message,ReadOnlyMemory<byte> payload=default,CancellationToken ct=default)
    {
        var json=JsonSerializer.SerializeToUtf8Bytes(message,Options);
        if(json.Length>1048576)throw new InvalidDataException("响应过大");
        byte[] head=new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(head,(uint)json.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(4),(ulong)payload.Length);
        await pipe.WriteAsync(head,ct);
        await pipe.WriteAsync(json,ct);
        if(!payload.IsEmpty)await pipe.WriteAsync(payload,ct);
        await pipe.FlushAsync(ct);
    }
}
sealed class Worker(Stream pipe, LiveWorker<Detector> detector)
{
    sealed class Job(JsonObject request)
    {
        public JsonObject Request=request;
        public CancellationTokenSource Cancel=new();
        public bool UserCancelled;
        public Stopwatch Timer=Stopwatch.StartNew();
    }
    readonly object sync=new();
    readonly SemaphoreSlim writer=new(1,1);
    Job? active;
    Task pending=Task.CompletedTask;
    async Task Send(object obj)
    {
        await writer.WaitAsync();
        try{await Wire.Write(pipe,obj);}
        finally{writer.Release();}
    }
    object Response(JsonObject m,Report report,double elapsed=0,string? activeRevision=null)=>new{
        type="result",sessionId=Wire.Id(m["sessionId"])?m["sessionId"]:null,requestId=Wire.Id(m["requestId"])?m["requestId"]:null,algorithmVersion=Wire.Version,
        recipeId=Wire.Id(m["recipeId"])?m["recipeId"]:null,recipeVersion=Wire.Str(m,"recipeId")=="panel-v1"?Wire.RecipeVersion:null,
        screenModelId=Wire.Id(m["screenModelId"])?m["screenModelId"]:null,waveformId=Wire.Id(m["waveformId"])?m["waveformId"]:null,exposureUs=m["exposureUs"] is JsonValue val && val.TryGetValue<double>(out double u)&&double.IsFinite(u)?u:(double?)null,
        width=Wire.Int(m,"width"),height=Wire.Int(m,"height"),elapsedMs=Math.Round(elapsed,2),
        activeRevision,report.Status,report.Defects,report.ErrorCode,report.Message,report.MeanV,report.MeanRgb,report.ScreenBox,report.CameraBox};
    static Report Cancelled(bool user)=>new("CANCELLED",user?"CANCELLED":"TIMEOUT",user?"已取消":"检测超时",[]);
    Report? Validate(JsonObject m,int n)
    {
        if(!Wire.Id(m["sessionId"])||!Wire.Id(m["requestId"]))return Report.Invalid("BAD_ID","缺少有效的会话或请求编号");
        if(!Wire.Id(m["screenModelId"]))return Report.Invalid("BAD_MODEL","缺少屏幕型号");
        if(Wire.Str(m,"recipeId")!="panel-v1")return Report.Invalid("RECIPE_NOT_FOUND","配方不存在");
        var wave=Wire.Str(m,"waveformId");
        if(wave=="black")return Report.Invalid("HOST_EXEMPT","纯黑免检由上位机记录");
        if(!Detector.Waveforms.Contains(wave))return Report.Invalid("BAD_WAVEFORM","波形不支持");
        int width = Wire.Int(m,"width");
        int height = Wire.Int(m,"height");
        if(width <= 0 || height <= 0)
            return Report.Invalid("BAD_SIZE","图像宽高必须为正整数");
        int channels = Wire.Str(m,"pixelFormat") switch { "RGB8" => 3, "Mono8" => 1, _ => 0 };
        if(channels == 0) return Report.Invalid("BAD_FORMAT","需要 RGB8 或 Mono8");
        int stride = Wire.Int(m,"stride");
        if(stride < (long)width * channels)
            return Report.Invalid("BAD_STRIDE","行步长过小");
        if((long)stride * height != n || Wire.Int(m,"bufferLength") != n)
            return Report.Invalid("BAD_LENGTH","像素长度必须等于 stride × height");
        if(Wire.Int(m,"timeoutMs") is <1 or >600000)return Report.Invalid("BAD_TIMEOUT","超时范围 1–600000 ms");
        if(m["exposureUs"] is not JsonValue e|| !e.TryGetValue<double>(out double us)||!double.IsFinite(us)||us<=0)
            return Report.Invalid("BAD_EXPOSURE","曝光必须为正数");
        return null;
    }
    async Task Process(Job job,byte[] data)
    {
        var m=job.Request;
        int limit=Wire.Int(m,"timeoutMs");
        Report r;
        string? revision=null;
        try{
            job.Cancel.CancelAfter(limit);
            r=await detector.UseAsync(d =>
            {
                revision=detector.Revision;
                if (Environment.GetEnvironmentVariable("VF_RECIPE_TRACE") == "1")
                    Console.Error.WriteLine(JsonSerializer.Serialize(new { revision=detector.Revision,
                        sessionId=m["sessionId"],requestId=m["requestId"] }));
                return d.Inspect(data,Wire.Int(m,"width"),Wire.Int(m,"height"),Wire.Int(m,"stride"),Wire.Str(m,"pixelFormat"),
                    Wire.Str(m,"waveformId"),job.Cancel.Token);
            }, job.Cancel.Token);
        }catch(OperationCanceledException){ r=Cancelled(job.UserCancelled); }
        catch(Exception ex){Console.Error.WriteLine(ex);r=new("ERROR","ENGINE_ERROR","算法执行失败，请检查标准错误输出",[]);}
        lock(sync){
            if(job.UserCancelled||job.Cancel.IsCancellationRequested||job.Timer.Elapsed.TotalMilliseconds>=limit)r=Cancelled(job.UserCancelled);
            active=null;
            job.Cancel.Dispose();
        }
        await Send(Response(m,r,job.Timer.Elapsed.TotalMilliseconds,revision));
    }
    public async Task Serve()
    {
        var scratch=new byte[65536];
        try{
            while(true){
                var (m,n)=await Wire.Read(pipe);
                var type=Wire.Str(m,"type");

                Report? bad=type=="inspect"?Validate(m,n):n!=0?Report.Invalid("CONTROL_PIXELS","控制消息不能带图像"):null;
                if(type=="inspect"&&bad==null){
                    lock(sync)if(active!=null)bad=new("ERROR","BUSY","当前工位忙",[]);
                }
                if(bad!=null){
                    while(n>0){int len=Math.Min(n,scratch.Length);await pipe.ReadExactlyAsync(scratch.AsMemory(0,len));n-=len;}
                    await Send(Response(m,bad));continue;
                }
                if(type=="inspect"){
                    var data=GC.AllocateUninitializedArray<byte>(n);
                    await pipe.ReadExactlyAsync(data);
                    await pending;
                    var job=new Job(m);
                    lock(sync)active=job;
                    pending=Task.Run(()=>Process(job,data));
                    continue;
                }
                if(type is "cancel" or "shutdown"){
                    bool match;
                    lock(sync){
                        match=active!=null&&(type=="shutdown"||
                            (JsonNode.DeepEquals(m["sessionId"],active.Request["sessionId"])&&
                             JsonNode.DeepEquals(m["targetRequestId"]??m["requestId"],active.Request["requestId"])));
                        if(match){active!.UserCancelled=true;active.Cancel.Cancel();}
                    }
                    if(type=="shutdown")await pending;
                    await Send(new{type=type+"Ack",sessionId=Wire.Id(m["sessionId"])?m["sessionId"]:null,requestId=Wire.Id(m["requestId"])?m["requestId"]:null,accepted=match||type=="shutdown"});
                    if(type=="shutdown")return;
                }else await Send(Response(m,Report.Invalid("BAD_TYPE","未知消息类型")));
            }
        }finally{
            lock(sync)active?.Cancel.Cancel();
            await pending;
        }
    }
}
class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding=new System.Text.UTF8Encoding(false);
        if(args is ["--self-test"])return await SelfTest.Run();
        if (args is ["--publish", _] or ["--status"] or ["--rollback"])
        {
            try
            {
                var channel = new RecipeChannel(Wire.Root, RecipeChannel.Panel);
                channel.VerifyPanelRuntime();
                var state = channel.State();
                if (args is ["--publish", var draft])
                {
                    var path = Path.GetFullPath(draft);
                    if (RecipeChannel.IsManagedPath(path)) throw new InvalidDataException("请选择调试副本。");
                    var graph = JsonSerializer.Deserialize<VisionPlatform.Runtime.Projects.ProjectDocument>(
                        File.ReadAllText(path), VisionPlatform.Contracts.Nodes.JsonDefaults.Options)!;
                    state = await channel.PublishAsync(graph, state.Generation, Path.Combine(Path.GetDirectoryName(path)!, "panel-v1.json"));
                }
                if (args is ["--rollback"]) state = channel.Rollback(state.Generation);
                if (args[0] != "--status") state = await channel.ConfirmPanelAsync(state);
                Console.WriteLine(JsonSerializer.Serialize(new { worker=Environment.ProcessPath, version=Wire.Version,
                    online=channel.WorkerRunning(), state }, Wire.Options));
                return state.Error == null && state.Pending == null ? 0 : 1;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        string Arg(string name){int i=Array.IndexOf(args,name);return i<0||i+1>=args.Length?"":args[i+1];}
        var name=Arg("--pipe");
        if(string.IsNullOrWhiteSpace(name)){Console.Error.WriteLine("用法 --pipe <name> --protocol 1.0 或 --self-test");return 2;}
        using var pipe=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
        string code="STARTUP_FAILED";
        try{
            await pipe.ConnectAsync(15000);
            if(Arg("--protocol")!=Wire.Protocol){code="PROTOCOL_MISMATCH";throw new InvalidDataException("仅支持协议 1.0");}
            var manifest=Wire.Manifest();
            Wire.RecipeVersion=Wire.Str(manifest,"recipeVersion");
            if(Wire.Str(manifest,"protocolVersion")!=Wire.Protocol||Wire.Str(manifest,"algorithmVersion")!=Wire.Version||
               Wire.RecipeVersion is not ("1.1.0" or "1.0.0"))throw new InvalidDataException("清单版本不一致");
            var channel = new RecipeChannel(Wire.Root, RecipeChannel.Panel);
            channel.VerifyPanelRuntime();
            bool first = true;
            await using var engine=await LiveWorker<Detector>.StartAsync(channel, (s,ct) =>
            {
                // Factory and previously acknowledged snapshots have already passed qualification.
                bool qualify = !first;
                first = false;
                return Detector.PrepareAsync(s, Wire.Root, ct, qualify);
            }, monitor: !args.Contains("--offline-test"));
            if (await engine.UseAsync(d => Task.FromResult(d.Recipe.RecipeVersion)) != Wire.RecipeVersion)
                throw new InvalidDataException("配方与清单版本不一致");
            manifest["activeRevision"]=engine.Revision;
            Console.Error.WriteLine($"AlgorithmWorker {Wire.Version} {Wire.Root} active={engine.Revision}");
            manifest["type"]="ready";manifest["sessionId"]=null;manifest["requestId"]=null;
            await Wire.Write(pipe,manifest);
            code="FRAME_ERROR";
            await new Worker(pipe,engine).Serve();
            return 0;
        }catch(Exception ex){
            Console.Error.WriteLine(ex);
            try{if(pipe.IsConnected)await Wire.Write(pipe,new{type="error",sessionId=(string?)null,requestId=(string?)null,status="ERROR",errorCode=code,message=ex.Message});}catch{}
            return 1;
        }
    }
}

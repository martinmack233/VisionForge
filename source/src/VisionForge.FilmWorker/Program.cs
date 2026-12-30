using System.Diagnostics;
using VisionPlatform.Plugins.Deployment;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Imaging;

namespace Ccd2;

internal static class Program
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { WriteIndented=false, Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static object ParseId(string raw)
    {
        if (raw.Length>1024 || string.IsNullOrWhiteSpace(raw)) throw new InvalidDataException("任务 ID 为空或过长。");
        // Canonical decimal numbers keep numeric JSON type. Preserve leading zeroes and text IDs.
        if (Environment.GetEnvironmentVariable("BOJI_FILM_ID_TYPE")!="string" &&
            ulong.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out var n) &&
            raw==n.ToString(CultureInfo.InvariantCulture)) return n;
        return raw;
    }
    static async Task<int> Main(string[] args)
    {
        Console.InputEncoding=new UTF8Encoding(false);
        using var protocol=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)) { AutoFlush=true, NewLine="\n" };
        using var diagnostics=new StreamWriter(Console.OpenStandardError(),new UTF8Encoding(false)) { AutoFlush=true, NewLine="\n" };
        Console.SetError(diagnostics);
        Console.SetOut(diagnostics);
        var sw=Stopwatch.StartNew();
        Package? pack=null;
        Calibration? cal=null;
        bool check=args.FirstOrDefault()=="--check-film", suite=args.FirstOrDefault()=="--self-test";
        try
        {
            if (args is ["--help"])
            {
                protocol.WriteLine("FilmWorker.exe <mapName> | --check-film <image> [--calibration-root <dir>] | --self-test --calibration-root <dir>");
                return 0;
            }
            var explicitRoot=args switch
            {
                ["--check-film",_, "--calibration-root",var root] => Path.GetFullPath(root),
                ["--self-test","--calibration-root",var root] => Path.GetFullPath(root),
                ["--check-film",_] => null,
                [var name] when !name.StartsWith("--") => null,
                _ => throw new ArgumentException("参数错误，请用 --help 查看命令。")
            };
            pack=Package.Load();
            cal=Calibration.Load(explicitRoot ?? Environment.GetEnvironmentVariable(Files.CalEnv),explicitRoot!=null);
            var channel = new RecipeChannel(Files.Root, RecipeChannel.Film);
            // Offline inspection never owns the production worker lease or consumes its pending operation.
            await using var offline = check || suite ? new Engine(channel.Load(channel.State().Active).Project,cal) : null;
            await using var live = offline == null ? await LiveWorker<Engine>.StartAsync(channel,
                (snapshot, token) => FilmQualification.PrepareAsync(snapshot, cal, Files.Root, token)) : null;
            using var shared=check || suite ? null : new SharedFrames(args[0]);
            shared?.SetOverlay(null);
            var ready=new {
                ready=true, algorithm=pack.Version, algorithmVersion=pack.Version, interfaceVersion=Files.Protocol,
                algorithmStamp=pack.Stamp, calibrationStamp=cal.Stamp, calibrationMode=cal.Mode, calibrationValid=true,
                machineId=cal.Machine, calibrationVersion=cal.Revision, cameraSN=cal.Serial,
                robotBaseFrame="robot_base", width=Files.Width, height=Files.Height, inputFormat="Mono8",
                outputFormat="BGR8", outputOffset=shared?.OutputOffset, separateOutput=shared?.Separate,
                startupMs=Math.Round(sw.Elapsed.TotalMilliseconds,3)
            };
            Console.Error.WriteLine(JsonSerializer.Serialize(ready,Json));
            if (shared!=null) Write(ready);

            async Task<Result> Process(string rawId,string? image)
            {
                var timer=Stopwatch.StartNew();
                object? id=null;
                string? revision = null;
                Result result;
                try
                {
                    id=ParseId(rawId);
                    using var frame=image==null ? shared!.Capture() : ImageFile.LoadBounded(image,null,Files.Pixels);
                    result=offline != null ? await offline.Process(frame, null) :
                        await live!.UseAsync(engine => { revision = live.Revision; return engine.Process(frame, shared!.SetOverlay); });
                }
                catch(Exception ex)
                {
                    Console.Error.WriteLine(ex);
                    result=Result.Fail(cal.Mode,id==null?"invalid_id":image!=null?"invalid_image":"processing_error",ex.Message);
                }
                if(!result.Found) shared?.SetOverlay(null);
                double ms=Math.Round(timer.Elapsed.TotalMilliseconds,3);
                var response=new {
                    id,result,annotated=shared!=null && result.Found,calibrationStamp=cal.Stamp,algorithm=pack.Version,
                    algorithmStamp=pack.Stamp,ms,interfaceVersion=Files.Protocol
                };
                Write(response);
                Console.Error.WriteLine(JsonSerializer.Serialize(new {id,revision,algorithm=pack.Version,calibrationStamp=cal.Stamp,
                    result.Status,result.Reason,result.Detail,ms},Json));
                return result;
            }
            if(check) return (await Process("1",Path.GetFullPath(args[1]))).Found ? 0 : 2;
            if(suite)
            {
                var (passed,count)=await FilmQualification.VerifyAsync(Process, Files.Root);
                var ok=count>=8 && count==passed;
                Write(new {selfTest=ok,passed,total=count});
                return ok ? 0 : 2;
            }
            while(await Console.In.ReadLineAsync() is string line) await Process(line,null);
            return 0;
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine(ex);
            Write(new {ready=false,error=ex.Message,algorithm=pack?.Version,algorithmStamp=pack?.Stamp,
                calibrationStamp=cal?.Stamp,interfaceVersion=Files.Protocol,ms=Math.Round(sw.Elapsed.TotalMilliseconds,3)});
            return 1;
        }
        void Write(object value) => protocol.WriteLine(JsonSerializer.Serialize(value,Json));
    }
}

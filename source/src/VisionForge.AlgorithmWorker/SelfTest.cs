using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using OpenCvSharp;

static class SelfTest
{
    record Case(string File,string Status,string? Code,string? Kind,int X,int Y,int Area,int CameraX,int CameraY);
    static void Check(bool valid,string hint){if(!valid)throw new InvalidDataException(hint);}

    public static async Task<int> Run()
    {
        Process? child=null;
        try
        {
            string root=Wire.Root;
            string list=Path.Combine(root,"文件校验清单.json");
            var hashes=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(list))!;
            foreach(var (path,hash) in hashes)
            {
                using var f=File.OpenRead(Path.Combine(root,path));
                Check(Convert.ToHexString(SHA256.HashData(f)).Equals(hash,StringComparison.OrdinalIgnoreCase),path);
            }
            Console.WriteLine($"SHA256 PASS ({hashes.Count})");
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct=limit.Token;
            var manifest=Wire.Manifest();
            Check(Wire.Str(manifest,"protocolVersion")==Wire.Protocol,"protocolVersion");
            var name="VF-Test-"+Guid.NewGuid().ToString("N");
            using var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous);
            child=Process.Start(new ProcessStartInfo(Path.Combine(root,Wire.Str(manifest,"executable"))){
                ArgumentList={"--pipe",name,"--protocol",Wire.Protocol,"--offline-test"},UseShellExecute=false,CreateNoWindow=true
            })!;
            await pipe.WaitForConnectionAsync(ct);
            async Task<JsonObject> Receive()
            {
                var (m,n)=await Wire.Read(pipe,ct);
                Check(n==0,"response payload");
                return m;
            }
            var ready=await Receive();
            Check(Wire.Str(ready,"type")=="ready"&&Wire.Str(ready,"algorithmVersion")==Wire.Version,ready.ToJsonString());
            Console.WriteLine("Active revision "+ready["activeRevision"]);
            var session=Guid.NewGuid().ToString("N");
            string folder=Path.Combine(root,"Tests");
            var cases=JsonSerializer.Deserialize<Case[]>(File.ReadAllText(Path.Combine(folder,"expected.json")),Wire.Options)!;
            int seq=0;
            foreach(var test in cases)
            {
                using var mat=Cv2.ImDecode(File.ReadAllBytes(Path.Combine(folder,test.File)),ImreadModes.Unchanged);
                if (Wire.Str(ready,"recipeVersion")=="1.0.0" && test.Code=="BAD_SIZE") continue;
                bool rgb=mat.Channels()==3;
                if(rgb)Cv2.CvtColor(mat,mat,ColorConversionCodes.BGR2RGB);
                int row=mat.Cols*mat.Channels(), stride=row+17;
                byte[] data=new byte[stride*mat.Rows];
                Array.Fill(data,(byte)255);
                for(int y=0,rows=mat.Rows;y<rows;y++)Marshal.Copy(mat.Ptr(y),data,y*stride,row);
                var request=new {type="inspect",sessionId=session,requestId=++seq,screenModelId="test",
                    waveformId=test.File=="red_bright.png"?"red":"white",recipeId="panel-v1",width=mat.Cols,height=mat.Rows,stride,
                    pixelFormat=rgb?"RGB8":"Mono8",bufferLength=data.Length,exposureUs=1500,timeoutMs=10000};
                await Wire.Write(pipe,request,data,ct);
                var res=await Receive();
                var defects=res["defects"]!.AsArray();
                Check(Wire.Str(res,"type")=="result" && Wire.Int(res,"requestId")==seq &&
                      Wire.Int(res,"width")==mat.Cols && Wire.Int(res,"height")==mat.Rows &&
                      Wire.Str(res,"sessionId")==session && Wire.Str(res,"status")==test.Status &&
                      (string?)res["errorCode"]==test.Code && defects.Count==(test.Kind==null?0:1),res.ToJsonString());
                if(Wire.Str(ready,"recipeVersion")=="1.1.0" && test.Status is ("OK" or "NG"))
                    Check(res["screenBox"] is JsonObject,"missing panel "+test.File);
                if(test.CameraX==0)Check(res["cameraBox"]==null,"unexpected camera "+test.File);
                else{
                    var camera=res["cameraBox"]!.AsObject();
                    Check(Math.Abs(Wire.Int(camera,"x")+Wire.Int(camera,"width")*.5-test.CameraX)<1 &&
                        Math.Abs(Wire.Int(camera,"y")+Wire.Int(camera,"height")*.5-(test.CameraY==0 ? 1184 : test.CameraY))<1.5,"camera "+test.File);
                    var panel=res["screenBox"]!.AsObject();
                    if (test.CameraY==0) Check(Wire.Int(panel,"x")==256 && Wire.Int(panel,"y")==636 &&
                        Wire.Int(panel,"width")==2416 && Wire.Int(panel,"height")==1096,"bounds "+test.File);
                }
                if(test.Kind!=null){
                    var d=defects[0]!.AsObject();
                    Check(Wire.Str(d,"type")==test.Kind&&Wire.Int(d,"areaPx")==test.Area&&
                          Math.Abs((double)d["centerX"]!-test.X)<1&&Math.Abs((double)d["centerY"]!-test.Y)<1,d.ToJsonString());
                }
                if(test.File=="red_bright.png")Check((double)res["meanRgb"]![0]!>50&&(double)res["meanRgb"]![2]! == 0,"RGB order");
                Console.WriteLine($"PASS {test.File} {test.Status} {test.Kind}");
            }
            await Wire.Write(pipe,new {type="shutdown",sessionId=session,requestId=++seq},default,ct);
            Check(Wire.Str(await Receive(),"type")=="shutdownAck","shutdownAck");
            await child.WaitForExitAsync(ct);
            Check(child.ExitCode==0,"exit");
            Console.WriteLine("SELF-TEST PASS");
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine("SELF-TEST FAILED "+ex);return 1;}
        finally{if(child!=null){if(!child.HasExited)child.Kill();child.Dispose();}}
    }
}

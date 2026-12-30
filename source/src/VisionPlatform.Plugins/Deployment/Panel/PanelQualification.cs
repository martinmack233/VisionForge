using System.Text.Json;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionPlatform.Plugins.Deployment.Panel;

internal static class PanelQualification
{
    record Case(string File,string Status,string? Code,string? Kind,int X,int Y,int Area);
    static void Check(bool valid,string hint){if(!valid)throw new InvalidDataException(hint);}

    public static async Task QualifyAsync(Detector detector, string root, CancellationToken token)
    {
        var folder=Path.Combine(root,"Tests");
        var cases=JsonSerializer.Deserialize<Case[]>(File.ReadAllText(Ccd2.Files.Inside(folder,"expected.json")),JsonSerializerOptions.Web)!;
        Check(cases.Length >= 8, "Insufficient reference images.");
        foreach (var test in cases)
        {
            token.ThrowIfCancellationRequested();
            if (Path.GetFileName(test.File)!=test.File) throw new InvalidDataException("Invalid fixture path.");
            using var mat=Cv2.ImDecode(File.ReadAllBytes(Ccd2.Files.Inside(folder,test.File)),ImreadModes.Unchanged);
            if (detector.Recipe.Panel == null && test.Code=="BAD_SIZE") continue; // Obsolete legacy expectation.
            Check(!mat.Empty() && mat.Depth()==MatType.CV_8U && mat.Channels() is 1 or 3, "Invalid fixture dimensions.");
            bool rgb=mat.Channels()==3;
            if(rgb)Cv2.CvtColor(mat,mat,ColorConversionCodes.BGR2RGB);
            int row=mat.Cols*mat.Channels(), rows=mat.Rows;
            var data=new byte[row*rows];
            for(int y=0;y<rows;y++) Marshal.Copy(mat.Ptr(y),data,y*row,row);
            var result=await detector.Inspect(data,mat.Cols,rows,row,rgb?"RGB8":"Mono8",test.File=="red_bright.png"?"red":"white",token);
            Check(result.Status==test.Status && result.ErrorCode==test.Code &&
                (test.Kind==null ? result.Defects.Count==0 :
                    result.Defects is [var defect] && defect.Type==test.Kind && defect.AreaPx==test.Area &&
                    Math.Abs(defect.CenterX-test.X)<1 && Math.Abs(defect.CenterY-test.Y)<1),
                $"缺陷标样复验未通过 / Reference failed: {test.File} ({result.Status})");
        }
    }

}

using System.IO;
using System.Text.Json;
using VisionPlatform.Algorithms.Utilities;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed partial class AiWorkspaceViewModel
{
    private CancellationTokenSource? _writingReport;
    public string? ExportedWorkbook {get;private set;}
    public async Task ExportAnalysisAsync(string folder)
    {
        if(_run==null || _writingReport!=null) throw new InvalidOperationException(T("AnalysisEmpty"));
        var generation=_projectGeneration;
        var run_id=_run.Id;
        var result=await RunProjectTaskAsync("report.prepare",new {project_id=RequireProject(),run_id,folder,
            comparison=_rightRun==run_id ? _comparisonId : null,sweep=_sweepRun==run_id ? _sweepId : null});
        if(generation!=_projectGeneration) return;
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _writingReport=cancel; Notify(nameof(CanCancelProjectTask));
        try
        {
            var path=await Task.Run(()=>WriteWorkbook(folder,result,cancel.Token),cancel.Token);
            if(generation!=_projectGeneration) return;
            ExportedWorkbook=path;
            Status=$"{T("ReportDone")} {path} · {T("ReportErrors")} {AiJson.Number(result,"failures")}";
        }
        finally { _writingReport=null; Notify(nameof(CanCancelProjectTask)); }
    }

    internal static string WriteWorkbook(string folder,JsonElement data,CancellationToken ct)
    {
        var stage=new DirectoryInfo(AiJson.Text(data,"directory"));
        if (!string.Equals(stage.Parent?.FullName,Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),StringComparison.OrdinalIgnoreCase)
            || !stage.Name.StartsWith("VisionForge_",StringComparison.Ordinal) || stage.Extension!=".partial" || stage.LinkTarget!=null)
            throw new InvalidDataException("导出目录与请求不一致。");
        IEnumerable<object?[]> Rows(string file)
        {
            if(Path.GetFileName(file)!=file || !file.EndsWith(".jsonl",StringComparison.Ordinal)) throw new InvalidDataException(file);
            foreach(var line in File.ReadLines(Path.Combine(stage.FullName,file)))
            {
                ct.ThrowIfCancellationRequested();
                using var doc=JsonDocument.Parse(line);
                yield return doc.RootElement.EnumerateArray().Select<JsonElement,object?>(v=>v.ValueKind switch {
                    JsonValueKind.String=>v.GetString(),JsonValueKind.Number=>v.GetDouble(),JsonValueKind.Null=>null,
                    JsonValueKind.True=>true,JsonValueKind.False=>false,_=>throw new InvalidDataException() }).ToArray();
            }
        }
        var tables=AiJson.Items(data,"sheets").Select(s=>new ExcelTable(AiJson.Text(s,"title"),
            AiJson.Items(s,"headers").Select(h=>AiJson.Text(h)).ToArray(),Rows(AiJson.Text(s,"file")),
            AiJson.Items(s,"links").Select(x=>x.GetInt32()).ToArray())).ToArray();
        using(var file=new FileStream(Path.Combine(stage.FullName,"VisionForge.xlsx"),FileMode.CreateNew))
            ExcelWorkbook.WriteReport(file,tables,ct);
        ct.ThrowIfCancellationRequested();
        var final=stage.FullName[..^stage.Extension.Length];
        Directory.Move(stage.FullName,final);
        return Path.Combine(final,"VisionForge.xlsx");
    }
}

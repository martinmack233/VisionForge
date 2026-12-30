using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed record ThresholdPoint(double Value,string Label);
public sealed partial class AiWorkspaceViewModel
{
    private string _sweepStatus="",_sweepId="",_sweepRun="",_sweepModel="",_sweepHash="";
    private (string Path,string Before,string Applied)? _undo;
    private ThresholdPoint? _point;
    private JsonElement[] _changesByThreshold=[];
    private JsonElement _sweepData;
    private (string Thresholds, string Miss, string Overkill, int Priority, string Classes, string Batch)? _sweptSettings;
    private (string, string, string, int, string, string) SweepSettings =>
        (Thresholds, SweepMaxMiss, SweepMaxOverkill, SweepPriority, AnalysisClass, AnalysisBatch);
    public string Thresholds { get; set; }="0.10,0.20,0.25,0.30,0.40,0.50,0.60,0.70,0.80,0.90";
    public string SweepMaxMiss { get; set; }="";
    public string SweepMaxOverkill { get; set; }="";
    public int SweepPriority { get; set; }
    public string SweepStatus { get=>_sweepStatus; private set=>Set(ref _sweepStatus,value); }
    public ThresholdPoint[] SweepPoints { get; private set; }=[];
    public PointCollection MissCurve { get; private set; }=new();
    public PointCollection OverkillCurve { get; private set; }=new();
    public ThresholdPoint? SelectedThreshold { get=>_point; set { if(Set(ref _point,value)) Notify(nameof(SweepChanges)); } }
    public IEnumerable<StudyItem> SweepChanges=>_changesByThreshold.Where(r=>AiJson.Number(r,"threshold")==SelectedThreshold?.Value && AiJson.Boolean(r,"changed"))
        .Select(r=>new StudyItem("",$"{AiJson.Text(r,"filename")} · {AiDisplay.Outcome(AiJson.Text(r,"before"))} → {AiDisplay.Outcome(AiJson.Text(r,"after"))} · {AiJson.Field(r,"original")} → {AiJson.Field(r,"scores")}",_sweepRun,(int)AiJson.Number(r,"index")));
    public IEnumerable<AnalysisRun> ValidationRuns=>AnalysisRuns.Where(r=>r.Kind=="evaluation" && r.Status=="completed" && r.Split=="val" && r.Mode is "" or "industrial");
    public AnalysisRun? ValidationRun
    {
        get=>_run?.Split=="val" ? _run : null;
        set
        {
            if(value==null || !ValidationRuns.Contains(value)) return;
            SelectedAnalysisRun=value;
            Notify(nameof(ValidationRun)); Notify(nameof(ThresholdContext));
        }
    }
    public void SelectValidationRun()
    {
        if(ValidationRun==null && _run!=null)
            ValidationRun=ValidationRuns.FirstOrDefault(r=>r.Model==_run.Model);
    }
    public string ThresholdContext=>ValidationRun==null?T("SweepValidation"):$"{_run?.LocalizedLabel}\n{AnalysisClass} · {AnalysisBatch}";

    private void ClearSweep(bool resetUndo=true)
    {
        if (resetUndo) _undo=null;
        _sweepData=default;
        _sweptSettings=null;
        SweepPoints=[]; _changesByThreshold=[]; SweepStatus=_sweepId=_sweepRun="";
        SweepMaxMiss=SweepMaxOverkill="";
        SelectedThreshold=null; MissCurve=new(); OverkillCurve=new();
        Notify(nameof(SweepPoints)); Notify(nameof(MissCurve)); Notify(nameof(OverkillCurve));
    }
    public async Task RunSweepAsync()
    {
        if (_run==null || AiJson.Text(_effective,"split")!="val") throw new InvalidOperationException(T("SweepValidation"));
        var thresholds=Thresholds.Split([',','，',' '],StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>AiJson.Parse(s,"Confidence",0,1)).ToArray();
        var request=_runRequest;
        var settings=SweepSettings;
        var data=await RunProjectTaskAsync("study.sweep",new {project_id=RequireProject(),run_id=_run.Id,thresholds,
            classes=Any(AnalysisClass)?"":AnalysisClass,batch=Any(AnalysisBatch)?"":AnalysisBatch,
            goal=SweepPriority==1?"overkill_rate":"miss_rate",miss_rate=SweepMaxMiss,overkill_rate=SweepMaxOverkill});
        var rows=await StudyRowsAsync(data);
        if (request!=_runRequest) return;
        if (settings!=SweepSettings) throw new InvalidOperationException(T("AiSweepStale"));
        _sweptSettings=settings;
        _sweepId=AiJson.Text(data,"id"); _sweepRun=_run.Id; _sweepModel=AiJson.Text(data,"model"); _sweepHash=AiJson.Text(data,"model_sha256");
        _changesByThreshold=rows;
        _sweepData=data;
        PresentSweep(data, true);
    }

    private void PresentSweep(JsonElement data, bool selectBest)
    {
        var current = SelectedThreshold?.Value;
        var points=AiJson.Items(data,"points"); var best=AiJson.Optional(data,"best");
        var advice=AiJson.Text(data,"advice");
        var recommended = advice == "candidate" ? best : null;
        PointCollection Curve(string field)=>new(points.Where(r=>AiJson.Optional(r,field).HasValue)
            .Select(r=>new Point(10+AiJson.Number(r,"threshold")*480,130-AiJson.Number(r,field)*120)));
        MissCurve=Curve("miss_rate"); OverkillCurve=Curve("overkill_rate");
        SweepPoints=points.Select(r=>new ThresholdPoint(AiJson.Number(r,"threshold"),$"{AiJson.Number(r,"threshold"):0.###}     {Rates(r)}" +
            (AiJson.Field(r,"object_counts") is { ValueKind: JsonValueKind.Object } counts ?
                $"\nTP {AiJson.Number(counts,"tp")}   FP {AiJson.Number(counts,"fp")}   FN {AiJson.Number(counts,"fn")}" : ""))).ToArray();
        Notify(nameof(SweepPoints)); Notify(nameof(MissCurve)); Notify(nameof(OverkillCurve));
        SelectedThreshold=SweepPoints.FirstOrDefault(t=>t.Value==(selectBest ? recommended : current));
        Notify(nameof(SweepChanges));
        SweepStatus=$"{T("SweepCount")} {AiJson.Number(data,"count")} · {T("Version_skipped")} {AiJson.Number(data,"excluded")}    "+
            (advice switch {
                "candidate" => $"{T("SweepBest")} {recommended:G} · {T("AiSweepCompare")}",
                "one_sided" => T("AiSweepOneSided"),
                "misses" => T("AiSweepMiss"),
                "no_match" => T("SweepNone"),
                _ => T("AiSweepUnverified")
            });
    }
    public async Task ApplyThresholdAsync()
    {
        if (SelectedThreshold==null || _run?.Id!=_sweepRun || !String.Equals(TestModelPath,_sweepModel,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("SweepSame"));
        if (_sweptSettings != SweepSettings) throw new InvalidOperationException(T("AiSweepStale"));
        var gen=_projectGeneration; var file=TestModelPath; var point=SelectedThreshold;
        await using var stream=File.OpenRead(file);
        var sha=Convert.ToHexString(await SHA256.HashDataAsync(stream));
        if(gen!=_projectGeneration || point!=SelectedThreshold || file!=TestModelPath || _sweptSettings!=SweepSettings ||
            !String.Equals(sha,_sweepHash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("AnalysisStale"));
        var next=point.Value.ToString("G",CultureInfo.InvariantCulture);
        _undo=(file,ConfidenceText,next); ConfidenceText=next; Notify(nameof(ConfidenceText));
        Status=SweepStatus=T("SweepApplied")+" "+next;
    }
    public void UndoThreshold()
    {
        if (_undo is not {} undo || undo.Path!=TestModelPath || undo.Applied!=ConfidenceText) throw new InvalidOperationException(T("SweepCannotUndo"));
        ConfidenceText=undo.Before; _undo=null; Notify(nameof(ConfidenceText)); Status=SweepStatus=T("SweepRestored");
    }
}

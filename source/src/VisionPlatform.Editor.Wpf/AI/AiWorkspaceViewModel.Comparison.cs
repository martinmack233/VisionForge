using System.Text;
using System.Text.Json;
using VisionPlatform.AI.Deployment;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed record StudyItem(string Group,string Label,string Run,int Index);
public sealed partial class AiWorkspaceViewModel
{
    public Func<Task> RestoreModelAsync { get; set; }=()=>Task.CompletedTask;
    private string _summaryText="",_nodeLabel="",_comparisonId="",_rightRun="";
    private StudyItem[] _changes=[];
    private (long Generation,string Target,string Before,JsonElement Config,string Verdict)? _live;
    private int _outcomeGroup;
    private (string Miss,string Overkill,string Critical)? _verifiedRules;
    private (string Miss,string Overkill,string Critical) CurrentRules=>(CompareMiss,CompareOverkill,CriticalIds);
    private void LoadRules(JsonElement settings)
    {
        CompareOverkill=AiJson.Text(settings,"overkill_rate"); CompareMiss=AiJson.Text(settings,"miss_rate"); CriticalIds=AiJson.Text(settings,"critical");
        Notify(nameof(CompareOverkill)); Notify(nameof(CompareMiss)); Notify(nameof(CriticalIds));
    }
    public string CompareSummary { get=>_summaryText; private set=>Set(ref _summaryText,value); }
    public string NodeLabel { get=>_nodeLabel; private set=>Set(ref _nodeLabel,value); }
    public string CompareOverkill { get; set; }="";
    public string CompareMiss { get; set; }="";
    public string CriticalIds { get; set; }="";
    public bool CompareProfiles { get; set; }
    public AnalysisRun? BaselineRun { get; set; }
    public AnalysisRun? CandidateRun { get; set; }
    public AnalysisRun[] StudyRuns { get; private set; }=[];
    public int OutcomeGroup { get=>_outcomeGroup; set { if(Set(ref _outcomeGroup,value)) Notify(nameof(VisibleChanges)); } }
    public IEnumerable<StudyItem> VisibleChanges=>_changes.Where(i=>OutcomeGroup switch {
        1=>i.Group=="fixed",2=>i.Group=="added",3=>i.Group=="both_wrong",4=>i.Group=="correct",
        5=>i.Group is "unpaired" or "invalid" or "truth_changed",_=>true});
    private (JsonElement Result, JsonElement[] Rows)? _comparisonData;
    private void ClearStudies()
    {
        _comparisonData = null;
        _live=null; _verifiedRules=null; CompareProfiles=false;
        Notify(nameof(CompareProfiles));
        _changes=[]; CompareSummary=NodeLabel=_comparisonId=_rightRun="";
        BaselineRun=CandidateRun=null; StudyRuns=[]; LoadRules(default);
        Notify(nameof(VisibleChanges)); Notify(nameof(StudyRuns));
        ClearSweep();
    }
    public async Task RefreshStudyRunsAsync()
    {
        if(!HasProject) return;
        var gen=_projectGeneration;
        var runs=await Call("analysis.runs",ProjectPayload());
        if(gen!=_projectGeneration) return;
        var previous = (BaselineRun?.Id, CandidateRun?.Id);
        StudyRuns=AiJson.Items(runs,"items").Where(r=>AiJson.Text(r,"status")=="completed" && AiJson.Text(r,"kind")=="evaluation"
            && AiJson.Text(r,"mode") is "" or "industrial")
            .Select(r=>new AnalysisRun(AiJson.Text(r,"id"),AiJson.Text(r,"model"),AiJson.Text(r,"dataset"),
                AiJson.Text(r,"id"),"completed","","evaluation",AiJson.Text(r,"split"))
                { CreatedAt=AiJson.Text(r,"created_at"), ModelHash=AiJson.Text(r,"model_sha256"), Mode=AiJson.Text(r,"mode") }).ToArray();
        Notify(nameof(StudyRuns));
        BaselineRun=StudyRuns.FirstOrDefault(r=>r.Id==previous.Item1);
        CandidateRun=StudyRuns.FirstOrDefault(r=>r.Id==previous.Item2);
        if (BaselineRun is null && CandidateRun is null)
            (BaselineRun, CandidateRun) = SuggestComparison(StudyRuns);
        Notify(nameof(BaselineRun));
        Notify(nameof(CandidateRun));
        NodeLabel=Session.SelectedNode?.TypeId=="YoloInference"
            ? $"{Session.ProjectName} · {Session.SelectedNode.NodeId} · {DeploymentHistory.Current(Session).ModelPath}" : T("StudyNoNode");
    }
    internal static (AnalysisRun? Before, AnalysisRun? After) SuggestComparison(IEnumerable<AnalysisRun> newestFirst)
    {
        var candidates = new Dictionary<string, AnalysisRun>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in newestFirst)
        {
            if (run.Mode != "industrial" || run.Split != "test" || run.ModelHash.Length != 64 || string.IsNullOrWhiteSpace(run.Dataset))
                continue;
            if (!candidates.TryAdd(run.Dataset, run) && !string.Equals(run.ModelHash, candidates[run.Dataset].ModelHash, StringComparison.OrdinalIgnoreCase))
                return (run, candidates[run.Dataset]);
        }
        return (null,null);
    }
    private static string Rates(JsonElement data)
    {
        string Rate(string count,string denom)
        {
            var rate=AiJson.Optional(data,count+"_rate");
            return $"{AiJson.Number(data,count)}/{AiJson.Number(data,denom)}  "+(rate.HasValue ? rate.Value.ToString("P2") : "—");
        }
        return $"{T("Analysis_overkill")} {Rate("overkill","true_ok")}    {T("Analysis_miss")} {Rate("miss","true_ng")}";
    }
    private async Task<JsonElement[]> StudyRowsAsync(JsonElement result)
    {
        var gen=_projectGeneration; var rows=new List<JsonElement>();
        for(int offset=0;offset<AiJson.Number(result,"total");offset+=100)
        {
            var page=await Call("study.rows",new {project_id=RequireProject(),id=AiJson.Text(result,"id"),offset});
            if(gen!=_projectGeneration) throw new OperationCanceledException();
            rows.AddRange(AiJson.Items(page,"items"));
        }
        return rows.ToArray();
    }
    private static string StudyDetails(JsonElement result)
    {
        var output=new StringBuilder();
        if (AiJson.Items(result,"missing_critical").Length>0)
            output.AppendLine($"{T("Study_insufficient")} · ID {AiJson.Field(result,"missing_critical")}");
        foreach(var group in AiJson.Field(result,"groups").EnumerateObject())
            output.Append($"{T("Study_"+group.Name)} {group.Value}    ");
        output.AppendLine().AppendLine(T("StudyDiff"));
        var diff=AiJson.Field(result,"differences");
        if(!diff.EnumerateObject().Any()) output.AppendLine("—");
        foreach(var property in diff.EnumerateObject())
            output.AppendLine($"{AiDisplay.Token(property.Name)}   {property.Value[0]} → {property.Value[1]}");
        output.AppendLine(T("StudyClasses"));
        int side=0;
        foreach(var categories in AiJson.Items(result,"categories"))
        {
            string label=side++==0?"A":"B";
            foreach(var category in categories.EnumerateObject())
            {
                var counts=category.Value;
                output.AppendLine($"{label} · ID {category.Name}    {AiDisplay.Format("ObjectCount",AiJson.Number(counts,"tp"),AiJson.Number(counts,"fp"),AiJson.Number(counts,"fn"))}");
            }
        }
        return output.ToString();
    }

    public async Task CompareRunsAsync(bool live)
    {
        _live=null; CompareSummary=""; _changes=[]; Notify(nameof(VisibleChanges));
        var project_id=RequireProject(); var profiles=CompareProfiles;
        var critical=CriticalIds; var miss_rate=CompareMiss; var overkill_rate=CompareOverkill;
        var gen=Session.ProjectGeneration; var target=Session.SelectedNode;
        var previous=target?.Parameters.GetRawText();
        JsonElement result;
        if(live)
        {
            var nodeOptions=DeploymentHistory.Current(Session);
            if(nodeOptions.UseRoi || nodeOptions.ExecutionBackend!="onnx-cpu" || nodeOptions.ExpectedModelSha256.Length==0 ||
                nodeOptions.ExpectedDeploymentSha256.Length==0) throw new InvalidOperationException(T("StudyUnsupported"));
            var selected=SelectedModel ?? throw new InvalidOperationException(T("StudyChoose"));
            if(selected.Sha256.Length==0 || !selected.Exists) throw new InvalidOperationException(T("StudyChoose"));
            var match_iou=AiJson.Parse(MatchIouText,"Match IoU",.001,1);
            var baseline=new {model=nodeOptions.ModelPath,model_sha256=nodeOptions.ExpectedModelSha256,
                deployment_sha256=nodeOptions.ExpectedDeploymentSha256,imgsz=nodeOptions.ImageSize,batch=nodeOptions.BatchSize,
                tiled=nodeOptions.Tiled,tile_width=nodeOptions.TileWidth,tile_height=nodeOptions.TileHeight,overlap=nodeOptions.Overlap,
                iou=nodeOptions.Iou,conf=nodeOptions.Confidence,merge_iou=nodeOptions.MergeIou,class_ids=nodeOptions.ClassIds,
                max_det=nodeOptions.MaxDetections,match_iou,ng_classes=NgClassesText,ng_min_count=AiJson.Integer(NgCountText,"NG",1,100000)};
            var candidate=JsonSerializer.SerializeToElement(profiles ? DetectionConfig() : baseline)
                .EnumerateObject().ToDictionary(p=>p.Name,p=>(object)p.Value.Clone());
            candidate.Remove("deployment_sha256"); candidate["model"]=selected.Path;
            candidate["model_sha256"]=selected.Sha256; candidate["match_iou"]=match_iou;
            candidate["max_det"]=nodeOptions.MaxDetections;
            var node=$"{Session.ProjectName} · {target!.NodeId}";
            result=await RunProjectTaskAsync("study.live",new {project_id,baseline,candidate,dataset=EvaluationDataset,
                critical,profiles,miss_rate,overkill_rate,node});
            if(gen!=Session.ProjectGeneration || target!=Session.SelectedNode || previous!=target.Parameters.GetRawText() || selected.Path!=SelectedModel?.Path)
                throw new InvalidOperationException(T("AnalysisStale"));
        }
        else
        {
            if(BaselineRun==null || CandidateRun==null) throw new InvalidOperationException(T("StudyChoose"));
            if(BaselineRun.Id==CandidateRun.Id) throw new InvalidOperationException(T("AiStudySameRun"));
            result=await RunProjectTaskAsync("study.compare",new {project_id,left=BaselineRun.Id,right=CandidateRun.Id,profiles,critical,miss_rate,overkill_rate});
        }
        var rows=await StudyRowsAsync(result);
        _verifiedRules=(miss_rate,overkill_rate,critical);
        if(live) _live=(gen,target!.NodeId,previous!,AiJson.Field(result,"candidate_options"),AiJson.Text(result,"verdict"));
        _rightRun=AiJson.Text(result,"right"); _comparisonId=AiJson.Text(result,"id");
        _comparisonData = (result, rows);
        OutcomeGroup=0;
        PresentStudy(result, rows);
    }

    private void PresentStudy(JsonElement result, JsonElement[] rows)
    {
        var left=AiJson.Text(result,"left");
        var hashes=AiJson.Items(result, "model_hashes").Select(h=>AiJson.Text(h)).ToArray();
        var identity=hashes.Length==2 && hashes.All(h=>h.Length==64) ?
            $"A [{hashes[0][..8]}] → B [{hashes[1][..8]}]\n" : "";
        var after = AiJson.Field(result, "after");
        var caution = AiJson.Number(after, "miss") > 0 || AiJson.Number(AiJson.Field(after,"object_counts"), "fn") > 0
            ? T("AiDeployReviewMiss") : T("AiDeployVerifyProcess");
        string Delta(string key)=>AiJson.Optional(AiJson.Field(result,"delta"),key)?.ToString("+0.00;-0.00;0.00")??"—";
        CompareSummary=$"{T("Study_"+AiJson.Text(result,"verdict"))} · {T("StudyAlert")} {AiJson.Number(result,"critical_count")}\n"+
            identity + caution + "\n" +
            $"A  {Rates(AiJson.Field(result,"before"))}\nB  {Rates(after)}\n"+
            $"Δ {T("Analysis_overkill")} {Delta("overkill_rate")} {T("AiLocPP")}    {T("Analysis_miss")} {Delta("miss_rate")} {T("AiLocPP")}\n"+
            $"{string.Join("\n",AiJson.Items(result,"errors").Select(v=>AiJson.Text(v)))}\n{StudyDetails(result)}";
        _changes=rows.Select(r=>{
            var group=AiJson.Text(r,"group"); var right=AiJson.Optional(r,"right");
            var mark=AiJson.Items(r,"critical").Length>0 ? "⚠ " : "";
            return new StudyItem(group,$"{mark}{T("Study_"+group)} · {AiJson.Text(r,"filename")} · {AiDisplay.Outcome(AiJson.Text(r,"before"))} → {AiDisplay.Outcome(AiJson.Text(r,"after"))} {AiJson.Text(r,"error")}",
                right.HasValue ? _rightRun : left,(int)(right??AiJson.Number(r,"left")));
        }).ToArray();
        Notify(nameof(VisibleChanges));
    }

    private async Task ApplyLiveCandidateAsync()
    {
        var live=_live!.Value;
        var config=live.Config;
        var path=AiJson.Text(config,"model");
        int Size(string key)=>(int)AiJson.Number(config,key);
        var verified=await Call("deployment.inspect",new {project_id=RequireProject(),model_path=path,image_size=Size("imgsz"),batch=Size("batch")});
        if (CurrentRules!=_verifiedRules || !_live.Equals(live) || Session.ProjectGeneration!=live.Generation || Session.SelectedNode?.NodeId!=live.Target ||
            Session.SelectedNode.Parameters.GetRawText()!=live.Before || SelectedModel?.Path!=path ||
            AiJson.Text(verified,"model_sha256")!=AiJson.Text(config,"model_sha256") ||
            AiJson.Text(verified,"deployment_sha256")!=AiJson.Text(config,"deployment_sha256"))
            throw new InvalidOperationException(T("AnalysisStale"));
        if(live.Verdict!="passed") throw new InvalidOperationException(T("Study_"+live.Verdict));
        await ConfirmDeploymentAsync(new AiModelSelection(path,verified,AiJson.Number(config,"conf"),AiJson.Number(config,"iou"),
            Size("imgsz"),AiJson.Boolean(config,"tiled"),Size("tile_width"),Size("tile_height"),AiJson.Number(config,"overlap"),
            AiJson.Number(config,"merge_iou"),RequireProject(),WorkspaceId,SelectedModel.Id)
            {ClassIds=string.Join(",",AiJson.Items(config,"class_ids").Select(c=>c.GetInt32())),BatchSize=Size("batch"),
             ComparedTarget=(live.Generation,live.Target,live.Before)},false);
        Status=T("ConfirmNode");
    }

    public async Task FocusObservationAsync(StudyItem row)
    {
        var sameRun=_run?.Id==row.Run && _rows.Length>0;
        _analysisTask=null; _analysisRun=row.Run;
        await RefreshAnalysisAsync(true);
        if (_run?.Id!=row.Run) return;
        ObjectLevel=false;
        if(sameRun && _rows.Length>0) ResetFilters();
        else await LoadRunAsync(_run);
        if (_run?.Id==row.Run) SelectedAnalysisRow=AnalysisRows.FirstOrDefault(r=>r.Index==row.Index);
    }
}

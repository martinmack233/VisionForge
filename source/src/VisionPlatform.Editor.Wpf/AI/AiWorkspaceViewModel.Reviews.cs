using System.Text;
using System.Text.Json;
using System.Windows;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed partial class AiWorkspaceViewModel
{
    private JsonElement _review;
    private string _reason = "", _part = "", _reviewBatch = "", _reviewStatus = "", _reviewHistory = "";
    private bool _reviewEditing;
    private AiImageItem? _beforeReview;
    public string ReviewReason { get => _reason; set => Set(ref _reason,value); }
    public string ReviewPart { get => _part; set => Set(ref _part,value); }
    public string ReviewBatch { get => _reviewBatch; set => Set(ref _reviewBatch,value); }
    public string ReviewStatus { get => _reviewStatus; private set => Set(ref _reviewStatus,value); }
    public string ReviewHistory { get => _reviewHistory; private set => Set(ref _reviewHistory,value); }
    public bool ReviewEditing { get => _reviewEditing; private set => Set(ref _reviewEditing,value); }
    public bool ReviewReady => _review.ValueKind == JsonValueKind.Object;
    public event Action<bool>? ReviewEditorRequested;

    // Both buttons submit an explicit human verdict. Unknown predictions never imply an error.
    public string ReviewOkLabel => T(AiJson.Text(_detail,"predicted_quality") switch
    {
        "OK" => "AiAcceptCorrect", "NG" => "AiConfirmOverkill", _ => "ReviewOk"
    });
    public string ReviewNgLabel => T(AiJson.Text(_detail,"predicted_quality") switch
    {
        "OK" => "AiConfirmMiss", "NG" => "AiRejectCorrect", _ => "ReviewNg"
    });

    internal static string QueueBlock(JsonElement review)
    {
        var last = AiJson.Field(review, "latest");
        if (AiJson.Text(review, "reserved").Length != 0) return "AiHoldoutHint";
        if (AiJson.Text(last, "use").Length != 0) return "AiAlreadyInQueue";
        return AiJson.Text(last, "quality") switch
        {
            "OK" => "",
            "NG" => AiJson.Items(last, "boxes").Length == 0 ? "ReviewNeedsBoxes" : "",
            _ => "AiConfirmFirst"
        };
    }
    public bool CanQueueReview => QueueBlock(_review).Length == 0;
    public string ReviewQueueHint => T(QueueBlock(_review) is { Length: > 0 } key ? key : "AiQueueKey");

    private void DisplayReview(JsonElement result)
    {
        _review = result; Notify(nameof(ReviewReady));
        var latest = AiJson.Field(result,"latest");
        ReviewReason = AiJson.Text(latest,"reason");
        ReviewPart = AiJson.Text(latest,"part");
        ReviewBatch = AiJson.Text(latest,"batch");
        if (ReviewBatch == "") ReviewBatch = AiJson.Text(_detail,"batch");
        UpdateReviewStatus();
    }

    private void UpdateReviewStatus()
    {
        Notify(nameof(ReviewOkLabel)); Notify(nameof(ReviewNgLabel));
        Notify(nameof(CanQueueReview)); Notify(nameof(ReviewQueueHint));
        var result = _review;
        ReviewHistory = string.Join("\n",AiJson.Items(result,"history").Select(AiDisplay.ReviewEntry));
        var latest = AiJson.Field(result, "latest");
        var quality = AiJson.Text(latest,"quality");
        ReviewStatus = !ReviewReady ? "" : $"{T("ReviewState")} {T("Review_" + (quality.Length == 0 ? "pending" : quality))} · {T("ReviewQueued")} {AiJson.Number(result,"queue_count")}";
        if (AiJson.Text(result,"reserved") is {Length:>0} hold) ReviewStatus += $" · {T("ReviewProtected")} {AiDisplay.Token(hold)}";
        if (AiJson.Text(latest,"use") is {Length:>0} use) ReviewStatus += $" · ✓ {AiDisplay.Token(use)}";
        if (quality == "NG" && AiJson.Items(latest,"boxes").Length == 0) ReviewStatus += " · " + T("ReviewNeedsBoxes");
    }
    public async Task SubmitReviewAsync(string action, bool approved = false)
    {
        if (!ReviewReady || _run is null || _row is null) throw new InvalidOperationException(T("AiSelectImage"));
        if (action == "queue" && !CanQueueReview) throw new InvalidOperationException(ReviewQueueHint);
        var request = _rowRequest;
        var response = await Call("review.save",new { project_id=RequireProject(),run_id=_run.Id,index=_row.Index,
            expected_revision=AiJson.Text(_review,"revision"), action, approved, reason=ReviewReason,
            part=ReviewPart, batch=ReviewBatch, boxes=action=="correct" ? Boxes.Select(b=>b.ToPayload()).ToArray() : null });
        if (request != _rowRequest) return;
        DisplayReview(response);
        Status = ReviewStatus;
    }

    public async Task BeginReviewEditAsync()
    {
        if (ReviewEditing || _run is null || _row is null || !ReviewReady) return;
        var version = _rowRequest;
        await FlushAnnotationsAsync();
        if (version != _rowRequest) return;
        var preview = await Call("analysis.preview", new { project_id=RequireProject(),run_id=_run.Id,index=_row.Index });
        var path = AiJson.Text(preview,"path");
        if (version != _rowRequest || ReviewEditing) { await ReleaseTransferAsync(path); return; }
        _beforeReview = SelectedImage;
        ++_imageRequest; ++_tileVersion;
        var priorPreview = PreviewPath;
        ReviewEditing = true;
        var corrected = AiJson.Field(AiJson.Field(_review,"latest"),"boxes");
        var truth = corrected.ValueKind == JsonValueKind.Array ? corrected : AiJson.Field(_detail,"truth");
        var boxes = AiJson.Items(truth).Select(ReadBox).ToArray();
        ImageWidth=(int)AiJson.Number(preview,"width"); ImageHeight=(int)AiJson.Number(preview,"height");
        _image = _loadedImage = new AiImageItem("review:"+_run.Id+":"+_row.Index,_row.Name,AiJson.Text(_detail,"image"),"",
            ImageWidth,ImageHeight,true,ReviewBatch,boxes.Length);
        _loadedProjectId = null; _annotationDirty = false; _annotationUndo.Clear();
        Notify(nameof(SelectedImage)); PreviewPath=path; AiJson.Replace(Boxes,boxes);
        var misses = AiJson.Items(AiJson.Field(_detail,"matching"),"unmatched_truth");
        var focus = misses.Length > 0 ? (int)AiJson.Number(misses[Math.Max(0,_target-1)%misses.Length]) : 0;
        SelectedBox=boxes.ElementAtOrDefault(focus) ?? boxes.FirstOrDefault();
        RefreshAnnotationLabels(); ReloadAnnotationDraft(); AnnotationState=T("ReviewDraft");
        ReviewEditorRequested?.Invoke(true);
        await ReleaseTransferAsync(priorPreview);
    }
    public void SuggestReviewBoxes()
    {
        if (!ReviewEditing) return;
        BeginAnnotationEdit();
        foreach (var box in AiJson.Items(_detail,"prediction").Select(ReadBox))
        {
            if (!Classes.Any(c=>c.Id==box.ClassId)) continue;
            if (Boxes.Any(b=>b.X==box.X && b.Y==box.Y && b.Width==box.Width && b.Height==box.Height && b.ClassId==box.ClassId)) continue;
            box.Id=Guid.NewGuid().ToString("N"); Boxes.Add(box); SelectedBox=box;
        }
        AnnotationEdited();
    }
    public async Task EndReviewEditAsync(bool save)
    {
        if (!ReviewEditing) return;
        if (save)
        {
            if (AnnotationDraft.HasChanges) throw new InvalidOperationException(T("ReviewApplyFirst"));
            await SubmitReviewAsync("correct");
        }
        var path = PreviewPath; PreviewPath="";
        _image = _loadedImage = null; SelectedBox=null; Boxes.Clear(); _annotationUndo.Clear();
        _annotationDirty=false; ReviewEditing=false; ImageWidth=ImageHeight=0; AnnotationState="";
        Notify(nameof(SelectedImage)); ReviewEditorRequested?.Invoke(false);
        SelectedImage=_beforeReview; _beforeReview=null;
        await ReleaseTransferAsync(path);
    }

    private string? _projectTaskId;
    private string? ProjectTaskId
    {
        get => _projectTaskId;
        set { if (Set(ref _projectTaskId,value)) Notify(nameof(CanCancelProjectTask)); }
    }
    public bool CanCancelProjectTask => ProjectTaskId!=null || _writingReport!=null;
    public async Task CancelProjectTaskAsync()
    {
        _writingReport?.Cancel();
        if (ProjectTaskId is { } id) await Call("tasks.cancel",new { task_id=id });
    }
    private async Task<JsonElement> RunProjectTaskAsync(string method, object payload)
    {
        var generation = _projectGeneration;
        var project = RequireProject();
        var response = await Call(method,payload);
        if (generation != _projectGeneration) throw new OperationCanceledException();
        RememberTask(response,method);
        var id = AiJson.Text(response,"task_id");
        ProjectTaskId=id;
        try { return await WaitForProjectTaskAsync(project,id); }
        finally { if (ProjectTaskId==id) ProjectTaskId=null; }
    }

    private async Task<JsonElement> WaitForProjectTaskAsync(string project,string id)
    {
        while (ProjectTaskId==id)
        {
            var tasks = await Call("tasks.list",new { project_id=project });
            if (ProjectTaskId!=id) throw new OperationCanceledException();
            var task = AiJson.Items(tasks,"items").FirstOrDefault(t=>AiJson.Text(t,"task_id")==id);
            switch (AiJson.Text(task,"status"))
            {
                case "completed": return AiJson.Field(task,"result");
                case "running": case "waiting": await Task.Delay(200,_lifetime.Token); break;
                case "cancelled": case "stopped": throw new OperationCanceledException();
                default: throw new InvalidOperationException(AiJson.Text(task,"error"));
            }
        }
        throw new OperationCanceledException();
    }
    public async Task ImportFieldAsync(string[] paths)
    {
        var result = await RunProjectTaskAsync("review.field",new { project_id=RequireProject(),paths,
            prediction_run=_run is { Kind:"inference", Status:"completed" } ? _run.Id : null });
        _analysisTask=null;
        _analysisRun=AiJson.Text(result,"id"); await RefreshAnalysisAsync(true);
    }
    public async Task ReanalyzeAsync()
    {
        if (_run is null) return;
        var result = await RunProjectTaskAsync("review.reanalyze",new { project_id=RequireProject(),run_id=_run.Id });
        _analysisTask=null;
        _analysisRun=AiJson.Text(result,"id"); await RefreshAnalysisAsync(true);
    }
    public async Task ImportDecisionsAsync(string path, Func<string,bool> approve)
    {
        if (_run is null) throw new InvalidOperationException(T("AnalysisEmpty"));
        var version=_runRequest;
        var project_id=RequireProject(); var run_id=_run.Id;
        var result=await RunProjectTaskAsync("review.csv",new { project_id,run_id,path });
        var token=AiJson.Text(result,"token"); int total=(int)AiJson.Number(result,"total");
        var report=new StringBuilder($"{T("ReviewMapping")} {AiJson.Number(result,"ready")} / {total}\n");
        for (int offset=0;offset<total;offset+=100)
        {
            if (version!=_runRequest) return;
            var page=await Call("review.mapping",new { project_id,token,offset });
            foreach (var row in AiJson.Items(page,"items"))
                report.AppendLine($"{AiJson.Text(row,"line")} · {AiJson.Text(row,"file")} → {AiJson.Text(row,"target")} · {AiJson.Text(row,"quality")} · {T("Csv_"+AiJson.Text(row,"status"))}");
        }
        if (version!=_runRequest || !approve(report.ToString()) || version!=_runRequest) return;
        var applied=await RunProjectTaskAsync("review.csv",new { project_id,run_id,path,confirm=token });
        if (version!=_runRequest) return;
        Status=$"{T("ReviewApplied")} {AiJson.Number(applied,"applied")}";
        await LoadRowAsync(_row);
    }
}

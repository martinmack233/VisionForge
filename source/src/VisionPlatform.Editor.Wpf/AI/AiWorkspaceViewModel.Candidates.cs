using System.Text.Json;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed partial class AiWorkspaceViewModel
{
    private int _trainingMode;
    private string _candidateName="", _parentDescription="";
    public int TrainingMode
    {
        get => _trainingMode;
        set
        {
            if (value is < 0 or > 2 || !Set(ref _trainingMode, value)) return;
            if (value != 0 && _suggestedModel != null) TrainingModel = "";
            if (value == 0) SuggestLocalWeights();
            Notify(nameof(IsIncremental));
            Notify(nameof(IsNewTraining));
            Notify(nameof(UsesTrainingInputs));
        }
    }
    public bool IsNewTraining => TrainingMode == 0;
    public bool UsesTrainingInputs => TrainingMode != 2;
    public bool IsIncremental => TrainingMode==1;
    public string CandidateName { get=>_candidateName; set=>Set(ref _candidateName,value); }
    public string ParentDescription { get=>_parentDescription; private set=>Set(ref _parentDescription,value); }

    private static string ModelDetails(JsonElement model)
    {
        var lineage=AiJson.Field(model,"lineage");
        var metrics=AiJson.Field(model,"metrics").ToString();
        if (lineage.ValueKind!=JsonValueKind.Object) return metrics;
        return $"{T("CandidateSource")} {AiJson.Text(lineage,"parent_run")}\nSHA256 {AiJson.Text(lineage,"parent_sha256")}\n"+
               $"{T("VersionTitle")} {AiJson.Text(lineage,"version")} · {AiDisplay.Token(AiJson.Text(lineage,"state"))}\n{metrics}";
    }

    public async Task OpenIncrementalAsync(bool fromModel)
    {
        TrainingMode=1;
        if (CanUsePreparedDataset) TrainingDataset=PreparedDatasetPath;
        TrainingPageRequested?.Invoke();
        if (fromModel) TrainingModel=SelectedModel?.Path ?? "";
        ParentDescription="";
        if (TrainingModel.Length>0) await ReadParentAsync();
    }

    public async Task ReadParentAsync()
    {
        var model=CleanPathInput(TrainingModel);
        var generation=_projectGeneration;
        var source=await Call("candidate.source",new { project_id=RequireProject(),model });
        if (generation!=_projectGeneration || model!=CleanPathInput(TrainingModel) || !IsIncremental) return;
        TrainingModel=AiJson.Text(source,"model");
        var config=AiJson.Field(source,"config");
        string Setting(string key,string fallback)=>AiJson.Text(config,key) is {Length:>0} s ? s : fallback;
        EpochsText=Setting("epochs",EpochsText); BatchText=Setting("batch",BatchText);
        InputSizeText=Setting("imgsz",InputSizeText); LearningRateText=Setting("lr0",LearningRateText);
        Device=Setting("device",Device); Optimizer=Setting("optimizer",Optimizer);
        if (AiJson.Field(config,"amp").ValueKind is JsonValueKind.True or JsonValueKind.False)
        { UseAmp=AiJson.Boolean(config,"amp"); Notify(nameof(UseAmp)); }
        ParentDescription=$"{T("CandidateSource")} {AiJson.Text(source,"run_id")}\n{AiJson.Field(source,"names")}\n{AiJson.Field(source,"preprocess")}";
    }

    private async Task<JsonElement?> LaunchCandidateAsync(object payload,Func<string,bool> approve)
    {
        var generation=_projectGeneration;
        var config=JsonSerializer.SerializeToElement(payload).GetProperty("config");
        var model=TrainingModel; var dataset=TrainingDataset; var name=CandidateName;
        var project_id=RequireProject();
        var result=await RunProjectTaskAsync("candidate.preview",new { project_id,model,dataset,name });
        var confirm=AiJson.Text(result,"token");
        var report=VersionSummary(AiJson.Field(result,"stats"));
        report.AppendLine($"{name} · {AiDisplay.Token(AiJson.Text(result,"strategy"))}\n{model}\nSHA256 {AiJson.Text(result,"parent_sha256")}");
        report.AppendLine($"{AiJson.Field(result,"classes")}\n{AiJson.Field(result,"preprocess")}\n{config}");
        foreach(var warning in AiJson.Items(result,"warnings")) report.AppendLine(AiJson.Text(warning));
        for(int offset=0;offset<AiJson.Number(result,"changed");offset+=100)
        {
            var page=await Call("candidate.changes",new {project_id,token=confirm,offset});
            if(generation!=_projectGeneration) return null;
            foreach(var row in AiJson.Items(page,"items"))
                report.AppendLine($"{AiDisplay.Token(AiJson.Text(row,"split"))} · {AiJson.Text(row,"filename")} · {AiJson.Text(row,"revision")}");
        }
        if(generation!=_projectGeneration || !IsIncremental || (model,dataset,name)!=(TrainingModel,TrainingDataset,CandidateName)) return null;
        if(!approve(report.ToString()) || generation!=_projectGeneration) return null;
        var task=await RunProjectTaskAsync("candidate.launch",new {project_id,model,dataset,name,config,confirm});
        Status=T("CandidateSubmitted");
        return JsonSerializer.SerializeToElement(new {task_id=AiJson.Text(task,"task_id"),status="waiting"});
    }
}

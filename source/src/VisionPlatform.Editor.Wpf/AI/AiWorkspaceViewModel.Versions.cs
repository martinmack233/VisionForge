using System.IO;
using System.Text;
using System.Text.Json;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed record DatasetParent(string Id, string Label);

public sealed partial class AiWorkspaceViewModel
{
    private DatasetParent? _versionParent;
    private bool _onlyNew;
    private string _versionState = "";
    public IReadOnlyList<DatasetParent> VersionParents { get; private set; } = [];
    public DatasetParent? VersionParent { get => _versionParent; set => Set(ref _versionParent,value); }
    public int VersionStrategy { get; set; }
    public string VersionSeed { get; set; } = "42";
    public bool IncludeHistory => !OnlyNew;
    public bool OnlyNew { get => _onlyNew; set { if (Set(ref _onlyNew,value)) Notify(nameof(IncludeHistory)); } }
    public string VersionState { get => _versionState; private set => Set(ref _versionState,value); }

    private void UpdateParents(IEnumerable<JsonElement> items)
    {
        var previous = _versionParent?.Id;
        var parents = items.Where(p => AiJson.Text(p,"kind")=="dataset" && AiJson.Text(p,"status")=="completed")
            .Select(p => new DatasetParent(AiJson.Text(p,"id"),
                $"{AiJson.Text(p,"created_at")} · {Path.GetFileName(AiJson.Text(p,"output_path"))}")).ToList();
        if (parents.Count==0) parents.Add(new("",T("VersionRoot")));
        if (VersionParents.SequenceEqual(parents)) return;
        var newest = VersionParents.FirstOrDefault()?.Id;
        VersionParents=parents; Notify(nameof(VersionParents));
        VersionParent = newest==parents[0].Id ? parents.FirstOrDefault(p=>p.Id==previous) ?? parents[0] : parents[0];
    }

    public async Task ShowQueueAsync(Action<string> show)
    {
        var generation = _projectGeneration;
        var result = await Call("review.queue",ProjectPayload());
        if (generation!=_projectGeneration) return;
        var rows = AiJson.Items(result,"items");
        var text = new StringBuilder($"{T("ReviewQueued")} {rows.Length}\n");
        foreach (var r in rows)
            text.AppendLine($"{AiJson.Text(r,"filename")} · {AiJson.Text(r,"quality")} · {AiDisplay.Token(AiJson.Text(r,"use"))} · {AiJson.Text(r,"part")} · {AiJson.Text(r,"batch")} · {AiJson.Text(r,"sha256")[..12]}");
        show(text.ToString());
    }

    private static StringBuilder VersionSummary(JsonElement s)
    {
        var text = new StringBuilder();
        string N(string key) => AiJson.Text(s,key);
        text.AppendLine($"{T("VersionCount")} {N("sources")}  (+/− {N("positive")}/{N("negative")})    {T("VersionChanged")} {N("changed")}");
        text.AppendLine($"{T("VersionCrops")} {N("tiles")}  (+/− {N("positive_tiles")}/{N("negative_tiles")})");
        foreach (string key in new[] {"splits","classes","skipped"})
        {
            var pairs = AiJson.Field(s,key).EnumerateObject().Select(x =>
                (key=="skipped" ? T("Version_"+x.Name) : key=="splits" ? AiDisplay.Token(x.Name) : x.Name)+" × "+x.Value);
            text.AppendLine($"{T("Version_"+key)}   {string.Join("    ",pairs.DefaultIfEmpty("—"))}");
        }
        text.AppendLine(T("VersionIsolation"));
        foreach (var warning in AiJson.Items(s,"warnings")) text.AppendLine("⚠ "+AiJson.Text(warning));
        if (AiJson.Number(s,"warning_count")>30) text.AppendLine($"… {N("warning_count")}");
        return text;
    }

    public async Task PreviewVersionAsync(Func<string,bool> approve)
    {
        var generation = _projectGeneration;
        var project_id = RequireProject();
        await FlushAnnotationsAsync();
        if (generation!=_projectGeneration) return;
        object Request(string? token = null) => new { project_id, parent_id=VersionParent?.Id ?? "",
            seed=AiJson.Integer(VersionSeed,T("VersionSeed"),0,int.MaxValue),
            strategy=OnlyNew ? "new_only" : VersionStrategy==1 ? "representative" : "all", options=DatasetOptions(), token };
        var request=Request();
        VersionState="";
        var result=await RunProjectTaskAsync("versions.preview",request);
        var token=AiJson.Text(result,"token");
        var report=VersionSummary(AiJson.Field(result,"stats"));
        report.AppendLine($"{T("VersionParent")} {VersionParent?.Label} · {T("VersionSeed")} {VersionSeed}");
        report.AppendLine(T(OnlyNew ? "VersionOnlyNew" : VersionStrategy==1 ? "VersionRepresentative" : "VersionAll"));
        report.AppendLine(T("VersionMembers"));
        for (var offset=0;offset<AiJson.Number(result,"total");offset+=100)
        {
            var page=await Call("versions.members",new { project_id,token,offset });
            if (generation!=_projectGeneration) return;
            foreach (var m in AiJson.Items(page,"items"))
            {
                var included=AiJson.Field(m,"included").GetBoolean();
                var group=AiJson.Text(m,"group")[..8];
                var sha=AiJson.Text(m,"sha256")[..12];
                var rev=AiJson.Text(m,"revision")[..8];
                var tags=AiJson.Items(m,"parts").Concat(AiJson.Items(m,"batches")).Select(v=>AiJson.Text(v));
                report.AppendLine($"{(included ? AiDisplay.Token(AiJson.Text(m,"split")) : "—")} · {AiJson.Text(m,"filename")} · {string.Join("/",tags)} · {group} · {sha} · {rev} · {AiDisplay.Token(AiJson.Text(m,"use"))}");
            }
        }
        if (generation!=_projectGeneration || JsonSerializer.Serialize(request)!=JsonSerializer.Serialize(Request())) throw new OperationCanceledException();
        if (!approve(report.ToString()) || generation!=_projectGeneration) return;
        var built=await RunProjectTaskAsync("versions.build",Request(token));
        _preparationTaskId=null;
        await RefreshHistoryAsync();
        if (generation!=_projectGeneration) return;
        _preparedProjectId=project_id;
        PreparedDatasetPath=Path.Combine(AiJson.Text(built,"path"),"data.yaml");
        VersionState=$"{T("VersionReady")} {AiJson.Text(built,"run_id")[..8]}";
        Status=DataPreparationStatus=VersionState;
    }
}

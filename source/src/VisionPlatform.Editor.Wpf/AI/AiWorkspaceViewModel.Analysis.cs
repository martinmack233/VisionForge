using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed record AnalysisRun(string Id, string Model, string Dataset, string Label, string Status, string Error, string Kind = "", string Split = "")
{
    public string ShortLabel { get; init; } = Label;
    public string CreatedAt { get; init; } = "";
    public string ModelHash { get; init; } = "";
    public string Mode { get; init; } = "";
    public string LocalizedLabel
    {
        get
        {
            if (CreatedAt.Length == 0) return Label;
            var dataset = Path.GetFileName(Dataset);
            if (Split.Length > 0 && !dataset.EndsWith(" · " + Split, StringComparison.Ordinal)) dataset += " · " + Split;
            var hash = ModelHash.Length >= 8 ? $" [{ModelHash[..8]}]" : "";
            return $"{CreatedAt} · {AiDisplay.Token(Kind)} · {Path.GetFileName(Model)}{hash} · {AiDisplay.Dataset(dataset)} · {AiDisplay.Token(Status)} · {Id[..Math.Min(8,Id.Length)]}";
        }
    }
}
public sealed record AnalysisRow(int Index, string Name, string Thumbnail, string Batch, string[] Classes,
    string Outcome, string Unit, JsonElement Objects)
{
    public bool Matches(string filter) => filter switch
    {
        "all" => true,
        "valid" => Outcome is "overkill" or "miss" or "correct_ok" or "correct_ng",
        "tp" or "fp" or "fn" => AiJson.Number(Objects, filter) > 0,
        _ => Outcome == filter
    };
}

public sealed partial class AiWorkspaceViewModel
{
    private static string T(string key) => UiText.Current[key];
    private static string Known(JsonElement item, string key) =>
        AiJson.Text(item, key) is { Length: > 0 } s ? s : T("AnalysisUnknown");
    private long _historyRequest, _runRequest, _rowRequest, _regionRequest;
    private AnalysisRun[] _runs = [];
    private AnalysisRow[] _rows = [];
    private AnalysisRun? _run;
    private AnalysisRow? _row;
    private string _analysisModel = "", _analysisDataset = "", _analysisBatch = "", _analysisClass = "";
    private string _allLabel = T("AiFilterAll");
    private string _analysisFilter = "all", _analysisInfo = "", _analysisEvidence = "", _analysisPath = "";
    private JsonElement _summary, _detail, _effective;
    private bool _showTruth = true, _showPrediction = true, _objectLevel;
    private readonly List<AiBox> _targets = [];
    private int _target;
    public event Action<AiBox>? LocateAnalysis;
    public Func<JsonElement, Task>? PresentAnalysisTileAsync { get; set; }
    public ObservableCollection<AiBox> AnalysisBoxes { get; } = [];
    public ObservableCollection<AiClassItem> AnalysisColors { get; } =
        [new(-10, "GT", "#51D5BF"), new(-11, "Pred", "#FFCA55"), new(-12, "FN", "#FF7184"), new(-13, "FP", "#FF925B")];
    public IReadOnlyList<AnalysisRun> AnalysisRuns { get; private set; } = [];
    public IReadOnlyList<AnalysisRow> AnalysisRows { get; private set; } = [];
    public IEnumerable<string> AnalysisModels => Options(_runs.Select(r => r.Model));
    public IEnumerable<string> AnalysisDatasets => Options(_runs.Select(r => r.Dataset));
    public IEnumerable<string> AnalysisBatches => Options(_rows.Select(r => r.Batch));
    public IEnumerable<string> AnalysisClasses => Options(_rows.SelectMany(r => r.Classes));
    private static IEnumerable<string> Options(IEnumerable<string> values) =>
        values.Where(s => s.Length > 0).Distinct().Order().Prepend(T("AiFilterAll")).ToArray();
    private static bool Any(string? value) => string.IsNullOrEmpty(value) || value == T("AiFilterAll");
    public string AnalysisModel { get => _analysisModel; set { if (value != null && Set(ref _analysisModel, value)) FilterRuns(); } }
    public string AnalysisDataset { get => _analysisDataset; set { if (value != null && Set(ref _analysisDataset, value)) FilterRuns(); } }
    public string AnalysisClass { get => _analysisClass; set { if (value != null && Set(ref _analysisClass, value)) FilterRows(); } }
    public string AnalysisBatch { get => _analysisBatch; set { if (value != null && Set(ref _analysisBatch, value)) FilterRows(); } }
    public bool ObjectLevel { get => _objectLevel; set { if (Set(ref _objectLevel,value)) FilterAnalysis("all"); } }
    public bool ShowTruth { get => _showTruth; set { if (Set(ref _showTruth, value)) BuildLayers(); } }
    public bool ShowPrediction { get => _showPrediction; set { if (Set(ref _showPrediction, value)) BuildLayers(); } }
    public string AnalysisInfo
    {
        get => _analysisInfo;
        private set { if (Set(ref _analysisInfo, value)) Notify(nameof(AnalysisPrompt)); }
    }
    public bool HasAnalysis => _rows.Length > 0;
    public bool AnalysisIsEmpty => !HasAnalysis;
    public bool NoAnalysisMatch => HasAnalysis && AnalysisRows.Count == 0;
    public string AnalysisPrompt => !HasProject ? T("AiAnalysisStart") :
        string.IsNullOrEmpty(AnalysisInfo) || AnalysisInfo == T("AnalysisEmpty") ? T("AiAnalysisNoData") : AnalysisInfo;
    public string AnalysisUnit { get; private set; } = "";
    public string AnalysisVerdict => _row == null ? "" : AiDisplay.Outcome(_row.Outcome);
    public string AnalysisDecision => _detail.ValueKind == JsonValueKind.Object
        ? $"{T("AiPredicted")}  {AiDisplay.Quality(Known(_detail,"predicted_quality"))}    {T("AiOriginalTruth")}  {AiDisplay.Quality(Known(_detail,"ground_truth_quality"))}" : "";
    private string _analysisError = "";
    public string AnalysisWarning => _analysisError.Length > 0 ? UiText.Message(_analysisError) :
        _row?.Outcome == "pending" ? T("AnalysisUnverified") : "";
    public string AnalysisFilterKey
    {
        get => _analysisFilter;
        set
        {
            if (string.IsNullOrEmpty(value) || value == _analysisFilter) return;
            if (value is "tp" or "fp" or "fn" || _analysisFilter is "tp" or "fp" or "fn" || value == "all")
                Set(ref _objectLevel, value is "tp" or "fp" or "fn", nameof(ObjectLevel));
            FilterAnalysis(value);
        }
    }
    public string AnalysisTotal => _rows.Length.ToString();
    public string MissCount => OutcomeSummary("miss");
    public string OverkillCount => OutcomeSummary("overkill");
    private string OutcomeSummary(string key) => AiJson.Optional(_summary, key + "_rate") is { } rate
        ? $"{Known(_summary,key)} · {rate:0.##%}" : Known(_summary, key);
    public string AnalysisEvidence { get => _analysisEvidence; private set => Set(ref _analysisEvidence, value); }
    public string AnalysisPath { get => _analysisPath; private set => Set(ref _analysisPath, value); }
    public int AnalysisWidth { get; private set; }
    public int AnalysisHeight { get; private set; }
    public string AnalysisCount => $"{AnalysisRows.Count} / {_rows.Length}";
    public string AnalysisFilter => T("Analysis_" + _analysisFilter);
    public string AnalysisValid => Known(_summary, "valid");
    public string AnalysisPending => Known(_summary, "pending");
    public string AnalysisFailed => Known(_summary, "failed");
    public string AnalysisOverkill => Rate("overkill", "true_ok");
    public string AnalysisMiss => Rate("miss", "true_ng");
    private string Rate(string key, string denominator) => AiJson.Optional(_summary,key+"_rate") is { } rate
        ? $"{Known(_summary,key)}/{Known(_summary,denominator)} · {rate:0.##%}" : T("AnalysisNA");
    public string AnalysisObjects => AiJson.Field(_summary,"object_counts") is { ValueKind: JsonValueKind.Object } obj
        ? AiDisplay.Format("ObjectCount", Known(obj,"tp"), Known(obj,"fp"), Known(obj,"fn")) : T("AnalysisNoBoxes");
    public AnalysisRun? SelectedAnalysisRun
    {
        get => _run;
        set { if (Set(ref _run, value)) _ = RunUiAsync(() => LoadRunAsync(value)); }
    }
    public AnalysisRow? SelectedAnalysisRow
    {
        get => _row;
        set { if (Set(ref _row,value)) _ = RunUiAsync(() => LoadRowAsync(value)); }
    }

    partial void ResetAnalysis()
    {
        ++_historyRequest;
        _runs = []; _analysisModel = _analysisDataset = T("AiFilterAll");
        AnalysisRuns = []; Notify(nameof(AnalysisRuns));
        SelectedAnalysisRun = null;
        AnalysisInfo = "";
        Notify(nameof(AnalysisPrompt));
        Notify(nameof(AnalysisModels)); Notify(nameof(AnalysisDatasets));
    }

    public async Task RefreshAnalysisAsync(bool fromTest = false)
    {
        if (!_supportsIndustrial) throw new InvalidOperationException(T("AnalysisUpgrade"));
        var request = ++_historyRequest;
        JsonElement response;
        try { response = await Call("analysis.runs", ProjectPayload()); }
        catch when (request != _historyRequest) { return; }
        if (request != _historyRequest) return;
        _runs = AiJson.Items(response, "items").Select(r =>
        {
            var hash = AiJson.Text(r,"model_sha256");
            var model = Known(r,"model") + (hash.Length > 0 ? $" [{hash[..Math.Min(10,hash.Length)]}]" : ""); var id = Known(r,"id");
            var dataset = $"{Known(r,"dataset")} · {Known(r,"split")}";
            var label = $"{Known(r,"created_at")} · {Known(r,"kind")} · {Path.GetFileName(model)} · {Path.GetFileName(dataset)} · {Known(r,"status")} · {id[..Math.Min(8,id.Length)]}";
            var time = Known(r, "created_at");
            if (DateTimeOffset.TryParse(time, out var date)) time = date.ToString("yyyy-MM-dd HH:mm:ss");
            return new AnalysisRun(id, model, dataset, label, Known(r,"status"), AiJson.Text(r,"error"), Known(r,"kind"), AiJson.Text(r,"split"))
            {
                CreatedAt = time,
                ModelHash = AiJson.Text(r,"model_sha256"), Mode = AiJson.Text(r,"mode"),
                ShortLabel = $"{time}  ·  {Path.GetFileName(Known(r,"model"))}  ·  {Path.GetFileName(dataset)}"
            };
        }).ToArray();
        _analysisModel = _analysisDataset = T("AiFilterAll");
        Notify(nameof(AnalysisModels)); Notify(nameof(AnalysisDatasets)); Notify(nameof(AnalysisModel)); Notify(nameof(AnalysisDataset));
        FilterRuns(fromTest ? _analysisRun : _run?.Id);
    }

    private void FilterRuns(string? preferred = null)
    {
        AnalysisRuns = _runs.Where(r => (Any(AnalysisModel) || r.Model == AnalysisModel)
            && (Any(AnalysisDataset) || r.Dataset == AnalysisDataset)).ToArray();
        Notify(nameof(AnalysisRuns));
        SelectedAnalysisRun = AnalysisRuns.FirstOrDefault(r => r.Id == preferred) ?? AnalysisRuns.FirstOrDefault();
        if (_run is null) AnalysisInfo = T("AnalysisEmpty");
    }

    private async Task LoadRunAsync(AnalysisRun? run)
    {
        var request = ++_runRequest;
        ClearSweep(false);
        _rows = []; _summary = _effective = default; AnalysisInfo = "";
        AnalysisConfig = ""; Notify(nameof(AnalysisConfig));
        ResetFilters();
        if (run is null) return;
        if (run.Status != "completed") { AnalysisInfo = $"{AiDisplay.Token(run.Status)} · {UiText.Message(run.Error)}"; return; }
        AnalysisInfo = T("AnalysisLoading");
        var rows = new List<AnalysisRow>();
        JsonElement page;
        do
        {
            try { page = await Call("analysis.results", new { project_id = RequireProject(), run_id = run.Id, offset = rows.Count }); }
            catch (Exception e) { if (request == _runRequest) AnalysisInfo = e.GetBaseException().Message; return; }
            if (request != _runRequest) return;
            var items = AiJson.Items(page,"items");
            foreach (var item in items)
                rows.Add(new((int)AiJson.Number(item,"index"), Known(item,"name"), AiJson.Text(item,"thumbnail"),
                    Known(item,"batch"), AiJson.Items(item,"classes").Select(x => AiJson.Text(x)).ToArray(),
                    Known(item,"outcome"), Known(item,"unit"), AiJson.Field(item,"objects")));
            if (items.Length == 0) break;
        } while (rows.Count < AiJson.Number(page,"total"));
        _rows = rows.ToArray(); _summary = AiJson.Field(page,"summary");
        _effective = AiJson.Field(page,"effective");
        UpdateAnalysisInfo();
        ResetFilters();
    }

    private void UpdateAnalysisInfo()
    {
        var cfg = _effective;
        var scope = _rows.Any(r => r.Unit == "tile") ? T("AnalysisTiles") :
            _rows.Any(r => r.Unit != "image") ? T("AnalysisUnknownUnit") : T("AnalysisImages");
        AnalysisUnit = scope;
        Notify(nameof(AnalysisUnit));
        AnalysisInfo = _rows.Length == 0 ? T("AnalysisEmpty") :
            $"{scope} · {AiDisplay.Token(Known(cfg,"backend"))} / {AiDisplay.Token(Known(cfg,"device"))} · {Known(cfg,"imgsz")} px · {AiDisplay.Token("conf")} {Known(cfg,"conf")} · NMS {Known(cfg,"iou")} · {T("AiLocMatch")} {Known(cfg,"match_iou")} · {AnalysisObjects}";
        if (AiJson.Text(cfg,"mode")=="field")
            AnalysisInfo = $"{T("ReviewField")} · {T("FieldPredictions")} {_rows.Count(r=>r.Outcome!="failed")-AiJson.Number(_summary,"unpredicted")}/{_rows.Length}";
        if (AiJson.Field(cfg,"official") is { ValueKind: JsonValueKind.Object } official)
            AnalysisInfo = $"PT AP · mAP50 {Known(official,"map50")} · mAP50-95 {Known(official,"map5095")}  |  " + AnalysisInfo;
        AnalysisConfig = cfg.ValueKind == JsonValueKind.Object && cfg.EnumerateObject().Any()
            ? JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }) : T("AnalysisUnknown");
        Notify(nameof(AnalysisConfig));
    }
    public string AnalysisConfig { get; private set; } = "";
    private void RelocalizeAnalysis()
    {
        // Keep the selection and any unsaved review fields. No service round trip.
        var all = T("AiFilterAll");
        if (_analysisModel == _allLabel) _analysisModel = all;
        if (_analysisDataset == _allLabel) _analysisDataset = all;
        if (_analysisClass == _allLabel) _analysisClass = all;
        if (_analysisBatch == _allLabel) _analysisBatch = all;
        _allLabel = all;
        if (HasAnalysis) UpdateAnalysisInfo();
        else if (_run != null && _run.Status != "completed") AnalysisInfo = $"{AiDisplay.Token(_run.Status)} · {UiText.Message(_run.Error)}";
        if (_row != null && _detail.ValueKind == JsonValueKind.Object)
        {
            UpdateEvidence(_row, _detail);
            var index = _target;
            BuildLayers();
            _target = index;
        }
        UpdateReviewStatus();
        foreach (var property in new[] { nameof(AnalysisModels), nameof(AnalysisDatasets), nameof(AnalysisClasses),
            nameof(AnalysisBatches), nameof(AnalysisModel), nameof(AnalysisDataset), nameof(AnalysisClass),
            nameof(AnalysisBatch), nameof(AnalysisWarning), nameof(AnalysisPrompt), nameof(AnalysisDecision),
            nameof(AnalysisVerdict), nameof(AnalysisFilter), nameof(AnalysisMiss), nameof(AnalysisOverkill) })
            Notify(property);
    }
    public void ResetAnalysisView()
    {
        var previous = _run?.Id;
        _analysisModel = _analysisDataset = T("AiFilterAll");
        Notify(nameof(AnalysisModel)); Notify(nameof(AnalysisDataset));
        FilterRuns(previous);
        ShowTruth = ShowPrediction = true;
        ResetFilters();
    }
    private void ResetFilters()
    {
        _analysisClass = _analysisBatch = T("AiFilterAll");
        _objectLevel = false;
        foreach (var key in new[] { nameof(AnalysisBatches), nameof(AnalysisClasses), nameof(AnalysisClass), nameof(AnalysisBatch),
            nameof(ObjectLevel), nameof(HasAnalysis), nameof(AnalysisIsEmpty), nameof(AnalysisPrompt),
            nameof(AnalysisTotal), nameof(MissCount), nameof(OverkillCount),
            nameof(AnalysisValid), nameof(AnalysisPending), nameof(AnalysisFailed), nameof(AnalysisOverkill), nameof(AnalysisMiss), nameof(AnalysisObjects) })
            Notify(key);
        FilterAnalysis("all");
        Notify(nameof(ThresholdContext));
    }
    public void FilterAnalysis(string filter)
    {
        _analysisFilter = filter; Notify(nameof(AnalysisFilter)); Notify(nameof(AnalysisFilterKey)); FilterRows();
    }
    private void FilterRows()
    {
        AnalysisRows = _rows.Where(r => r.Matches(_analysisFilter)
            && (!ObjectLevel || r.Objects.ValueKind == JsonValueKind.Object)
            && (Any(AnalysisBatch) || AnalysisBatch == r.Batch)
            && (Any(AnalysisClass) || r.Classes.Contains(AnalysisClass))).ToArray();
        Notify(nameof(AnalysisRows)); Notify(nameof(AnalysisCount)); Notify(nameof(NoAnalysisMatch));
        SelectedAnalysisRow = AnalysisRows.FirstOrDefault();
    }
    public void MoveAnalysis(int delta)
    {
        if (AnalysisRows.Count == 0) return;
        var index = _row is null ? -1 : AnalysisRows.TakeWhile(r => r != _row).Count();
        SelectedAnalysisRow = AnalysisRows[Math.Clamp(index+delta,0,AnalysisRows.Count-1)];
    }

    private async Task LoadRowAsync(AnalysisRow? row)
    {
        var request = ++_rowRequest;
        _detail = default; DisplayReview(default); AnalysisPath = ""; AnalysisEvidence = ""; BuildLayers();
        _analysisError = "";
        Notify(nameof(AnalysisVerdict)); Notify(nameof(AnalysisDecision)); Notify(nameof(AnalysisWarning));
        if (row is null || _run is null)
        {
            if (_rows.Length > 0) AnalysisEvidence = T("AnalysisNoMatch");
            return;
        }
        var args = new { project_id = RequireProject(), run_id = _run.Id, index = row.Index };
        try
        {
            var detail = await Call("analysis.detail", args);
            if (request != _rowRequest) return;
            _detail = detail;
            Notify(nameof(AnalysisDecision));
            if (AiJson.Text(detail,"error") is { Length: > 0 } error)
            {
                _analysisError = error;
                Notify(nameof(AnalysisWarning));
            }
            UpdateEvidence(row, detail);
            BuildLayers();
            if (_supportsReview && row.Outcome != "failed")
            {
                var review = await Call("review.get", args);
                if (request != _rowRequest) return;
                DisplayReview(review);
            }
            var preview = await Call("analysis.preview", args);
            try
            {
                if (request != _rowRequest) return;
                AnalysisWidth = (int)AiJson.Number(preview,"width"); AnalysisHeight = (int)AiJson.Number(preview,"height");
                Notify(nameof(AnalysisWidth)); Notify(nameof(AnalysisHeight));
                AnalysisPath = AiJson.Text(preview,"path");
                if (PresentAnalysisPreviewAsync != null) await PresentAnalysisPreviewAsync(preview);
                if (request == _rowRequest) LocateNextError();
            }
            finally { await ReleaseTransferAsync(AiJson.Text(preview,"path")); }
        }
        catch (Exception e)
        {
            if (request != _rowRequest) return;
            _analysisError = e.GetBaseException().Message;
            Notify(nameof(AnalysisWarning));
            AnalysisEvidence += "\n" + AnalysisWarning;
        }
    }
    private void UpdateEvidence(AnalysisRow row, JsonElement detail)
    {
        var m = AiJson.Field(detail,"matching");
        AnalysisEvidence = $"{row.Name}\n{T("Analysis_"+row.Outcome)}\n{T("AnalysisActual")} {AiDisplay.Quality(Known(detail,"ground_truth_quality"))}  →  {AiDisplay.Quality(Known(detail,"predicted_quality"))}\n" +
            $"{T("AnalysisBatch")} {row.Batch}\n{AiDisplay.Format("ObjectCount", Known(m,"tp"),Known(m,"fp"),Known(m,"fn"))}\n{UiText.Message(AiJson.Text(detail,"error"))}";
        if (row.Outcome == "pending") AnalysisEvidence += "\n" + T("AnalysisUnverified");
        if (AiJson.Text(_effective, "mode") == "industrial")
        {
            var rule = AiJson.Field(_effective,"truth_rule");
            if (AiJson.Text(rule,"classes").Length == 0 && AiJson.Number(rule,"minimum_count") == 1)
                AnalysisEvidence += "\n" + T("AnalysisKnownRule");
            AnalysisEvidence += $"\n{T("AnalysisMinNG")} {Known(_effective,"ng_min_count")}";
        }
    }

    public Func<JsonElement, Task>? PresentAnalysisPreviewAsync { get; set; }
    private void BuildLayers()
    {
        _targets.Clear(); _target = 0; AnalysisBoxes.Clear();
        var matches = AiJson.Field(_detail,"matching");
        void Layer(bool truth)
        {
            var missed = AiJson.Items(matches,truth ? "unmatched_truth" : "unmatched_predictions")
                .Select(x => (int)AiJson.Number(x)).ToHashSet();
            var items = AiJson.Items(_detail,truth ? "truth" : "prediction");
            for (int i=0; i<items.Length; i++)
            {
                var item = items[i]; var box = ReadBox(item);
                var error = missed.Contains(i);
                var tag = truth ? (error ? "FN" : "GT") : (error ? "FP" : "Pred");
                box.Label = $"{AiDisplay.Token(tag)} · {box.ClassId}" + (truth ? "" : $"  {AiJson.Number(item,"confidence"):0.000}");
                box.Label += AiJson.Text(item,"reason") switch
                {
                    "wrong_class" => " · " + T("AnalysisWrongClass"),
                    "duplicate" => " · " + T("AnalysisDuplicate"),
                    _ => ""
                };
                box.ClassId = truth ? (error ? -12 : -10) : (error ? -13 : -11);
                AnalysisBoxes.Add(box);
                if (error) _targets.Add(box);
            }
        }
        if (ShowTruth) Layer(true);
        if (ShowPrediction) Layer(false);
    }
    public void LocateNextError()
    {
        if (_targets.Count > 0) LocateAnalysis?.Invoke(_targets[_target++ % _targets.Count]);
    }
    public async Task RequestAnalysisRegionAsync(Rect area)
    {
        if (_run is null || _row is null || AnalysisPath.Length == 0) return;
        var request = ++_regionRequest; var version = _rowRequest;
        try
        {
            var tile = await Call("analysis.tile", new { project_id = RequireProject(), run_id = _run.Id, index = _row.Index,
                x = (int)area.X, y = (int)area.Y, width = (int)Math.Ceiling(area.Width), height = (int)Math.Ceiling(area.Height) });
            try
            {
                if (request == _regionRequest && version == _rowRequest && PresentAnalysisTileAsync != null)
                    await PresentAnalysisTileAsync(tile);
            }
            finally { await ReleaseTransferAsync(AiJson.Text(tile,"path")); }
        }
        catch (Exception e) { if (version == _rowRequest && request == _regionRequest) AnalysisEvidence += "\n" + e.GetBaseException().Message; }
    }
}

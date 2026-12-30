using System.Text.Json;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed partial class AiWorkspaceViewModel
{
    public string TrainingCoverage
    {
        get
        {
            var unused = Classes.Where(c => c.AnnotationCount == 0).Select(c => c.Name).ToArray();
            return (unused.Length > 0 ? string.Format(T("AiNoProjectBoxes"), string.Join(", ", unused)) + "\n" : "")
                + T("AiGroupTraining");
        }
    }

    public string ModelEvidence => SelectedModel is { } model ? DescribeEvidence(model.Coverage, model.Evaluations) : "";

    public string ModelWarning => SelectedModel is { } model ? DeploymentWarning(model) : "";
    public string TestModelWarning => string.IsNullOrWhiteSpace(TestModelPath) ? "" : DeploymentWarning(
        Models.FirstOrDefault(m => _testModelHash.Length == 64 ?
            string.Equals(m.Sha256, _testModelHash, StringComparison.OrdinalIgnoreCase) :
            string.Equals(m.Path, TestModelPath, StringComparison.OrdinalIgnoreCase)));
    internal string PendingModelWarning { get; private set; } = "";

    // Keep the warning tied to the checked artifact throughout the host's modal confirmation.
    // A rollback is a separate operation and must never inherit the selected model's evidence.
    private async Task ConfirmDeploymentAsync(AiModelSelection selection, bool create)
    {
        var hash = AiJson.Text(selection.Deployment, "model_sha256");
        var model = hash.Length == 64 ? Models.FirstOrDefault(m => string.Equals(m.Sha256, hash, StringComparison.OrdinalIgnoreCase)) : null;
        PendingModelWarning = DeploymentWarning(model, selection.Confidence);
        try { await ApplyModelAsync!(selection, create); }
        finally { PendingModelWarning = ""; }
    }

    internal static string DeploymentWarning(AiModelItem? model, double? confidence = null)
    {
        var coverage = model?.Coverage ?? default;
        var sources = AiJson.Field(coverage, "sources");
        var issues = new List<string>();
        var incomplete = false;
        var missed = false;
        var differentThreshold = false;
        foreach (var split in new[] { "test", "val" })
        {
            var evaluation = AiJson.Field(model?.Evaluations ?? default, split);
            var counts = AiJson.Field(evaluation, "object_counts");
            var miss = AiJson.Optional(evaluation, "miss");
            var fn = AiJson.Optional(counts, "fn");
            var fp = AiJson.Optional(counts, "fp");
            var overkill = AiJson.Optional(evaluation, "overkill");
            var valid = AiJson.Optional(evaluation, "valid");
            var threshold = AiJson.Optional(evaluation, "confidence");
            if (miss > 0 || fn > 0 || fp > 0 || overkill > 0)
            {
                missed |= miss > 0 || fn > 0;
                issues.Add(string.Format(T("AiDeployErrors"), split, miss?.ToString() ?? "?", fn?.ToString() ?? "?",
                    overkill?.ToString() ?? "?", fp?.ToString() ?? "?"));
            }
            if (confidence.HasValue && threshold.HasValue && confidence != threshold) differentThreshold = true;
            incomplete |= valid is not > 1 || valid != AiJson.Optional(evaluation, "image_count") ||
                AiJson.Optional(evaluation, "true_ok") is not > 0 || AiJson.Optional(evaluation, "true_ng") is not > 0 ||
                miss is null || fn is null || fp is null || overkill is null || threshold is null;
        }
        if (missed) issues.Add(T("AiDeployReviewMiss"));
        if (differentThreshold) issues.Add(T("AiDeployRecheckThreshold"));
        var classes = AiJson.Items(coverage, "classes");
        var empty = classes.Count(c => AiJson.Optional(c, "train") == 0);
        if (empty > 0) issues.Add(string.Format(T("AiDeployEmpty"), empty));
        if (incomplete || classes.Length == 0 || AiJson.Optional(sources, "val") is not > 1 ||
            AiJson.Optional(sources, "test") is not > 1 || AiJson.Optional(coverage, "unknown_batches") != 0 ||
            AiJson.Optional(coverage, "batch_count") is not > 1 ||
            classes.Any(c => AiJson.Number(c,"train") > 0 && (AiJson.Number(c,"val") <= 0 || AiJson.Number(c,"test") <= 0)))
            issues.Add(T("AiDeployVerifySplits"));
        return T(issues.Count == 0 ? "AiDeployVerifyProcess" : "AiDeployPractice") + " " + string.Join(" ", issues);
    }

    internal static string DescribeEvidence(JsonElement coverage, JsonElement evaluations)
    {
        static string Value(JsonElement obj, string key) => AiJson.Text(obj, key) is { Length: > 0 } n ? n : "—";
        static string Splits(JsonElement obj) => $"{Value(obj, "train")} / {Value(obj, "val")} / {Value(obj, "test")}";
        var lines = new List<string>();
        var sources = AiJson.Field(coverage, "sources");
        if (sources.ValueKind == JsonValueKind.Object)
        {
            // Advisory only. More than one held-out image still does not establish production readiness.
            if (AiJson.Number(sources, "val") <= 1 || AiJson.Number(sources, "test") <= 1)
                lines.Add(T("AiPracticeOnly"));
            lines.Add(string.Format(T("AiSourceSplits"), Splits(sources), Value(coverage, "batch_count"), Value(coverage, "unknown_batches")));
            var classes = AiJson.Items(coverage, "classes");
            var unused = classes.Where(c => AiJson.Number(c, "train") == 0).Select(c => Value(c,"name")).ToArray();
            if (unused.Length > 0) lines.Add(string.Format(T("AiNoTrainBoxes"), string.Join(", ", unused)));
            lines.Add(T("AiSourceBoxes") + " " + string.Join(" · ", classes.Select(c => $"{Value(c, "name")} {Splits(c)}")));
        }
        else lines.Add(T("AiCoverageUnknown"));
        if (AiJson.Field(coverage, "counts") is { ValueKind: JsonValueKind.Object } counts)
            lines.Add(string.Format(T("AiDatasetSplits"), Splits(counts)));
        lines.Add(T("AiLatestEvaluation"));
        foreach (var split in new[] { "val", "test" })
        {
            var summary = AiJson.Field(evaluations, split);
            if (summary.ValueKind != JsonValueKind.Object)
            {
                lines.Add($"{split} · {T("AiEvaluationMissing")}");
                continue;
            }
            var countsByObject = AiJson.Field(summary, "object_counts");
            lines.Add(string.Format(T("AiEvaluationLine"), split, Value(summary, "valid"), Value(summary, "image_count"),
                Value(summary, "confidence"), Value(summary, "matching_iou"), Value(summary, "miss"), Value(summary, "overkill"),
                Value(countsByObject, "tp"), Value(countsByObject, "fp"), Value(countsByObject, "fn")));
        }
        return string.Join("\n", lines);
    }
}

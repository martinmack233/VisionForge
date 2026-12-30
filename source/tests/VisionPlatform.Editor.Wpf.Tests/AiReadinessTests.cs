using System.Text.Json;
using VisionPlatform.Editor.Wpf.AI;
using VisionPlatform.Editor.Wpf.Localization;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class AiReadinessTests
{
    [Fact]
    public void ComparisonProposesDifferentModelsFromSameIndependentSetOnly()
    {
        AnalysisRun Run(string id, char hash) => new(id, "model.onnx", "test/data.yaml", "", "completed", "", "evaluation", "test")
            { ModelHash = new string(hash, 64), Mode = "industrial" };
        var newer = Run("1", 'b');
        var older = Run("5", 'a');
        AnalysisRun[] mismatches = [newer, Run("2", 'b'), Run("3", 'a') with { Split = "val" },
            Run("4", 'a') with { Dataset = "other/data.yaml" }, Run("6", 'a') with { Mode = "official" }];
        Assert.Null(AiWorkspaceViewModel.SuggestComparison(mismatches).Before);
        var pair = AiWorkspaceViewModel.SuggestComparison(mismatches.Append(older));
        Assert.Equal(older, pair.Before);
        Assert.Equal(newer, pair.After);
    }

    private static AiModelItem Model(object coverage, object evaluations) => new("id", "name", "demo.onnx", "run", "", "", new string('a', 64))
    {
        Coverage = JsonSerializer.SerializeToElement(coverage), Evaluations = JsonSerializer.SerializeToElement(evaluations)
    };

    [Fact]
    public void SmallSampleWarnsOnBothKindsOfMissAndUnusedClasses()
    {
        var model = Model(new { sources = new { train = 5, val = 1, test = 1 },
                classes = new[] { new { train = 0 }, new { train = 5 } } },
            new { val = new { miss = 0, overkill = 0, object_counts = new { fn = 1, fp = 1 }, confidence = .25 },
                test = new { miss = 1, overkill = 0, object_counts = new { fn = 1, fp = 0 }, confidence = .25 } });
        var warning = AiWorkspaceViewModel.DeploymentWarning(model, .35);
        var t = UiText.Current;
        Assert.Contains(string.Format(t["AiDeployErrors"], "val", 0, 1, 0, 1), warning);
        Assert.Contains(string.Format(t["AiDeployErrors"], "test", 1, 1, 0, 0), warning);
        Assert.Contains(string.Format(t["AiDeployEmpty"], 1), warning);
        Assert.Contains(t["AiDeployReviewMiss"], warning);
        Assert.Contains(t["AiDeployRecheckThreshold"], warning);
        Assert.Contains(t["AiDeployVerifySplits"], warning);
    }

    [Fact]
    public void MissingOrOneSidedEvidenceNeverMeansPassed()
    {
        var coverage = new { sources = new { train = 30, val = 10, test = 10 }, batch_count = 6, unknown_batches = 0,
            classes = new[] { new { train = 8, val = 4, test = 3 } } };
        object Evaluation(int good) => new { valid = 10, image_count = 10, true_ok = good, true_ng = 10 - good,
            miss = 0, overkill = 0, object_counts = new { fn = 0, fp = 0 }, confidence = .25 };
        var t = UiText.Current;
        Assert.Contains(t["AiDeployVerifySplits"], AiWorkspaceViewModel.DeploymentWarning(null));
        Assert.Contains(t["AiDeployVerifySplits"], AiWorkspaceViewModel.DeploymentWarning(
            Model(coverage, new { val = Evaluation(0), test = Evaluation(4) })));
        Assert.Contains(t["AiDeployVerifyProcess"], AiWorkspaceViewModel.DeploymentWarning(
            Model(coverage, new { val = Evaluation(6), test = Evaluation(4) })));
    }
}

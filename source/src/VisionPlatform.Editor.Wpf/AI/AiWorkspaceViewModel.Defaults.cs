using System.Globalization;
using System.IO;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed partial class AiWorkspaceViewModel
{
    private int _splitPreset;
    private bool _starterSplit;
    private string _trainPercent = "80", _validationPercent = "10", _testPercent = "10";
    public int SplitPreset
    {
        get => _splitPreset;
        set
        {
            if (value is < 0 or > 3 || !Set(ref _splitPreset, value)) return;
            Notify(nameof(CustomSplit));
            Notify(nameof(SplitError));
        }
    }
    public bool CustomSplit => SplitPreset == 3;
    public string StarterSplitLabel => _starterSplit && Grouping == "batch" ? T("AiSplitStarter") : "4  :  1  :  1";
    public string TrainPercent { get => _trainPercent; set { if (Set(ref _trainPercent, value)) Notify(nameof(SplitError)); } }
    public string ValidationPercent { get => _validationPercent; set { if (Set(ref _validationPercent, value)) Notify(nameof(SplitError)); } }
    public string TestPercent { get => _testPercent; set { if (Set(ref _testPercent, value)) Notify(nameof(SplitError)); } }
    public string SplitError => CustomSplit && !TryCustomSplit(out _) ? T("AiInvalidSplit") : "";

    public void ResetSplit()
    {
        Grouping = "batch";
        Notify(nameof(StarterSplitLabel));
        SplitPreset = _starterSplit ? 2 : 0;
        TrainPercent = "80";
        ValidationPercent = TestPercent = "10";
    }

    private bool TryCustomSplit(out double[] ratios)
    {
        ratios = [];
        static bool Read(string text, out decimal value) =>
            decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out value)
            && value is >= 0 and <= 100;
        if (!Read(TrainPercent, out var train) || train == 0 || !Read(ValidationPercent, out var val)
            || !Read(TestPercent, out var test) || train + val + test != 100) return false;
        ratios = [(double)(train / 100), (double)(val / 100), (double)(test / 100)];
        return true;
    }

    // Keep full precision at the service boundary, including the six-batch starter split.
    internal double[] SplitRatios() => SplitPreset switch
    {
        0 => [.8, .1, .1],
        1 => [.7, .2, .1],
        2 => [4d / 6, 1d / 6, 1d / 6],
        _ => TryCustomSplit(out var ratios) ? ratios : throw new ArgumentException(T("AiInvalidSplit"))
    };

    private string? _suggestedModel;
    public string TrainingModelName => string.IsNullOrWhiteSpace(TrainingModel)
        ? T("AiPickWeights") : Path.GetFileName(CleanPathInput(TrainingModel));

    private void SuggestLocalWeights()
    {
        if (!IsNewTraining || (_suggestedModel == null && !string.IsNullOrWhiteSpace(TrainingModel))) return;
        string? found = null;
        if (Path.IsPathFullyQualified(YoloRoot))
        {
            var root = Path.Combine(YoloRoot, "models", "pretrained");
            // Restrict suggestions to standard local detector weights, never project checkpoints.
            foreach (var name in new[] { "yolo26n.pt", "yolo26s.pt", "yolo26m.pt" })
            {
                var path = Path.Combine(root, name);
                if (File.Exists(path)) { found = path; break; }
            }
        }
        TrainingModel = found ?? "";
        _suggestedModel = found;
    }

    public string TrainingSummary => string.Format(T("AiTrainSummary"), EpochsText, BatchText, InputSizeText);
    private void TrainingOptionsChanged()
    {
        ClearTrainingError("Settings");
        Notify(nameof(TrainingSummary));
    }

    public void ResetTrainingDefaults()
    {
        if (!UsesTrainingInputs) return;
        Device = "0";
        EpochsText = "100";
        BatchText = "8";
        InputSizeText = "640";
        Optimizer = "auto";
        LearningRateText = "0.01";
        UseAmp = true;
        ClearTrainingError("Settings");
        SuggestLocalWeights();
    }
}

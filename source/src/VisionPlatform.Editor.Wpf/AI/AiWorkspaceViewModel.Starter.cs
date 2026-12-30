using System.Globalization;
using System.IO;
using System.Text.Json;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.AI;

public sealed partial class AiWorkspaceViewModel
{
    private Task _projectChangeTask = Task.CompletedTask;
    private string _starterStatus = "离线可查看说明和12张合成原图；执行准备需先配置现有Python并连接工作区。不会下载模型或自动训练。";
    private string _preparationStatus = UiText.Chinese("AiPreparationHint", "");
    private string _preparedDatasetPath = "";
    private string? _preparationTaskId, _preparationProjectId, _preparedProjectId;
    public event Action? TrainingPageRequested;
    public event Action? StarterProjectReady;
    public string StarterResourceDirectory => Path.Combine(AppContext.BaseDirectory, "AIExamples", "starter-v1");
    private string? _starterImage;
    public IReadOnlyList<string> StarterImages => Enumerable.Range(1, 12).Select(number => $"source-{number:D2}.png")
        .Where(file => File.Exists(Path.Combine(StarterResourceDirectory, file))).ToArray();
    public string? SelectedStarterImage
    {
        get => _starterImage ?? StarterImages.FirstOrDefault();
        set { if (value is not null && StarterImages.Contains(value) && Set(ref _starterImage, value)) Notify(nameof(StarterPreviewPath)); }
    }
    public string? StarterPreviewPath => SelectedStarterImage is { } image ? Path.Combine(StarterResourceDirectory, image) : null;
    public string StarterInstructions
    {
        get
        {
            var file = UiText.Current.Language == "en-US" ? "README.en.md" : "README.md";
            var path = Path.Combine(StarterResourceDirectory, file);
            return File.Exists(path) ? File.ReadAllText(path) : UiText.Current["AiStarterMissingGuide"];
        }
    }
    public string StarterStatus { get => _starterStatus; private set => Set(ref _starterStatus, value); }
    private Func<string>? _preparationMessage;
    public string DataPreparationStatus
    {
        get => _preparationMessage?.Invoke() ?? _preparationStatus;
        private set { _preparationMessage = null; _preparationStatus = value; Notify(nameof(DataPreparationStatus)); }
    }
    public string PreparedDatasetPath { get => _preparedDatasetPath; private set { if (Set(ref _preparedDatasetPath, value)) Notify(nameof(CanUsePreparedDataset)); } }
    public bool CanUsePreparedDataset => HasProject && _preparedProjectId == SelectedProject?.Id && File.Exists(PreparedDatasetPath);
    public async Task PrepareStarterExampleAsync(bool fresh)
    {
        if (!IsConnected) { StarterStatus = "请先在环境设置中选择已有Python和数据目录，再连接工作区。离线说明和静态图片仍可查看。"; return; }
        await Work(async () =>
        {
            StarterStatus = "正在通过原导入服务准备独立示例图片、类别和标注；不会启动训练。";
            try
            {
                var response = await Call("examples.starter.prepare", new { fresh });
                var projectId = AiJson.Text(AiJson.Field(response, "project"), "id");
                await RefreshProjectsAsync();
                var alreadySelected = SelectedProject?.Id == projectId;
                SearchText = "";
                ReviewFilter = ReviewFilters[0];
                _page = 0;
                Notify(nameof(SearchText));
                Notify(nameof(ReviewFilter));
                SelectedProject = Projects.Single(p => p.Id == projectId);
                if (alreadySelected) await RefreshImagesAsync();
                else await _projectChangeTask;
                if (SelectedProject?.Id != projectId || Images.Count == 0)
                    throw new InvalidOperationException(UiText.Current["AiStarterEmptyProject"]);
                var options = AiJson.Field(response, "recommended");
                TileWidthText = AiJson.Number(options, "tile_width").ToString(CultureInfo.InvariantCulture); TileHeightText = AiJson.Number(options, "tile_height").ToString(CultureInfo.InvariantCulture);
                OverlapText = AiJson.Number(options, "overlap").ToString(CultureInfo.InvariantCulture);
                _starterSplit = true;
                ResetSplit();
                DatasetTiled = true;
                foreach (var property in new[] { nameof(TileWidthText), nameof(TileHeightText), nameof(OverlapText), nameof(DatasetTiled) }) Notify(property);
                SelectedImage = Images.FirstOrDefault(); StarterStatus = AiJson.Text(response, "message");
                StarterProjectReady?.Invoke();
            }
            catch (Exception ex) { StarterStatus = "示例准备未完成：" + ex.GetBaseException().Message; throw; }
        });
    }
    public void UsePreparedDatasetForTraining()
    {
        if (!CanUsePreparedDataset) throw new InvalidOperationException("请先为当前AI项目成功生成可训练数据集 data.yaml。");
        TrainingDataset = PreparedDatasetPath; TrainingPageRequested?.Invoke();
        Status = "已将本次成功的数据集带入训练页。请检查初始权重和CUDA配置，再显式开始训练；未替换权重或启动任务。";
    }
    private void ResetPreparationContext()
    {
        _preparationTaskId = _preparationProjectId = _preparedProjectId = null; PreparedDatasetPath = "";
        DataPreparationStatus = "先生成数据集，再用于模型训练。";
        Notify(nameof(CanUsePreparedDataset));
    }
    private void UpdatePreparationStatus(JsonElement[] tasks)
    {
        if (_preparationProjectId != SelectedProject?.Id || _preparationTaskId is null) return;
        var task = tasks.FirstOrDefault(t => AiJson.Text(t, "task_id") == _preparationTaskId);
        if (task.ValueKind != JsonValueKind.Object) return;
        var kind = AiJson.Text(task, "kind"); var state = AiJson.Text(task, "status");
        if (state == "completed")
        {
            if (kind == "dataset")
            {
                var resultPath = AiJson.Text(AiJson.Field(task, "result"), "path");
                var yaml = Path.IsPathFullyQualified(resultPath) ? Path.Combine(resultPath, "data.yaml") : "";
                _preparedProjectId = _preparationProjectId; PreparedDatasetPath = File.Exists(yaml) ? yaml : "";
                DataPreparationStatus = CanUsePreparedDataset ? "可训练数据集生成完成。点击“用于模型训练”进入下一步；训练尚未开始。" : "数据处理返回完成，但未找到data.yaml，请查看任务详情。";
            }
            else DataPreparationStatus = "切片任务完成；尚未生成可训练数据集，也没有开始训练。请点击“生成可训练数据集”。";
        }
        else if (state is "failed" or "cancelled" or "interrupted")
        {
            var error = AiJson.Text(task, "error");
            _preparationMessage = () => AiDisplay.Format("PrepFail", AiDisplay.Token(state), UiText.Message(error));
            Notify(nameof(DataPreparationStatus));
        }
        else
        {
            var progress = AiJson.Field(task, "progress");
            var current = AiJson.Number(progress, "current");
            var total = AiJson.Number(progress, "total");
            _preparationMessage = () => AiDisplay.Format("PrepCount", AiDisplay.Token(kind), current, total);
            Notify(nameof(DataPreparationStatus));
        }
    }
}

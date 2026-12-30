using System.Windows;
using VisionPlatform.Editor.Wpf.Localization;
using System.Windows.Controls;
using VisionPlatform.AI.Deployment;
using VisionPlatform.Editor.Wpf.AI;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf;

public partial class MainWindow
{
    private bool IsCurrentWorkspace(string workspaceId) => _aiClient.IsRunning &&
        AiPage.ViewModel.IsConnected && AiPage.ViewModel.WorkspaceId == workspaceId;

    private async Task ApplyAiModelAsync(AiModelSelection selection, bool createNew)
    {
        if (!IsCurrentWorkspace(selection.AiWorkspaceId)) throw new InvalidOperationException(UiText.Current["AnalysisStale"]);
        if (Session.IsBusy) throw new InvalidOperationException("请先停止当前检测流程，再配置 AI 模型。");
        if (ParametersView.HasUnappliedDraft)
        {
            var decision = ChooseAiDialog("处理参数草稿", "当前节点有尚未应用的参数。请选择先应用或明确放弃，再应用 AI 模型。", "先应用草稿", "放弃草稿", "取消");
            if (decision == 0) throw new OperationCanceledException();
            if (decision == 1 && !ParametersView.ApplyChanges()) throw new InvalidOperationException("参数草稿未通过校验，模型尚未应用。");
            if (decision == 2) ParametersView.DiscardDraft();
        }
        var generation=Session.ProjectGeneration;
        var target=Session.SelectedNode;
        var verified = await AiModelDeployment.VerifyAsync(_aiClient, selection.ModelPath, selection.ImageSize, selection.AiProjectId);
        if (!selection.BuiltIn)
        {
            var machine = new VisionPlatform.Contracts.Deployment.MachineConfigurationStore().Load();
            if (!System.IO.File.Exists(machine.DetectionPython) || !System.IO.File.Exists(System.IO.Path.Combine(machine.DetectionComponentRoot, "component.json")))
                throw new InvalidOperationException(UiText.Current["AiExternalNeedsComponent"]);
        }
        if (selection.ComparedTarget is {} compared && (compared.Generation!=generation ||
            target?.NodeId!=compared.Node || target?.Parameters.GetRawText()!=compared.Parameters))
            throw new InvalidOperationException(UiText.Current["AnalysisStale"]);
        if (!IsCurrentWorkspace(selection.AiWorkspaceId) || generation!=Session.ProjectGeneration || target!=Session.SelectedNode || selection.AiProjectId!=AiPage.ViewModel.SelectedProject?.Id ||
            !string.Equals(selection.Deployment.GetProperty("model_sha256").GetString(),verified.ModelSha256,StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(selection.Deployment.GetProperty("deployment_sha256").GetString(),verified.DeploymentSha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(UiText.Current["AnalysisStale"]);
        var options = new AiNodeApplyOptions
        {
            ProjectId = selection.AiProjectId, WorkspaceId = selection.AiWorkspaceId, ModelRecordId = selection.ModelRecordId ?? "",
            Confidence = selection.Confidence, Iou = selection.Iou, MergeIou = selection.MergeIou,
            ClassIds = selection.ClassIds, BatchSize = selection.BatchSize, BuiltIn = selection.BuiltIn,
            Tiled = selection.Tiled, TileWidth = selection.TileWidth, TileHeight = selection.TileHeight, Overlap = selection.Overlap
        };
        var next=AiModelDeployment.Preview(Session,verified,_aiClient.Settings,options,createNew,true);
        var before=createNew ? null : DeploymentHistory.Current(Session);
        var diff = DeploymentHistory.Describe(before, next);
        if (createNew)
        {
            if (!AiPage.ConfirmCreation(Session.ProjectName, diff, Session, out var source)) throw new OperationCanceledException();
            options = options with { AutoConnectImage = false, ImageSource = source };
        }
        else if (!AiPage.ConfirmChange(Session.ProjectName + " · " + target!.NodeId, diff)) throw new OperationCanceledException();
        if (!IsCurrentWorkspace(selection.AiWorkspaceId) || generation!=Session.ProjectGeneration || target!=Session.SelectedNode || ParametersView.HasUnappliedDraft ||
            (!createNew && before!=DeploymentHistory.Current(Session))) throw new InvalidOperationException(UiText.Current["AnalysisStale"]);
        if (createNew)
        {
            using var edit = Session.BeginEdit("创建检测节点");
            AiModelDeployment.ApplyToNode(Session, verified, _aiClient.Settings,options,true,true);
            Session.SetAiProjectLink(new AiProjectLink(selection.AiProjectId,selection.AiWorkspaceId,_aiClient.Settings.DataHome));
            Session.SetStatus(options.ImageSource is { } source
                ? string.Format(UiText.Current["AiWiredImage"], source.Node.Name, source.Name)
                : UiText.Current["AiUnwiredImage"]);
        }
        else await DeploymentHistory.ReplaceAsync(Session,_aiClient.Settings.DataHome,next);
        FitEditorViews();
    }
    private async Task RestoreAiModelAsync()
    {
        var workspaceId=AiPage.ViewModel.WorkspaceId;
        if (!IsCurrentWorkspace(workspaceId)) throw new InvalidOperationException(UiText.Current["AnalysisStale"]);
        var generation=Session.ProjectGeneration;
        var node=Session.SelectedNode;
        var current=DeploymentHistory.Current(Session);
        var previous=await DeploymentHistory.RestorePreviewAsync(Session,_aiClient.Settings.DataHome);
        await AiModelDeployment.VerifyAsync(_aiClient,previous.ModelPath,previous.ImageSize,previous.AIProjectId);
        if (!IsCurrentWorkspace(workspaceId) || ParametersView.HasUnappliedDraft || generation!=Session.ProjectGeneration || node!=Session.SelectedNode ||
            current!=DeploymentHistory.Current(Session)) throw new InvalidOperationException(UiText.Current["AnalysisStale"]);
        if(!AiPage.ConfirmChange(Session.ProjectName+" · "+node!.NodeId,DeploymentHistory.Describe(current,previous))) return;
        if(!IsCurrentWorkspace(workspaceId) || generation!=Session.ProjectGeneration || node!=Session.SelectedNode || current!=DeploymentHistory.Current(Session))
            throw new InvalidOperationException(UiText.Current["AnalysisStale"]);
        await DeploymentHistory.RestoreAsync(Session,_aiClient.Settings.DataHome,previous);
        Session.SetStatus(UiText.Current["RestoredNode"]);
    }
    private Task<AiCloseChoice> ConfirmAiCloseAsync(string message)
    {
        var decision = ChooseAiDialog("AI 任务仍在运行", message + "\n保留训练时，任务 ID 和输出目录会保存，下次连接后可继续管理；其他短时任务将取消。", "停止任务后关闭", "保留训练并关闭", "返回工作区");
        return Task.FromResult(decision switch { 1 => AiCloseChoice.StopTasks, 2 => AiCloseChoice.ContinueTraining, _ => AiCloseChoice.Cancel });
    }
    private int ChooseAiDialog(string title, string message, string first, string second, string cancel)
    {
        var choice = 0;
        var dialog = new Window { Title = UiText.Get(title), Owner = this, Width = 580, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        dialog.SetResourceReference(BackgroundProperty, "StudioPanel"); dialog.SetResourceReference(ForegroundProperty, "StudioForeground");
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = string.Join("\n", message.Split('\n').Select(UiText.Get)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 20) });
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (text, value) in new[] { (first, 1), (second, 2), (cancel, 0) })
        {
            var button = new Button { Content = UiText.Get(text), IsCancel = value == 0, MinWidth = 90 };
            button.Click += (_, _) => { choice = value; dialog.DialogResult = value != 0; };
            actions.Children.Add(button);
        }
        panel.Children.Add(actions); dialog.Content = panel; dialog.ShowDialog(); return choice;
    }
}

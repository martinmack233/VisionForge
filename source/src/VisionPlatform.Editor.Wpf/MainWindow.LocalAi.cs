using System.IO;
using System.Windows;
using VisionPlatform.Editor.Core.Catalog;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf;

public partial class MainWindow
{
    private async void EnableLocalAi_Click(object sender, RoutedEventArgs e)
    {
        var text = UiText.Current;
        if (Session.IsBusy) { Session.SetStatus(text["DeployLocMessageStop"]); return; }
        if (!PrepareOperatorParameters()) return;
        if (Session.ProjectPath == null || Workspace.IsTemplateProject)
        {
            if (!await SaveProject(true, prepareAi: false)) return;
        }
        else if (Session.HasChanges)
        {
            if (MessageBox.Show(this, text["LocalAiSave"], text["LocalAiMenu"], MessageBoxButton.OKCancel,
                    MessageBoxImage.Question) != MessageBoxResult.OK || !await SaveProject(false, prepareAi: false)) return;
        }
        if (Session.ProjectPath is not { } path || Session.IsBusy || Session.HasChanges) return;
        if (MessageBox.Show(this, text["LocalAiConfirm"] + "\n\n" + Path.GetDirectoryName(path),
            text["LocalAiMenu"], MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await PrepareLocalAiAsync(path, automatic: false);
    }

    internal async Task PrepareLocalAiAsync(string path, bool automatic)
    {
        var generation = Session.ProjectGeneration;
        bool Changed() => Session.ProjectGeneration != generation || Session.ProjectPath != path || !IsLoaded;
        var text = UiText.Current;
        try
        {
            var status = await LocalAiProject.EnableAsync(path, automatic);
            if (Changed()) return;
            if (automatic)
            {
                if (status == LocalAiStatus.Created) Session.SetStatus(text["LocalAiAuto"]);
                return;
            }
            var key = status switch
            {
                LocalAiStatus.SharedFolder => "LocalAiShared",
                LocalAiStatus.ExistingRules => "LocalAiConflict",
                LocalAiStatus.ModifiedGuide => "LocalAiModified",
                _ => "LocalAiReady"
            };
            MessageBox.Show(this, text[key] + "\n\n" + Path.GetDirectoryName(path), text["LocalAiMenu"],
                MessageBoxButton.OK, key == "LocalAiReady" ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            if (Changed()) return;
            var message = text["LocalAiFailure"] + " " + ex.Message;
            if (automatic) Session.SetStatus(message);
            else MessageBox.Show(this, message, text["LocalAiMenu"], MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

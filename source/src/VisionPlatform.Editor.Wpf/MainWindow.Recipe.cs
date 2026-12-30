using System.IO;
using System.Windows;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Plugins.Deployment;

namespace VisionPlatform.Editor.Wpf;

public partial class MainWindow
{
    private void RecipePublish_Click(object sender, RoutedEventArgs e)
    {
        if (Session.IsBusy || !PrepareOperatorParameters()) return;
        if (Session.ProjectPath is not { } path || RecipeChannel.IsManagedPath(path) || Workspace.IsTemplateProject)
        {
            Session.SetStatus(UiText.Current["RecipeProtected"]);
            return;
        }
        var folder = _workspaceStateDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionStudio");
        new RecipeWindow(Session.SnapshotProject(), path, folder) { Owner = this }.ShowDialog();
    }
}

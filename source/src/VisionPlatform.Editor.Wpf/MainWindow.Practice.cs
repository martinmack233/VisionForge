using System.IO;
using System.Windows;
using System.Windows.Controls;
using VisionPlatform.Editor.Core.Catalog;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf;

public partial class MainWindow
{
    private async void Practice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true } button || Session.IsBusy) return;
        button.IsEnabled = false;
        try
        {
            await WorkspaceReady;
            if (_closed || Session.IsBusy || !await ConfirmDiscard()) return;
            var path = CreatePracticeCopy(Workspace.Settings.DefaultProjectDirectory);
            await OpenProjectAsync(path, discardChanges: true);
            if (!string.Equals(Session.ProjectPath, path, StringComparison.OrdinalIgnoreCase)) return;
            // The learner runs the graph explicitly. Opening a copy never triggers execution.
            Session.SelectedNode = Session.Nodes.Single(n => n.NodeId == "blobs");
            ShowInspector(0);
            Session.SetStatus(UiText.Current["BrightPracticeReady"]);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, UiText.Current["PracticeOpenError"] + "\n" + ex.Message,
                UiText.Current["StartBrightPractice"], MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { button.IsEnabled = true; }
    }

    internal string CreatePracticeCopy(string parent)
    {
        var directory = Path.Combine(Path.GetFullPath(parent), "VF-Practice-" + Guid.NewGuid().ToString("N")[..12]);
        var path = Path.Combine(directory, "project.json");
        if (Workspace.IsExamplePath(path))
            throw new InvalidOperationException(UiText.Current["PracticeFolderReadOnly"]);

        // Copy the two embedded files only, even when the on-disk tutorial has been edited.
        var assembly = typeof(LocalAiProject).Assembly;
        Directory.CreateDirectory(directory);
        foreach (var name in new[] { "input.png", "project.json" })
        {
            using var resource = assembly.GetManifestResourceStream("VisionForge.Example.demo/" + name)
                ?? throw new FileNotFoundException(name);
            using var output = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write);
            resource.CopyTo(output);
        }
        return path;
    }
}

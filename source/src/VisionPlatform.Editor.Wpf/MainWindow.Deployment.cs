using System.Windows;
using VisionPlatform.Contracts.Deployment;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf;
public partial class MainWindow
{
    private SetupWindow? _setupWindow;
    public void ShowSetup()
    {
        if (_setupWindow is { IsVisible: true }) { _setupWindow.Activate(); return; }
        _setupWindow = new SetupWindow { Owner = this };
        _setupWindow.Saved += async configuration =>
        {
            try
            {
                Workspace.DefaultProjectDirectory = System.IO.Path.Combine(configuration.DataDirectory, "Projects"); Workspace.LogDirectory = configuration.LogDirectory;
                await Workspace.SaveSettingsAsync();
                if (!AiPage.ViewModel.IsConnected) AiPage.ViewModel.ApplyTrainingMachineConfiguration(configuration);
                Session.SetStatus(UiText.Current["DeployLocMessageApplied"]);
            }
            catch (Exception ex) { Session.SetStatus(UiText.Current["DeployLocMessagePrefixSettings"] + UiText.Message(ex.Message)); }
        };
        _setupWindow.Show();
    }
    public void ShowFirstSetupIfNeeded()
    {
        try { if (!new MachineConfigurationStore().Load().SetupCompleted) ShowSetup(); }
        catch (Exception ex) { Session.SetStatus(UiText.Current["DeployLocMessagePrefixReview"] + UiText.Message(ex.Message)); ShowSetup(); }
    }
    private async void Standalone_Click(object sender, RoutedEventArgs e) => await OpenDeliveryAsync(false);
    private async void Station_Click(object sender, RoutedEventArgs e)
    {
        // The general station exporter cannot update the named-pipe panel backend.
        if (Session.ProjectPath is { } path &&
            string.Equals(System.IO.Path.GetFileName(path), "panel.json", StringComparison.OrdinalIgnoreCase) &&
            (System.IO.File.Exists(System.IO.Path.ChangeExtension(path, null) + "-v1.json") ||
             System.IO.Path.GetFileName(RecipeWindow.Suggest(path)) == "VF-02"))
        {
            RecipePublish_Click(sender, e);
            return;
        }
        await OpenDeliveryAsync(true);
    }

    private async Task OpenDeliveryAsync(bool station, string? node = null, string? port = null)
    {
        try
        {
            if (Session.IsBusy) { Session.SetStatus(UiText.Current["DeployLocMessageStop"]); return; }
            if (!PrepareOperatorParameters()) return;
            if (Session.HasChanges || Session.ProjectPath is null || Workspace.IsTemplateProject)
            {
                if (Session.ProjectPath is not null && !Workspace.IsTemplateProject &&
                    MessageBox.Show(this, UiText.Current[station ? "StationSave" : "StandaloneSave"],
                        UiText.Current[station ? "StationTitle" : "StandaloneTitle"],
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                if (!await SaveProject(false)) return;
            }
            if (Session.ProjectPath is null || Session.IsBusy || Session.HasChanges) return;
            Window window = station ? new StationWindow(Session, initialNode: node, initialPort: port) : new StandaloneExportWindow(Session);
            window.Owner = this;
            window.ShowDialog();
        }
        catch (Exception ex) { Session.SetStatus(DeploymentText.Detail(ex.Message)); }
    }

    public void ShowProjectPackages() => CreatePackageWindow();
    private ProjectPackageWindow? CreatePackageWindow()
    {
        if (Session.IsBusy) { Session.SetStatus(UiText.Current["DeployLocMessageStop"]); return null; }
        var window = new ProjectPackageWindow(Session, () => SaveProject(false))
        {
            Owner = this, OpenProject = path => OpenProjectAsync(path), PrepareExport = PrepareOperatorParameters
        };
        window.Show();
        return window;
    }
    private void Setup_Click(object sender, RoutedEventArgs e) => ShowSetup();
    private void Packages_Click(object sender, RoutedEventArgs e) => ShowProjectPackages();
}

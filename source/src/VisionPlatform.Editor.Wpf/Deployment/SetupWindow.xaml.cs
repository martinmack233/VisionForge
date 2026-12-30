using System.IO;
using System.Windows;
using Microsoft.Win32;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Contracts.Deployment;
using VisionPlatform.Editor.Core.Deployment;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Deployment;
public partial class SetupWindow : Window
{
    private readonly MachineConfigurationStore _store;
    private CancellationTokenSource? _operation;
    private int _revision;
    public SetupReport? Report { get; private set; }
    public event Action<MachineConfiguration>? Saved;
    public SetupWindow(MachineConfigurationStore? store = null)
    {
        InitializeComponent(); _store = store ?? new();
        try { SetConfiguration(_store.Load()); } catch (Exception ex) { Notice.Show(() => DeploymentText.Detail(ex.Message)); SetConfiguration(new()); }
        ComponentDestination.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionStudio", "Components", "yolo-detection-1.0.0");
        foreach (var box in new[] { DetectionPython, DetectionComponent, TrainingRoot, TrainingPython, BoqSdk, BoqWorker, DriverDirectory, DataDirectory, CacheDirectory, LogDirectory, ModelPath })
            box.TextChanged += (_, _) => InvalidateReport();
        TrainingEnabled.Checked += (_, _) => InvalidateReport(); TrainingEnabled.Unchecked += (_, _) => InvalidateReport();
        Closed += (_, _) => _operation?.Cancel();
    }
    private void InvalidateReport()
    {
        _revision++; Report = null; Results.ItemsSource = null; ExportButton.IsEnabled = false;
        if (_operation is null) Notice.Label("DeployLocMessageChanged");
    }
    public void SetConfiguration(MachineConfiguration c)
    {
        DetectionPython.Text = c.DetectionPython; DetectionComponent.Text = c.DetectionComponentRoot; TrainingEnabled.IsChecked = c.TrainingEnabled;
        TrainingRoot.Text = c.TrainingRoot; TrainingPython.Text = c.TrainingPython; BoqSdk.Text = c.BoqSdkPath;
        BoqWorker.Text = MachineConfiguration.ResolveBoqWorker(c.BoqWorkerPath);
        DriverDirectory.Text = c.VendorDriverDirectory; DataDirectory.Text = c.DataDirectory; CacheDirectory.Text = c.CacheDirectory; LogDirectory.Text = c.LogDirectory;
    }
    public MachineConfiguration Configuration => new() { DetectionPython = DetectionPython.Text.Trim(), DetectionComponentRoot = DetectionComponent.Text.Trim(), TrainingEnabled = TrainingEnabled.IsChecked == true,
        TrainingRoot = TrainingRoot.Text.Trim(), TrainingPython = TrainingPython.Text.Trim(), BoqSdkPath = BoqSdk.Text.Trim(), BoqWorkerPath = BoqWorker.Text.Trim(), VendorDriverDirectory = DriverDirectory.Text.Trim(),
        DataDirectory = DataDirectory.Text.Trim(), CacheDirectory = CacheDirectory.Text.Trim(), LogDirectory = LogDirectory.Text.Trim() };
    public async Task CheckAsync()
    {
        if (_operation is not null) return; using var operation = new CancellationTokenSource(); _operation = operation; CheckButton.IsEnabled = SaveButton.IsEnabled = false;
        try
        {
            var revision = _revision; var snapshot = Configuration; var model = ModelPath.Text.Trim();
            Notice.Label("DeployLocMessageChecking");
            var report = await SetupDiagnostics.CheckAsync(snapshot, model, operation.Token);
            if (revision != _revision) { Notice.Label("DeployLocMessageStale"); return; }
            Report = report; Results.ItemsSource = Report.Checks; ExportButton.IsEnabled = true;
            Notice.Label("DeployLocMessageChecked");
        }
        catch (OperationCanceledException) { Notice.Label("DeployLocMessageCancelled"); }
        catch (Exception ex) { Notice.Show(() => DeploymentText.Detail(ex.Message)); }
        finally { _operation = null; CheckButton.IsEnabled = SaveButton.IsEnabled = true; }
    }
    public async Task SaveConfigurationAsync()
    {
        var c = Configuration with { SetupCompleted = true }; await _store.SaveAsync(c); Saved?.Invoke(c); Notice.Label("DeployLocMessageSaved");
    }
    private async void Check_Click(object sender, RoutedEventArgs e) => await CheckAsync();
    private async void Save_Click(object sender, RoutedEventArgs e) { try { await SaveConfigurationAsync(); } catch (Exception ex) { Notice.Show(() => DeploymentText.Detail(ex.Message)); } }
    private async void Export_Click(object sender, RoutedEventArgs e)
    { if (Report is null) return; var d = new SaveFileDialog { Filter = UiText.Current["DeployLocFilterExport"], FileName = "VisionForge-diagnostics.json" }; if (d.ShowDialog(this) == true) try { await SetupDiagnostics.ExportRedactedAsync(d.FileName, Report); Notice.Label("DeployLocMessageExported"); } catch (Exception ex) { Notice.Show(() => DeploymentText.Detail(ex.Message)); } }
    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || LocalRights.IsChecked != true) return; using var operation = new CancellationTokenSource(); _operation = operation; InstallButton.IsEnabled = CheckButton.IsEnabled = SaveButton.IsEnabled = false;
        try { await DetectionComponentTool.RunAsync(DetectionPython.Text.Trim(), ["install", "--source", ComponentSource.Text.Trim(), "--destination", ComponentDestination.Text.Trim(), "--recipe", DetectionComponentTool.RecipePath, "--ack-local-use"], operation.Token); DetectionComponent.Text = Path.GetFullPath(ComponentDestination.Text.Trim()); Notice.Label("DeployLocMessageBuilt"); }
        catch (OperationCanceledException) { Notice.Label("DeployLocMessageBuildCancelled"); } catch (Exception ex) { Notice.Show(() => DeploymentText.Detail(ex.Message)); }
        finally { _operation = null; InstallButton.IsEnabled = LocalRights.IsChecked == true; CheckButton.IsEnabled = SaveButton.IsEnabled = true; }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void File(System.Windows.Controls.TextBox box, string filter) { var d = new OpenFileDialog { Filter = filter, CheckFileExists = true }; if (d.ShowDialog(this) == true) box.Text = Path.GetFullPath(d.FileName); }
    private void Folder(System.Windows.Controls.TextBox box) { var d = new OpenFolderDialog(); if (d.ShowDialog(this) == true) box.Text = Path.GetFullPath(d.FolderName); }
    private void ChooseDetectionPython_Click(object s, RoutedEventArgs e) => File(DetectionPython, UiText.Current["AiPythonPickerFilter"]);
    private void ChooseComponent_Click(object s, RoutedEventArgs e) => Folder(DetectionComponent);
    private void ChooseModel_Click(object s, RoutedEventArgs e) => File(ModelPath, "ONNX (*.onnx)|*.onnx");
    private void ChooseSource_Click(object s, RoutedEventArgs e) => Folder(ComponentSource);
    private void ChooseTrainingRoot_Click(object s, RoutedEventArgs e) => Folder(TrainingRoot);
    private void ChooseTrainingPython_Click(object s, RoutedEventArgs e) => File(TrainingPython, UiText.Current["AiPythonPickerFilter"]);
    private void ChooseSdk_Click(object s, RoutedEventArgs e) => File(BoqSdk, "SDK (*.dll)|*.dll");
    private void ChooseWorker_Click(object s, RoutedEventArgs e) => File(BoqWorker, UiText.Current["DeployLocFilterWorker"]);
    private void ChooseDriver_Click(object s, RoutedEventArgs e) => Folder(DriverDirectory);
}

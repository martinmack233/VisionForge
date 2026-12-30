using System.IO;
using System.Windows;
using System.Diagnostics;
using Microsoft.Win32;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Deployment;
public sealed class PackageResourceRow(PackageResource resource)
{
    public PackageResource Resource { get; } = resource;
    public string Id => Resource.Id;
    public string Kind => Resource.Kind;
    public string Name => Resource.Kind is "VirtualFolder" or "OcrLanguage"
        ? $"{Resource.Files.Count} · {Size(Resource.Files.Sum(f => f.Bytes))} · {Path.GetFileName(Resource.Files[0].Path)}" : Path.GetFileName(Resource.PortablePath);
    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024d:N1} KiB",
        < 1073741824 => $"{bytes / 1048576d:N1} MiB",
        _ => $"{bytes / 1073741824d:N2} GiB"
    };
    public string ModeKey => Resource.Included ? "PackageIncluded" : "PackageExternal";
    public string Mode => UiText.Current[ModeKey];
    public string RelocationPath { get; set; } = "";
}
public partial class ProjectPackageWindow : Window
{
    private readonly IEditorSession _session;
    private readonly Func<Task<bool>> _save;
    private readonly ProjectPackageStore _packages;
    private CancellationTokenSource? _operation;
    private string? _exportedPackage;
    public PackageInspection? Inspection { get; private set; }
    public IReadOnlyList<PackageResourceRow> ResourceRows { get; private set; } = [];
    public string? ImportedProject { get; private set; }
    public Func<string, Task>? OpenProject { get; set; }
    public Func<bool>? PrepareExport { get; init; }
    public ProjectPackageWindow(IEditorSession session, Func<Task<bool>> save)
    {
        _session = session; _save = save; _packages = new(session.Registry, new Dictionary<string, string> { ["cvinspect.pattern"] = "0.34.0+0eddfbaa" });
        InitializeComponent();
        ShowSource();
        Activated += (_, _) =>
        {
            DecisionSummary.Text = DeliveryGuide.Decision(session);
            var source = session.ProjectPath ?? UiText.Current["PackageNotSaved"];
            if (source == SourceProject.Text) return;
            ShowSource();
            ExportSummary.Text = "";
            IncludeModels.IsChecked = Rights.IsChecked = false;
        };
        Closed += (_, _) => _operation?.Cancel();
    }
    private void ShowSource()
    {
        DecisionSummary.Text = DeliveryGuide.Decision(_session);
        ExportActions.Visibility = Visibility.Collapsed;
        if (_session.ProjectPath is { } path) SourceProject.Text = path;
        else SourceProject.Label("PackageNotSaved");
    }
    internal Task PreflightAsync(string path)
    {
        PackageTabs.SelectedIndex = 1;
        PackagePath.Text = Path.GetFullPath(path);
        return Work(() => InspectPackageAsync(PackagePath.Text));
    }
    public async Task InspectPackageAsync(string path)
    {
        Inspection = await Task.Run(() => _packages.InspectAsync(path, _operation?.Token ?? default)); ResourceRows = Inspection.Manifest.Resources.Select(r => new PackageResourceRow(r)).ToArray(); ResourceGrid.ItemsSource = ResourceRows;
        ImportButton.IsEnabled = Inspection.CanImport; ImportName.Text = Inspection.Manifest.ProjectName;
        var inspection = Inspection;
        InspectionSummary.Show(() => DescribeInspection(inspection));
        Status.Text = "";
    }
    private static string DescribeInspection(PackageInspection inspection)
    {
        var summary = inspection.CanImport
            ? string.Format(UiText.Current["PackageChecked"], inspection.Manifest.Resources.Count, inspection.ExternalResources.Count)
            : UiText.Current["PackageRejected"] + "\n" + string.Join("\n", inspection.Problems.Select(DeploymentText.Detail));
        if (inspection.Manifest.AiProjectId is { } projectId)
            summary += "\n" + string.Format(UiText.Current["PackageAiLink"], projectId);
        if (inspection.ExternalResources.Any(r => r.Kind == "VirtualFolder"))
            summary += "\n" + UiText.Current["PackageExternalCamera"];
        return summary;
    }
    public async Task ImportPackageAsync(string package, string destination, string? name = null)
    {
        var relocations = ResourceRows.Where(r => !r.Resource.Included).ToDictionary(r => r.Id, r => r.RelocationPath.Trim());
        ImportedProject = null;
        OpenImportedButton.IsEnabled = false;
        ImportedProject = await Task.Run(() => _packages.ImportAsync(package, new(destination, name, relocations), _operation?.Token ?? default));
        OpenImportedButton.IsEnabled = true;
        Status.Show(() => string.Format(UiText.Current["PackageImported"], ImportedProject));
    }
    private async Task Work(Func<Task> action, bool trackExportSource = false)
    {
        if (_operation is not null) return; using var operation = new CancellationTokenSource(); _operation = operation;
        var sourceGeneration = _session.ProjectGeneration;
        var sourcePath = _session.ProjectPath;
        bool Replaced() => _session.ProjectGeneration != sourceGeneration || _session.ProjectPath != sourcePath;
        void WatchSource(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (Replaced()) operation.Cancel();
        }
        if (trackExportSource) _session.PropertyChanged += WatchSource;
        PackageTabs.IsEnabled = false;
        Status.Label("PackageWorking");
        try { await action(); }
        catch (OperationCanceledException) { Status.Label("PackageCancelled"); }
        catch (Exception ex) { Status.Show(() => DeploymentText.Detail(ex.Message)); }
        finally
        {
            if (trackExportSource)
            {
                _session.PropertyChanged -= WatchSource;
                if (Replaced())
                {
                    ShowSource();
                    IncludeModels.IsChecked = Rights.IsChecked = false;
                    ExportSummary.Text = "";
                    Status.Text = "";
                }
            }
            _operation = null; PackageTabs.IsEnabled = true; ImportButton.IsEnabled = Inspection?.CanImport == true;
        }
    }
    private async void SaveProject_Click(object sender, RoutedEventArgs e) { if (await _save()) ShowSource(); }
    private async void CheckDelivery_Click(object sender, RoutedEventArgs e)
    {
        if (_exportedPackage != null) await PreflightAsync(_exportedPackage);
    }
    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Path.GetDirectoryName(_exportedPackage) is { } folder && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            else Status.Label("DeliverFileChanged");
        }
        catch (Exception ex) { Status.Show(() => DeploymentText.Detail(ex.Message)); }
    }
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        ExportActions.Visibility = Visibility.Collapsed;
        ExportSummary.Text = "";
        if (_session.IsBusy || PrepareExport?.Invoke() == false || _session.HasChanges || _session.ProjectPath is null)
        {
            Status.Label("PackageSaveBeforeExport");
            return;
        }
        SourceProject.Text = _session.ProjectPath;
        var options = new PackageExportOptions(IncludeModels.IsChecked == true, Rights.IsChecked == true)
            { IncludeVirtualImages = IncludeVirtualImages.IsChecked == true };
        var source = SourceProject.Text;
        await Work(async () =>
        {
            var token = _operation!.Token;
            var plan = await Task.Run(() => _packages.PrepareExportAsync(source, options, token), token);
            token.ThrowIfCancellationRequested();
            if (_session.ProjectPath != source || _session.HasChanges || _session.IsBusy)
                throw new InvalidOperationException(UiText.Current["PackageSaveBeforeExport"]);
            var preview = DescribeExport(plan, options.IncludeVirtualImages);
            ExportSummary.Show(() => DescribeExport(plan, options.IncludeVirtualImages));
            string target;
            PackageManifest manifest;
            if (plan.PackageCount > 1)
            {
                if (MessageBox.Show(this, preview + "\n\n" + UiText.Current["PackageBatchConfirm"], Title,
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    throw new OperationCanceledException();
                var folder = new OpenFolderDialog { Title = UiText.Current["PackageBatchDestination"] };
                if (folder.ShowDialog(this) != true) throw new OperationCanceledException();
                target = Path.Combine(folder.FolderName, "Replay-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                manifest = await Task.Run(() => plan.WriteBatchesAsync(target, token), token);
            }
            else
            {
                var dialog = new SaveFileDialog { Title = preview.Replace('\n', ' '), Filter = UiText.Current["ProjectPackageVspkg"] + "|*.vspkg",
                    FileName = "Inspection.vspkg", OverwritePrompt = true };
                if (dialog.ShowDialog(this) != true) throw new OperationCanceledException();
                target = dialog.FileName;
                manifest = await Task.Run(() => plan.WriteAsync(target, token), token);
            }
            _exportedPackage = plan.PackageCount > 1
                ? Path.Combine(target, $"Replay-0001-of-{plan.PackageCount:D4}.vspkg") : target;
            CheckDelivery.SetBinding(ContentProperty, UiText.LabelBinding(plan.PackageCount > 1
                ? "DeliverCheckBatch" : "DeliverCheckPackage"));
            ExportActions.Visibility = Visibility.Visible;
            var external = manifest.Resources.Count(r => !r.Included);
            ExportSummary.Show(() => target + "\n" + DescribeExport(plan, options.IncludeVirtualImages) + "\n" + (plan.PackageCount > 1 ? UiText.Current["PackageBatchesReady"]
                : string.Format(UiText.Current["PackageFileCount"], manifest.Resources.Count - external, manifest.Files.Count))
                + "\n" + string.Join("\n", manifest.Resources.Where(r => plan.PackageCount == 1 || r.Kind != "VirtualFolder")
                    .OrderBy(r => r.Included).Select(r => new PackageResourceRow(r))
                    .Select(row => $"{row.Mode} · {DeploymentText.Resource(row.Kind)} · {row.Name}")));
            Status.Show(() => external > 0 ? string.Format(UiText.Current["PackageHasExternal"], external)
                : UiText.Current[plan.PackageCount > 1 ? "PackageBatchesReady" : "PackageReadyToMove"]);
        }, trackExportSource: true);
    }
    internal static string DescribeExport(PackageExportPlan plan, bool includeImages)
    {
        var photos = plan.ImageCount == 0 ? "" : string.Format(UiText.Current["PackagePhotoEstimate"], plan.ImageCount,
            PackageResourceRow.Size(plan.ImageBytes), UiText.Current[includeImages ? "PackageIncluded" : "PackageExternal"]) + "\n";
        return photos + string.Format(UiText.Current["PackagePlanSize"], plan.PackageCount, PackageResourceRow.Size(plan.UncompressedBytes));
    }
    private void ChoosePackage_Click(object sender, RoutedEventArgs e) { var d = new OpenFileDialog { Filter = UiText.Current["ProjectPackageVspkg"] + "|*.vspkg", InitialDirectory = Path.Combine(AppContext.BaseDirectory, "ProjectPackages") }; if (d.ShowDialog(this) == true) PackagePath.Text = Path.GetFullPath(d.FileName); }
    private void ChooseDestination_Click(object sender, RoutedEventArgs e) { var d = new OpenFolderDialog(); if (d.ShowDialog(this) == true) Destination.Text = Path.Combine(d.FolderName, "Imported-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")); }
    private void PackagePath_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (ImportButton is null) return;
        Inspection = null; ImportedProject = null;
        ImportButton.IsEnabled = OpenImportedButton.IsEnabled = false;
        ResourceRows = []; ResourceGrid.ItemsSource = null;
        InspectionSummary.Label("SelectAPackageAndRun");
        Status.Text = "";
    }
    private async void Inspect_Click(object sender, RoutedEventArgs e) => await Work(() => InspectPackageAsync(PackagePath.Text.Trim()));
    private async void Import_Click(object sender, RoutedEventArgs e) => await Work(() => ImportPackageAsync(PackagePath.Text.Trim(), Destination.Text.Trim(), ImportName.Text));
    private void Locate_Click(object sender, RoutedEventArgs e)
    {
        if (ResourceGrid.SelectedItem is not PackageResourceRow row || row.Resource.Included) { Status.Label("PackageChooseExternal"); return; }
        if (row.Kind is "VirtualFolder" or "OcrLanguage") { var d = new OpenFolderDialog(); if (d.ShowDialog(this) == true) row.RelocationPath = Path.GetFullPath(d.FolderName); }
        else { var d = new OpenFileDialog { Filter = row.Kind == "Model" ? "ONNX (*.onnx)|*.onnx" : UiText.Current["DeployLocFilterResource"] + "|*.*", CheckFileExists = true }; if (d.ShowDialog(this) == true) row.RelocationPath = Path.GetFullPath(d.FileName); }
        ResourceGrid.Items.Refresh();
    }
    private async void OpenImported_Click(object sender, RoutedEventArgs e) { if (ImportedProject is not null && OpenProject is not null) try { await OpenProject(ImportedProject); Close(); } catch (Exception ex) { Status.Show(() => DeploymentText.Detail(ex.Message)); } }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

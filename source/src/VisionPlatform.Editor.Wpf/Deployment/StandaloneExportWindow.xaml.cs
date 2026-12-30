using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal partial class StandaloneExportWindow : Window
{
    private readonly IEditorSession _session;
    private readonly long _generation;
    private readonly string _source;
    private readonly StandaloneExporter _exporter;
    private CancellationTokenSource? _operation;
    private bool _closeAfterCancellation;
    private StandaloneDelivery? _delivery;
    private string? _testFolder;

    internal StandaloneExportWindow(IEditorSession session, StandaloneRuntime? runtime = null)
    {
        _session = session;
        _generation = session.ProjectGeneration;
        _source = session.ProjectPath ?? throw new InvalidOperationException(UiText.Current["PackageSaveBeforeExport"]);
        _exporter = new(runtime ?? StandaloneRuntime.Current);
        InitializeComponent();
        SourceName.Text = session.ProjectName;
        SourceName.ToolTip = _source;
        DecisionSummary.Text = DeliveryGuide.Decision(session);
        if (StandaloneProject.NeedsAssetRights(session)) Rights.Visibility = Visibility.Visible;
    }

    private bool Changed => _session.ProjectGeneration != _generation || _session.ProjectPath != _source
        || _session.HasChanges || _session.IsBusy;

    private void ShowNotice(string message, string color)
    {
        Notice.Visibility = Visibility.Visible;
        Notice.SetResourceReference(ForegroundProperty, color);
        Notice.Text = message;
    }

    private bool Ready()
    {
        if (_operation is not null || CompletedPath.Text.Length != 0) return false;
        if (Changed) ShowNotice(UiText.Current["PackageSaveBeforeExport"], "StudioWarning");
        else if (Rights.Visibility == Visibility.Visible && Rights.IsChecked != true)
            ShowNotice(UiText.Current["StandaloneConfirmRights"], "StudioWarning");
        else return true;
        return false;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!Ready()) return;
        try
        {
            var name = StandaloneExporter.SuggestedName(_session.ProjectName);
            string destination;
            if (Zip.IsChecked == true)
            {
                var picker = new SaveFileDialog
                {
                    FileName = name + ".zip", DefaultExt = ".zip", Filter = UiText.Current["StandaloneZipFilter"],
                    OverwritePrompt = false, Title = UiText.Current["StandaloneZipTitle"]
                };
                if (picker.ShowDialog(this) != true) return;
                destination = picker.FileName;
            }
            else
            {
                var picker = new OpenFolderDialog { Title = UiText.Current["StandaloneFolderTitle"] };
                if (picker.ShowDialog(this) != true) return;
                destination = Path.Combine(picker.FolderName, name);
            }
            await ExportToAsync(destination);
        }
        catch (Exception ex) { ShowNotice(DeploymentText.Detail(ex.Message), "StudioFailure"); }
    }

    internal async Task ExportToAsync(string destination)
    {
        if (!Ready()) return;
        var zip = Zip.IsChecked == true;
        var authorized = Rights.IsChecked == true;
        using var operation = _operation = new CancellationTokenSource();
        void WatchProject(object? sender, PropertyChangedEventArgs e)
        {
            if (Changed) operation.Cancel();
        }
        _session.PropertyChanged += WatchProject;
        Working.Visibility = Visibility.Visible;
        Working.IsIndeterminate = true;
        Choices.IsEnabled = ExportButton.IsEnabled = false;
        Dismiss.SetBinding(ContentProperty, UiText.LabelBinding("CancelCurrentOperation"));
        var progress = new Progress<string>(text =>
        {
            if (_operation == operation && !operation.IsCancellationRequested) ShowNotice(text, "StudioMutedForeground");
        });
        try
        {
            var result = await Task.Run(() => _exporter.ExportAsync(_source, destination, zip, authorized, progress, operation.Token),
                operation.Token);
            if (Changed) { _closeAfterCancellation = true; return; }
            ShowNotice(string.Format(UiText.Current[zip ? "StandaloneZipReady" : "StandaloneFolderReady"],
                result.Resources, result.Launcher), "StudioSuccess");
            CompletedPath.Text = result.Destination;
            _delivery = result;
            if (zip) CheckDelivery.SetBinding(ContentProperty, UiText.LabelBinding("DeliverExtractStandalone"));
            CompletedPath.Visibility = Reveal.Visibility = Visibility.Visible;
            ExportButton.Visibility = Choices.Visibility = Visibility.Collapsed;
            if (result.Requirements.Count != 0)
            {
                Requirements.Visibility = Visibility.Visible;
                Requirements.Text = UiText.Current["StandaloneDependencies"] + "\n" + string.Join("\n", result.Requirements);
            }
        }
        catch (OperationCanceledException) { ShowNotice(UiText.Current["PackageCancelled"], "StudioMutedForeground"); }
        catch (Exception ex) { ShowNotice(DeploymentText.Detail(ex.Message), "StudioFailure"); }
        finally
        {
            _session.PropertyChanged -= WatchProject;
            _operation = null;
            Working.IsIndeterminate = false;
            Working.Visibility = Visibility.Collapsed;
            Choices.IsEnabled = ExportButton.IsEnabled = true;
            Dismiss.SetBinding(ContentProperty, UiText.LabelBinding("Close"));
            if (_closeAfterCancellation || Changed) Close();
        }
    }

    private async void CheckDelivery_Click(object sender, RoutedEventArgs e)
    {
        if (_delivery == null || _operation != null) return;
        using var operation = _operation = new CancellationTokenSource();
        CheckDelivery.IsEnabled = false;
        try
        {
            if (_testFolder == null && _delivery.ArchiveHash != null)
            {
                var picker = new OpenFolderDialog { Title = UiText.Current["DeliverTestFolder"] };
                if (picker.ShowDialog(this) != true) return;
                Working.Visibility = Visibility.Visible;
                Working.IsIndeterminate = true;
                var parent = picker.FolderName;
                _testFolder = await Task.Run(() => _delivery.ExtractForTestAsync(parent, operation.Token));
                CheckDelivery.SetBinding(ContentProperty, UiText.LabelBinding("DeliverCheckStandalone"));
                ShowNotice(string.Format(UiText.Current["DeliverTestReady"], _testFolder), "StudioSuccess");
            }
            operation.Token.ThrowIfCancellationRequested();
            DeliveryGuide.OpenTest(_testFolder ?? _delivery.Destination, _delivery.Launcher);
        }
        catch (OperationCanceledException) { ShowNotice(UiText.Current["PackageCancelled"], "StudioMutedForeground"); }
        catch (Exception ex) { ShowNotice(DeploymentText.Detail(ex.Message), "StudioFailure"); }
        finally
        {
            Working.IsIndeterminate = false;
            Working.Visibility = Visibility.Collapsed;
            CheckDelivery.IsEnabled = true;
            _operation = null;
            if (_closeAfterCancellation) Close();
        }
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = CompletedPath.Text;
            if (!Directory.Exists(path)) path = Path.GetDirectoryName(path)!;
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowNotice(DeploymentText.Detail(ex.Message), "StudioFailure"); }
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is null) Close();
        else _operation.Cancel();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_operation is not null)
        {
            _closeAfterCancellation = true;
            _operation.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }
}

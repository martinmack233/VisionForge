using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Plugins.Builtin;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal partial class StandaloneRunWindow : Window
{
    private enum Phase { Opening, Unavailable, Ready, Running, Cancelling, Cancelled, Failed, Complete, Closing }

    private readonly EditorSession _session = new();
    private readonly string _projectPath;
    private Phase _phase = Phase.Opening;
    private bool _started, _needsConfirmation, _closed;
    private EditorRunCompletion? _completion;
    private string? _error, _previewError;
    private static UiText Texts => UiText.Current;
    private static bool English => Texts.Language == "en-US";
    internal Task Operation { get; private set; } = Task.CompletedTask;

    public StandaloneRunWindow(string projectPath)
    {
        _projectPath = projectPath;
        InitializeComponent();
        _session.RunCompleted += (_, result) => _completion = result;
        Viewport.PreviewError += message =>
        {
            if (_phase == Phase.Closing) return;
            _previewError = message;
            RenderAlert();
        };
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_started || _phase == Phase.Closing) return;
        _started = true;
        Operation = OpenProjectAsync();
    }

    private async Task OpenProjectAsync()
    {
        Render();
        try
        {
            // Read only the packaged configuration. No input, device or output node is run on startup.
            await _session.OpenConfigurationAsync(_projectPath);
            if (_phase == Phase.Closing) return;
            var project = _session.SnapshotProject();
            var requirements = StandaloneProject.GetMachineRequirements(project);
            _needsConfirmation = requirements.Count > 0;
            SafetyPanel.Visibility = Visible(_needsConfirmation);
            SafetyNotice.ToolTip = string.Join(Environment.NewLine, requirements);
            OutputNotice.Visibility = Visible(project.Nodes.Any(n => n.IsEnabled && n.NodeTypeId is "SaveImage" or "GenerateExcel"));
            _phase = project.Nodes.Any(n => n.IsEnabled) ? Phase.Ready : Phase.Unavailable;
        }
        catch (Exception ex)
        {
            if (_phase == Phase.Closing) return;
            _phase = Phase.Unavailable;
            _error = ex.Message;
        }
        Render();
    }

    private bool CanRun => _phase is Phase.Ready or Phase.Complete or Phase.Failed or Phase.Cancelled
        && (!_needsConfirmation || SafetyCheck.IsChecked == true);

    private void Safety_Changed(object sender, RoutedEventArgs e) => RunButton.IsEnabled = CanRun;

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        if (CanRun) Operation = RunOnceAsync();
    }

    private async Task RunOnceAsync()
    {
        _completion = null;
        _previewError = _error = null;
        _phase = Phase.Running;
        Images.ItemsSource = null;
        ClearImage();
        Render();
        try
        {
            await _session.RunAsync(EditorRunMode.All);
            if (_phase == Phase.Closing) return;
            _phase = _completion?.Status switch
            {
                NodeExecutionStatus.Success => Phase.Complete,
                NodeExecutionStatus.Cancelled => Phase.Cancelled,
                _ => Phase.Failed
            };
            _error = _completion?.Error;
        }
        catch (Exception ex)
        {
            if (_phase == Phase.Closing) return;
            _phase = ex is OperationCanceledException ? Phase.Cancelled : Phase.Failed;
            if (_phase == Phase.Failed) _error = ex.Message;
        }
        Render();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_phase != Phase.Running) return;
        _phase = Phase.Cancelling;
        _session.Cancel();
        Render();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.F5 or Key.Escape) || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (e.Key == Key.F5) Run_Click(sender, e);
        else Cancel_Click(sender, e);
    }

    private void Language_Click(object sender, RoutedEventArgs e)
    {
        Texts.SetLanguage(English ? "zh-CN" : "en-US");
        if (_needsConfirmation)
            SafetyNotice.ToolTip = string.Join(Environment.NewLine, StandaloneProject.GetMachineRequirements(_session.SnapshotProject()));
        Render();
    }

    private void Render()
    {
        var running = _phase is Phase.Running or Phase.Cancelling;
        var hasResults = _phase is Phase.Complete or Phase.Failed;
        var status = Texts["RunWindow" + _phase];
        ProjectTitle.Text = _phase is Phase.Opening or Phase.Unavailable ? status : _session.ProjectName;
        LanguageButton.Content = English ? "中文" : "EN";
        SafetyCheck.IsEnabled = !running;
        RunButton.Visibility = Visible(!running);
        RunButton.IsEnabled = CanRun;
        CancelButton.Visibility = Visible(running);
        CancelButton.IsEnabled = _phase == Phase.Running;
        Progress.Visibility = Visible(running || _phase is Phase.Opening or Phase.Closing);
        Status.Text = status;
        Status.Foreground = Ink(_phase is Phase.Unavailable or Phase.Failed ? "StudioFailure" : "StudioForeground");
        Elapsed.Text = _completion is null ? "" : $"{_completion.Elapsed.TotalMilliseconds:F1} ms";
        var outputs = hasResults ? _session.CurrentOutputs : null;
        var verdict = _phase == Phase.Complete && !_session.InvalidStationSettings
            ? StationValues.Resolve(_session.SnapshotProject(), outputs!, _session.StationSettings?.Options) : null;
        Verdict.ToolTip = _session.InvalidStationSettings ? Texts["StationInvalidSettings"]
            : verdict?.NotExecuted == true ? Texts["StationSkippedDecision"]
            : verdict?.HasDecision == true ? string.Join(", ", verdict.Sources.Keys) : null;
        Verdict.Text = verdict?.IsOk switch
        {
            true => "OK",
            false => "NG",
            _ when verdict?.Conflict == true => Texts["RunWindowConflict"],
            _ => _phase == Phase.Complete ? Texts["RunWindowUnknown"] : "—"
        };
        Verdict.Foreground = Ink(verdict?.IsOk == true ? "StudioSuccess"
            : verdict?.IsOk == false || verdict?.Conflict == true ? "StudioFailure" : "StudioMutedForeground");
        ImageHint.Text = _phase switch
        {
            Phase.Ready => Texts["RunWindowHint"],
            Phase.Complete => Texts["RunWindowNoImage"],
            _ => status
        };

        var nodes = _session.Nodes;
        Count.Text = nodes.Count.ToString();
        Operators.ItemsSource = nodes.Select(node => Describe(node, hasResults, outputs?.GetValueOrDefault(node.NodeId),
            verdict?.Sources.GetValueOrDefault(node.NodeId))).ToArray();
        if (_phase == Phase.Complete) PopulateImages(outputs!);
        RenderAlert();
    }

    private void RenderAlert()
    {
        var message = _phase switch
        {
            Phase.Unavailable => Texts[_error is null ? "RunWindowEmpty" : "RunWindowOpenError"],
            Phase.Failed => Texts["RunWindowRunError"],
            _ => ""
        };
        if (!string.IsNullOrWhiteSpace(_error)) message += " " + UiText.Message(_error);
        if (!string.IsNullOrWhiteSpace(_previewError)) message += " " + Texts["RunWindowPreviewError"] + " " + UiText.Message(_previewError);
        ErrorText.Text = message.Trim();
        Alert.Visibility = Visible(ErrorText.Text.Length != 0);
    }

    private sealed record OperatorRow(string Name, string State, Brush Ink, string Detail, string Duration)
    {
        public Visibility DetailVisibility => Visible(Detail.Length != 0 || Duration.Length != 0);
    }

    private OperatorRow Describe(EditorNode node, bool hasResults, IReadOnlyDictionary<string, object>? output, bool? final)
    {
        var state = !node.IsEnabled ? Texts["RunWindowDisabled"]
            : !hasResults || node.Status == "未运行" ? Texts["RunWindowIdle"] : UiText.Term(node.Status);
        var ran = hasResults && node.IsEnabled && node.Status is "Success" or "Failed";
        var detail = !ran ? "" : node.ErrorMessage.Length != 0 ? UiText.Message(node.ErrorMessage)
            : English ? node.EnglishSummary : node.Summary;
        if (ran && detail.Length == 0 && output is not null)
        {
            if (final.HasValue)
                detail = final.Value ? "OK" : "NG";
            else if (output.GetValueOrDefault("BlobCount") is int count)
                detail = $"{UiText.Term("BlobCount")}  {count}";
            else if (output.GetValueOrDefault("Decision") is InspectionDecision decision)
                detail = decision.IsIndeterminate ? Texts["RunWindowUnknown"] : decision.Verdict;
            else if (output.Values.OfType<ImageFrame>().FirstOrDefault() is { } image)
                detail = $"{image.Width} × {image.Height} px";
            else if (output.Values.OfType<YoloInferenceResult>().FirstOrDefault() is { } inference)
                detail = $"{UiText.Term("Count")}  {inference.Detections.Count}";
            else if (output.FirstOrDefault(pair => pair.Value is int or double or float) is { Key: not null } number)
                detail = $"{UiText.Term(number.Key)}  {number.Value:G5}";
        }
        var color = !ran ? "StudioMutedForeground" : node.Status == "Failed" ? "StudioFailure" : "StudioSuccess";
        return new(Label(node), state, Ink(color), detail, ran ? $"{node.ExecutionMilliseconds:F1} ms" : "");
    }

    private string Label(EditorNode node)
    {
        var standard = NodeLabels.DefaultName(_session.Catalog, node.TypeId);
        return English ? NodeLabels.English(node.Name, node.TypeId, standard) : NodeLabels.Chinese(node.Name, node.TypeId, standard);
    }

    private sealed record ImageChoice(EditorNode Node, string? Port, string Name, int Priority);

    private void PopulateImages(IReadOnlyDictionary<string, IReadOnlyDictionary<string, object>> outputs)
    {
        var previous = Images.SelectedItem as ImageChoice;
        var choices = new List<ImageChoice>();
        foreach (var node in _session.Nodes)
        {
            if (node.Status != "Success" || !outputs.TryGetValue(node.NodeId, out var values)) continue;
            if (node.TypeId == "ImageDisplay")
            {
                if (values.ContainsKey("Image")) choices.Add(new(node, null, Label(node), 3));
                continue;
            }
            // A filter can emit both its binary mask and geometry. Show the overlay on its source first.
            foreach (var (port, value) in values)
            {
                var priority = value switch
                {
                    YoloInferenceResult { Success: true } or OcrResult { Success: true } or CodeReadResult { Success: true }
                        or MeasurementResult { Valid: true } or BlobResults or TemplateMatchResult { Success: true }
                        or RotatedRectRoi => 2,
                    ImageFrame => 1,
                    _ => 0
                };
                if (priority > 0) choices.Add(new(node, port, $"{Label(node)} · {UiText.Term(port)}", priority));
            }
        }
        Images.ItemsSource = choices;
        Images.Visibility = Visible(choices.Count > 0);
        var preferred = choices.FirstOrDefault(c => c.Node == previous?.Node && c.Port == previous?.Port);
        if (preferred is not null) Images.SelectedItem = preferred;
        else
        {
            foreach (var choice in choices.AsEnumerable().Reverse().OrderByDescending(c => c.Priority))
            {
                Images.SelectedItem = choice;
                if (Viewport.SourceImage is not null) break;
            }
        }
    }

    private void Images_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_phase != Phase.Complete || Images.SelectedItem is not ImageChoice choice) return;
        _previewError = null;
        try
        {
            // Explicit displays own their overlay inputs. For all other operators let the session
            // find the matching upstream frame and coordinate space for this particular result.
            var display = choice.Node.TypeId == "ImageDisplay";
            if (display) _session.SelectedNode = choice.Node;
            else _session.BrowseResult(choice.Node, choice.Port);
            Viewport.Overlays = _session.Overlays;
            Viewport.MeasurementOverlays = display ? [] : _session.MeasurementOverlays;
            Viewport.RecognitionOverlays = _session.RecognitionOverlays;
            Viewport.SourceImage = _session.DisplayImage;
            Viewport.Visibility = Visible(Viewport.SourceImage is not null);
            Placeholder.Visibility = Visible(Viewport.SourceImage is null);
        }
        catch (Exception ex)
        {
            ClearImage();
            _previewError = ex.Message;
        }
        RenderAlert();
    }

    private void ClearImage()
    {
        Viewport.SourceImage = null;
        Viewport.Visibility = Images.Visibility = Visibility.Collapsed;
        Placeholder.Visibility = Visibility.Visible;
    }

    private Brush Ink(string key) => TryFindResource(key) as Brush ?? SystemColors.ControlTextBrush;
    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closed || e.Cancel) return;
        e.Cancel = true;
        if (_phase == Phase.Closing) return;
        _phase = Phase.Closing;
        IsEnabled = false;
        Status.Text = Texts["RunWindowClosing"];
        _session.Cancel();
        // Allow WPF to finish processing Closing before the final Close, even for an idle window.
        await Dispatcher.Yield();
        try
        {
            await Operation;
            Viewport.Dispose();
            await Viewport.DrainAsync();
            await _session.CloseAsync();
        }
        catch (Exception ex) { Trace.TraceWarning(ex.Message); }
        finally
        {
            try { _session.Dispose(); }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
            _closed = true;
            Close();
        }
    }
}

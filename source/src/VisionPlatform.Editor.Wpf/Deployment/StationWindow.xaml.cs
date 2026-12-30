using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VisionForge.SDK;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal partial class StationWindow : Window
{
    internal sealed record Choice(string? Id, string Label);
    private sealed record Timing(string Node, string Duration);
    private sealed record TrialReport(string Project, DateTimeOffset Date, StationOptions Settings,
        int Width, int Height, WarmUpReport WarmUp, InspectionResult? Trial, BenchmarkReport? Benchmark, string? TestImage);

    private readonly IEditorSession _session;
    private readonly long _generation;
    private readonly string _projectPath;
    private readonly string _console;
    private readonly StandaloneRuntime _runtime;
    private readonly ProjectDocument _graph;
    private CancellationTokenSource? _work;
    private TrialReport? _report;
    private bool _closePending;
    private string? _samplePath;
    private string? _exported;
    private string? _previewRelease;
    private sealed record PreviewWorker(StationClient Client, string Fingerprint, StationOptions Settings, WarmUpReport WarmUp);
    private PreviewWorker? _previewWorker;
    private Task _workerClosing = Task.CompletedTask;
    internal long PreviewLoads { get; private set; }

    private static string T(string suffix, params object[] values)
        => string.Format(UiText.Current["Station" + suffix], values);
    private bool Changed => _session.ProjectGeneration != _generation || _session.ProjectPath != _projectPath
        || _session.IsBusy || _session.HasChanges;
    private static string? Id(ComboBox box) => (box.SelectedItem as Choice)?.Id;
    private static Choice Option(NodeSpecification n) => new(n.NodeId, $"{n.Name}  ·  {n.NodeId}");

    internal StationWindow(IEditorSession session, string? console = null, string? initialNode = null,
        string? initialPort = null, StandaloneRuntime? runtime = null)
    {
        _session = session;
        _runtime = runtime ?? StandaloneRuntime.Current;
        _generation = session.ProjectGeneration;
        _projectPath = session.ProjectPath ?? throw new InvalidOperationException(UiText.Current["PackageSaveBeforeExport"]);
        _console = console ?? Path.Combine(AppContext.BaseDirectory, "VisionPlatform.Console.exe");
        _graph = session.SnapshotProject();
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            if (WindowState == WindowState.Normal && IsVisible && area.Contains(new Point(Left, Top)) &&
                Top + ActualHeight > area.Bottom)
                Top = Math.Max(area.Top, area.Bottom - ActualHeight);
        };
        ProjectTitle.Text = _graph.ProjectName;
        ProjectTitle.ToolTip = _projectPath;
        if (StandaloneProject.NeedsAssetRights(session)) Rights.Visibility = Visibility.Visible;

        var incoming = _graph.Connections.Select(c => c.TargetNodeId).ToHashSet();
        var inputs = _graph.Nodes.Where(n => n is { IsEnabled: true, NodeTypeId: "ImageInput" } &&
            !incoming.Contains(n.NodeId)).OrderByDescending(n => n.NodeId == "input").Select(Option).ToList();
        Input.ItemsSource = inputs;
        InputLabel.Visibility = Input.Visibility = inputs.Count == 1 ? Visibility.Collapsed : Visibility.Visible;
        Input.SelectionChanged += (_, _) => SelectInput();
        if (inputs.Count > 0) Input.SelectedIndex = 0;
        else
        {
            Trial.IsEnabled = TryOther.IsEnabled = MeasureButton.IsEnabled = ExportButton.IsEnabled = false;
            AddOutput.IsEnabled = false;
            Tell(T("NeedInput"), "StudioWarning");
        }
        if (inputs.Count > 0) LoadOutputs(initialNode, initialPort);
        if (Decision.SelectedIndex < 0 && inputs.Count > 0 && _settingsBytes == null)
            Tell(T("PickDecision"), "StudioWarning");
        Input.SelectionChanged += (_, _) => { RefreshExpected(); SettingsChanged(); };
        RefreshExpected();
        Decision.SelectionChanged += (_, _) => { RefreshExpected(); SettingsChanged(); };
        Expected.SelectionChanged += (_, _) => ResetReport();
        Overlay.SelectionChanged += (_, _) => SettingsChanged();
        GuardFrames.Checked += (_, _) => SettingsChanged();
        GuardFrames.Unchecked += (_, _) => SettingsChanged();
        foreach (var field in new[] { WarmCount, Target, Deadline })
            field.TextChanged += (_, _) => SettingsChanged();
        TestCount.TextChanged += (_, _) => ResetReport();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.S && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
            {
                if (_work == null && _dirty) SaveBindings_Click(this, e);
                e.Handled = true;
                return;
            }
            if (e.Key != System.Windows.Input.Key.Escape) return;
            if (_work != null) _work.Cancel();
            else Close();
            e.Handled = true;
        };
    }

    private void SelectInput()
    {
        if (Id(Input) is not { } id)
        {
            SourcesPanel.Visibility = InputLabel.Visibility = Input.Visibility = Visibility.Visible;
            _ports = [];
            OutputNode.ItemsSource = null;
            AddOutput.IsEnabled = false;
            foreach (var row in _fields) LabelSource(row);
            SetSample(null);
            return;
        }
        var source = _graph.Nodes.Single(n => n.NodeId == id);
        var active = _graph.Nodes.Where(n => n.IsEnabled).ToDictionary(n => n.NodeId);
        var reachable = StationPolicy.Reachable(_graph,id);
        RefreshPorts(id);
        var children = active.Values.Where(n => reachable.Contains(n.NodeId)).ToList();
        var decisions = StationPolicy.DecisionNodes(_graph, id)
            .OrderByDescending(n => n.NodeTypeId == "ResultDisplay").ThenByDescending(n => n.NodeId == "decision")
            .Select(Option).ToList();
        decisions.Add(new(null, T("NoDecision")));
        Decision.ItemsSource = decisions;
        // A decision forwarded to a single display has one unambiguous endpoint.
        var forwarded = _graph.Connections.Where(c => c.TargetPort == "Decision" &&
            decisions.Any(d => d.Id == c.TargetNodeId)).Select(c => c.SourceNodeId).ToHashSet();
        var terminals = decisions.Where(d => d.Id != null && !forwarded.Contains(d.Id)).ToArray();
        Decision.SelectedIndex = terminals.Length switch
        {
            0 => decisions.Count == 1 ? 0 : -1,
            1 => decisions.IndexOf(terminals[0]),
            _ => -1
        };
        DecisionLabel.Visibility = Decision.Visibility = decisions.Count == 1 ? Visibility.Collapsed : Visibility.Visible;
        var overlays = children.Where(n => n.NodeTypeId == "CollectionDisplay")
            .OrderByDescending(n => n.NodeId == "badView").ThenByDescending(n => n.NodeId == "view")
            .Select(Option).ToList();
        overlays.Add(new(null, T("NoGraphics")));
        Overlay.ItemsSource = overlays;
        Overlay.SelectedIndex = 0;
        OverlayLabel.Visibility = Overlay.Visibility = overlays.Count == 1 ? Visibility.Collapsed : Visibility.Visible;

        SourcesPanel.Visibility = Input.Visibility == Visibility.Visible || Decision.Visibility == Visibility.Visible ||
            Overlay.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        var file = source.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)?.Path;
        SetSample(string.IsNullOrWhiteSpace(file) ? null : ProjectStore.ResolveResourcePath(_session.ResourceRoot, file));
    }

    private void RefreshExpected()
    {
        var hasDecision = Id(Decision) != null;
        Expected.ItemsSource = hasDecision ? new[] { "OK", "NG" } : new[] { T("DataOnly") };
        Expected.SelectedIndex = 0;
        Expected.IsEnabled = hasDecision;
        var format = InputParameters()?.PixelFormat;
        FormatHint.Text = T("FormatHint", format?.ToString() ?? T("RawInput"));
    }

    private ImageInputParameters? InputParameters() =>
        _graph.Nodes.FirstOrDefault(n => n.NodeId == Id(Input))?.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options);

    private void ResetReport()
    {
        _report = null;
        _previewRelease = null;
        ShowPreview(null);
        Results.Visibility = Reveal.Visibility = Visibility.Collapsed;
        StateLabel.Text = T("Idle");
        if (Id(Input) == null) return;
        if (Decision.SelectedIndex < 0)
            Tell(T("PickDecision"), "StudioWarning");
        else if (Overlay.SelectedIndex < 0)
            Tell(T("ChooseAgain"), "StudioWarning");
        else Tell(_samplePath is null ? T("PickHint") : T("SampleHint"));
    }

    internal void SetSample(string? path)
    {
        InvalidatePreviewWorker();
        _samplePath = path;
        Sample.Text = path is null ? T("SampleEmpty") : Path.GetFileName(path);
        Sample.ToolTip = path ?? T("SampleHelp");
        ResetReport();
    }

    private void InvalidatePreviewWorker()
    {
        ReadyHint.Visibility = Visibility.Collapsed;
        Trial.SetBinding(ContentProperty, UiText.LabelBinding("StationTrial"));
        if (_previewWorker == null) return;
        var client = _previewWorker.Client;
        _previewWorker = null;
        _workerClosing = client.DisposeAsync().AsTask();
    }

    private static string Fingerprint(string project, string standard, CancellationToken ct)
    {
        // Check actual content even when an image is replaced under the same name.
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        foreach (var file in new[] { project, standard })
        {
            using var stream = File.OpenRead(file);
            hash.AppendData(BitConverter.GetBytes(stream.Length));
            int length;
            while ((length = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, length);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = T("Browse"), Filter = T("ImageFilter"), CheckFileExists = true };
        if (picker.ShowDialog(this) == true) SetSample(picker.FileName);
    }

    internal StationOptions ReadOptions()
    {
        if (Id(Input) is not { } input) throw new InvalidDataException(T("NeedInput"));
        if (Decision.SelectedIndex < 0) throw new InvalidDataException(T("PickDecision"));
        if (Overlay.SelectedIndex < 0) throw new InvalidDataException(T("ChooseAgain"));
        if (!int.TryParse(WarmCount.Text, out var warm) || warm is < 3 or > 20 ||
            !int.TryParse(Deadline.Text, out var timeout) || timeout is < 100 or > 600000)
            throw new InvalidDataException(T("InvalidLimits"));
        double? target = null;
        if (!string.IsNullOrWhiteSpace(Target.Text))
        {
            if ((!double.TryParse(Target.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var ms) &&
                 !double.TryParse(Target.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out ms)) ||
                !double.IsFinite(ms) || ms <= 0) throw new InvalidDataException(T("InvalidTarget"));
            target = ms;
        }
        var options = new StationOptions
        {
            Outputs = ReadFields(),
            InputId = input, DecisionId = Id(Decision), OverlayId = Id(Overlay), IncludeGraphics = Id(Overlay) != null,
            WarmUpCount = warm, TimeoutMs = timeout, TargetMs = target,
            GuardFrames = GuardFrames.IsChecked == true,
            SegmentInspection = SegmentMap.Applies(_projectPath, _graph.Nodes.Where(n => n.IsEnabled).Select(n => n.NodeId))
        };
        StationProtocol.Validate(options);
        StationPolicy.Validate(_graph, input, options.DecisionId, options.OverlayId);
        if (options.Outputs != null)
            StationPorts.Validate(_graph, _session.Registry, input, options.Outputs.Select(o => (o.NodeId,o.Port,o.Type,o.Unit)));
        return options;
    }

    internal static CameraFrame ReadFrame(string path, CancellationToken ct, ImageInputParameters? input = null)
    {
        // Only raw Bayer needs an explicit interpretation at decode. Let the actual
        // worker convert ordinary camera bytes so tests exercise the production path.
        var raw = input?.PixelFormat is VisionPlatform.Contracts.Images.PixelFormat.BayerRG8
            or VisionPlatform.Contracts.Images.PixelFormat.BayerGB8 ? input.PixelFormat : null;
        using var image = ImageFile.LoadBounded(path, raw, input?.MaximumPixels ?? ImageFile.DefaultMaximumPixels, ct);
        using var lease = image.Lease();
        var format = Enum.Parse<FrameFormat>(image.PixelFormat.ToString());
        var size = StationProtocol.FrameBytes(image.Width, image.Height, image.Stride, format);
        var bytes = new byte[size];
        for (int y = 0; y < image.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            lease.GetRowSpan(y).CopyTo(bytes.AsSpan(y * image.Stride, image.Stride));
        }
        return new(bytes, image.Width, image.Height, image.Stride, format);
    }

    private async void Trial_Click(object sender, RoutedEventArgs e) => await TestAsync(false);
    private async void Measure_Click(object sender, RoutedEventArgs e) => await TestAsync(true);

    private async void TryOther_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = T("TryOther"), Filter = T("ImageFilter"), CheckFileExists = true };
        if (picker.ShowDialog(this) == true) await TestAsync(false, picker.FileName);
    }

    internal Task TestAsync(bool benchmark, string? testPath = null) => RunAsync(async ct =>
    {
        ResetReport();
        var options = ReadOptions();
        if (options.Outputs != null)
            options = options with { ReleaseId = _previewWorker?.Settings.ReleaseId ?? Guid.NewGuid().ToString("N") };
        var count = 1;
        if (benchmark && (!int.TryParse(TestCount.Text, out count) || count is < 1 or > 10000))
            throw new InvalidDataException(T("InvalidCount"));
        if (_samplePath is not { } path) throw new InvalidDataException(T("PickHint"));
        if (!File.Exists(_console)) throw new FileNotFoundException(T("NeedRuntime"));
        void ProgressMessage(string label, int done, int total)
        {
            Working.IsIndeterminate = false;
            Working.Maximum = total; Working.Value = done;
            Tell(T("Progress", label, done, total));
        }
        var warm = ProgressFor<int>(ct, done =>
        {
            if (done <= options.WarmUpCount) ProgressMessage(T("Warming"), done, options.WarmUpCount);
            else ProgressMessage(T("Stabilizing"), done - options.WarmUpCount, 3);
        });
        var measured = ProgressFor<int>(ct, done => ProgressMessage(T("Testing"), done, count));
        var stage = ProgressFor<string>(ct, key =>
        {
            Working.IsIndeterminate = true;
            StateLabel.Text = T(key);
            Tell(T(key));
        });
        StateLabel.Text = T("Loading"); Tell(T("Reading"));
        await _workerClosing;
        var fingerprint = await Task.Run(() => Fingerprint(_projectPath, path, ct), ct);
        if (_previewWorker is { } previous && (previous.Fingerprint != fingerprint ||
            previous.Client.State != StationState.Ready ||
            (previous.Settings with { Outputs = null }) != (options with { Outputs = null }) ||
            !(previous.Settings.Outputs ?? []).SequenceEqual(options.Outputs ?? [])))
        {
            InvalidatePreviewWorker();
            await _workerClosing;
            if (options.Outputs != null) options = options with { ReleaseId = Guid.NewGuid().ToString("N") };
        }
        var worker = _previewWorker;
        var input = InputParameters();
        CameraFrame? standard = null;
        if (worker == null)
        {
            var client = new StationClient();
            try
            {
                standard = await Task.Run(() => ReadFrame(path, ct, input), ct);
                client.WarmUpProgress += warm.Report;
                stage.Report("Loading");
                await client.LoadProjectAsync(_console, _projectPath, options, ct);
                stage.Report("Warming");
                var warmup = await client.WarmUpAsync(standard, ct);
                ct.ThrowIfCancellationRequested();
                worker = _previewWorker = new PreviewWorker(client, fingerprint, options, warmup);
                PreviewLoads++;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
            finally { client.WarmUpProgress -= warm.Report; }
        }
        ReadyHint.Visibility = Visibility.Visible;
        Trial.SetBinding(ContentProperty, UiText.LabelBinding("StationRepeat"));
        stage.Report("Testing");
        var frame = testPath == null && standard != null ? standard :
            await Task.Run(() => ReadFrame(testPath ?? path, ct, input), ct);
        FormatHint.Text = T("FormatPair", frame.Format, input?.PixelFormat?.ToString() ?? frame.Format.ToString());
        InspectionResult? trial = null;
        BenchmarkReport? results = null;
        if (benchmark) results = await worker.Client.BenchmarkAsync(frame, count, measured, ct);
        else trial = await worker.Client.TestAsync(1, frame, ct);
        var data = new TrialReport(_graph.ProjectName, DateTimeOffset.Now, options, frame.Width, frame.Height,
            worker.WarmUp, trial, results, Path.GetFileName(testPath));
        ct.ThrowIfCancellationRequested();
        if (Changed) return;
        _report = data;
        _previewRelease = data.Settings.ReleaseId;
        ShowResults(data);
    });

    private void ShowResults(TrialReport data)
    {
        ShowPreview(data.Trial);
        Metrics.Visibility = data.Benchmark is null ? Visibility.Collapsed : Visibility.Visible;
        var lines = new List<string>
        {
            T("RunInfo", data.Width, data.Height, data.WarmUp.TimesMs.Length, data.WarmUp.TimesMs[0])
        };
        if (data.TestImage != null) lines.Add(T("TestFrame", data.TestImage));
        if (data.Benchmark is { } r)
        {
            Average.Text = $"{r.AverageMs:F2} ms";
            P95.Text = $"{r.P95Ms:F2} ms";
            P99.Text = $"{r.P99Ms:F2} ms";
            lines.Add(T("ResultsTime", r.Count, r.FirstMs, r.MinMs, r.MaxMs));
            lines.Add(T("Breakdown", r.AverageTransferMs, r.AverageEngineMs, r.AverageOtherMs));
            lines.Add(T("Peak", r.PeakMemoryBytes / 1048576d));
            if (r.TargetMs != null) lines.Add(T("Over", r.TargetMs, r.OverTarget));
            ShowTimes(r.NodeAverageMs);
            Tell(T("BenchDone"), r.OverTarget > 0 ? "StudioWarning" : "StudioSuccess");
        }
        else if (data.Trial is { } item)
        {
            var verdict = !item.Success ? T("Failed") : item.IsOk switch { true => "OK", false => "NG", null => T("NoDecision") };
            if (item.Success && item.IsOk == null && item.Outputs != null && data.Settings.DecisionId == null)
                verdict = T("RunOnly");
            else if (item.Success && item.IsOk == null && !string.IsNullOrWhiteSpace(item.Reason))
                verdict = UiText.Term("UNKNOWN");
            lines.Add(T("TrialTime", verdict, item.TotalMs, item.EngineMs));
            if (item.Success && item.IsOk == null && !string.IsNullOrWhiteSpace(item.Reason) &&
                item.Outputs?.Any(f => !f.Value.Valid && item.Reason == $"{f.Key}: {f.Value.Reason}") != true)
                lines.Add(EditorResultText.Reason(item.Reason));
            if (item.DefectCount is int defects)
                lines.Add(T(data.Settings.SegmentInspection ? "AlarmSegments" : "Defects", defects));
            if (item.GraphicsTruncated) lines.Add(T("Limited"));
            ShowTimes(item.NodeMs);
            if (item.Success && data.TestImage == null && data.Settings.DecisionId != null &&
                item.IsOk != (Expected.SelectedIndex == 0))
                Tell(T("ExpectationFailed", Expected.Text, item.Status), "StudioWarning");
            else
                Tell(item.Success ? T("TrialDone") : FailureText(item.Error ?? T("Failed")),
                    !item.Success ? "StudioFailure" : item.IsOk == true ? "StudioSuccess" : item.IsOk == null && item.Reason == null ? "StudioMutedForeground" : "StudioWarning");
        }
        StateLabel.Text = T(data.Trial?.Success == false ? "Failed" : "Complete");
        Summary.Text = string.Join(Environment.NewLine, lines);
        Results.Visibility = Visibility.Visible;
        Body.UpdateLayout();
        Body.ScrollToEnd();
    }

    private void ShowTimes(Dictionary<string, double> times)
    {
        var names = _graph.Nodes.ToDictionary(n => n.NodeId, n => n.Name);
        Times.ItemsSource = times.OrderByDescending(pair => pair.Value)
            .Select(pair => new Timing(names.GetValueOrDefault(pair.Key, pair.Key), $"{pair.Value:F2} ms")).ToArray();
        Details.IsExpanded = false;
        Details.Visibility = times.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Report_Click(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { FileName = $"VF-{DateTime.Now:yyyyMMdd-HHmmss}.json", Filter = "JSON|*.json",
            DefaultExt = ".json", Title = T("Report"), OverwritePrompt = false };
        if (picker.ShowDialog(this) == true) await SaveReportAsync(picker.FileName);
    }

    internal Task SaveReportAsync(string path) => RunAsync(async ct =>
    {
        var report = _report ?? throw new InvalidOperationException(T("NoReport"));
        await Task.Run(async () =>
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions(StationProtocol.Json) { WriteIndented = true });
            ct.ThrowIfCancellationRequested();
            var staging = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".vf-report-{Guid.NewGuid():N}.tmp");
            var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            try
            {
                await using (stream) await stream.WriteAsync(json, ct);
                ct.ThrowIfCancellationRequested();
                File.Move(staging, path);
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }, ct);
        StateLabel.Text = T("Complete");
        Tell(T("Saved", path), "StudioSuccess");
    });

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = T("ExportFolder") };
        if (picker.ShowDialog(this) != true) return;
        var name = StandaloneExporter.SuggestedName(_graph.ProjectName);
        var suffix = UiText.Current["StandaloneSuffix"];
        var first = Path.Combine(picker.FolderName, name[..^suffix.Length] + "SDK");
        var target = first;
        for (int number = 2; Path.Exists(target); number++) target = first + "-" + number;
        await ExportToAsync(target);
    }

    internal Task ExportToAsync(string destination) => RunAsync(async ct =>
    {
        var options = ReadOptions();
        var confirm = Rights.IsChecked == true;
        if (Rights.Visibility == Visibility.Visible && !confirm) throw new InvalidOperationException(UiText.Current["StandaloneConfirmRights"]);
        StateLabel.Text = T("Exporting");
        var progress = ProgressFor<string>(ct, text => Tell(DeploymentText.Detail(text)));
        if (_published != null)
        {
            var changes = string.Join(", ", ChangedFields(_published,options));
            if (changes.Length != 0 && MessageBox.Show(this,T("FieldsChanged","\n\n" + changes + "\n\n"),
                Title,MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                StateLabel.Text = T("Cancelled");
                return;
            }
        }
        if (_samplePath == null) throw new InvalidDataException(T("PickHint"));
        if (options.Outputs != null)
            options = options with { ReleaseId = _previewRelease ?? Guid.NewGuid().ToString("N") };
        bool? expectedOk = options.DecisionId == null ? null : Expected.SelectedIndex switch
        {
            0 => true, 1 => false, _ => throw new InvalidDataException(T("ChooseExpected"))
        };
        var result = await Task.Run(() => StationExporter.PublishAsync(_runtime,_projectPath,destination,options,
            confirm,progress,ct,_samplePath,_graph.ProjectId,expectedOk),ct);
        if (Changed) return;
        _previewRelease = null;
        InvalidatePreviewWorker();
        _exported = destination;
        StateLabel.Text = T("Complete");
        Tell(T("VerifiedSave", options.DecisionId ?? T("DataOnly"),
            expectedOk == null ? T("DataOnly") : result.Status, destination), "StudioSuccess");
        Reveal.Visibility = Visibility.Visible;
        if (_dirty || options.Outputs != null || _settingsBytes != null)
        {
            try { SaveBindings(options,true); }
            catch (Exception ex) { Tell(T("SavedOnlyPackage", destination, ex.Message),"StudioWarning"); }
        }
    });

    private void CheckDelivery_Click(object sender, RoutedEventArgs e)
    {
        if (_work != null || _exported == null) return;
        try { DeliveryGuide.OpenTest(_exported, "StationTest.exe"); }
        catch (Exception ex) { Tell(DeploymentText.Detail(ex.Message), "StudioFailure"); }
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_exported != null && Directory.Exists(_exported))
                Process.Start(new ProcessStartInfo(_exported) { UseShellExecute = true });
        }
        catch (Exception ex) { Tell(DeploymentText.Detail(ex.Message), "StudioFailure"); }
    }

    private IProgress<TValue> ProgressFor<TValue>(CancellationToken token, Action<TValue> update) => new Progress<TValue>(value =>
    {
        if (_work?.Token == token && !token.IsCancellationRequested && !Changed) update(value);
    });

    private void Tell(string text, string color = "StudioMutedForeground")
    {
        Notice.SetResourceReference(ForegroundProperty, color);
        Notice.Text = text;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_work != null) return;
        if (Changed) { Tell(UiText.Current["PackageSaveBeforeExport"], "StudioWarning"); return; }
        using var work = _work = new CancellationTokenSource();
        void Watch(object? sender, PropertyChangedEventArgs args) { if (Changed) work.Cancel(); }
        _session.PropertyChanged += Watch;
        Settings.IsEnabled = SaveReport.IsEnabled = ExportButton.IsEnabled = false;
        Working.Visibility = Visibility.Visible; Working.IsIndeterminate = true;
        Dismiss.SetBinding(ContentProperty, UiText.LabelBinding("CancelCurrentOperation"));
        try { await action(work.Token); }
        catch (OperationCanceledException)
        {
            InvalidatePreviewWorker();
            StateLabel.Text = T("Cancelled");
            Tell(UiText.Current["PackageCancelled"]);
        }
        catch (Exception ex)
        {
            if (_previewWorker?.Client.State != StationState.Ready) InvalidatePreviewWorker();
            StateLabel.Text = T(ex is TimeoutException ? "TimeoutState" : "Failed");
            Tell(FailureText(ex.Message), "StudioFailure");
        }
        finally
        {
            _session.PropertyChanged -= Watch;
            _work = null;
            Working.IsIndeterminate = false; Working.Visibility = Visibility.Collapsed;
            Settings.IsEnabled = SaveReport.IsEnabled = true;
            ExportButton.IsEnabled = Id(Input) != null;
            Dismiss.SetBinding(ContentProperty, UiText.LabelBinding("Close"));
            if (_closePending || Changed) Close();
        }
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        if (_work != null) _work.Cancel();
        else Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_work != null)
        {
            _closePending = true; _work.Cancel(); e.Cancel = true;
        }
        else if (_dirty && !_discard && !Changed)
        {
            try { SaveBindings(ReadOptions(), false); }
            catch (Exception ex)
            {
                e.Cancel = true;
                DiscardBindings.Visibility = Visibility.Visible;
                Tell(T("SaveFailed", FailureText(ex.Message)), "StudioFailure");
            }
        }
        if (!e.Cancel) InvalidatePreviewWorker();
        base.OnClosing(e);
    }
}

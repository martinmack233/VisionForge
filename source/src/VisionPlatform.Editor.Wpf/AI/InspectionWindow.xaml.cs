using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using VisionPlatform.AI.Inspection;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.AI;

public partial class InspectionWindow : Window
{
    private sealed record Row(Observation Item, string Title, string Subtitle, string Tag);
    private readonly AiWorkspaceViewModel workspace;
    private readonly long generation;
    private readonly string? projectId;
    private CancellationTokenSource? task, previewTask;
    private DirectoryInfo? samples;
    private ProjectDocument? project;
    private string projectRoot = "", projectName = "";
    private bool closed, demo, demoGraph, updating, expired;
    private int rowGeneration;
    private double zoom = 1;
    private string previewHash = "";
    private string? statusKey;
    private string statusSuffix = "";
    private bool refreshingLabels;
    private Observation? selected;
    internal InspectionReview? Review { get; private set; }
    private static string T(string key) => UiText.Current["Inspect" + key];
    private static string TextOf(Verdict v) => v == Verdict.Unknown ? T("Unknown") : v.ToString();
    private static string Label(ErrorKind k) => k switch
    {
        ErrorKind.Overkill => UiText.Current["Analysis_overkill"],
        ErrorKind.Miss => UiText.Current["Analysis_miss"],
        ErrorKind.Correct => T("Correct"),
        _ => T("Pending")
    };
    private bool Current => !closed && !expired && generation == workspace.Session.ProjectGeneration && projectId == workspace.SelectedProject?.Id;
    private string Endpoint => Final.SelectedItem as string ?? "";
    private string Port => Review?.History.FinalNode == Endpoint ? Review.History.FinalPort : "IsOk";

    public InspectionWindow(AiWorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        generation = workspace.Session.ProjectGeneration;
        projectId = workspace.SelectedProject?.Id;
        InitializeComponent();
        workspace.Session.PropertyChanged += OnContextChanged;
        workspace.PropertyChanged += OnContextChanged;
        UiText.Current.PropertyChanged += OnLanguageChanged;
        TitleLine.Text = T("Intro");
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        SizeChanged += (_, _) =>
        {
            LowerPanel.MaxHeight = Math.Clamp(ActualHeight - 415, 100, 340);
            DetailScroll.MaxHeight = Math.Clamp(ActualHeight - 545, 90, 225);
        };
        Buttons();
    }

    private int? statusFailures;
    private void SetStatus(string? key, string suffix = "", int? failures = null)
    {
        statusKey = key;
        statusSuffix = suffix;
        statusFailures = failures;
        Status.Text = key == null ? suffix : T(key) + suffix + (failures == null ? "" : $"   ·   {T("Failed")} {failures}");
    }

    private async void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (closed || e.PropertyName != nameof(UiText.Language)) return;
        if (statusKey != null) SetStatus(statusKey, statusSuffix, statusFailures);
        if (!Current) return;
        if (Review == null) { TitleLine.Text = T("Intro"); return; }
        ShowProjectInfo();
        // Rebuild the visible labels without replaying, changing zoom or reloading evidence.
        await Populate(labelsOnly: true);
    }

    private void OnContextChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not ("ProjectGeneration" or "SelectedProject") || Current || closed) return;
        expired = true;
        Dispatcher.InvokeAsync(() =>
        {
            task?.Cancel();
            previewTask?.Cancel();
            Invalidate();
            Buttons();
        });
    }

    private void Invalidate()
    {
        Review = null; Rows.ItemsSource = null; ShowRow(null);
        Counts.Text = Scope.Text = ProjectInfo.Text = "";
        SetStatus("Change");
        if (task == null) RemoveDemo();
    }

    private void Buttons()
    {
        Toolbar.IsEnabled = Configuration.IsEnabled = Area.IsEnabled = task == null && Current;
        CancelTask.Visibility = task == null ? Visibility.Collapsed : Visibility.Visible;
        Single.IsEnabled = selected?.State == EvidenceState.Ready || Level.SelectedIndex == 1 && selected != null;
        Export.IsEnabled = Batch.IsEnabled = Review != null;
    }

    private async Task Work(Func<CancellationToken, Task> action)
    {
        if (task != null || !Current) return;
        using var owner = new CancellationTokenSource();
        task = owner;
        Buttons();
        SetStatus("Busy");
        try
        {
            await action(owner.Token);
            if (statusKey == "Busy") SetStatus("Done");
        }
        catch (OperationCanceledException) { SetStatus("Cancelled"); }
        catch (Exception ex) { SetStatus("Failed", " · " + UiText.Message(ex.GetBaseException().Message)); }
        finally
        {
            task = null;
            if (!Current) Invalidate();
            Buttons();
        }
    }

    private void RemoveDemo()
    {
        var dir = samples;
        samples = null;
        try { dir?.Delete(true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "CSV / JSONL / JSON|*.csv;*.jsonl;*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) await OpenAsync(dialog.FileName);
    }
    private async void Demo_Click(object sender, RoutedEventArgs e) => await OpenAsync(null);

    internal Task OpenAsync(string? path, string? example = null) => Work(async ct =>
    {
        var dir = path == null ? Directory.CreateTempSubdirectory("VisionForge-Examples-") : null;
        try
        {
            var model = await Task.Run(() =>
            {
                var history = InspectionImport.Read(path ?? InspectionDemo.Create(dir!.FullName, ct), ct);
                return new InspectionReview(history, InspectionAggregation.Analyze(history.Frames, ct));
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (!Current) return;
            var graph = dir != null ? InspectionDemo.Graph() : workspace.Session.SnapshotProject();
            RemoveDemo();
            samples = dir; dir = null;
            demo = model.History.Frames.Any(f => f.Synthetic);
            Review = model;
            updating = true;
            Level.SelectedIndex = Filter.SelectedIndex = 0;
            Area.IsChecked = false;
            updating = false;
            SetProject(graph, samples?.FullName ?? workspace.Session.ResourceRoot, "", path == null);
            await Populate(path == null ? example : null);
            if (path == null && selected != null) await Replay(false, ct);
        }
        finally { dir?.Delete(true); }
    });

    private async void Project_Click(object sender, RoutedEventArgs e)
    {
        if (Review == null) return;
        var dialog = new OpenFileDialog { Filter = UiText.Current["ProjectFileFilter"] };
        if (dialog.ShowDialog(this) != true) return;
        await UseProjectAsync(dialog.FileName);
    }

    internal Task UseProjectAsync(string path) => Work(async ct =>
    {
        var doc = await Task.Run(() =>
        {
            using var file = File.OpenRead(InspectionImport.LocalPath(path));
            if (file.Length > 16 * 1024 * 1024) throw new InvalidDataException("Project > 16 MiB");
            var settings = new JsonSerializerOptions(JsonDefaults.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
            var graph = JsonSerializer.Deserialize<ProjectDocument>(file, settings) ?? throw new InvalidDataException();
            _ = OfflineReplay.DecisionNodes(graph);
            return graph;
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (Current) SetProject(doc, Path.GetDirectoryName(path)!, Path.GetFileName(path), false);
    });

    private void SetProject(ProjectDocument graph, string root, string name, bool example)
    {
        if (Review == null) return;
        var endpoints = OfflineReplay.DecisionNodes(graph);
        var reports = graph.Nodes.Where(n => n.IsEnabled && n.NodeTypeId == "ResultDisplay").ToArray();
        var pinned = Review.History.FinalNode;
        updating = true;
        project = graph; projectRoot = root; projectName = name; demoGraph = example;
        Final.ItemTemplate = example ? (DataTemplate)Resources["DemoEndpoint"] : null;
        Area.Visibility = Visibility.Collapsed;
        Final.ItemsSource = endpoints;
        Final.SelectedItem = pinned.Length > 0 ? pinned : endpoints.Length == 1 ? endpoints[0] : reports.Length == 1 ? reports[0].NodeId : null;
        Final.IsEnabled = pinned.Length == 0;
        updating = false;
        ResetComparison();
        Details.IsExpanded = false;
        if (Endpoint.Length == 0) SetStatus("PickNode");
    }

    private void ResetComparison()
    {
        if (Review == null || project == null) return;
        Review.Reset();
        ShowProjectInfo();
        Stats();
        Describe();
    }

    private void ShowProjectInfo()
    {
        if (Review == null || project == null) return;
        var origin = demoGraph ? T("DemoFlag") : projectName.Length == 0 ? T("Current") : projectName;
        var name = demoGraph ? UiText.Current["AiLocDemoSet"] : project.ProjectName;
        var decision = demoGraph ? $"{AiDisplay.Token(Endpoint)} · {AiDisplay.Token(Port)}" : $"{Endpoint}.{Port}";
        ProjectInfo.Text = $"{origin} · {name} · {decision}  " +
            (Review.History.ProjectHash.Length > 0 ? T("Locked") : T("Unverified"));
    }

    private void Area_Click(object sender, RoutedEventArgs e)
    {
        if (!demoGraph || task != null || !Current) return;
        SetProject(InspectionDemo.Graph(Area.IsChecked == true ? 70 : 100), projectRoot, projectName, true);
        SetStatus("ReplayAfterChange");
    }
    private void Final_Changed(object sender, SelectionChangedEventArgs e) { if (!updating) ResetComparison(); }
    private async void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (!updating && Review != null) await Populate(); }

    private void Stats()
    {
        if (Review == null) return;
        var s = Review.Summary;
        static string Ratio(int n, int d) => d == 0 ? "—" : $"{n}/{d}";
        static string Score(string title, Accuracy a) => $"{T(title)} {a.Total}   {Label(ErrorKind.Miss)} {Ratio(a.Misses, a.TrueNg)}   " +
            $"{Label(ErrorKind.Overkill)} {Ratio(a.Overkills, a.TrueOk)}   {T("Unknown")} {a.Unknown}";
        Counts.Text = (demo ? T("DemoFlag") + "    " : "") + Score("Views", s.ImageScores) + "    |    " + Score("Parts", s.PartScores);
        Scope.Text = $"{T(Review.History.HasRoster ? "Roster" : "NoRoster")}   ·   {T("Complete")} {s.CompleteScores.Total}/{s.Parts.Length}   ·   " +
            $"{T("Unlinked")} {s.Unlinked}   ·   {T("Repeated")} {s.Repeated}   ·   {T("Conflict")} {s.Conflicts}";
        if (Review.Count > 0)
        {
            bool byPart = Level.SelectedIndex == 1 || Review.Attempts.Any(a => a.WholePart);
            Scope.Text += "   |   " + T(byPart ? "Parts" : "Views") + " · " + Score("Replay", byPart ? Review.ReplayPartScores : Review.ReplayImageScores);
        }
    }

    private async Task Populate(string? example = null, bool labelsOnly = false)
    {
        if (Review == null) return;
        var s = Review.Summary;
        bool parts = Level.SelectedIndex == 1;
        var version = ++rowGeneration;
        int filter = Filter.SelectedIndex;
        bool Match(ErrorKind error, bool pending) => filter switch
        {
            1 => error == ErrorKind.Overkill,
            2 => error == ErrorKind.Miss,
            3 => pending || error == ErrorKind.Unknown,
            _ => true
        };
        string NameOf(HistoryFrame f) => demo && f.Note is "glare" or "scratch" ? T(f.Note == "glare" ? "Glare" : "Scratch") : Path.GetFileName(f.File);
        string Summary(Verdict truth, Verdict recorded) => $"{T("Truth")} {TextOf(truth)}    {T("Record")} {TextOf(recorded)}";
        var items = parts ? s.Parts.Where(p => Match(p.Error, !p.Complete || p.Disagrees)).Select(p =>
            new Row(p.Observations.OrderByDescending(o => o.Error is ErrorKind.Miss or ErrorKind.Overkill).First(),
                $"{p.Key.Part} · {BatchName(p.Key.Batch)} / {p.Key.Cycle}", $"{T("Truth")} {TextOf(p.Truth)}    {T("Calc")} {TextOf(p.Calculated)}",
                p.Conflict ? T("Conflict") : Label(p.Error) + (p.Complete ? "" : " · " + T("Missing")))) :
            s.Images.Where(o => (o.Frame.View.Length != 0 || o.Frame.State != EvidenceState.Missing) &&
                Match(o.Error, o.State != EvidenceState.Ready || o.Frame.Truncated)).Select(o =>
                new Row(o, $"{o.Frame.Part} {o.Frame.ViewKey}  {NameOf(o.Frame)}".Trim() is { Length: > 0 } title ? title : o.Frame.EventId,
                    Summary(o.Frame.Truth, o.Decision), o.State == EvidenceState.Ready ? Label(o.Error) : T(o.State.ToString())));
        var result = s.Images.Length > 2000 ? await Task.Run(items.ToArray) : items.ToArray();
        if (version != rowGeneration || Review?.Summary != s || !Current) return;
        if (labelsOnly && Rows.SelectedItem is Row active)
        {
            refreshingLabels = true;
            try
            {
                Rows.ItemsSource = result;
                Rows.SelectedItem = result.FirstOrDefault(r => r.Item == active.Item);
            }
            finally { refreshingLabels = false; }
            Stats();
            Describe();
            if (selected != null) ShowViews(selected, Review);
            return;
        }
        Rows.ItemsSource = result;
        if (result.Length > 0)
        {
            Rows.SelectedItem = example == null ? result[0] :
                result.FirstOrDefault(r => r.Item.Frame.Note == example) ?? result[0];
            Rows.ScrollIntoView(Rows.SelectedItem);
        }
        else ShowRow(null);
        Stats();
    }

    private void Row_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingLabels) ShowRow((Rows.SelectedItem as Row)?.Item);
    }

    private async void ShowRow(Observation? row)
    {
        selected = row;
        previewTask?.Cancel();
        Preview.Source = null; previewHash = ""; zoom = 1; DrawBoxes();
        Views.Children.Clear();
        Buttons();
        Describe();
        var review = Review;
        if (row == null || review == null) return;
        ShowViews(row, review);
        await ShowPreviewAsync(row, review);
    }

    private void ShowViews(Observation row, InspectionReview review)
    {
        Views.Children.Clear();
        if (review.Part(row) is { } part)
        {
            foreach (var obs in part.Observations.Take(96))
            {
                var button = new Button
                {
                    Content = $"{obs.Frame.ViewKey}  {TextOf(obs.Decision)}",
                    Margin = new Thickness(0, 0, 5, 2),
                    IsEnabled = obs != row,
                    ToolTip = obs.Frame.EventId
                };
                button.Click += (_, _) => ShowRow(obs);
                Views.Children.Add(button);
            }
        }
    }

    private async Task ShowPreviewAsync(Observation row, InspectionReview review)
    {
        Placeholder.Text = T("NoImage");
        if (row.Frame.File.Length == 0) return;
        using var owner = new CancellationTokenSource();
        previewTask = owner;
        try
        {
            Placeholder.Text = T("Busy");
            var (bitmap, hash) = await Task.Run(() =>
            {
                var path = InspectionImport.Image(review.History, row.Frame, owner.Token);
                using var held = File.OpenRead(path);
                var digest = InspectionImport.Hash(path, owner.Token);
                if (row.Frame.Sha256.Length != 0 && digest != row.Frame.Sha256) throw new InvalidDataException("SHA256");
                return (LoadPreview(path, owner.Token), digest);
            }, owner.Token);
            if (!owner.IsCancellationRequested && Current)
            {
                Preview.Source = bitmap; previewHash = hash; Placeholder.Text = ""; FitPreview();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!owner.IsCancellationRequested && Current) Placeholder.Text = UiText.Message(ex.Message); }
        finally { if (previewTask == owner) previewTask = null; }
    }

    private static BitmapSource LoadPreview(string path, CancellationToken ct)
    {
        using var frame = ImageFile.LoadBounded(path, ct: ct);
        return Bitmap(frame, ct);
    }

    // Reuse the exact offline fixture on the entry cards. No files or service calls.
    public static BitmapSource GlarePreview => ExampleImages.Glare;
    public static BitmapSource ScratchPreview => ExampleImages.Scratch;
    private static class ExampleImages
    {
        internal static readonly BitmapSource Glare = Create("glare");
        internal static readonly BitmapSource Scratch = Create("scratch");
        private static BitmapSource Create(string kind)
        {
            using var frame = InspectionDemo.CreatePlate(kind);
            return Bitmap(frame);
        }
    }

    private static BitmapSource Bitmap(VisionPlatform.Contracts.Images.ImageFrame frame, CancellationToken ct = default)
    {
        using var lease = frame.Lease();
        var format = frame.PixelFormat switch
        {
            VisionPlatform.Contracts.Images.PixelFormat.RGB8 => PixelFormats.Rgb24,
            VisionPlatform.Contracts.Images.PixelFormat.BGR8 => PixelFormats.Bgr24,
            _ => PixelFormats.Gray8
        };
        int stride = frame.Width * (format.BitsPerPixel / 8);
        var pixels = new byte[checked(stride * frame.Height)];
        for (int y = 0; y < frame.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            lease.GetRowSpan(y).CopyTo(pixels.AsSpan(y * stride));
        }
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, format, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private string BatchName(string value) => samples != null && value == "DEMO" ? UiText.Current["AiLocSampleDemo"] : value;

    private void Describe()
    {
        Area.Visibility = demoGraph && selected != null &&
            (selected.Frame.Note == "scratch" || Area.IsChecked == true) ? Visibility.Visible : Visibility.Collapsed;
        if (selected is not { } o || Review == null)
        {
            TitleLine.Text = T("NoRows"); Verdicts.Text = PartLine.Text = Tip.Text = Trace.Text = Placeholder.Text = "";
            return;
        }
        var f = o.Frame;
        var p = Review.Part(o);
        var attempt = Review.Find(o);
        var replay = attempt?.Result;
        var trace = new List<string>();
        TitleLine.Text = $"{f.Part}  {f.ViewKey}    {Path.GetFileName(f.File)}   ·   {(o.State == EvidenceState.Ready ? Label(o.Error) : T(o.State.ToString()))}";
        Verdicts.Text = $"{T("Truth")}  {TextOf(f.Truth)}     {T("Record")}  {TextOf(o.Decision)}     {T("Replay")}  " +
            (attempt is { WholePart: false } ? TextOf(attempt.Result.Decision) : "—");
        PartLine.Text = p == null ? T("Unlinked") : $"{T("Parts")} {p.Key.Part}   ·   {T("Truth")} {TextOf(p.Truth)}   ·   " +
            $"{T("Record")} {TextOf(p.Recorded)}   ·   {T("Calc")} {TextOf(p.Calculated)}" +
            (Review.Count > 0 ? $"   ·   {T("Replay")} {TextOf(Review.Replayed(p))}" : "") +
            (p.Conflict ? "   ·   " + T("Conflict") : "") + (p.Disagrees ? "   ·   " + T("Difference") : "") +
            (p.Missing.Length > 0 ? $"   ·   {T("Missing")} {string.Join(", ", p.Missing)}" : "");
        string tip = demoGraph ? f.Note switch
        {
            "glare" => T("GlareTip"),
            "scratch" => T(Area.IsChecked != true ? "ScratchTip" :
                replay?.Decision != Verdict.NG ? "ReplayAfterChange" :
                Review.Summary.Images.All(image => Review.Find(image) != null) ? "ScratchBatchDone" : "ScratchFix"),
            _ => ""
        } : f.Note;
        if (p?.Calculated == Verdict.NG && o.Error == ErrorKind.Miss) tip = T("Covered") + " " + tip;
        if (f.Truncated) tip = T("Partial") + " · " + tip;
        if (replay?.Error.Length > 0) tip = T("Failed") + " · " + UiText.Message(replay.Error);
        Tip.Text = tip;
        if (p != null)
        {
            var official = Review.Summary.RecordedScores;
            trace.Add($"{T("Parts")} · {T("Record")}   {Label(ErrorKind.Miss)} {official.Misses}   {Label(ErrorKind.Overkill)} {official.Overkills}   {T("Unknown")} {official.Unknown}");
        }
        var revision = samples != null ? AiDisplay.Token(f.Revision) : f.Revision;
        trace.Add($"{BatchName(f.Batch)} / {f.Part} / {f.Cycle}  ·  {f.EventId}  ·  {f.Camera} {f.Trigger} {f.FrameId}  {f.Source} {revision}");
        if (f.TruthSource.Length > 0 || f.Rule.Length > 0) trace.Add($"{T("Truth")} · {f.TruthSource}   {T("Calc")} · {f.Rule}");
        if (f.ModelDecision != Verdict.Unknown || f.NodeDecision != Verdict.Unknown)
            trace.Add($"{UiText.Current["Model"]} {TextOf(f.ModelDecision)}   →   {UiText.Current["Node"]} {TextOf(f.NodeDecision)}   →   {T("Record")} {TextOf(o.Decision)}");
        if (f.Details.Length != 0) trace.Add(f.Details.Length > 4096 ? f.Details[..4096] + " … " + T("Partial") : f.Details);
        if (replay == null) trace.Add(T("Evidence"));
        else
        {
            foreach (var step in replay.Steps)
            {
                var kind = ReplayDisplay.Kind(workspace.Session.Catalog, step.Kind);
                var node = demoGraph ? AiDisplay.Token(step.NodeId) : step.NodeId;
                trace.Add(AiDisplay.Format("TraceKind", node, kind, AiDisplay.Token(step.Status), ReplayDisplay.Evidence(step, demoGraph)));
                foreach (var box in step.Boxes.Take(8))
                {
                    var space = demoGraph && box.Space == "image" ? UiText.Current["AiLocDemoSpace"] : box.Space;
                    trace.Add($"   {box.Label}   ({box.X:0.##}, {box.Y:0.##}) {box.Width:0.##} × {box.Height:0.##}   @ {space}");
                }
                if (step.Truncated || step.Boxes.Length > 8) trace.Add("… " + T("Partial"));
            }
            if (replay.Excluded.Length > 0) trace.Add(T("Excluded") + " · " + string.Join(", ",
                replay.Excluded.Select(item => ReplayDisplay.Excluded(workspace.Session.Catalog, item))));
            trace.Add($"ID {replay.RunId} · SHA256 {replay.GraphHash}");
        }
        Trace.Text = string.Join(Environment.NewLine, trace);
        DetailScroll.ScrollToHome();
        DrawBoxes();
    }

    internal Task StartReplayAsync(bool all) => Work(ct => Replay(all, ct));
    private async void Single_Click(object sender, RoutedEventArgs e) => await StartReplayAsync(false);
    private async void Batch_Click(object sender, RoutedEventArgs e) => await StartReplayAsync(true);
    private async Task Replay(bool all, CancellationToken ct)
    {
        if (project == null || Review == null) return;
        var graph = project; var review = Review;
        var endpoint = Endpoint; var port = Port;
        if (endpoint.Length == 0) { Details.IsExpanded = true; SetStatus("PickNode"); return; }
        var python = workspace.PythonPath;
        var engine = workspace.YoloRoot;
        var multi = OfflineReplay.InputNodes(graph).Length > 1;
        IEnumerable<Observation> rows = all ? review.Summary.Images : selected == null ? [] :
            Level.SelectedIndex == 1 && review.Part(selected) is { } p ? p.Observations.Where(o => o.Used) : [selected];
        rows = rows.Where(o => o.State == EvidenceState.Ready);
        if (multi)
        {
            if (rows.Any(o => review.Part(o) == null))
                throw new InvalidDataException("多源回放需要完整工件键 / Missing cycle for multi-input replay.");
            rows = rows.DistinctBy(o => o.Frame.Key);
        }
        var list = rows.ToArray();
        if (list.Length == 0) { SetStatus("NoRows"); return; }
        if (all) review.Reset();
        else foreach (var row in list) review.Forget(row, multi);
        Describe();
        int completed = 0, failed = 0;
        try
        {
            foreach (var row in list)
            {
                if (!Current) return;
                ct.ThrowIfCancellationRequested();
                SetStatus("RunCount", $"   {completed + 1} / {list.Length}   ·   {row.Frame.EventId}");
                ReplayResult result;
                try
                {
                    result = await Task.Run(async () =>
                    {
                        var images = OfflineReplay.Bind(review.History, review.Summary, row, graph, ct);
                        return await ReplayWorker.StartAsync(new(graph, projectRoot, endpoint, port, images, python, engine, review.History.ProjectHash), ct);
                    }, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException) { result = ReplayResult.Failed(e.GetBaseException().Message); }
                if (!Current) return;
                ct.ThrowIfCancellationRequested();
                review.Record(new(row, multi, endpoint, port, result));
                completed++;
                if (result.Error.Length != 0) failed++;
                if (selected == row || multi && selected?.Frame.Key == row.Frame.Key) Describe();
            }
            SetStatus("RunCount", $"   {completed} / {list.Length}", failed);
        }
        finally { if (Current) { Stats(); Describe(); } }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (Review == null) return;
        var dialog = new OpenFolderDialog();
        if (dialog.ShowDialog(this) != true) return;
        var folder = Path.Combine(dialog.FolderName, $"Review-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        await Work(async ct => { await Task.Run(() => Review.Export(folder, ct), ct); SetStatus(null, folder); });
    }

    private async void SaveDemo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog();
        if (dialog.ShowDialog(this) != true) return;
        var folder = Path.Combine(dialog.FolderName, $"Demo-{Guid.NewGuid():N}");
        await Work(async ct => SetStatus(null, await Task.Run(() => InspectionDemo.Create(folder, ct), ct)));
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => task?.Cancel();
    private void OnClosed(object? sender, EventArgs e)
    {
        closed = true;
        workspace.Session.PropertyChanged -= OnContextChanged;
        workspace.PropertyChanged -= OnContextChanged;
        UiText.Current.PropertyChanged -= OnLanguageChanged;
        task?.Cancel();
        previewTask?.Cancel();
        if (task == null) RemoveDemo();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { if (task != null) task.Cancel(); else Close(); e.Handled = true; }
        if (e.Key == Key.F5 && task == null && Single.IsEnabled) { Single_Click(sender, e); e.Handled = true; }
    }

    private void Boxes_Click(object sender, RoutedEventArgs e) => DrawBoxes();

    private void DrawBoxes()
    {
        Overlay.Children.Clear();
        Boxes.Visibility = Visibility.Collapsed;
        if (Preview.Source is not BitmapSource bitmap || selected == null || Review?.Find(selected) is not { } item) return;
        var regions = item.Result.Steps.Where(step => step.OriginalEvent == selected.Frame.EventId &&
            step.OriginalHash == previewHash && previewHash.Length != 0).SelectMany(s => s.Boxes);
        double scale = Preview.Width / bitmap.PixelWidth;
        foreach (var box in regions)
        {
            Boxes.Visibility = Visibility.Visible;
            if (Boxes.IsChecked != true) break;
            var mark = new System.Windows.Shapes.Rectangle
            {
                Stroke = Brushes.Gold,
                StrokeThickness = 2,
                Width = Math.Max(4, box.Width * scale + 4),
                Height = Math.Max(4, box.Height * scale + 4)
            };
            Canvas.SetLeft(mark, box.X * scale - 2); Canvas.SetTop(mark, box.Y * scale - 2);
            Overlay.Children.Add(mark);
        }
    }

    private void FitPreview()
    {
        if (Preview.Source is not BitmapSource bitmap) return;
        Viewport.HorizontalScrollBarVisibility = Viewport.VerticalScrollBarVisibility =
            zoom <= 1 ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        double scale = Math.Min(Math.Max(1, Viewport.ActualWidth - 4) / bitmap.PixelWidth, Math.Max(1, Viewport.ActualHeight - 4) / bitmap.PixelHeight) * zoom;
        Preview.Width = scale * bitmap.PixelWidth; Preview.Height = scale * bitmap.PixelHeight; DrawBoxes();
    }
    private void Fit_Click(object sender, RoutedEventArgs e) { zoom = 1; FitPreview(); }
    private void Resized(object sender, SizeChangedEventArgs e) => FitPreview();
    private void Zoom(object sender, MouseWheelEventArgs e)
    {
        zoom = Math.Clamp(zoom * (e.Delta > 0 ? 1.25 : 0.8), 1, 32); FitPreview(); e.Handled = true;
    }
}

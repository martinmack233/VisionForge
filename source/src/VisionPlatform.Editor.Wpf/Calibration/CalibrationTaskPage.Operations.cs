using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private RobotPoseConvention ReadConvention() => new(Value<RobotMatrixDirection>(Direction), Value<CalibrationLengthUnit>(LengthUnit),
        BaseFrame.Text.Trim(), Value<RobotEndKind>(EndKind), EndFrame.Text.Trim());

    private void ConventionChanged()
    {
        if (!CanChange) return;
        _edited = true;
        _conventionEdited = true;
        AssignPoses();
        Invalidate(false);
        if (_posePath is not null && !CanUseFilePoses(ReadConvention())) Status("CalPoseStale", Path.GetFileName(_posePath));
    }

    private void AssignPoses()
    {
        var convention = ReadConvention();
        ReadToolTransform();
        var counts = _samples.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var sample in _samples)
        {
            sample.Duplicate = counts[sample.Name] > 1;
            var raw = _poses?.GetValueOrDefault(sample.Name);
            var manual = sample.ManualPose is { } candidate && ManualFramesMatch(candidate, convention) ? candidate : null;
            RobotPoseEntry? pair = manual is not null
                ? new(sample.Name, RigidCalibrationPose.Read(manual.BaseFromEndMetres), null, manual.Time, manual.Source, manual.Provenance, manual.ToolId,
                    ToolConflict: !ManualToolMatches(manual, convention))
                : sample.RequireExplicitPairing || sample.Duplicate || !CanUseFilePoses(convention) ? null : raw;
            if (pair is { ToolConflict: true }) pair = pair with { BaseFromEnd = null, Error = "CalPoseToolConflict" };
            if (pair?.BaseFromEnd is { } feedback && UsesTcpOffset)
                pair = _flangeFromTcp is { } offset ? pair with { BaseFromEnd = feedback.Compose(offset) }
                    : pair with { BaseFromEnd = null, Error = "CalTcpOffsetIncomplete" };
            if (pair is null && (sample.ManualPose is not null && !ManualFramesMatch(sample.ManualPose, convention) ||
                raw is not null && !CanUseFilePoses(convention))) pair = new(sample.Name, null, "CalPoseFrameConflict");
            sample.SetPair(pair, pair?.BaseFromEnd is null ? null : manual);
        }
        _view.Refresh();
    }

    private async void ImportPoses_Click(object sender, RoutedEventArgs e)
    {
        var file = ChooseJson("CalImportPoses", _posePath);
        if (file is not null) await ImportPoseDocumentAsync(file);
    }

    private async void Template_Click(object sender, RoutedEventArgs e)
    {
        var file = SelectOutputPath("robot-poses-template.json");
        if (file is null) return;
        var convention = ReadConvention();
        await RunJob("CalSaving", ct => { RobotPoseFile.SaveTemplate(file, convention, ct); return file; }, value => Status("CalSaved", value));
    }

    internal void OfferIntrinsics(string path) { _offeredPath = path; Refresh(); }

    private async void LoadIntrinsics_Click(object sender, RoutedEventArgs e)
    {
        var path = ChooseJson("CalLoadIntrinsics", _intrinsicPath);
        if (path is not null) await LoadIntrinsicsAsync(path);
    }

    private async void UseIntrinsics_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIntrinsicResult is { } result) UseIntrinsicResult(result);
        else if (_offeredPath is { } path) await LoadIntrinsicsAsync(path, source: "CalIntrinsicThisResult");
    }

    internal Task LoadIntrinsicsAsync(string path, string? expectedHash = null, string source = "CalIntrinsicFile") => RunJob("CalLoading", ct =>
    {
        var kind = CalibrationDataset.InspectJson(path);
        if (kind == CalibrationJsonKind.RobotPoses) return (Reference: (CalibrationReference?)null, Calibration: (CameraCalibrationResource?)null);
        if (kind == CalibrationJsonKind.Extrinsics) throw new InvalidDataException(T("CalWrongExtrinsicsFile"));
        var reference = CalibrationReference.Read(path, ct);
        return (Reference: (CalibrationReference?)reference, Calibration: (CameraCalibrationResource?)CameraCalibrationStore.Load(path, ct, expectedHash ?? reference.Sha256));
    }, result =>
    {
        if (result.Calibration is { } calibration) ApplyIntrinsics(calibration, result.Reference, source);
        else { _wrongIntrinsicFile = path; Step(SetupTab, true); Status("CalWrongPoseFile"); Refresh(); }
    });

    private async void Detect_Click(object sender, RoutedEventArgs e) => await DetectAsync();

    internal async Task DetectAsync()
    {
        if (Busy || (IsPlane ? !PlaneDetect.IsEnabled : !DetectButton.IsEnabled)) return;
        if (!_external && !await InspectImageSizesAsync()) return;
        BoardDetectionOptions board;
        try { board = ReadBoard(); }
        catch (Exception ex) { Error("CalInvalid", ex); return; }
        var rows = IsPlane && UseScaraContacts.IsChecked == true
            ? EffectiveSamples.Where(s => s.Pair?.BaseFromEnd is not null).ToArray() : EffectiveSamples;
        if (rows.Length == 0) { Status("CalScaraBoardsNeeded"); return; }
        var inputs = rows.Select(s => (s.Path, s.Reference, s.Orientation, s.Confirmed,
            Fixture: s.Duplicate ? null : _fixture?.GetValueOrDefault(s.Name))).ToArray();
        var intrinsics = _intrinsics;
        var progress = new Progress<int>(n =>
        {
            if (_job is { IsCancellationRequested: false }) { Progress.Value = n; Status("CalProgress", n, inputs.Length); }
        });
        Progress.Maximum = inputs.Length;
        foreach (var sample in rows) sample.Reset(preserveReview: true);
        Invalidate(false);
        await RunJob("CalDetecting", ct =>
        {
            var detections = new Detection[inputs.Length];
            var width = intrinsics?.Width ?? _resolution?.Width ?? 0;
            var height = intrinsics?.Height ?? _resolution?.Height ?? 0;
            for (var i = 0; i < inputs.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var input = inputs[i];
                var reference = input.Reference;
                var referenceState = CalibrationReferenceState.Matched;
                try
                {
                    if (reference is null) reference = CalibrationReference.Read(input.Path, ct);
                    else referenceState = reference.Check(ct);
                    if (referenceState != CalibrationReferenceState.Matched)
                        throw new InvalidDataException(T("CalReferenceIssue", T("CalReference" + referenceState)));
                    using var frame = ImageFile.Load(input.Path);
                    if (width == 0) { width = frame.Width; height = frame.Height; }
                    if (frame.Width != width || frame.Height != height)
                        throw new InvalidDataException(T("CalSizeMismatch", frame.Width, frame.Height, width, height));
                    var observation = CameraCalibrationSolver.Detect(frame, board, recoverLargeChessboards: true, ct);
                    var order = input.Confirmed && board.Orientations().Contains(input.Orientation)
                        ? (input.Orientation, observation.Found) : ChooseOrientation(frame, observation, input.Fixture);
                    detections[i] = new(observation, order.Item1, order.Item2, observation.Diagnostic, referenceState, reference);
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException || ex is OpenCvSharp.OpenCVException || ex is NotSupportedException)
                {
                    detections[i] = new(null, input.Orientation, input.Confirmed, ex.GetBaseException().Message, referenceState, reference);
                }
                ((IProgress<int>)progress).Report(i + 1);
            }
            var failed = detections.Select((detection, index) => (detection, index))
                .Where(row => row.detection.Observation is { Found: false }).Select(row => inputs[row.index].Path).ToArray();
            var suggestion = failed.Length > detections.Length / 2 ? FindBoardSuggestion(board, failed, ct) : null;
            return (detections, suggestion);
        }, result =>
        {
            for (var i = 0; i < result.detections.Length; i++) rows[i].SetDetection(result.detections[i]);
            _suggestedBoard = result.suggestion;
            ApplyAutomaticGroups();
            UpdateReview();
            _view.Refresh();
            if (Selected is null && SampleList.Items.Count > 0) SampleList.SelectedIndex = 0;
            Step(ReviewTab);
            Status("CalDetected", rows.Count(s => s.Observation?.Found == true), rows.Length);
        });
    }

    private static double Distance(Point2D a, Point2D b) => Math.Pow(a.X-b.X, 2) + Math.Pow(a.Y-b.Y, 2);

    private async void Solve_Click(object sender, RoutedEventArgs e)
    {
        if (CanContinueScara) { await ContinueScaraAsync(); return; }
        await SolveAsync();
    }

    internal async Task SolveAsync()
    {
        if (IsPlane) { await SolvePlaneAsync(); return; }
        if (Busy || SolveBlocker() is { }) return;
        var included = EffectiveSamples;
        var excluded = Exclusions();
        var refs = CurrentReferences();
        Invalidate(false);
        try
        {
            _solving = true;
            if (_external)
            {
                var intrinsics = _intrinsics!;
                var mount = Mount;
                var diagnostic = IsDiagnosticOnly(included);
                var limits = new HandEyeLimits(Number(MaxPixels.Text, double.NaN), Number(MaxMm.Text, double.NaN), Number(MaxDegrees.Text, double.NaN));
                var views = included.Select(s => new HandEyeSample(s.SolveName, s.Observation!, s.Orientation, s.Pair!.BaseFromEnd!, s.Group, s.Confirmed)).ToArray();
                await RunJob("CalSolving", ct =>
                {
                    CheckReferences(refs, ct);
                    return HandEyeCalibrationSolver.Solve(views, intrinsics, limits, mount, ct) with { DiagnosticOnly = diagnostic };
                }, fit =>
                {
                    _externalFit = fit;
                    foreach (var sample in included) sample.Estimate = fit.BoardPoses[sample.SolveName];
                    ValidationTable.ItemsSource = fit.Views.Where(row => row.Group == CalibrationGroup.Validation).ToArray();
                    Step(ResultTab);
                    Status(fit.DiagnosticOnly ? "CalDiagnosticPoseSource" : fit.Passed ? "CalValidationPassed" : "CalValidationFailed");
                });
            }
            else
            {
                var conditions = CaptureConditions();
                var views = included.Select(s => new CalibrationCapture(s.SolveName, s.Observation!)).ToArray();
                await RunJob("CalSolving", ct => { CheckReferences(refs, ct); return CameraCalibrationSolver.Solve(views, conditions, excluded, ct); }, fit =>
                {
                    _intrinsicFit = fit;
                    foreach (var sample in included)
                    {
                        var errors = fit.PixelErrors[sample.SolveName];
                        var board = sample.Observation!.Board;
                        sample.IntrinsicResiduals = Enumerable.Range(0, errors.Count)
                            .Select(id => errors[board.DetectionIndex(id, sample.Orientation)] with { Id = id }).ToArray();
                    }
                    Step(ResultTab);
                    Status(fit.HasInsufficientPoseCoverage ? "CalIntrinsicPractice" : "CalIntrinsicSolved");
                });
            }
        }
        catch (Exception ex) { _solveError = ex.Message; Error("CalInvalid", ex); }
        finally { _solving = false; Refresh(); }
    }

    private void Invalidate(bool notify = true)
    {
        if (_scaraFit is not null || _planeFit is not null && CurrentPlaneInputs.Any(input => !IsCurrent(input))) ResetPlaneResult();
        var hadResult = _intrinsicFit is not null || _externalFit is not null;
        _intrinsicFit = null;
        _externalFit = null;
        ApplyAutomaticGroups();
        _solveError = null;
        ValidationTable.ItemsSource = null;
        foreach (var sample in _samples)
        {
            sample.IntrinsicResiduals = null;
            sample.Estimate = null;
        }
        if (CorrectedToggle.IsChecked == true) CorrectedToggle.IsChecked = false;
        if (notify && hadResult) Status("CalFitStale");
        Refresh();
        UpdateReview();
    }

    private CalibrationReview[] Exclusions() => _samples.Where(s => s.Excluded)
        .Select(s => new CalibrationReview(s.Name, false, s.Exclusion, null)).ToArray();

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!HasExportableResult || Busy) return;
        var path = SelectOutputPath(IsPlane ? "planar-calibration.json" :
            _external ? Mount == CameraMount.EyeInHand ? "end_T_camera.json" : "base_T_camera.json" : "camera-calibration.json");
        if (path is null) return;
        var write = CaptureResultWriter();
        await RunJob("CalSaving", ct => { write(path, ct); return path; }, saved =>
        {
            Status("CalSaved", saved);
            if (!_external) IntrinsicsSaved?.Invoke(saved);
        });
    }

    private Action<string, CancellationToken> CaptureResultWriter()
    {
        if (IsPlane && _planeFit is { Passed: true } plane)
        {
            var references = PlaneReferences();
            var map = plane.Map.WithOutputZ(PlaneZ);
            return (path, ct) => { CheckReferences(references, ct); map.Save(path, ct); };
        }
        var ownFit = _intrinsicFit;
        var external = _externalFit;
        var loaded = _intrinsics;
        var convention = EffectiveConvention();
        var board = EffectiveSamples.First().Observation!.Board;
        var notes = GeometryNotes.Text.Trim();
        var excluded = Exclusions();
        var refs = CurrentReferences();
        return (path, ct) =>
        {
            CheckReferences(refs, ct);
            if (ownFit is not null) CameraCalibrationStore.Save(path, ownFit.Calibration, ct);
            else EyeToHandCalibration.Save(path, external!, loaded!, convention, board, notes, excluded, ct);
        };
    }

    internal Task ExportDiagnosticsAsync(string path)
    {
        var report = SnapshotDiagnostics();
        return RunJob("CalSaving", ct => { CalibrationTaskStore.SaveDiagnostics(path, report, ct); return path; }, value => Status("CalSaved", value));
    }

    private CalibrationReference[] CurrentReferences() => EffectiveSamples.Select(s => s.Reference)
        .Concat(new[] { _intrinsicReference, _poseReference }).OfType<CalibrationReference>().ToArray();

    private static void CheckReferences(CalibrationReference[] references, CancellationToken ct)
    {
        foreach (var reference in references)
        {
            var state = reference.Check(ct);
            if (state != CalibrationReferenceState.Matched)
                throw new InvalidDataException($"{reference.Path}: {T("CalReference" + state)}. {T("CalActionRelocate")}");
        }
    }

    private Sample[] _exclusionUndo = [];
    private readonly System.Windows.Threading.DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromSeconds(8) };

    private void Exclude_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        _exclusionUndo = SampleList.SelectedItems.OfType<Sample>().Where(s => !s.Excluded).ToArray();
        if (_exclusionUndo.Length == 0) return;
        foreach (var sample in _exclusionUndo) sample.Excluded = true;
        RefreshAfterExclusion();
        ShowExclusionNotice();
        _undoTimer.Stop();
        _undoTimer.Start();
    }

    private void ShowExclusionNotice()
    {
        UndoText.Text = _exclusionUndo.Length == 1 ? T("CalSampleExcluded", _exclusionUndo[0].Name) :
            T("CalSamplesExcluded", _exclusionUndo.Length);
        UndoNotice.Visibility = Visibility.Visible;
    }

    private void UndoExclude_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        foreach (var sample in _exclusionUndo) sample.Excluded = false;
        _exclusionUndo = [];
        _undoTimer.Stop();
        UndoNotice.Visibility = Visibility.Collapsed;
        RefreshAfterExclusion();
    }

    private void Include_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || (sender as FrameworkElement)?.DataContext is not Sample sample || !sample.Excluded) return;
        sample.Excluded = false;
        _exclusionUndo = _exclusionUndo.Where(item => item != sample).ToArray();
        if (_exclusionUndo.Length == 0) { _undoTimer.Stop(); UndoNotice.Visibility = Visibility.Collapsed; }
        else if (UndoNotice.Visibility == Visibility.Visible) ShowExclusionNotice();
        RefreshAfterExclusion();
    }

    private void RefreshAfterExclusion()
    {
        RefreshResolution();
        Invalidate();
        if (SampleFilter.SelectedValue is 3) _view.Refresh();
    }

    private string? ChooseJson(string title, string? current = null)
    {
        var dialog = new OpenFileDialog { Title = T(title), Filter = T("CalJsonFilter"), CheckFileExists = true,
            InitialDirectory = current is null ? "" : Path.GetDirectoryName(current) ?? "" };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    private string? ChooseOutput(string name)
    {
        var dialog = new SaveFileDialog { DefaultExt = ".json", AddExtension = true, FileName = name, Filter = T("CalJsonFilter") };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    private Task SaveDocumentAsync<TValue>(string path, TValue value) => RunJob("CalSaving", ct =>
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value, JsonDefaults.Options));
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
            return path;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }, saved => Status("CalSaved", saved));

    private void Status(string key, params object[] arguments)
    {
        _status = key;
        _statusArgs = arguments;
        StatusText.Text = T(key, arguments);
    }

    private void Error(string key, Exception exception) => Status(key, new CalibrationMessage(exception.GetBaseException().Message));

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _job?.Cancel();
        _previewWork?.Cancel();
        Status("CalCancelling");
        Refresh();
    }

    private async Task RunJob<TValue>(string status, Func<CancellationToken, TValue> operation, Action<TValue> completed)
    {
        if (Busy) return;
        _previewWork?.Cancel();
        using var cts = new CancellationTokenSource();
        _job = cts;
        Progress.Value = 0;
        Progress.IsIndeterminate = status != "CalDetecting";
        Status(status);
        Refresh();
        try
        {
            await _previewTask;
            cts.Token.ThrowIfCancellationRequested();
            var task = Task.Run(() => operation(cts.Token), cts.Token);
            _jobTask = task;
            var result = await task;
            if (!_closing && !cts.IsCancellationRequested) completed(result);
            else if (!_closing) Status("CalCancelled");
        }
        catch (OperationCanceledException) { if (!_closing) Status("CalCancelled"); }
        catch (Exception ex)
        {
            if (_solving) _solveError = ex.GetBaseException().Message;
            if (!_closing) Error("CalOperationFailed", ex);
        }
        finally
        {
            _job = null;
            Progress.IsIndeterminate = false;
            if (!_closing) { Refresh(); UpdateReview(); QueuePreview(); }
        }
    }

    private sealed record Detection(BoardObservation? Observation, BoardOrientation Orientation, bool Confirmed,
        string Error, CalibrationReferenceState ReferenceState, CalibrationReference? Reference);
}

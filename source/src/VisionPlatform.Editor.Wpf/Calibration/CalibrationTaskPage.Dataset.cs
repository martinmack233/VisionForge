using System.IO;
using System.Windows;
using System.Windows.Controls;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Imaging;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private CameraMount Mount => MountSelection.SelectedItem is Choice<CameraMount> item ? item.Value : CameraMount.EyeToHand;
    private CameraCalibrationResource? _currentIntrinsicResult;
    private string? _intrinsicSourceKey;
    private string? _wrongIntrinsicFile;
    private string? _datasetRoot;
    private int _otherJsonCount;
    private BoardDetectionOptions? _suggestedBoard;
    private bool _conventionEdited;
    private bool _usingMemoryIntrinsics;
    private bool HasUnknownFeedback => EffectiveSamples.Any(s => s.Pair is { BaseFromEnd: not null, Provenance: RobotPoseProvenance.Unknown } &&
        s.MatchedManualPose?.CartesianInput is null);
    private bool PoseSourceUnknown(Sample sample) => sample.Pair?.Provenance == RobotPoseProvenance.Unknown &&
        sample.MatchedManualPose?.SettledConfirmed != true && (sample.MatchedManualPose?.CartesianInput is not null || LegacyFeedbackConfirmed.IsChecked != true);
    private bool IsDiagnosticOnly(IEnumerable<Sample> rows) => rows.Any(s => s.Pair?.Provenance switch
    {
        RobotPoseProvenance.Target or RobotPoseProvenance.Unverified => true,
        RobotPoseProvenance.Unknown => PoseSourceUnknown(s),
        _ => false
    });

    internal event Action<CameraCalibrationResource>? ContinueWithIntrinsics;
    private void ContinueExtrinsics_Click(object sender, RoutedEventArgs e)
    {
        if (!Busy && _intrinsicFit is { } fit) ContinueWithIntrinsics?.Invoke(fit.Calibration);
    }

    internal void UseIntrinsicResult(CameraCalibrationResource value)
    {
        if (Busy) return;
        _currentIntrinsicResult = value;
        ApplyIntrinsics(value, reference: null, "CalIntrinsicThisResult");
        if (!IsPlane) Step(PairTab, true);
    }

    private void ApplyIntrinsics(CameraCalibrationResource value, CalibrationReference? reference, string source)
    {
        var geometryChanged = _intrinsics?.GeometryId != value.GeometryId;
        if (_intrinsics is null && _samples.Count == 0 && !_boardEdited && value.Board is { } board)
            SetBoard(board, board.SquareSize, board.SquareSize);
        _intrinsics = value;
        _intrinsicReference = reference;
        _intrinsicPath = reference?.Path;
        _intrinsicFingerprint = value.GeometryId;
        _intrinsicSourceKey = source;
        _usingMemoryIntrinsics = reference is null;
        _wrongIntrinsicFile = null;
        _inputIssues.RemoveAll(i => i.Code == "intrinsics_reference");
        if (geometryChanged)
        {
            _changing = true;
            try { GeometryConfirmed.IsChecked = false; PlaneFullGeometry.IsChecked = false; }
            finally { _changing = false; }
            ResetPlaneResult();
            // The raw detected image points survive changes to K/distortion if the image size still matches.
            foreach (var row in _samples.Where(s => s.Observation is null ||
                s.Observation.Width != value.Width || s.Observation.Height != value.Height))
                row.Reset(preserveReview: true);
            Invalidate(false);
        }
        else Refresh();
        Status("CalIntrinsicsChanged");
    }

    private IReadOnlyList<(string File, string Label, string? Hash)> ProjectIntrinsicCandidates()
    {
        if (_projectSession is not { IsBusy: false } session) return [];
        return session.Nodes.Where(n => n.TypeId == "LoadCameraCalibration" && n.Parameters.TryGetProperty("Path", out var path) &&
                path.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(path.GetString()))
            .Select(n =>
            {
                var file = ProjectStore.ResolveResourcePath(session.ResourceRoot, n.Parameters.GetProperty("Path").GetString()!);
                var hash = n.Parameters.TryGetProperty("ExpectedSha256", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? value.GetString() : null;
                return (File: file, Label: $"{n.Name} · {file}", Hash: hash);
            }).Where(n => File.Exists(n.File)).DistinctBy(n => (n.File.ToUpperInvariant(), n.Hash)).ToArray();
    }

    internal async void OfferProjectIntrinsics()
    {
        if (Busy || _intrinsics is not null) return;
        var candidates = ProjectIntrinsicCandidates();
        if (candidates.Count == 1)
        {
            var item = candidates[0];
            await LoadIntrinsicsAsync(item.File, item.Hash, "CalIntrinsicProject");
        }
        else Refresh();
    }

    private async void ProjectIntrinsics_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        var candidates = ProjectIntrinsicCandidates();
        var choice = PickCandidate(candidates.Select(c => c.Label).ToArray(), "CalFromProject");
        if (choice >= 0) await LoadIntrinsicsAsync(candidates[choice].File, candidates[choice].Hash, "CalIntrinsicProject");
    }

    private async void Directory_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        if (BrowseFolder("CalChooseDataset", _datasetRoot) is { } path) await ImportDatasetAsync(path);
    }

    internal async Task ImportDatasetAsync(string path)
    {
        if (Busy) return;
        CalibrationDataset? scan = null;
        await RunJob("CalLoading", ct => CalibrationDataset.Scan(path, ct), result => scan = result);
        if (scan is null) return;
        if (_external && scan.Tasks.Length > 0 &&
            Ask(T(_samples.Count > 0 ? "CalDatasetReplaceWithTask" : "CalDatasetRestoreTask"), T("CalChooseDataset"), MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            var task = PickCandidate(scan.Tasks, "CalChooseDataset");
            if (task >= 0) { await OpenTaskAsync(scan.Tasks[task]); return; }
        }
        if (scan.Images.Length > 0) await AddSamplesAsync(scan.Images);
        _datasetRoot = path;
        _otherJsonCount = scan.OtherJson.Length;
        if (_external)
        {
            var p = IsPlane && scan.RobotPoses.Length > 1 ? -1 : PickCandidate(scan.RobotPoses, "CalImportPoses");
            if (p >= 0) await ImportPoseDocumentAsync(scan.RobotPoses[p]);
            if (_intrinsics is null)
            {
                var i = PickCandidate(scan.Intrinsics, "CalLoadIntrinsics");
                if (i >= 0) await LoadIntrinsicsAsync(scan.Intrinsics[i]);
            }
            if (_intrinsics is null) Step(SetupTab, true);
            else Step(PairTab, true);
        }
        Refresh();
        Status("CalDatasetLoaded", scan.Images.Length, scan.OtherJson.Length);
    }

    private int PickCandidate(IReadOnlyList<string> options, string title, string prompt = "CalChooseCandidate")
    {
        if (options.Count <= 1) return options.Count - 1;
        var list = new ListBox { ItemsSource = options, MaxHeight = 240, Margin = new(0, 6, 0, 8) };
        var accept = new Button { Content = T("CalConfirmSelection"), IsDefault = true, IsEnabled = false };
        list.SelectionChanged += (_, _) => accept.IsEnabled = list.SelectedIndex >= 0;
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(new Button { Content = T("Cancel"), IsCancel = true });
        buttons.Children.Add(accept);
        var panel = new StackPanel { Margin = new(14) };
        panel.Children.Add(new TextBlock { Text = T(prompt), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(list);
        panel.Children.Add(buttons);
        var dialog = new Window { Title = T(title), Width = 650, SizeToContent = SizeToContent.Height, Content = panel,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "StudioBackground");
        accept.Click += (_, _) => dialog.DialogResult = true;
        Themes.ThemeResources.ShowToolWindow(this, dialog);
        return dialog.DialogResult == true ? list.SelectedIndex : -1;
    }

    private bool IsOutOfTolerance(Sample row) => _externalFit?.Views.Any(v => v.Image == row.SolveName &&
        (v.ReprojectionRmsPixels > _externalFit.Limits.ReprojectionPixels ||
         v.TranslationErrorMm > _externalFit.Limits.TranslationMillimetres || v.RotationErrorDegrees > _externalFit.Limits.RotationDegrees)) == true;

    private void FocusProblem_Click(object sender, RoutedEventArgs e)
    {
        if (sender == PoseFileShortcut)
        {
            if (_wrongIntrinsicFile is { } path) _ = ImportPoseDocumentAsync(path);
            return;
        }
        if (sender is Button { Tag: string id } && int.TryParse(id, out var filter)) FocusSamples(filter);
    }

    private void FocusSamples(int filter)
    {
        SampleFilter.SelectedValue = filter;
        _view.Refresh();
        if (SampleList.Items.Count > 0)
        {
            SampleList.SelectedIndex = 0;
            SampleList.ScrollIntoView(SampleList.SelectedItem);
        }
        if (filter > 0) Step(ReviewTab);
        UpdateReview();
    }

    private void RefreshDatasetSummary()
    {
        var rows = EffectiveSamples;
        var paired = rows.Count(s => s.Pair?.BaseFromEnd is not null);
        var failed = rows.Count(s => s.Detected && s.Observation?.Found != true);
        var ambiguous = rows.Count(s => s.Observation?.Found == true && !s.Confirmed);
        var outOfTolerance = rows.Count(IsOutOfTolerance);
        var issues = rows.Count(s => s.ReferenceState != CalibrationReferenceState.Matched || s.Detected && s.Observation?.Found != true || _external &&
            (s.Pair?.BaseFromEnd is null || s.Observation?.Found == true && !s.Confirmed || IsOutOfTolerance(s)));
        DatasetActions.Visibility = Show(_samples.Count > 0 && (_external || issues != 0));
        AllPhotosLink.Content = issues == 0 ? T("CalDatasetPhotos", _samples.Count) : T("CalDatasetIssueCount", _samples.Count, issues);
        PairedLink.Visibility = Show(_external && paired != 0);
        PairedLink.Content = T("CalDatasetPaired", paired);
        UnpairedLink.Visibility = Show(_external && paired != rows.Length);
        UnpairedLink.Content = T("CalDatasetMissing", rows.Length - paired);
        FailedLink.Visibility = Show(failed != 0);
        FailedLink.Content = T("CalDatasetFailed", failed);
        OrientationLink.Visibility = Show(_external && ambiguous != 0);
        OrientationLink.Content = T("CalDatasetAmbiguous", ambiguous);
        VerifyLink.Visibility = Show(outOfTolerance != 0);
        VerifyLink.Content = T("CalDatasetOutOfTolerance", outOfTolerance);
        LegacyFeedbackConfirmed.Visibility = Show(_external && HasUnknownFeedback);
        DatasetWarnings.Text = _external && IsDiagnosticOnly(rows) ? T("CalDiagnosticPoseSource") :
            _otherJsonCount > 0 ? T("CalDatasetOtherJson", _otherJsonCount) : "";
        var folders = ProblemFolders();
        RelocateButton.IsEnabled = !Busy && (_samples.Count > 0 || folders.Length > 0);
        RelocateButton.ToolTip = folders.Length > 0 ? string.Join(Environment.NewLine, folders) : null;
        var action = folders.Length > 0 ? "CalActionRecoverFile" :
            _inputIssues.FirstOrDefault(i => i.Code is "intrinsics_reference" or "pose_reference")?.Action;
        if (action is not null)
            DatasetWarnings.Text = (T(action) + " " + DatasetWarnings.Text).TrimEnd();
        BoardSuggestion.Visibility = Show(!Busy && _suggestedBoard is not null);
        if (_suggestedBoard is { } candidate)
            BoardSuggestion.Content = T("CalDifferentBoard", BoardColumns.Text, BoardRows.Text, candidate.Columns, candidate.Rows);
    }

    private static BoardDetectionOptions? FindBoardSuggestion(BoardDetectionOptions board, string[] failedPaths, CancellationToken ct)
    {
        if (board.Kind != CalibrationBoardKind.Chessboard || failedPaths.Length < 3) return null;
        var candidates = new[] { (9, 6), (11, 8), (8, 6), (7, 6) }
            .Where(size => size != (board.Columns, board.Rows) && size != (board.Rows, board.Columns))
            .Select(size => board with { Columns = size.Item1, Rows = size.Item2 }).ToArray();
        var matches = new int[candidates.Length];
        foreach (var path in failedPaths.Take(6))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var image = ImageFile.Load(path);
                for (var i = 0; i < candidates.Length; i++)
                    if (CameraCalibrationSolver.Detect(image, candidates[i], ct).Found) matches[i]++;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or OpenCvSharp.OpenCVException) { }
        }
        var supported = candidates.Where((_, i) => matches[i] >= 3).ToArray();
        return supported.Length == 1 ? supported[0] : null;
    }

    private async void ApplyBoardSuggestion_Click(object sender, RoutedEventArgs e)
    {
        if (_suggestedBoard is not { } board || Busy) return;
        SetBoard(board, Number(NominalPitch.Text, board.SquareSize), Number(MeasuredPitch.Text, board.SquareSize));
        BoardChanged();
        await DetectAsync();
    }
}

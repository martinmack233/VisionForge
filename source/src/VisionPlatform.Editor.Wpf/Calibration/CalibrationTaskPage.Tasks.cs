using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private CalibrationReference? _intrinsicReference, _poseReference;
    private RobotPoseConvention? _appliedConvention;
    private string? _poseConventionSource, _intrinsicFingerprint, _solveError;
    private readonly List<CalibrationIssue> _inputIssues = [];
    private bool _solving;
    private Func<CalibrationManualPose?>? _devicePose;
    internal Func<string, string?, MessageBoxResult>? Confirm { get; set; }

    private MessageBoxResult Ask(string message, string title, MessageBoxButton buttons) =>
        Confirm?.Invoke(message, title) ?? MessageBox.Show(Window.GetWindow(this), message, title, buttons,
            MessageBoxImage.Question, buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.Cancel);

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new CalibrationSamplesWindow(_samples.Select(s => s.Path), PickPhotos);
        VisionPlatform.Editor.Wpf.Themes.ThemeResources.ShowToolWindow(this, dialog);
        if (dialog.ConfirmedPaths is { } paths) await ApplySampleSelectionAsync(paths);
    }

    private static string[] PickPhotos(Window owner)
    {
        var dialog = new OpenFileDialog { Multiselect = true, CheckFileExists = true, Filter = T("CalImageFilter"), Title = T("CalSelectSamples") };
        return dialog.ShowDialog(owner) == true ? dialog.FileNames : [];
    }

    internal Task<bool> AddCapturedAsync(string path, CalibrationCaptureSource source) => AddSamplesAsync([path], false, source);
    internal void UseDevicePose(Func<CalibrationManualPose?> pose) => _devicePose = pose;

    internal Task<bool> AddSamplesAsync(string[] paths, bool replace = false, CalibrationCaptureSource? capture = null) =>
        ApplySampleSelectionAsync(replace ? paths : _samples.Select(s => s.Path).Concat(paths), capture);

    internal async Task<bool> ApplySampleSelectionAsync(IEnumerable<string> selectedPaths, CalibrationCaptureSource? capture = null)
    {
        if (Busy) return false;
        var selected = selectedPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length > 120) { Status("CalTooManySamples"); return false; }
        var paths = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        var prior = _samples.Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (prior.SetEquals(paths)) return false;

        var retained = _samples.Where(s => paths.Contains(s.Path)).ToArray();
        var added = selected.Where(path => !prior.Contains(path)).ToArray();
        var previous = Selected;
        var committed = false;
        await RunJob("CalLoading", ct => added.Select(path => CalibrationReference.Read(path, ct)).ToArray(), references =>
        {
            var hashes = retained.Select(s => s.Reference?.Sha256).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var accepted = _external ? references : references.Where(r => hashes.Add(r.Sha256)).ToArray();
            var ignored = references.Length - accepted.Length;
            if (ignored > 0 && accepted.Length == 0 && retained.Length == _samples.Count)
            {
                Status("CalIdenticalPhotos", selected.Length, _samples.Count, ignored);
                return;
            }
            _changing = true;
            try
            {
                foreach (var row in _samples.Where(s => !paths.Contains(s.Path)).ToArray()) _samples.Remove(row);
                foreach (var reference in accepted)
                    _samples.Add(new(reference.Path, false) { Reference = reference, Capture = capture, RequiresPose = _external });
                if (previous is not null && retained.Contains(previous)) SampleList.SelectedItem = previous;
                else if (SampleList.Items.Count > 0) SampleList.SelectedIndex = 0;
            }
            finally { _changing = false; }
            _exclusionUndo = [];
            _undoTimer.Stop();
            UndoNotice.Visibility = Visibility.Collapsed;
            ClearSampleIssues();
            _suggestedBoard = null;
            ResetResolution(keepSelection: true);
            AssignPoses();
            Invalidate(false);
            committed = true;
            if (ignored > 0) Status("CalIdenticalPhotos", selected.Length, _samples.Count, ignored);
            else Status("CalSamplesApplied", _samples.Count);
        });
        return committed;
    }

    private void ClearSampleIssues() => _inputIssues.RemoveAll(issue => issue.Photo is not null);

    private async void PortableTask_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || IsPlane || _samples.Count == 0) return;
        var picker = new OpenFolderDialog { Title = T("CalPortableTip") };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            await SaveTaskAsync(Path.Combine(picker.FolderName, $"Calibration-{DateTime.Now:yyyyMMdd-HHmmss}"), portable: true);
    }

    private async void RestoreTask_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || IsPlane || ChooseJson("CalOpenTask") is not { } path) return;
        if ((_samples.Count > 0 || _intrinsics is not null || _poses is not null) &&
            Ask(T("CalDatasetReplaceWithTask"), T("CalOpenTask"), MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await OpenTaskAsync(path);
    }

    internal async Task SaveTaskAsync(string path, bool portable = false)
    {
        BoardDetectionOptions board;
        try { board = ReadBoard(); }
        catch (Exception ex) { Error("CalInvalid", ex); return; }
        var rows = _samples.Select(s => (s.Path, s.Reference, s.Group, s.Orientation, s.Confirmed, s.Exclusion, s.Capture, s.ManualPose, s.RequireExplicitPairing, s.Excluded)).ToArray();
        var limits = ReadLimits();
        var conditions = CaptureConditions();
        var convention = _external ? ReadConvention() : null;
        var offsetInput = _external ? _offsetEditor.Read(showError: false) : null;
        var toolOffset = _external && (UseTcpOffset.IsChecked == true || offsetInput is not null)
            ? new CalibrationToolOffset(UseTcpOffset.IsChecked == true, OffsetTcpFrame.Text.Trim(), offsetInput) : null;
        var poseFileConvention = _poseFileConvention;
        var source = _poseConventionSource;
        var intrinsics = _intrinsicReference;
        var memoryIntrinsics = _usingMemoryIntrinsics ? _intrinsics : null;
        var poses = _poseReference;
        var geometry = RecordedValue(GeometryNotes);
        var confirmed = GeometryIsConfirmed;
        var fingerprint = _intrinsicFingerprint;
        var mount = Mount;
        var legacyFeedback = LegacyFeedbackConfirmed.IsChecked == true;
        var nominal = Number(NominalPitch.Text, board.SquareSize);
        var measured = Number(MeasuredPitch.Text, board.SquareSize);
        await RunJob("CalSaving", ct =>
        {
            var samples = rows.Select(s => new CalibrationTaskSample(s.Reference ?? CalibrationReference.Read(s.Path, ct),
                s.Group, s.Orientation, s.Confirmed, s.Exclusion, s.Capture, s.ManualPose, s.RequireExplicitPairing, s.Excluded)).ToArray();
            var task = new CalibrationTaskDocument(1, Mode, board, nominal, measured, conditions, samples,
                intrinsics, fingerprint, poses, convention, source, limits, geometry, confirmed, mount, legacyFeedback)
            { ToolOffset = toolOffset, PoseFileConvention = poseFileConvention };
            if (portable) CalibrationTaskStore.SavePortable(path, task, memoryIntrinsics, ct);
            else CalibrationTaskStore.Save(path, task, ct);
            return task;
        }, task =>
        {
            for (var i = 0; i < _samples.Count; i++) _samples[i].Reference = task.Samples[i].Image;
            Status(portable ? "CalPortableSaved" : "CalSaved", path);
        });
    }

    internal Task OpenTaskAsync(string path) => RunJob("CalLoading", ct =>
        ReadTask(CalibrationTaskStore.Load(path, ct), ct), restored =>
        {
            _datasetRoot = Path.GetDirectoryName(Path.GetFullPath(path));
            _scaraContinuationDraft = null;
            _lastScaraContinuation = null;
            ApplyTask(restored);
        });

    private CalibrationTaskMode Mode => _external ? CalibrationTaskMode.EyeToHand : CalibrationTaskMode.Intrinsics;

    private RestoredTask ReadTask(CalibrationTaskDocument task, CancellationToken ct)
    {
        if (task.Mode != Mode) throw new ArgumentException(T("CalTaskModeMismatch"));
        var references = task.Samples.Select(s => s.Image.Check(ct)).ToArray();
        var inputs = CheckInputs(task.Intrinsics, task.IntrinsicsFingerprint, task.Poses, task.PoseFileConvention ?? task.Convention, ct);
        return new(task, references, inputs);
    }

    private void ApplyTask(RestoredTask restored)
    {
        var task = restored.Task;
        _changing = true;
        try
        {
            _fixture = null;
            _exampleFields.Clear();
            _manualGroups = _external && task.Samples.Any(s => s.Group == CalibrationGroup.Validation);
            _inputIssues.Clear();
            _otherJsonCount = 0;
            _suggestedBoard = null;
            ApplyInputs(restored.Inputs);
            SetBoard(task.Board, task.NominalPitch, task.MeasuredPitch);
            CameraName.Text = task.Conditions.Camera; LensName.Text = task.Conditions.Lens; CaptureNotes.Text = task.Conditions.CaptureNotes;
            _intrinsicReference = task.Intrinsics; _intrinsicPath = task.Intrinsics?.Path;
            _intrinsicFingerprint = task.IntrinsicsFingerprint;
            _intrinsicSourceKey = "CalIntrinsicFile";
            _usingMemoryIntrinsics = false;
            _wrongIntrinsicFile = null;
            MountSelection.SelectedValue = task.Mount;
            LegacyFeedbackConfirmed.IsChecked = task.LegacyFeedbackConfirmed;
            _poseReference = task.Poses; _posePath = task.Poses?.Path;
            _appliedConvention = task.Convention;
            _poseFileConvention = task.Poses is null ? null : task.PoseFileConvention ?? task.Convention;
            _poseConventionSource = task.ConventionSource;
            if (task.Convention is { } convention) SetConvention(convention);
            UseTcpOffset.IsChecked = task.ToolOffset?.Enabled == true;
            OffsetTcpFrame.Text = task.ToolOffset?.TcpFrame ?? "tcp";
            _offsetEditor.SetValues(task.ToolOffset?.CartesianInput);
            _lastManualPoseFormat = null;
            ShowPoseMetadataFields([]);
            GeometryNotes.Text = task.GeometryNotes;
            GeometryNotesExpander.IsExpanded = false;
            GeometryConfirmed.IsChecked = task.GeometryConfirmed && _intrinsics is not null;
            MaxPixels.Text = Invariant(task.Limits.ReprojectionPixels); MaxMm.Text = Invariant(task.Limits.TranslationMillimetres);
            MaxDegrees.Text = Invariant(task.Limits.RotationDegrees);
            _samples.Clear();
            for (var i = 0; i < task.Samples.Length; i++)
            {
                var row = task.Samples[i];
                _samples.Add(new(row.Image.Path, false) { Reference = row.Image, ReferenceState = restored.References[i], RequiresPose = _external,
                    Group = row.Group, Orientation = row.Orientation, Confirmed = row.OrientationConfirmed,
                    Excluded = row.Excluded ?? row.Exclusion.Length > 0, Exclusion = row.Exclusion, Capture = row.Capture,
                    ManualPose = row.ManualPose is { ConventionSource: "manual_cartesian" } legacy
                        ? legacy with { SettledConfirmed = false, Provenance = RobotPoseProvenance.Unknown } : row.ManualPose,
                    RequireExplicitPairing = row.RequireExplicitPairing });
            }
            SampleFilter.SelectedValue = 0;
            SampleList.SelectedIndex = 0;
        }
        finally { _changing = false; }
        AssignPoses();
        ResetResolution();
        _planeInputs.Clear();
        SelectNextPlaneGroup();
        ResetPlaneResult();
        ShowCalibrationMode();
        Invalidate(false);
        ShowInputStatus(restored.Inputs);
    }

    private async void Relocate_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        // Missing source drives cannot be selected with a folder picker. Offer the recorded
        // directories, including JSON files kept separately from the photos.
        var folders = ProblemFolders();
        string? old;
        if (folders.Length > 0)
        {
            var index = PickCandidate(folders, "CalOldFolder", "CalRepairFolderHint");
            if (index < 0) return;
            old = folders[index];
        }
        else
        {
            if (_samples.Count == 0) return;
            old = BrowseFolder("CalOldFolder", Path.GetDirectoryName((Selected ?? _samples[0]).Path));
        }
        if (old is null) return;
        var replacement = BrowseFolder("CalNewFolderFor", null, old);
        if (replacement is not null) await RelocateSamplesAsync(old, replacement, repairOnly: folders.Length > 0);
    }

    private async void RefreshPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || Selected is not { ReferenceState: CalibrationReferenceState.Changed } sample) return;
        if (Ask(T("CalReadChangedPhotoConfirm", sample.Name), T("CalReadChangedPhoto"), MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await RunJob("CalLoading", ct => CalibrationReference.Read(sample.Path, ct), reference =>
        {
            if (_samples.Any(other => other != sample && reference.Sha256 == other.Reference?.Sha256))
            { Status("CalDuplicateImage"); return; }
            sample.Reference = reference;
            sample.ReferenceState = CalibrationReferenceState.Matched;
            sample.Size = null;
            sample.ManualPose = null;
            sample.Capture = null;
            sample.RequireExplicitPairing = true;
            sample.SetPair(null);
            sample.Reset();
            RefreshResolution();
            Invalidate(false);
            Status("CalDetectStale");
        });
    }

    internal Task RelocateSamplesAsync(string oldFolder, string newFolder, bool repairOnly = false)
    {
        if (Busy) return Task.CompletedTask;
        oldFolder = Path.GetFullPath(oldFolder);
        newFolder = Path.GetFullPath(newFolder);
        var photos = _samples.Select(s => (Row: s, s.Path, s.Reference, s.ReferenceState)).ToArray();
        var poseReference = _poseReference;
        var intrinsicReference = _intrinsicReference;
        var convention = _poseFileConvention;
        var fingerprint = _intrinsicFingerprint;
        var memoryIntrinsics = _usingMemoryIntrinsics ? _intrinsics : null;
        var recoverIntrinsics = NeedsFileRecovery("intrinsics_reference");
        var recoverPoses = NeedsFileRecovery("pose_reference");
        string Move(string path, bool needsRecovery)
        {
            // A repair targets one broken directory, not valid siblings or nested folders.
            if (repairOnly && (!needsRecovery || !string.Equals(Path.GetDirectoryName(path), oldFolder, StringComparison.OrdinalIgnoreCase))) return path;
            var relative = Path.GetRelativePath(oldFolder, path);
            return Path.IsPathFullyQualified(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : Path.GetFullPath(relative, newFolder);
        }
        CalibrationReference? MoveRef(CalibrationReference? reference, bool needsRecovery) =>
            reference is null ? null : reference with { Path = Move(reference.Path, needsRecovery) };
        return RunJob("CalLoading", ct =>
        {
            var destinations = photos.Select(s => Move(s.Path, s.ReferenceState != CalibrationReferenceState.Matched)).ToArray();
            if (destinations.Distinct(StringComparer.OrdinalIgnoreCase).Count() != destinations.Length)
                throw new InvalidDataException(T("CalRelocateCollision"));
            var relocated = photos.Zip(destinations, (s, destination) =>
            {
                var reference = s.Reference ?? CalibrationReference.Read(s.Path, ct);
                var moved = reference with { Path = destination };
                return (s.Row, Ref: moved, State: moved.Check(ct));
            }).ToArray();
            var intr = MoveRef(intrinsicReference, recoverIntrinsics);
            var pose = MoveRef(poseReference, recoverPoses);
            var inputs = CheckInputs(intr, fingerprint, pose, convention, ct, memoryIntrinsics);
            return (relocated, intr, pose, inputs);
        }, result =>
        {
            foreach (var (row, reference, state) in result.relocated)
            {
                row.SetPath(reference.Path);
                row.Reference = reference;
                if (state != CalibrationReferenceState.Matched || row.ReferenceState != CalibrationReferenceState.Matched)
                {
                    row.Size = null;
                    row.Reset(preserveReview: true);
                }
                row.ReferenceState = state;
                row.LanguageChanged();
            }
            _intrinsicReference = result.intr;
            _intrinsicPath = result.intr?.Path;
            _poseReference = result.pose;
            _posePath = result.pose?.Path;
            if (result.inputs.Poses is not null)
                _inputIssues.RemoveAll(i => i.Code == "pose_import" &&
                    string.Equals(i.PoseRecord, poseReference?.Path, StringComparison.OrdinalIgnoreCase));
            ApplyInputs(result.inputs);
            _suggestedBoard = null;
            if (_external && _intrinsics is null)
            {
                _changing = true;
                GeometryConfirmed.IsChecked = false;
                _changing = false;
            }
            AssignPoses();
            ResetResolution(keepSelection: true);
            Invalidate(false);
            ShowInputStatus(result.inputs);
        });
    }

    private string? BrowseFolder(string title, string? folder, params object[] args)
    {
        var dialog = new OpenFolderDialog { Title = T(title, args), InitialDirectory = folder ?? "" };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
    }

    private void SetConvention(RobotPoseConvention value)
    {
        Direction.SelectedValue = value.Direction; LengthUnit.SelectedValue = value.Unit;
        BaseFrame.Text = value.BaseFrame; EndKind.SelectedValue = value.EndKind; EndFrame.Text = value.EndFrame;
    }

    private static string Invariant(double number) => number.ToString("R", CultureInfo.InvariantCulture);
    private HandEyeLimits ReadLimits() => new(Number(MaxPixels.Text, double.NaN), Number(MaxMm.Text, double.NaN), Number(MaxDegrees.Text, double.NaN));
    private sealed record RestoredTask(CalibrationTaskDocument Task, CalibrationReferenceState[] References, CheckedInputs Inputs);
}

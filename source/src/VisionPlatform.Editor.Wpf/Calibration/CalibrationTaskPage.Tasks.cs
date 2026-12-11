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
            _changing = true;
            try
            {
                foreach (var row in _samples.Where(s => !paths.Contains(s.Path)).ToArray()) _samples.Remove(row);
                foreach (var reference in references)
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
            Status("CalSamplesApplied", _samples.Count);
        });
        return committed;
    }

    private void ClearSampleIssues() => _inputIssues.RemoveAll(issue => issue.Photo is not null);

    internal async Task SaveTaskAsync(string path)
    {
        BoardDetectionOptions board;
        try { board = ReadBoard(); }
        catch (Exception ex) { Error("CalInvalid", ex); return; }
        var rows = _samples.Select(s => (s.Path, s.Reference, s.Group, s.Orientation, s.Confirmed, s.Exclusion, s.Capture, s.ManualPose, s.RequireExplicitPairing, s.Excluded)).ToArray();
        var limits = ReadLimits();
        var conditions = new CameraCaptureConditions(CameraName.Text.Trim(), LensName.Text.Trim(), CaptureNotes.Text.Trim());
        var convention = _external ? ReadConvention() : null;
        var offsetInput = _external ? _offsetEditor.Read(showError: false) : null;
        var toolOffset = _external && (UseTcpOffset.IsChecked == true || offsetInput is not null)
            ? new CalibrationToolOffset(UseTcpOffset.IsChecked == true, OffsetTcpFrame.Text.Trim(), offsetInput) : null;
        var poseFileConvention = _poseFileConvention;
        var source = _poseConventionSource;
        var intrinsics = _intrinsicReference;
        var poses = _poseReference;
        var geometry = GeometryNotes.Text.Trim();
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
            CalibrationTaskStore.Save(path, task, ct);
            return task;
        }, task =>
        {
            for (var i = 0; i < _samples.Count; i++) _samples[i].Reference = task.Samples[i].Image;
            Status("CalSaved", path);
        });
    }

    internal Task OpenTaskAsync(string path) => RunJob("CalLoading", ct =>
        ReadTask(CalibrationTaskStore.Load(path, ct), ct), ApplyTask);

    private CalibrationTaskMode Mode => _external ? CalibrationTaskMode.EyeToHand : CalibrationTaskMode.Intrinsics;

    private RestoredTask ReadTask(CalibrationTaskDocument task, CancellationToken ct)
    {
        if (task.Mode != Mode) throw new ArgumentException(T("CalTaskModeMismatch"));
        var references = task.Samples.Select(s => s.Image.Check(ct)).ToArray();
        var problems = new List<CalibrationIssue>();
        CameraCalibrationResource? intrinsic = null;
        if (task.Intrinsics is { } i)
        {
            var state = i.Check(ct);
            if (state == CalibrationReferenceState.Matched)
            {
                intrinsic = CameraCalibrationStore.Load(i.Path, ct, i.Sha256);
                if (intrinsic.GeometryId != task.IntrinsicsFingerprint)
                {
                    intrinsic = null;
                    state = CalibrationReferenceState.Changed;
                }
            }
            if (state != CalibrationReferenceState.Matched)
                problems.Add(new("intrinsics_reference", null, null, $"{i.Path}: {state}", "same intrinsics fingerprint", "CalActionIntrinsics"));
        }
        IReadOnlyDictionary<string, RobotPoseEntry>? poses = null;
        if (task.Poses is { } p && (task.PoseFileConvention ?? task.Convention) is { } convention)
        {
            var state = p.Check(ct);
            if (state == CalibrationReferenceState.Matched)
            {
                try { poses = RobotPoseFile.Load(p.Path, convention, ct); }
                catch (Exception ex) when (ex is IOException or ArgumentException or System.Text.Json.JsonException)
                { problems.Add(new("pose_reference", null, p.Path, ex.Message, "valid pose JSON", "CalActionPose")); }
            }
            else problems.Add(new("pose_reference", null, p.Path, state.ToString(), "same pose file SHA-256", "CalActionRelocate"));
        }
        return new(task, references, intrinsic, poses, problems);
    }

    private void ApplyTask(RestoredTask restored)
    {
        var task = restored.Task;
        _changing = true;
        try
        {
            _fixture = null;
            _manualGroups = _external && task.Samples.Any(s => s.Group == CalibrationGroup.Validation);
            _inputIssues.Clear();
            _inputIssues.AddRange(restored.Problems);
            SetBoard(task.Board, task.NominalPitch, task.MeasuredPitch);
            CameraName.Text = task.Conditions.Camera; LensName.Text = task.Conditions.Lens; CaptureNotes.Text = task.Conditions.CaptureNotes;
            _intrinsics = restored.Intrinsic; _intrinsicReference = task.Intrinsics; _intrinsicPath = task.Intrinsics?.Path;
            _intrinsicFingerprint = task.IntrinsicsFingerprint;
            _intrinsicSourceKey = "CalIntrinsicFile";
            _usingMemoryIntrinsics = false;
            _wrongIntrinsicFile = null;
            MountSelection.SelectedValue = task.Mount;
            LegacyFeedbackConfirmed.IsChecked = task.LegacyFeedbackConfirmed;
            _poseReference = task.Poses; _posePath = task.Poses?.Path; _poses = restored.Poses;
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
            GeometryConfirmed.IsChecked = task.GeometryConfirmed && restored.Intrinsic is not null;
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
        Invalidate(false);
        Status("CalTaskRestored", _samples.Count, _samples.Count(s => s.ReferenceState != CalibrationReferenceState.Matched), restored.Problems.Count);
    }

    private async void Relocate_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || _samples.Count == 0) return;
        var old = BrowseFolder("CalOldFolder", Path.GetDirectoryName(Selected?.Path ?? _samples[0].Path));
        if (old is null) return;
        var replacement = BrowseFolder("CalNewFolder", null);
        if (replacement is not null) await RelocateSamplesAsync(old, replacement);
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

    internal Task RelocateSamplesAsync(string oldFolder, string newFolder)
    {
        if (Busy) return Task.CompletedTask;
        oldFolder = Path.GetFullPath(oldFolder);
        newFolder = Path.GetFullPath(newFolder);
        var photos = _samples.Select(s => (Row: s, s.Path, s.Reference)).ToArray();
        var poseReference = _poseReference;
        var intrinsicReference = _intrinsicReference;
        var convention = _poseFileConvention;
        var fingerprint = _intrinsicFingerprint;
        var memoryIntrinsics = _usingMemoryIntrinsics ? _intrinsics : null;
        string Move(string path)
        {
            var relative = Path.GetRelativePath(oldFolder, path);
            return Path.IsPathFullyQualified(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : Path.GetFullPath(relative, newFolder);
        }
        CalibrationReference? MoveRef(CalibrationReference? reference) => reference is null ? null : reference with { Path = Move(reference.Path) };
        return RunJob("CalLoading", ct =>
        {
            var destinations = photos.Select(s => Move(s.Path)).ToArray();
            if (destinations.Distinct(StringComparer.OrdinalIgnoreCase).Count() != destinations.Length)
                throw new InvalidDataException(T("CalRelocateCollision"));
            var relocated = photos.Zip(destinations, (s, destination) =>
            {
                var reference = s.Reference ?? CalibrationReference.Read(s.Path, ct);
                var moved = reference with { Path = destination };
                return (s.Row, Ref: moved, State: moved.Check(ct));
            }).ToArray();
            var intr = MoveRef(intrinsicReference);
            var pose = MoveRef(poseReference);
            var calibrated = intr is null ? memoryIntrinsics : intr.Check(ct) != CalibrationReferenceState.Matched ? null : CameraCalibrationStore.Load(intr.Path, ct, intr.Sha256);
            if (calibrated?.GeometryId != fingerprint) calibrated = null;
            var poses = pose is not null && convention is not null && pose.Check(ct) == CalibrationReferenceState.Matched
                ? RobotPoseFile.Load(pose.Path, convention, ct) : null;
            return (relocated, intr, pose, calibrated, poses);
        }, result =>
        {
            foreach (var (row, reference, state) in result.relocated)
            {
                row.SetPath(reference.Path);
                row.Reference = reference;
                row.ReferenceState = state;
                if (state != CalibrationReferenceState.Matched) row.Reset(preserveReview: true);
                row.LanguageChanged();
            }
            _intrinsicReference = result.intr;
            _intrinsicPath = result.intr?.Path;
            _intrinsics = result.calibrated;
            _poseReference = result.pose;
            _posePath = result.pose?.Path;
            _poses = result.poses;
            if (_external && _intrinsics is null)
            {
                _changing = true;
                GeometryConfirmed.IsChecked = false;
                _changing = false;
            }
            AssignPoses();
            ResetResolution(keepSelection: true);
            Invalidate(false);
            Status("CalRelocatedLive", _samples.Count, _samples.Count(s => s.ReferenceState != CalibrationReferenceState.Matched));
        });
    }

    private string? BrowseFolder(string title, string? folder)
    {
        var dialog = new OpenFolderDialog { Title = T(title), InitialDirectory = folder ?? "" };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
    }

    private void SetConvention(RobotPoseConvention value)
    {
        Direction.SelectedValue = value.Direction; LengthUnit.SelectedValue = value.Unit;
        BaseFrame.Text = value.BaseFrame; EndKind.SelectedValue = value.EndKind; EndFrame.Text = value.EndFrame;
    }

    private static string Invariant(double number) => number.ToString("R", CultureInfo.InvariantCulture);
    private HandEyeLimits ReadLimits() => new(Number(MaxPixels.Text, double.NaN), Number(MaxMm.Text, double.NaN), Number(MaxDegrees.Text, double.NaN));
    private sealed record RestoredTask(CalibrationTaskDocument Task, CalibrationReferenceState[] References, CameraCalibrationResource? Intrinsic,
        IReadOnlyDictionary<string, RobotPoseEntry>? Poses, List<CalibrationIssue> Problems);
}

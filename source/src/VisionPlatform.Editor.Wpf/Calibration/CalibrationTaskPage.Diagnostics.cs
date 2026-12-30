using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    internal Func<string, MessageBoxResult>? ConfirmPoseImport { get; set; }

    private static string ConventionText(RobotPoseConvention c) =>
        $"{(c.Direction == RobotMatrixDirection.BaseFromEnd ? "base_T_end" : "end_T_base")} · {(c.Unit == CalibrationLengthUnit.Metres ? "m" : "mm")} · {c.BaseFrame} · {T("CalEnd" + c.EndKind)} · {c.EndFrame}";

    private static string PoseField(string name) => name switch
    {
        "matrix_direction" => T("CalDirection"),
        "translation_unit" => T("CalUnit"),
        "base_frame" => T("CalBase"),
        "end_kind" => T("CalEndType"),
        "end_frame" => T("CalEndFrame"),
        _ => name
    };

    private static string DescribeDifference(string difference, RobotPoseConvention file, RobotPoseConvention current)
    {
        var field = difference.Split(':', 2)[0];
        string ValueFor(RobotPoseConvention convention) => field switch
        {
            "matrix_direction" => T("CalPose" + convention.Direction),
            "translation_unit" => T("CalUnit" + convention.Unit),
            "base_frame" => convention.BaseFrame,
            "end_kind" => T("CalEnd" + convention.EndKind),
            "end_frame" => convention.EndFrame,
            _ => ""
        };
        return PoseField(field) == field ? difference : $"{PoseField(field)} · {ValueFor(file)} / {ValueFor(current)}";
    }

    internal async Task ImportPoseDocumentAsync(string file)
    {
        if (Busy) return;
        try
        {
            var current = ReadConvention();
            var (meta, reference) = await Task.Run(() => (RobotPoseFile.Inspect(file, current), CalibrationReference.Read(file)));
            if (Busy) return;
            var adopted = meta.Convention ?? current;
            var differences = meta.Convention is null ? [] : RobotPoseFile.Differences(adopted, current);
            var isPartial = meta.MissingFields is { Count: > 0 };
            var message = isPartial ? T("CalPartialPoseConfirm", string.Join(", ", meta.MissingFields!.Select(PoseField)), ConventionText(adopted)) :
                meta.Convention is null ? T("CalLegacyPoseConfirm", ConventionText(current)) :
                T("CalFilePoseConfirm", ConventionText(adopted), ConventionText(current),
                    string.Join("\n", differences.Select(difference => DescribeDifference(difference, adopted, current))));
            var needsConfirmation = meta.IsLegacy || isPartial || differences.Length != 0 && (_appliedConvention is not null || _conventionEdited);
            ShowPoseMetadataFields(meta.IsLegacy ? ["matrix_direction", "translation_unit", "base_frame", "end_kind", "end_frame"] :
                (meta.MissingFields ?? []).Concat(needsConfirmation ? differences.Select(item => item.Split(':', 2)[0]) : []));
            var confirmation = !needsConfirmation ? MessageBoxResult.Yes :
                ConfirmPoseImport?.Invoke(message) ?? Ask(message, T("CalImportPoses"), MessageBoxButton.YesNo);
            if (confirmation != MessageBoxResult.Yes) return;
            await RunJob("CalLoading", ct =>
            {
                if (reference.Check(ct) != CalibrationReferenceState.Matched)
                    throw new InvalidDataException(T("CalReferenceIssue", reference.Path));
                var values = RobotPoseFile.Load(reference.Path, adopted, ct);
                if (reference.Check(ct) != CalibrationReferenceState.Matched)
                    throw new InvalidDataException(T("CalReferenceIssue", reference.Path));
                return values;
            }, values =>
            {
                _changing = true;
                try { SetConvention(adopted); LegacyFeedbackConfirmed.IsChecked = false; }
                finally { _changing = false; }
                _posePath = reference.Path;
                _poseReference = reference;
                _appliedConvention = adopted;
                _poseFileConvention = adopted;
                _poseConventionSource = isPartial ? "operator_confirmed_partial" : meta.IsLegacy ? "operator_confirmed_legacy" : "file_metadata";
                _poses = values;
                _wrongIntrinsicFile = null;
                _inputIssues.RemoveAll(i => i.Code is "pose_reference" or "pose_import");
                AssignPoses();
                Invalidate(false);
                var unmatched = values.Keys.Count(name => !_samples.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
                Status("CalPoseLoaded", _samples.Count(s => s.Pair?.BaseFromEnd is not null), _samples.Count, unmatched);
            });
        }
        catch (Exception ex)
        {
            _inputIssues.Add(new("pose_import", null, file, ex.Message, "valid versioned pose file", "CalActionPose"));
            Error("CalFileError", ex); Refresh();
        }
    }

    private void BindPose_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || Selected is not { } sample) { Status("CalSelectSample"); return; }
        try
        {
            var convention = ReadConvention();
            convention.Validate();
            var options = ((CanUseFilePoses(convention) ? _poses?.Values : null) ?? Array.Empty<RobotPoseEntry>())
                .Where(row => row.BaseFromEnd is not null && !row.ToolConflict)
                .Select(row => new PoseChoice($"{row.Image} · {row.Time?.ToString("O") ?? "—"}", row.Image, ImportedPose(row, convention)))
                .ToList();
            var fromRobot = _devicePose?.Invoke();
            var liveConflict = fromRobot is not null && (!ManualFramesMatch(fromRobot, convention) || !ManualToolMatches(fromRobot, convention));
            if (fromRobot is not null && !liveConflict)
                options.Add(new(fromRobot.Source, null, fromRobot));
            var liveIssue = liveConflict ? T("CalLivePoseFrameConflict", fromRobot!.EndFrame ?? "—", convention.EndFrame) : null;
            var initial = -1;
            if (sample.ManualPose is { CartesianInput: null } manual && ManualFramesMatch(manual, convention) &&
                ManualToolMatches(manual, convention))
            {
                initial = options.FindIndex(option => SamePose(option.Pose, manual));
                if (initial < 0)
                {
                    initial = options.Count;
                    options.Add(new(T("CalCurrentPose", manual.Source), null, manual));
                }
            }
            else if (!sample.Duplicate && sample.ManualPose?.CartesianInput is null)
            {
                var matching = options.Where(option => string.Equals(option.Image, sample.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matching.Length == 1) initial = options.IndexOf(matching[0]);
            }
            if (options.Count == 0) { EnterManualPose(sample, convention, liveIssue); return; }
            var picker = new ComboBox { ItemsSource = options, DisplayMemberPath = nameof(PoseChoice.Label), SelectedIndex = initial, Margin = new(0, 4, 0, 8) };
            AutomationProperties.SetAutomationId(picker, "CalibrationPosePicker");
            var panel = new StackPanel { Margin = new(13) };
            panel.Children.Add(new TextBlock { Text = T("CalBindPoseCheck", sample.Name, sample.Capture?.Frame.Timestamp.ToString("O") ?? "—", ConventionText(convention)), TextWrapping = TextWrapping.Wrap });
            if (liveIssue is not null) panel.Children.Add(new TextBlock { Text = liveIssue, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = T("CalPickPoseRequired"), ToolTip = T("CalTipMatrix"), Margin = new(0, 8, 0, 0) });
            panel.Children.Add(picker);
            var confirmed = new CheckBox { IsChecked = (picker.SelectedItem as PoseChoice)?.Pose.SettledConfirmed == true, Margin = new(0, 5, 0, 10) };
            AutomationProperties.SetAutomationId(confirmed, "CalibrationConfirmSettled");
            panel.Children.Add(confirmed);
            var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = new Button { Content = T("Cancel"), IsCancel = true };
            var enterManually = new Button { Content = T("CalManualPose") };
            AutomationProperties.SetAutomationId(enterManually, "CalibrationChooseManualPose");
            var button = new Button { Content = T("CalBindPose"), IsDefault = true };
            button.SetResourceReference(StyleProperty, "StudioPrimaryButton");
            AutomationProperties.SetAutomationId(button, "CalibrationConfirmPoseBinding");
            buttons.Children.Add(enterManually); buttons.Children.Add(cancel); buttons.Children.Add(button); panel.Children.Add(buttons);
            void RefreshPicker()
            {
                var pose = (picker.SelectedItem as PoseChoice)?.Pose;
                var requiresReview = sample.Capture is not null || pose?.ConventionSource == "ros2_tf";
                confirmed.Visibility = Show(pose is not null && (requiresReview ||
                    pose.Provenance == RobotPoseProvenance.Unknown && LegacyFeedbackConfirmed.IsChecked != true));
                confirmed.Content = T("CalSettledCheck") + (requiresReview ? " *" : "");
                button.IsEnabled = picker.SelectedItem is PoseChoice && (!requiresReview || confirmed.IsChecked == true);
            }
            Watch(confirmed, RefreshPicker);
            picker.SelectionChanged += (_, _) => { confirmed.IsChecked = false; RefreshPicker(); };
            RefreshPicker();
            var window = new Window { Title = T("CalSetPhotoPose"), Content = panel, Width = 560,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            AutomationProperties.SetAutomationId(window, "CalibrationBindPoseDialog");
            window.SetResourceReference(BackgroundProperty, "StudioBackground");
            button.Click += (_, _) => window.DialogResult = true;
            var useManual = false;
            enterManually.Click += (_, _) => { useManual = true; window.DialogResult = false; };
            VisionPlatform.Editor.Wpf.Themes.ThemeResources.ShowToolWindow(this, window);
            if (useManual) { EnterManualPose(sample, convention, liveIssue); return; }
            if (window.DialogResult != true || picker.SelectedItem is not PoseChoice choice) return;
            var pose = choice.Pose with { SettledConfirmed = choice.Pose.SettledConfirmed || confirmed.IsChecked == true,
                BaseFrame = convention.BaseFrame, EndFrame = convention.EndFrame, EndKind = convention.EndKind };
            AssignManualPose(sample, pose, convention);
        }
        catch (Exception ex) { Error("CalInvalid", ex); }
    }

    internal void BindImportedPose(string photo, string poseName, bool settled)
    {
        var sample = _samples.Single(s => s.Name == photo);
        var entry = _poses![poseName];
        var convention = ReadConvention();
        if (!CanUseFilePoses(convention) || entry.ToolConflict) return;
        AssignManualPose(sample, ImportedPose(entry, convention) with { SettledConfirmed = settled }, convention);
    }

    private CalibrationManualPose ImportedPose(RobotPoseEntry entry, RobotPoseConvention convention) =>
        new(entry.BaseFromEnd!.Rows(), (entry.Source ?? _posePath ?? "") + " / " + entry.Image, entry.Time,
            _poseConventionSource ?? "file", false, convention.BaseFrame, convention.EndFrame, convention.EndKind, entry.Provenance)
        { ToolId = entry.ToolId };

    private sealed record PoseChoice(string Label, string? Image, CalibrationManualPose Pose);
    private static bool SamePose(CalibrationManualPose a, CalibrationManualPose b) =>
        a.Source == b.Source && a.Time == b.Time && a.Provenance == b.Provenance && a.CartesianInput == b.CartesianInput && a.ToolId == b.ToolId &&
        a.BaseFromEndMetres.Zip(b.BaseFromEndMetres).All(pair => pair.First.SequenceEqual(pair.Second));

    private void AssignManualPose(Sample sample, CalibrationManualPose pose, RobotPoseConvention convention)
    {
        if (sample.ManualPose is { } previous && SamePose(previous, pose) && previous.SettledConfirmed == pose.SettledConfirmed)
            return;
        sample.ManualPose = pose;
        _appliedConvention = convention;
        _poseConventionSource ??= pose.ConventionSource;
        AssignPoses();
        Invalidate(false);
        Status(pose.SettledConfirmed ? "CalPoseReviewed" : "CalPoseNeedsReview");
    }

    private CalibrationIssue[] Issues()
    {
        var issues = _inputIssues.ToList();
        var available = EffectiveSamples;
        foreach (var sample in _samples)
        {
            void Add(string code, string? actual, string expected, string action) =>
                issues.Add(new(code, sample.Name, sample.Pair?.Image, actual, expected, action));
            if (sample.ReferenceState != CalibrationReferenceState.Matched) Add("image_reference", sample.ReferenceState.ToString(), "same image SHA-256", "CalActionRelocate");
            if (_external && sample.Pair?.BaseFromEnd is null)
                Add(sample.Pair?.Error switch
                {
                    "CalPoseToolConflict" => "tool_conflict", "CalPoseFrameConflict" => "pose_convention_conflict",
                    "CalTcpOffsetIncomplete" => "incomplete_tcp_offset", null => "unpaired",
                    var error when error.Contains("重复", StringComparison.Ordinal) => "duplicate_pose", _ => "invalid_matrix"
                }, sample.Pair?.Error is { } issue ? UiText.Get(issue) : null, "one unique rigid 4×4 pose", "CalActionPose");
            if (sample.Detected && sample.Observation?.Found != true)
                Add(sample.Error.StartsWith("原图", StringComparison.Ordinal) || sample.Error.StartsWith("Photo is", StringComparison.Ordinal)
                    ? "image_size" : "detection_failed", sample.Error, "complete target pattern at calibration image size", "CalActionRedetect");
            if (_external && sample.Capture is not null && sample.MatchedManualPose?.SettledConfirmed != true)
                Add("capture_pose_unconfirmed", sample.Capture.Frame.Timestamp.ToString("O"), "verified time and settled camera/pose pair", "CalActionPoseReview");
            if (_external && !IsPlane && !sample.Excluded && sample.Observation?.Found == true && !sample.Confirmed)
                Add("direction_unconfirmed", sample.Orientation.ToString(), "consistent physical board origin and axes", "CalCheckOrientation");
        }
        if (_poses is not null)
            issues.AddRange(_poses.Values.Where(p => !_samples.Any(s => s.Name.Equals(p.Image, StringComparison.OrdinalIgnoreCase)) && p.BaseFromEnd is null)
                .Select(p => new CalibrationIssue(p.Error?.Contains("重复", StringComparison.Ordinal) == true ? "duplicate_pose" : "invalid_matrix",
                    null, p.Image, p.Error, "one unique rigid 4×4 pose", "CalActionPose")));
        if (!_external && available.Length < 5)
            issues.Add(new("insufficient_samples", null, null, available.Length.ToString(CultureInfo.InvariantCulture), "≥ 5", "CalActionReview"));
        var camera = _external ? _intrinsics : _intrinsicFit?.Calibration;
        if (camera is { HasInsufficientPoseCoverage: true })
            issues.Add(new("intrinsic_pose_limited", null, null, FormattableString.Invariant($"{camera.MaximumViewNormalAngle:F4}°"),
                $"≥ {CameraCalibrationResource.MinimumViewNormalAngle}°", "CalCaptureTiltBoth"));
        else if (camera is { MaximumViewNormalAngle: null })
            issues.Add(new("intrinsic_pose_unknown", null, null, null, "board pose coverage record", "CalPoseUnknown"));
        if (_external && !IsPlane)
        {
            var fit = available.Where(s => s.Group == CalibrationGroup.Fit).ToArray();
            var held = available.Length - fit.Length;
            if (fit.Length < 5 || held is < 3 or > 5)
                issues.Add(new("insufficient_groups", null, null, $"fit={fit.Length}, validation={held}", "fit ≥ 5; validation 3–5", "CalActionReview"));
            var eligible = fit.Select(s => s.Pair?.BaseFromEnd).OfType<RigidCalibrationPose>().ToArray();
            if (eligible.Length >= 5 && !HandEyeCalibrationSolver.HasDiverseRotation(eligible))
                issues.Add(new("pose_degenerate", null, null, "fewer than two nonparallel axes with rotation ≥ 5°", "two independent rotation axes", "CalActionPoseDiversity"));
        }
        if (_solveError is not null) issues.Add(new("solve_failed", null, null, _solveError, "stable solution", "CalActionReview"));
        if (_externalFit is { Passed: false } result)
            foreach (var row in result.Views.Where(row => row.ReprojectionRmsPixels > result.Limits.ReprojectionPixels ||
                row.TranslationErrorMm > result.Limits.TranslationMillimetres || row.RotationErrorDegrees > result.Limits.RotationDegrees))
                issues.Add(new("over_limit", row.Image, null,
                    FormattableString.Invariant($"{row.ReprojectionRmsPixels:F4} px, {row.TranslationErrorMm:F4} mm, {row.RotationErrorDegrees:F4}°"),
                    FormattableString.Invariant($"≤ {result.Limits.ReprojectionPixels} px, {result.Limits.TranslationMillimetres} mm, {result.Limits.RotationDegrees}°"), "CalActionVerification"));
        return issues.ToArray();
    }

    internal CalibrationDiagnostics SnapshotDiagnostics()
    {
        var fit = _externalFit;
        var state = fit is not null ? fit.DiagnosticOnly ? CalibrationReviewState.DiagnosticOnly :
            fit.Passed ? CalibrationReviewState.Verified : CalibrationReviewState.VerificationFailed
            : _solveError is not null ? CalibrationReviewState.SolveFailed : _intrinsicFit is not null
                ? CalibrationReviewState.IntrinsicsSolved : CalibrationReviewState.NotSolved;
        var details = _samples.Select(s =>
        {
            var row = fit?.Views.FirstOrDefault(v => v.Image == s.SolveName);
            return new CalibrationDiagnosticSample(s.Name, s.Path, s.Group, s.Orientation, s.Confirmed, s.Exclusion,
                s.Pair?.Source ?? (s.Pair is null ? null : _posePath), s.Pair?.Time, s.Capture,
                row?.ReprojectionRmsPixels ?? s.Rms, row?.TranslationErrorMm, row?.RotationErrorDegrees, s.Excluded);
        }).ToArray();
        var limits = ReadLimits();
        if (!double.IsFinite(limits.ReprojectionPixels) || !double.IsFinite(limits.TranslationMillimetres) || !double.IsFinite(limits.RotationDegrees))
            limits = new();
        var issues = Issues().Select(i => i with { Action = T(i.Action) }).ToArray();
        var camera = _external ? _intrinsics : _intrinsicFit?.Calibration;
        return new(1, Mode, state, DateTimeOffset.Now, _external ? EffectiveConvention() : null,
            _poseConventionSource, camera?.GeometryId, issues, details, limits, fit?.Fit, fit?.Validation, _solveError)
        {
            IntrinsicsMaximumViewNormalAngle = camera?.MaximumViewNormalAngle,
            IntrinsicsTiltSpan = _intrinsicFit?.TiltSpan,
            IntrinsicsPositionCoverage = _intrinsicFit?.Coverage
        };
    }

}

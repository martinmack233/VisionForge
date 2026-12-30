using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Core.Common;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private CalibrationBoardKind? _drawnBoard;
    private CameraMount? _drawnMount;
    private double _drawnPitch;
    private (CalibrationCoverage Coverage, CalibrationTiltSpan? Tilt, string Language)? _captureDiagram;

    // A narrow column cuts camera-generated names off before their distinguishing timestamp.
    // Preserve the actual name in tooltips, sorting, pose pairing, exports and diagnostics.
    internal static string PhotoListLabel(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length >= 17 && DateTime.TryParseExact(stem.AsSpan(stem.Length - 17), "yyyyMMddHHmmssfff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        return name;
    }

    private void SampleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!CanChange) return;
        UpdateReview();
        QueuePreview();
    }

    private void ValidationSampleSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!CanChange || ValidationTable.SelectedItem is not HandEyeView view) return;
        SampleFilter.SelectedValue = 0;
        var sample = _samples.FirstOrDefault(s => s.SolveName == view.Image);
        if (sample is null) return;
        SampleList.SelectedItem = sample;
        SampleList.ScrollIntoView(sample);
    }

    private void ReviewOrientation()
    {
        if (!CanChange || Selected is not { } sample || Orientation.SelectedValue is not BoardOrientation value || sample.Orientation == value) return;
        sample.Orientation = value;
        sample.Confirmed = true;
        sample.Estimate = null;
        sample.Error = "";
        Invalidate();
        QueuePreview();
    }

    private void UpdateReview()
    {
        if (!_ready) return;
        if (IsPlane) { DrawPlaneOverlay(); return; }
        var sample = Selected;
        var wasChanging = _changing;
        _changing = true;
        try
        {
            var observation = sample?.Observation;
            Choices(Orientation, observation?.Board.Orientations() ?? [], o => T("CalOrder" + o), sample?.Orientation ?? BoardOrientation.Detected);
            Orientation.IsEnabled = observation?.Found == true;
            ConfirmSampleOrientation.IsChecked = sample?.Confirmed == true;
            ConfirmSampleOrientation.Visibility = Show(observation?.Found == true && sample?.Confirmed != true && observation.Board.Orientations().Length > 1);
            ReviewPoseAction.Visibility = Show(_external && sample is not null && (sample.Pair?.BaseFromEnd is null || PoseSourceUnknown(sample) ||
                sample.Capture is not null && sample.MatchedManualPose?.SettledConfirmed != true));
            UpdateSelectedPoseIssue(sample);
            ReviewBoardAction.Visibility = Show(sample is { Detected: true } && observation?.Found != true);
            Group.SelectedValue = sample?.Group ?? CalibrationGroup.Fit;
            Group.IsEnabled = sample is not null;
            RefreshPhotoButton.IsEnabled = sample?.ReferenceState == CalibrationReferenceState.Changed;
            RefreshPhotoButton.Visibility = Show(RefreshPhotoButton.IsEnabled);
            var message = new List<string>();
            if (sample is not null)
            {
                message.Add(sample.Name);
                if (observation is not null) message.Add(T("CalPhotoDetail", observation.Width, observation.Height, observation.Corners.Points.Count));
                if (!string.IsNullOrWhiteSpace(sample.Error)) message.Add(CalibrationMessage.Resolve(sample.Error));
                if (sample.ReferenceState != CalibrationReferenceState.Matched) message.Add(T("CalReferenceIssue", T("CalReference" + sample.ReferenceState)));
                if (sample.Capture is { } capture)
                    message.Add(T("CalImageSource", capture.DeviceId, capture.Frame.Sequence, capture.Frame.Timestamp, UiText.Term(capture.Frame.PixelFormat.ToString())));
                if (_external && sample.Pair?.BaseFromEnd is not null)
                    message.Add(T("CalPoseSourceInfo", sample.Pair.Source ?? _posePath ?? "—", sample.Pair.Time?.ToString("O", CultureInfo.InvariantCulture) ?? "—",
                        T("CalFeedback" + sample.Pair.Provenance)));
                if (sample.Detected && observation?.Found != true) message.Add(T("CalActionRedetect"));
                if (_external && sample.Pair?.BaseFromEnd is null) message.Add(T("CalPairProblem", CalibrationMessage.Resolve(sample.Pair?.Error ?? T("CalPairMissing"))));
                if (_external && observation?.Found == true && !sample.Confirmed) message.Add(T("CalCheckOrientation"));
                if (sample.Excluded) message.Add(sample.Exclusion.Length > 0 ? T("CalExcluded", sample.Exclusion) : T("CalStateExcluded"));
            }
            else message.Add(T("CalSelectSample"));
            ReviewDetails.Text = string.Join(Environment.NewLine, message);
            PhotoDetails.Text = string.Join(" · ", message.Take(3));
            PhotoDetails.ToolTip = ReviewDetails.Text;
            PointErrors.ItemsSource = sample?.Residuals?.OrderByDescending(error => error.Magnitude)
                .Select(error => new ResidualRow(error, error.Projected.X - error.Observed.X, error.Projected.Y - error.Observed.Y)).ToArray();
        }
        finally { _changing = wasChanging; }
        RefreshSelectionActions();
        DrawOverlay();
    }

    private void PointSelected(object sender, SelectionChangedEventArgs e) => DrawOverlay();

    private void ReviewBoard_Click(object sender, RoutedEventArgs e) => Step(SetupTab, true);

    private void RefreshSelectionActions()
    {
        var count = SampleList.SelectedItems.OfType<Sample>().Count(s => !s.Excluded);
        ExcludeButton.Content = count > 1 ? T("CalExcludeCount", count) : T("CalExclude");
        ExcludeButton.IsEnabled = !Busy && count != 0;
        BindPoseButton.IsEnabled = !Busy && Selected is not null;
    }

    private void Refresh()
    {
        if (!_ready) return;
        var loaded = _external ? _intrinsics : _intrinsicFit?.Calibration;
        IntrinsicHandoff.Visibility = Show(_external && loaded is not null && _samples.Count == 0);
        IntrinsicHandoff.Text = loaded is null ? "" : T(IsPlane ? "CalPlaneHandoff" : "CalExtrinsicHandoff",
            loaded.Width, loaded.Height, loaded.GeometryId[..12]);
        IntrinsicQuality.Visibility = Show(loaded is not null && loaded.HasInsufficientPoseCoverage != false);
        IntrinsicQuality.Text = loaded?.MaximumViewNormalAngle is double angle
            ? T("CalBoardCoverageNeedsReview", CalibrationPoseCoverage.DisplayAngle(angle)) : T("CalPoseUnknown");
        if (IsPlane) { RefreshPlane(); return; }
        var busy = Busy;
        MountSelection.IsEnabled = !busy;
        SwitchPlaneHint.Visibility = Show(CanContinueScara);
        ContinueScaraButton.IsEnabled = !busy;
        ScaraContinuationSave.Visibility = Show(_scaraFit is not null && _lastScaraContinuation is not null);
        ScaraConvertPhotos.Visibility = ScaraContinuationSave.Visibility;
        ScaraConvertPhotos.IsEnabled = ScaraContinuationSave.IsEnabled = !busy;
        var included = EffectiveSamples;
        var complete = included.Where(s => s.Observation?.Found == true).ToArray();
        _repeatedViews = _external ? [] : CameraCalibrationSolver.RepeatedViews(complete.Select(s => s.Observation!).ToArray())
            .Select(i => complete[i]).ToArray();
        ImportButton.IsEnabled = SampleButton.IsEnabled = SampleList.IsEnabled = Steps.IsEnabled = SampleFilter.IsEnabled = !busy;
        DirectoryButton.Visibility = Show(_external);
        DirectoryButton.IsEnabled = !busy;
        SampleButton.Visibility = Visibility.Visible;
        UndoExcludeButton.IsEnabled = !busy;
        PortableTaskButton.IsEnabled = !busy && _samples.Count > 0;
        RestoreTaskButton.IsEnabled = !busy;
        Resolution.IsEnabled = !busy;
        RefreshSelectionActions();
        DetectButton.IsEnabled = !busy && included.Length > 0 && BoardIsValid();
        SolveButton.ClearValue(FrameworkElement.ToolTipProperty);
        SolveButton.ClearValue(ToolTipService.ShowOnDisabledProperty);
        SolveButton.IsEnabled = !busy && SolveBlocker() is null;
        ExportButton.IsEnabled = !busy && HasExportableResult;
        UseSavedIntrinsics.IsEnabled = !busy && (_offeredPath is not null || _currentIntrinsicResult is not null);
        UseSavedIntrinsics.Visibility = Show(_offeredPath is not null || _currentIntrinsicResult is not null);
        ProjectIntrinsics.Visibility = Show(_external && ProjectIntrinsicCandidates().Count > 0);
        ChangeIntrinsics.Content = T(_intrinsics is null ? "CalChooseIntrinsicFile" : "CalChangeIntrinsic");
        ContinueExtrinsics.Visibility = Show(!_external && _intrinsicFit is not null);
        ContinueExtrinsics.IsEnabled = !busy;
        CorrectedToggle.IsEnabled = !busy && _intrinsicFit is not null && Selected?.Observation?.Found == true;
        CancelButton.IsEnabled = _job is { IsCancellationRequested: false };
        var (step, next) = _external ? ExternalStep() : IntrinsicStep();
        ShowWorkflowStep(step);
        SolveButton.Content = T("CalSolve");
        NextButton.Content = T("CalNextStep");
        var primary = next switch
        {
            "CalSelectSamples" => ImportButton, "CalChooseDataset" => DirectoryButton, "CalDetect" => DetectButton, "CalSolve" => SolveButton,
            "CalSave" => ExportButton, _ => NextButton
        };
        NextButton.Visibility = Show(primary == NextButton);
        SetPrimaryAction(primary);
        NextButton.IsEnabled = !busy;
        DetectButton.Visibility = Show(_samples.Count > 0);
        SolveButton.Visibility = Show(HasDetection);
        ExportButton.Visibility = Show(HasExportableResult);
        CancelButton.Visibility = Show(busy);
        var coverage = CameraCalibrationSolver.Coverage(included.Select(s => s.Observation).OfType<BoardObservation>());
        CoverageText.Text = T("CalCoverage", coverage.SampleCount, included.Length, coverage.OccupiedCells, coverage.HorizontalFraction, coverage.VerticalFraction);
        if (!_external && included.Length > 0)
            CoverageText.Text += Environment.NewLine + T("CalViewCount", included.Length,
                included.Select(s => s.Reference?.Sha256 ?? s.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                complete.Length - _repeatedViews.Length);
        if (!_external) RefreshCaptureGuide(coverage, complete.Length - _repeatedViews.Length);
        if (_external) GroupingSummary.Text = GroupingDescription(included);
        UpdateInputHints();
        RefreshImportTarget();
        IntrinsicsLabel.Text = _wrongIntrinsicFile is not null ? T("CalWrongPoseFile") :
            _intrinsics is null ? T("CalNoIntrinsics") : T("CalIntrinsicSourceInfo",
                string.IsNullOrEmpty(_intrinsics.Conditions.Camera) ? "—" :
                    _intrinsicSourceKey == "CalIntrinsicExample" && _exampleFields.ContainsKey(CameraName) ? CameraName.Text : _intrinsics.Conditions.Camera,
                _intrinsics.Width, _intrinsics.Height,
                _intrinsics.GeometryId[..12], T(_intrinsicSourceKey ?? "CalIntrinsicFile"), _intrinsicPath ?? "");
        IntrinsicsLabel.ToolTip = _intrinsicPath;
        PoseFileShortcut.Visibility = Show(_wrongIntrinsicFile is not null);
        PoseLabel.Text = T("CalPairedPhotoCount", _samples.Count(s => s.Pair?.BaseFromEnd is not null), _samples.Count);
        PoseLabel.ToolTip = _posePath;
        PoseConventionLabel.Text = CanUseFilePoses(ReadConvention()) && _poseFileConvention is { } convention
            ? T("CalPoseFileFormat", ConventionText(convention)) : "";
        RefreshTcpPanel();
        if (_external && _drawnMount != Mount)
        {
            RobotDiagram.Content = CalibrationDiagrams.Robot(Mount);
            MountExplanation.Text = T("CalMountExplanation" + Mount);
            _drawnMount = Mount;
        }
        RefreshDatasetSummary();
        UpdateSummary();
        var kind = Value<CalibrationBoardKind>(BoardKind);
        var pitch = Number(UseNominal.IsChecked == true ? NominalPitch.Text : MeasuredPitch.Text, 0);
        BoardHelp.Text = T("CalBoardHelp" + kind);
        if (_drawnBoard != kind || _drawnPitch != pitch)
        {
            BoardDiagram.Content = CalibrationDiagrams.Board(kind, pitch);
            _drawnBoard = kind;
            _drawnPitch = pitch;
        }
    }

    private void ShowWorkflowStep(int step) =>
        StepText.Text = T("CalStep", step, 3, T((_external ? "CalExternalStep" : "CalIntrinsicStep") + step));

    private void SetPrimaryAction(Button? primary)
    {
        foreach (var action in new[] { DirectoryButton, ImportButton, DetectButton, SolveButton, ExportButton })
        {
            action.ClearValue(StyleProperty);
            if (action == primary) action.SetResourceReference(StyleProperty, "StudioPrimaryButton");
        }
    }

    private (int, string) IntrinsicStep() => _samples.Count == 0 ? (1, "CalSelectSamples") :
        !CaptureFieldsReady || !BoardIsValid() ? (1, "CalBoard") :
        _intrinsicFit is not null ? (3, "CalSave") : SolveButton.IsEnabled ? (3, "CalSolve") :
        !HasDetection ? (2, "CalDetect") : (2, "CalReview");

    private (int, string) ExternalStep() => _intrinsics is null ? (1, "CalLoadIntrinsics") :
        _samples.Count == 0 ? (1, "CalChooseDataset") :
        !BoardIsValid() ? (1, "CalBoard") :
        HasExportableResult ? (3, "CalSave") :
        _externalFit is not null ? (3, "CalResults") :
        HasDetection && !PairingReady ? (2, "CalPair") :
        SolveButton.IsEnabled ? (3, "CalSolve") : !HasDetection ? (2, "CalDetect") : (2, "CalReview");

    private void RefreshCaptureGuide(CalibrationCoverage coverage, int distinctViews)
    {
        CaptureWelcome.Visibility = Show(_samples.Count == 0);
        CaptureReview.Visibility = Show(coverage.SampleCount > 0);
        CaptureResult.Visibility = Show(_intrinsicFit is not null);
        CaptureMore.IsEnabled = !Busy;
        var tilt = _intrinsicFit?.TiltSpan;
        var diagram = (coverage, tilt, UiText.Current.Language);
        if (_captureDiagram != diagram)
        {
            _captureDiagram = diagram;
            if (_samples.Count == 0) CaptureExample.Content = CalibrationDiagrams.Capture(coverage, null);
            if (coverage.SampleCount > 0) CaptureReviewDiagram.Content = CalibrationDiagrams.Capture(coverage, tilt);
            if (_intrinsicFit is not null) CaptureResultDiagram.Content = CalibrationDiagrams.Capture(coverage, tilt);
        }
        if (tilt is null)
        {
            CaptureReviewHint.Text = (distinctViews < 5 ? T("CalCaptureRemaining", 5 - distinctViews) + " " : "") +
                T(coverage.OccupiedCells < 9 ? "CalCaptureGaps" : "CalCaptureGridFull");
            CaptureResultHint.Text = "";
            return;
        }

        var horizontal = tilt.LeftRightDegrees < CameraCalibrationResource.MinimumViewNormalAngle;
        var vertical = tilt.ForwardBackDegrees < CameraCalibrationResource.MinimumViewNormalAngle;
        var suggestion = _intrinsicFit!.HasInsufficientPoseCoverage || horizontal && vertical ? "CalCaptureTiltBoth" :
            horizontal ? "CalCaptureTiltHorizontal" : vertical ? "CalCaptureTiltVertical" :
            coverage.OccupiedCells < 9 ? "CalCaptureGaps" : "CalCaptureVerify";
        CaptureReviewHint.Text = CaptureResultHint.Text =
            T("CalCaptureSpans", tilt.LeftRightDegrees, tilt.ForwardBackDegrees) + Environment.NewLine + T(suggestion);
        CaptureMore.Visibility = Show(suggestion != "CalCaptureVerify");
    }

    private void UpdateSummary()
    {
        IntrinsicPoseWarning.Visibility = Show(_intrinsicFit?.HasInsufficientPoseCoverage == true);
        if (_intrinsicFit is { } fit)
        {
            var cal = fit.Calibration;
            SummaryText.Text = T("CalIntrinsicRms", cal.ReprojectionRmsPixels!.Value, CalibrationPoseCoverage.DisplayAngle(fit.MaximumViewNormalAngle)) +
                $"\nfx {cal.Fx:F3} · fy {cal.Fy:F3}\ncx {cal.Cx:F3} · cy {cal.Cy:F3}\nk1/k2/p1/p2/k3: " +
                string.Join(" / ", cal.Distortion.Select(x => x.ToString("G5", CultureInfo.InvariantCulture)));
            ResultHelp.Text = T("CalIntrinsicResultHint");
        }
        else if (_scaraFit is { } scara && _lastScaraContinuation is not null)
        {
            SummaryText.Text = FormatScaraResult(scara);
            ResultHelp.Text = ScaraResultHint() ?? T("CalScaraContinuationDiagnostic");
        }
        else if (_externalFit is { } result)
        {
            SummaryText.Text = (result.DiagnosticOnly ? T("CalDiagnosticOnly") + "\n" : "") +
                T(result.Passed && result.DiagnosticOnly ? "CalDiagnosticWithinLimits" : result.Passed ? "CalValidationPassed" : "CalValidationFailed") + "\n\n" +
                Metrics(result.Fit, "CalGroupFit") + "\n\n" + Metrics(result.Validation, "CalGroupValidation") + "\n\n" +
                (result.Mount == CameraMount.EyeInHand ? "end_T_camera (m)\n" : "base_T_camera (m)\n") +
                string.Join("\n", result.CameraTransform.Rows().Select(r => string.Join("   ", r.Select(x => x.ToString("F5", CultureInfo.InvariantCulture)))));
            ResultHelp.Text = T("CalValidationHint");
        }
        else
        {
            SummaryText.Text = _solveError is { } error ? T("CalInvalid", CalibrationMessage.Resolve(error)) : T("CalNoResult");
            ResultHelp.Text = T(_external ? "CalExternalResultHint" : "CalIntrinsicResultHint");
        }
    }

    private static string Metrics(HandEyeGroupMetrics m, string label) =>
        T("CalMetrics", T(label), m.Count, m.TranslationRmsMm, m.MaximumTranslationMm, m.RotationRmsDegrees, m.MaximumRotationDegrees);

    private void QueuePreview()
    {
        _previewWork?.Cancel();
        if (!_ready || Busy) return;
        // A known missing input must not replace the recovery summary with a late preview error.
        if (Selected is not { } sample || sample.ReferenceState is CalibrationReferenceState.Missing or CalibrationReferenceState.Unreadable)
        {
            SetPreview(null, null, null);
            return;
        }
        var corrected = !_external && CorrectedToggle.IsChecked == true ? _intrinsicFit?.Calibration : null;
        var pose = _external && !IsPlane && sample.Estimate is null && sample.Observation?.Found == true ? _intrinsics : null;
        var cts = new CancellationTokenSource();
        _previewWork = cts;
        _previewTask = PreviewAsync(_previewTask, sample, sample.Observation, sample.Orientation, corrected, pose, cts);
        Refresh();
    }

    private async Task PreviewAsync(Task previous, Sample sample, BoardObservation? observation, BoardOrientation orientation,
        CameraCalibrationResource? corrected, CameraCalibrationResource? pose, CancellationTokenSource cts)
    {
        try
        {
            await previous;
            var ct = cts.Token;
            var result = await Task.Run(() => CreatePreview(sample.Path, observation, orientation, corrected, pose, ct), ct);
            if (_closing || ct.IsCancellationRequested || Selected != sample) { result.Frame.Dispose(); return; }
            if (result.Estimate is not null) sample.Estimate = result.Estimate;
            if (result.Error.Length > 0) sample.Error = result.Error;
            SetPreview(sample, result.Frame, result.Points);
            UpdateReview();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closing && !cts.IsCancellationRequested) { SetPreview(null, null, null); Error("CalPreviewError", ex); }
        }
        finally
        {
            if (ReferenceEquals(_previewWork, cts))
            {
                _previewWork = null;
                if (!_closing) Refresh();
            }
            cts.Dispose();
        }
    }

    private static Preview CreatePreview(string path, BoardObservation? points, BoardOrientation orientation,
        CameraCalibrationResource? corrected, CameraCalibrationResource? pose, CancellationToken ct)
    {
        using var original = ImageFile.Load(path);
        if (points is not null && (points.Width != original.Width || points.Height != original.Height))
            throw new InvalidDataException(T("CalImageChanged"));
        if (corrected is not null && points?.Found == true)
        {
            using var cache = new CameraUndistortionMapCache();
            var output = cache.Apply(original, corrected, new CameraUndistortionOptions(), ct);
            try
            {
                var mapped = CameraUndistortion.Points(points.Corners, output.Geometry, ct).Points;
                return new(output.Image, mapped, null, "");
            }
            catch { output.Image.Dispose(); throw; }
        }
        BoardPoseResult? estimate = null;
        var error = "";
        if (pose is not null && points is not null)
        {
            try { estimate = HandEyeCalibrationSolver.EstimateBoardPose(points, orientation, pose, ct); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OpenCvSharp.OpenCVException) { error = ex.Message; }
        }
        return new(original.Share(), null, estimate, error);
    }

    private void SetPreview(Sample? sample, ImageFrame? image, IReadOnlyList<Point2D>? corrected)
    {
        if (sample != _displayed) ResetPlaneProductTeaching();
        var old = _preview;
        _preview = image;
        _displayed = sample;
        _corrected = corrected;
        if (IsPlane) PlaneViewport.SourceImage = image;
        else Viewport.SourceImage = image;
        AutomationProperties.SetAutomationId(Viewport, corrected is null ? "CameraCalBefore" : "CameraCalAfter");
        old?.Dispose();
        DrawOverlay();
        if (IsPlane && sample is not null && sample == _planePixelSample && _planePixel is { } pixel)
            PresentPlanarTrial(pixel);
        if (IsPlane) RefreshPlaneProduct();
    }

    private void DrawOverlay()
    {
        if (IsPlane) { DrawPlaneOverlay(); return; }
        if (!_ready || _preview is null || _displayed is not { Observation.Found: true } sample || sample != Selected)
        {
            Viewport.RecognitionOverlays = null;
            return;
        }
        var board = sample.Observation.Board;
        if (_corrected is not null && _corrected.Count != board.Columns * board.Rows)
        {
            Viewport.RecognitionOverlays = null;
            return;
        }
        var points = sample.Observation.OrderedPoints(sample.Orientation, _corrected ?? sample.Observation.Corners.Points);
        var space = _preview.CoordinateSpace.Id;
        var overlay = new List<RecognitionOverlay> { new(RecognitionOverlayKind.Points, "", points, space) };
        if (ShowOrigin.IsChecked == true) overlay.Add(new(RecognitionOverlayKind.Label, "O", [points[0]], space));
        if (ShowAxes.IsChecked == true)
        {
            var x = points[2];
            // Row 2 (rather than row 1) lies on the physical Y axis of the staggered model.
            var y = points[(board.Kind == CalibrationBoardKind.AsymmetricCircles ? 2 : 1) * board.Columns];
            overlay.Add(new(RecognitionOverlayKind.Polyline, "", [points[0], x], space));
            overlay.Add(new(RecognitionOverlayKind.Polyline, "", [points[0], y], space));
            overlay.Add(new(RecognitionOverlayKind.Label, "+X", [x], space));
            overlay.Add(new(RecognitionOverlayKind.Label, "+Y", [y], space));
        }
        if (_corrected is null && ShowResiduals.IsChecked == true && sample.Residuals is { } errors)
        {
            var selected = (PointErrors.SelectedItem as ResidualRow)?.Error;
            var marked = selected is null ? errors.OrderByDescending(error => error.Magnitude).Take(8) : [selected];
            foreach (var error in marked)
            {
                var end = new Point2D(error.Observed.X + 10 * (error.Projected.X - error.Observed.X),
                    error.Observed.Y + 10 * (error.Projected.Y - error.Observed.Y));
                overlay.Add(new(RecognitionOverlayKind.Polyline, "", [error.Observed, end], space));
                if (selected is not null) overlay.Add(new(RecognitionOverlayKind.Label, $"#{error.Id} · {error.Magnitude:F2} px", [end], space));
            }
        }
        if (ShowIds.IsChecked == true)
            for (var i = 0; i < points.Count; i++) overlay.Add(new(RecognitionOverlayKind.Label, i.ToString(CultureInfo.InvariantCulture), [points[i]], space));
        Viewport.RecognitionOverlays = overlay;
    }

    internal async Task CloseAsync()
    {
        if (_closing) return;
        _closing = true;
        _undoTimer.Stop();
        if (_projectSession is not null) _projectSession.PropertyChanged -= ProjectChanged;
        _job?.Cancel();
        _previewWork?.Cancel();
        PropertyChangedEventManager.RemoveHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        try { await Task.WhenAll(_jobTask, _previewTask); }
        catch (Exception) { /* The worker reports faults while the page is open. */ }
        Viewport.SourceImage = null;
        PlaneViewport.SourceImage = null;
        _preview?.Dispose();
        Viewport.Dispose();
        PlaneViewport.Dispose();
        await Viewport.DrainAsync();
        await PlaneViewport.DrainAsync();
    }

    private sealed record Preview(ImageFrame Frame, IReadOnlyList<Point2D>? Points, BoardPoseResult? Estimate, string Error);
    private sealed record ResidualRow(CalibrationPixelError Error, double X, double Y)
    {
        public int Id => Error.Id;
        public double Magnitude => Error.Magnitude;
    }

    private sealed class Sample(string path, bool duplicate) : ObservableObject
    {
        private CalibrationGroup _group;
        private bool _excluded;
        private BoardPoseResult? _estimate;
        private IReadOnlyList<CalibrationPixelError>? _residuals;
        public string Path { get; private set; } = System.IO.Path.GetFullPath(path);
        public void SetPath(string path)
        {
            Path = path;
            Notify(nameof(Path)); Notify(nameof(Name)); Notify(nameof(ListLabel));
        }
        public string Name => System.IO.Path.GetFileName(Path);
        public string ListLabel => PhotoListLabel(Name);
        public bool Duplicate { get; set; } = duplicate;
        public string SolveName => Duplicate ? $"{Name} ({Path})" : Name;
        public PhotoSize? Size { get; set; }
        public bool OtherSize { get; set; }
        public CalibrationReference? Reference { get; set; }
        public CalibrationReferenceState ReferenceState { get; set; }
        public CalibrationCaptureSource? Capture { get; set; }
        public CalibrationManualPose? ManualPose { get; set; }
        public CalibrationManualPose? MatchedManualPose { get; private set; }
        public bool RequireExplicitPairing { get; set; }
        public RobotPoseEntry? Pair { get; private set; }
        public BoardObservation? Observation { get; private set; }
        public bool RequiresPose { get; init; }
        public string Error { get; set; } = "";
        public bool Detected { get; private set; }
        public BoardOrientation Orientation { get; set; }
        public bool Confirmed { get; set; }
        public string State => ObservationState + (RequiresPose && !Excluded && Pair?.BaseFromEnd is null ? " · " + PairState : "");
        public string StateDetails => State + (Error.Length > 0 ? "\n" + CalibrationMessage.Resolve(Error) : "");
        private string ObservationState => Excluded ? T("CalStateExcluded") : OtherSize ? T("CalOtherSize") : ReferenceState != CalibrationReferenceState.Matched ? T("CalReference" + ReferenceState) : !Detected ? T("CalStatePending") :
            Observation is { Found: true } found ? T("CalStatePointCount", found.Corners.Points.Count) : T("CalStateFailed");
        public string PairState => T(Pair?.BaseFromEnd is not null ? "CalPaired" : Pair is null ? "CalPairMissing" : "CalPairInvalid");
        public string GroupLabel => T("CalGroup" + Group);
        public bool Excluded { get => _excluded; set { if (Set(ref _excluded, value)) Notify(nameof(State)); } }
        public string Exclusion { get; set; } = "";
        public CalibrationGroup Group { get => _group; set { if (Set(ref _group, value)) Notify(nameof(GroupLabel)); } }
        public BoardPoseResult? Estimate { get => _estimate; set { if (Set(ref _estimate, value)) Notify(nameof(Rms)); } }
        public IReadOnlyList<CalibrationPixelError>? IntrinsicResiduals { get => _residuals; set { if (Set(ref _residuals, value)) Notify(nameof(Rms)); } }
        public IReadOnlyList<CalibrationPixelError>? Residuals => Estimate?.PixelErrors ?? IntrinsicResiduals;
        public double? Rms => Estimate?.ReprojectionRmsPixels ?? (IntrinsicResiduals is { Count: > 0 } errors
            ? Math.Sqrt(errors.Average(error => error.Magnitude * error.Magnitude)) : null);
        public void SetPair(RobotPoseEntry? pose, CalibrationManualPose? matchedManual = null)
        {
            Pair = pose;
            MatchedManualPose = matchedManual;
            Notify(nameof(PairState));
            Notify(nameof(State));
            Notify(nameof(StateDetails));
        }
        public void Reset(bool preserveReview = false)
        {
            Observation = null; Error = ""; Detected = false;
            if (!preserveReview) { Confirmed = false; Orientation = BoardOrientation.Detected; }
            Estimate = null; IntrinsicResiduals = null;
            Notify(nameof(State));
            Notify(nameof(StateDetails));
        }
        public void SetDetection(Detection data)
        {
            Observation = data.Observation; Orientation = data.Orientation; Confirmed = data.Confirmed; Error = data.Error; Detected = true;
            ReferenceState = data.ReferenceState;
            Reference = data.Reference;
            Notify(nameof(State));
            Notify(nameof(StateDetails));
        }
        public void LanguageChanged() { Notify(nameof(State)); Notify(nameof(StateDetails)); Notify(nameof(PairState)); Notify(nameof(GroupLabel)); }
    }
}

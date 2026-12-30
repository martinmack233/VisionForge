using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Recognition;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private readonly List<PlaneInput> _planeInputs = [];
    // Diagnostic product contacts must never become fixture-board correspondences.
    private IEnumerable<PlaneInput> CurrentPlaneInputs =>
        _planeInputs.Where(p => (p.Contact is not null) == (UseScaraContacts.IsChecked == true));
    private PlaneFit? _planeFit;
    private Point2D? _planePixel;
    private Sample? _planePixelSample;
    private CalibrationReference? _planePixelReference;
    private int _planePointNumber;
    private string _otherPlaneHeight = "";
    private bool _refreshingPlane;
    private (string Key, object[] Values)? _planeMessage;
    private bool IsPlane => _external && Mount == CameraMount.FourAxisPlane;
    private double PlaneZ => Number(PlaneHeight.Text, double.NaN);
    private double PlaneLimit => Number(PlaneTolerance.Text, double.NaN);
    private string PlaneBaseFrame => PlaneBase.Text.Trim();
    private PlaneInput? SelectedPlaneInput => (PlanePoints.SelectedItem as PlaneRow)?.Input;

    private void InitializePlane()
    {
        MountPickerPanel.Visibility = Show(_external);
        PlanePhotos.ItemsSource = _samples;
        PlaneViewport.PointPicked += (frame, pixel) =>
        {
            if (_preview?.FrameId == frame) PickPlanarPixel(pixel);
        };
        PlaneViewport.RoiChanged += CommitPlaneProductRoi;
        foreach (var field in new[] { PlaneProductAngle, PlaneToolX, PlaneToolY })
            field.TextChanged += (_, _) => { if (CanChange) RefreshPlaneProduct(); };
        foreach (var field in new[] { PlaneTolerance, PlaneBase })
            field.TextChanged += (_, _) => { if (CanChange) ResetPlaneResult(); };
        PlaneHeight.TextChanged += (_, _) =>
        {
            if (!CanChange) return;
            if (UseScaraContacts.IsChecked == true) { ResetPlaneResult(); return; }
            if (_planeFit is { Passed: true } && _status is "PlaneSetOutputZ" or "PlaneVerified") Status(PlaneSuccessMessage);
            RefreshPlane();
            if (_planePixelSample == Selected && _planePixel is { } pixel) PresentPlanarTrial(pixel);
        };
        Watch(PlaneFullGeometry, () => { if (CanChange) ResetPlaneResult(); });
        Watch(UseScaraContacts, () =>
        {
            if (!CanChange) return;
            ResetPlaneSelection();
            (PlaneHeight.Text, _otherPlaneHeight) = (_otherPlaneHeight, PlaneHeight.Text);
            PlaneX.Clear();
            PlaneY.Clear();
            ScaraAngle.Clear();
            SelectNextPlaneGroup();
            ResetPlaneResult();
            DrawPlaneOverlay();
        });
        Watch(PlaneSameTcp, () => { if (CanChange) RefreshPlane(); });
        PlaneBoardKind.SelectionChanged += (_, _) => SynchronizePlaneBoard();
        PlaneBoardColumns.TextChanged += (_, _) => SynchronizePlaneBoard();
        PlaneBoardRows.TextChanged += (_, _) => SynchronizePlaneBoard();
    }

    private void SynchronizePlaneBoard()
    {
        if (!CanChange || !IsPlane) return;
        _changing = true;
        try
        {
            BoardKind.SelectedValue = PlaneBoardKind.SelectedValue;
            BoardColumns.Text = PlaneBoardColumns.Text;
            BoardRows.Text = PlaneBoardRows.Text;
        }
        finally { _changing = false; }
        BoardChanged();
    }

    private void ShowCalibrationMode()
    {
        var layoutChanged = PlaneCalibrationLayout.Visibility != Show(IsPlane);
        PageScroll.Visibility = StandardInputMessages.Visibility = Show(!IsPlane);
        PlaneStatus.Visibility = Show(IsPlane);
        PlaneCalibrationLayout.Visibility = Show(IsPlane);
        if (IsPlane)
        {
            SampleFilter.SelectedValue = 0;
            if (Selected is null && _samples.Count > 0) SampleList.SelectedIndex = 0;
            _changing = true;
            try
            {
                PlanePhotos.SelectedItem = Selected;
                PlaneBoardKind.SelectedValue = BoardKind.SelectedValue;
                PlaneBoardColumns.Text = BoardColumns.Text;
                PlaneBoardRows.Text = BoardRows.Text;
            }
            finally { _changing = false; }
        }
        if (!layoutChanged) return;
        if (IsPlane) Viewport.SourceImage = null;
        else PlaneViewport.SourceImage = null;
        QueuePreview();
    }

    private void PlanePhotoChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingPlane || !CanChange || !IsPlane || PlanePhotos.SelectedItem is not Sample sample) return;
        if (Selected != sample)
        {
            ResetPlaneSelection();
            PlaneX.Clear();
            PlaneY.Clear();
            ScaraAngle.Clear();
            SampleList.SelectedItem = sample;
        }
        RefreshPlane();
    }

    private void ResetPlaneSelection()
    {
        _planePixel = null;
        _planePixelSample = null;
        _planePixelReference = null;
        _scaraHeading = null;
        _scaraHeadingPhoto = null;
        PlaneTrial.Text = "";
        PlaneSameTcp.IsChecked = false;
        ResetPlaneProductTeaching();
    }

    internal void PickPlanarPixel(Point2D pixel)
    {
        if (!IsPlane || Busy || _displayed is not { } sample || sample != Selected || _preview is not { } image ||
            pixel.X < 0 || pixel.Y < 0 || pixel.X >= image.Width || pixel.Y >= image.Height) return;
        _planePixel = pixel;
        _planePixelSample = sample;
        _planePixelReference = sample.Reference;
        PlaneSameTcp.IsChecked = false;
        RefreshPlane();
        PresentPlanarTrial(pixel);
        DrawPlaneOverlay();
    }

    private void PlaneAdd_Click(object sender, RoutedEventArgs e) => StorePlaneInput(null);

    private void PlaneUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPlaneInput is { } selected) StorePlaneInput(selected);
    }

    private void StorePlaneInput(PlaneInput? replace)
    {
        var x = Number(PlaneX.Text, double.NaN);
        var y = Number(PlaneY.Text, double.NaN);
        if (Busy) return;
        if (CurrentPlaneInputs.Count() >= 120 && replace is null) { ShowPlaneMessage("PlanePointLimit"); return; }
        if (_planePixel is not { } pixel || _planePixelSample is not { } sample || Selected != sample || _displayed != sample ||
            _preview is not { } image ||
            _planePixelReference is not { } reference || sample.Reference != reference || !PlaneSampleMatches(sample) ||
            !double.IsFinite(x) || !double.IsFinite(y) || PlaneBaseFrame.Length == 0 ||
            UseScaraContacts.IsChecked == true && !double.IsFinite(PlaneZ))
        { ShowPlaneMessage("PlanePointInputNeeded"); return; }
        if (_intrinsics is not { } camera) { ShowPlaneMessage("CalNoIntrinsics"); return; }
        if (!MatchesOriginalGeometry(image, camera))
        {
            _planeMessage = ("PlanePointImageMismatch", [image.Width, image.Height, camera.Width, camera.Height]);
            RefreshPlane();
            return;
        }
        ScaraContact? contact = null;
        var group = Value<CalibrationGroup>(PlaneGroup);
        var xy = new Point2D(x, y);
        var nextNumber = _planePointNumber + 1;
        var id = replace?.Correspondence.Id ?? $"P{nextNumber:00}";
        if (UseScaraContacts.IsChecked == true)
        {
            var angle = Number(ScaraAngle.Text, double.NaN);
            if (_scaraHeading is not { } heading || _scaraHeadingPhoto != sample ||
                double.Hypot(heading.X - pixel.X, heading.Y - pixel.Y) < 2 || !double.IsFinite(angle))
            { ShowPlaneMessage("CalScaraHeadingNeeded"); return; }
            if (CurrentPlaneInputs.Any(p => p != replace && (p.Reference.Sha256 == reference.Sha256 ||
                string.Equals(p.Photo.Name, sample.Name, StringComparison.OrdinalIgnoreCase))))
            { ShowPlaneMessage("ScaraRepeatedPhoto"); return; }
            contact = new(sample.Name, pixel, heading, xy, angle, group);
        }
        var correspondence = new PlaneCorrespondence(id, pixel, xy, group);
        var input = new PlaneInput(sample, reference, correspondence, PlaneZ, PlaneBaseFrame, image.Width, image.Height, contact);
        if (replace is null) { _planePointNumber = nextNumber; _planeInputs.Add(input); }
        else _planeInputs[_planeInputs.IndexOf(replace)] = input;
        _edited = true;
        ResetPlaneResult();
        RefreshPlaneRows(input);
        SelectNextPlaneGroup();
        DrawPlaneOverlay();
    }

    private void PlaneDelete_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || SelectedPlaneInput is not { } selected) return;
        _planeInputs.Remove(selected);
        ResetPlaneResult();
        RefreshPlaneRows(null);
        SelectNextPlaneGroup();
        DrawPlaneOverlay();
    }

    private void SelectNextPlaneGroup()
    {
        var inputs = CurrentPlaneInputs;
        var fitCount = inputs.Count(input => input.Correspondence.Group == CalibrationGroup.Fit);
        var hasValidation = inputs.Any(input => input.Correspondence.Group == CalibrationGroup.Validation);
        PlaneGroup.SelectedValue = fitCount >= (UseScaraContacts.IsChecked == true ? 2 : 4) && !hasValidation
            ? CalibrationGroup.Validation : CalibrationGroup.Fit;
    }

    private void PlaneUseTcp_Click(object sender, RoutedEventArgs e)
    {
        var convention = EffectiveConvention();
        if (Busy || PlaneSameTcp.IsChecked != true || _planePixelSample != Selected ||
            Selected?.Pair is not { BaseFromEnd: { } pose, Provenance: RobotPoseProvenance.ActualFeedback } ||
            convention.EndKind != RobotEndKind.FixedTcp || convention.BaseFrame != PlaneBaseFrame)
        { ShowPlaneMessage("PlaneTcpNeedsActual"); return; }
        var origin = pose.Map(0, 0, 0);
        if (!double.IsFinite(PlaneZ) || Math.Abs(origin.Z * 1000 - PlaneZ) > .5)
        { ShowPlaneMessage("PlaneTcpHeightMismatch"); return; }
        PlaneX.Text = Invariant(origin.X * 1000);
        PlaneY.Text = Invariant(origin.Y * 1000);
    }

    private void PlaneRowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingPlane || !CanChange || !IsPlane || SelectedPlaneInput is not { } input) return;
        PlanePhotos.SelectedItem = input.Photo;
        _planePixelSample = input.Photo;
        _planePixelReference = input.Reference;
        _planePixel = input.Correspondence.Pixel;
        PlaneX.Text = Invariant(input.Correspondence.BaseXY.X);
        PlaneY.Text = Invariant(input.Correspondence.BaseXY.Y);
        PlaneGroup.SelectedValue = input.Correspondence.Group;
        _scaraHeading = input.Contact?.Heading;
        _scaraHeadingPhoto = input.Contact is null ? null : input.Photo;
        ScaraAngle.Text = input.Contact is { } scara ? Invariant(scara.RobotAngleDegrees) : "";
        PlaneSameTcp.IsChecked = false;
        RefreshPlane();
        PresentPlanarTrial(input.Correspondence.Pixel);
        DrawPlaneOverlay();
    }

    private void PresentPlanarTrial(Point2D pixel)
    {
        PlaneTrial.Text = "";
        if (UseScaraContacts.IsChecked == true)
        {
            PresentScaraTrial(pixel);
            return;
        }
        if (_planeFit is not { } fit || _preview is null) return;
        object outputZ = double.IsFinite(PlaneZ) ? PlaneZ : "—";
        try
        {
            fit.Map.RequireOriginalImage(_preview);
            var reference = CurrentPlaneInputs.Where(x => x.Photo == Selected && x.Correspondence.Group == CalibrationGroup.Validation)
                .FirstOrDefault(x => Math.Abs(x.Correspondence.Pixel.X - pixel.X) < 2 && Math.Abs(x.Correspondence.Pixel.Y - pixel.Y) < 2);
            if (reference is not null && fit.Validation.Checks.FirstOrDefault(x => x.Id == reference.Correspondence.Id) is { } check)
            {
                PlaneTrial.Text = (fit.Passed ? "" : T("PlaneTrialUnverified") + " ") +
                    T("PlaneTrialMeasured", pixel.X, pixel.Y, check.Calculated.X, check.Calculated.Y, outputZ,
                    check.Expected.X, check.Expected.Y, check.Calculated.X - check.Expected.X, check.Calculated.Y - check.Expected.Y,
                    check.ErrorMm, check.Inside ? "" : T("PlaneOutside"));
                return;
            }
            PlaneTrial.Text = fit.Map.TryProject(pixel, out var point)
                ? T("PlaneTrialResult", pixel.X, pixel.Y, point.Xmm, point.Ymm, outputZ)
                : T("PlaneTrialOutside", pixel.X, pixel.Y);
            if (!fit.Passed) PlaneTrial.Text = T("PlaneTrialUnverified") + " " + PlaneTrial.Text;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OpenCvSharp.OpenCVException)
        { PlaneTrial.Text = ex.Message; }
    }

    private bool PlaneSampleMatches(Sample sample) =>
        !sample.Excluded && _samples.Contains(sample) && sample.ReferenceState == CalibrationReferenceState.Matched;

    private static bool MatchesOriginalGeometry(ImageFrame image, CameraCalibrationResource camera) =>
        image.Width == camera.Width && image.Height == camera.Height && image.CoordinateSpace == new ImageCoordinateSpace();

    private bool IsCurrent(PlaneInput input) => PlaneSampleMatches(input.Photo) && input.Reference == input.Photo.Reference &&
        (input.Contact is null || input.PlaneHeight == PlaneZ) && input.BaseFrame == PlaneBaseFrame &&
        _intrinsics is { } camera && input.ImageWidth == camera.Width && input.ImageHeight == camera.Height;

    private string? PlaneBlocker()
    {
        if (_intrinsics is null) return "CalNoIntrinsics";
        if (PlaneBaseFrame.Length == 0) return "PlaneNeedsBaseFrame";
        if (PlaneFullGeometry.IsChecked != true) return "PlaneNeedsGeometry";
        if (UseScaraContacts.IsChecked == true) return !double.IsFinite(PlaneZ) ? "PlaneNeedsHeight" : ScaraBlocker();
        if (!double.IsFinite(PlaneLimit) || PlaneLimit <= 0) return "PlaneNeedsTolerance";
        if (CurrentPlaneInputs.Any(input => !IsCurrent(input))) return "PlaneStalePoints";
        return CurrentPlaneInputs.Count(r => r.Correspondence.Group == CalibrationGroup.Fit) < 4 ? "PlaneNeedsFit" : null;
    }

    internal async Task SolvePlaneAsync()
    {
        if (Busy || !IsPlane || PlaneBlocker() is { }) return;
        if (UseScaraContacts.IsChecked == true) { await SolveScaraAsync(); return; }
        var camera = _intrinsics!;
        var baseFrame = PlaneBaseFrame;
        var limit = PlaneLimit;
        var work = CurrentPlaneInputs.ToArray();
        var references = PlaneReferences();
        ResetPlaneResult();
        await RunJob("CalSolving", ct =>
        {
            CheckReferences(references, ct);
            return PlanarCalibration.Solve(camera, baseFrame, 0, work.Select(input => input.Correspondence).ToArray(), limit, ct);
        }, fit =>
        {
            _planeFit = fit;
            RefreshPlaneRows(SelectedPlaneInput);
            Status(fit.Passed ? PlaneSuccessMessage : fit.Validation.Checks.Count == 0 ? "PlaneNeedsValidation" : "PlaneReviewErrors");
        });
    }

    private CalibrationReference[] PlaneReferences() =>
        CurrentPlaneInputs.Select(input => input.Reference).Append(_intrinsicReference).OfType<CalibrationReference>().Distinct().ToArray();

    private async void PlaneImportProject_Click(object sender, RoutedEventArgs e) => await ImportCurrentProjectAsync();

    private void ResetPlaneResult()
    {
        var hadResult = _planeFit is not null || _scaraFit is not null;
        if (_planeFit is not null) ResetPlaneProductTeaching();
        _planeFit = null;
        _scaraFit = null;
        _lastScaraContinuation = null;
        _scaraReview = null;
        if (_status is "CalOperationFailed" or "CalSaved" or "CalImportedExtrinsics" or "CalImportAlreadyPresent")
            Status("CalStart");
        PlaneTrial.Text = "";
        _planeMessage = hadResult ? ("PlaneResultStale", []) : null;
        RefreshPlaneRows(SelectedPlaneInput);
        if (IsPlane) RefreshPlane();
    }

    private void ShowPlaneMessage(string key)
    {
        _planeMessage = (key, []);
        RefreshPlane();
    }

    private void RefreshPlaneRows(PlaneInput? selection)
    {
        _refreshingPlane = true;
        try
        {
            var results = _planeFit?.Fit.Checks.Concat(_planeFit.Validation.Checks)
                .ToDictionary(check => check.Id, StringComparer.Ordinal);
            var rows = CurrentPlaneInputs.Select(input =>
            {
                var check = results?.GetValueOrDefault(input.Correspondence.Id);
                var error = !IsCurrent(input) ? T("PlanePointStale") : check is null ? "—" :
                    !check.Inside ? T("PlaneOutside") : check.ErrorMm.ToString("F2", CultureInfo.CurrentCulture);
                return new PlaneRow(input, T("CalGroup" + input.Correspondence.Group), error);
            }).ToArray();
            PlanePoints.ItemsSource = rows;
            PlanePoints.SelectedItem = rows.FirstOrDefault(row => row.Input == selection);
        }
        finally { _refreshingPlane = false; }
    }

    private void RefreshPlane()
    {
        if (!_ready || !IsPlane) return;
        var busy = Busy;
        var blocker = PlaneBlocker();
        var useScara = UseScaraContacts.IsChecked == true;
        PlaneModeInstructions.Text = T(useScara ? "PlaneScaraModeHint" : "PlaneModeHint");
        var inputs = CurrentPlaneInputs.ToArray();
        var fitCount = inputs.Count(input => input.Correspondence.Group == CalibrationGroup.Fit);
        var validationCount = inputs.Length - fitCount;
        var step = _samples.Count == 0 || blocker is "CalNoIntrinsics" or "PlaneNeedsHeight" or "PlaneNeedsBaseFrame" or "PlaneNeedsGeometry" or "PlaneNeedsTolerance"
            ? 1 : _planeFit is not null || blocker is null && validationCount > 0 ? 3 : 2;
        ShowWorkflowStep(step);
        MountSelection.IsEnabled = !busy;
        PlaneWorkspace.IsEnabled = !busy;
        PlaneHeight.IsEnabled = PlaneBase.IsEnabled = PlaneTolerance.IsEnabled = PlaneFullGeometry.IsEnabled = !busy;
        PlaneHeightPanel.Visibility = Show(useScara || _planeFit is { Passed: true } || PlaneSameTcp.IsChecked == true);
        var heightLabel = T(useScara ? "PlaneHeightLabel" : "PlaneOutputZLabel");
        var heightHint = T(useScara ? "PlaneHeightHint" : "PlaneOutputZHint");
        PlaneHeightCaption.Text = heightLabel;
        PlaneHeightCaption.ToolTip = PlaneHeight.ToolTip = heightHint;
        System.Windows.Automation.AutomationProperties.SetName(PlaneHeight, heightLabel);
        PlaneChangeIntrinsics.IsEnabled = !busy;
        PlaneUseIntrinsics.Visibility = Show(_currentIntrinsicResult is not null || _offeredPath is not null);
        PlaneUseIntrinsics.IsEnabled = !busy;
        PlaneProjectIntrinsics.Visibility = Show(ProjectIntrinsicCandidates().Count > 0);
        PlaneProjectIntrinsics.IsEnabled = !busy;
        PlaneIntrinsicsLabel.Text = _intrinsics is { } intrinsics
            ? T("CalIntrinsicSourceInfo", intrinsics.Conditions.Camera, intrinsics.Width, intrinsics.Height,
                intrinsics.GeometryId[..12], T(_intrinsicSourceKey ?? "CalIntrinsicFile"), _intrinsicPath ?? "")
            : T("CalNoIntrinsics");
        var guidance = blocker switch
        {
            "CalScaraCommonFrame" => T("ScaraFrameMismatch", EffectiveConvention().BaseFrame, PlaneBaseFrame),
            "CalScaraBoardsNeeded" => T("ScaraBoardsProgress", ScaraBoardSamples().Length),
            "CalScaraContactsNeeded" => T("ScaraContactsProgress", fitCount, validationCount),
            "PlaneStalePoints" when useScara => T("ScaraStaleContacts", inputs.Count(input => !IsCurrent(input))),
            null => null,
            _ => T(blocker)
        };
        PlaneStatus.Text = busy || _status is "CalOperationFailed" or "CalCancelled" or "CalSaved" or
            "CalImportedExtrinsics" or "CalImportAlreadyPresent" ? T(_status, _statusArgs) :
            _planeMessage is { } message ? T(message.Key, message.Values) :
            (_samples.Count == 0 && !useScara ? T("PlaneChoosePhoto") : guidance is not null ? guidance :
                validationCount == 0 ? T("PlaneAddIndependentCheck") : "");
        NextButton.Visibility = SampleButton.Visibility = DetectButton.Visibility = Visibility.Collapsed;
        ImportButton.IsEnabled = DirectoryButton.IsEnabled = !busy;
        DirectoryButton.Visibility = Visibility.Visible;
        SolveButton.Content = T(useScara ? "CalScaraSolve" : blocker is null && validationCount == 0 ? "PlaneTrialSolve" : "CalExternalStep3");
        SolveButton.IsEnabled = !busy && blocker is null;
        SolveButton.ToolTip = guidance;
        System.Windows.Controls.ToolTipService.SetShowOnDisabled(SolveButton, true);
        SolveButton.Visibility = Show(useScara || fitCount >= 4);
        ExportButton.Visibility = Show(HasExportableResult);
        ExportButton.IsEnabled = !busy && HasExportableResult;
        CancelButton.IsEnabled = _job is { IsCancellationRequested: false };
        CancelButton.Visibility = Show(busy);
        SetPrimaryAction(HasExportableResult ? ExportButton : step == 3 && blocker is null ? SolveButton :
            _samples.Count == 0 ? ImportButton : null);
        PlaneDetect.IsEnabled = !busy && EffectiveSamples.Length > 0 && BoardIsValid();
        ScaraBoardActions.Visibility = Show(useScara);
        ScaraBoardActions.IsEnabled = !busy;
        PlaneAdd.IsEnabled = !busy && _planePixel.HasValue && _planePixelSample == Selected;
        PlaneUpdate.IsEnabled = PlaneDelete.IsEnabled = !busy && SelectedPlaneInput is not null;
        PlaneImportActions.Visibility = Show(_planeFit is not null);
        PlaneCollectInstructions.Text = T(useScara ? "CalScaraCollect" : "PlaneCollectHint");
        PlanePointTitle.Text = T(useScara ? "PlanePointsTitle" : "PlaneBoardPointsTitle");
        ScaraContactFields.Visibility = Show(useScara);
        ScaraMarkHeading.IsEnabled = !busy && _planePixelSample == Selected && _planePixel.HasValue;
        ScaraSaveReport.Visibility = Show(useScara && _scaraFit is not null);
        ScaraSaveReport.IsEnabled = !busy;
        ScaraHeadingStatus.Text = _scaraHeadingPhoto == Selected && _scaraHeading is { } head ? $"({head.X:F1}, {head.Y:F1})" : "";
        PlaneGroupSummary.Text = T("PlaneGroupSummary", fitCount, validationCount);
        PlaneReuseSummary.Text = T("PlaneReuseSummary", _samples.Count, _samples.Count(s => s.Observation?.Found == true),
            _samples.Count(s => s.Pair?.BaseFromEnd is not null)) + (_samples.Any(s => s.Pair is
            { Provenance: RobotPoseProvenance.Target or RobotPoseProvenance.Unverified }) ? "\n" + T("PlaneDiagnosticPoses") : "");
        PlanePixelText.Text = _planePixel is { } p ? T("PlaneSelectedPixel", p.X, p.Y) : T("PlaneClickPixel");
        if (_planeFit is { } fit)
        {
            PlaneResult.Text = T(fit.Passed ? PlaneSuccessMessage : fit.Validation.Checks.Count == 0 ? "PlaneNeedsValidation" : "PlaneReviewErrors") +
                "\n" + T("PlaneFitStats", fit.Fit.Checks.Count, fit.Fit.RmsMm, fit.Fit.MaxMm,
                    fit.Validation.Checks.Count > 0
                        ? T("PlaneValidationStats", fit.Validation.Checks.Count, fit.Validation.RmsMm, fit.Validation.MaxMm)
                        : T("PlaneValidationNotMeasured"));
            if (!fit.Passed)
            {
                var all = fit.Validation.Checks.Concat(fit.Fit.Checks);
                if (all.FirstOrDefault(p => !p.Inside) is { } outside)
                    PlaneResult.Text += "\n" + T("PlaneCheckOutside", outside.Id);
                else if (all.MaxBy(p => p.ErrorMm) is { } worst && worst.ErrorMm > fit.Map.ToleranceMm)
                    PlaneResult.Text += "\n" + T("PlaneWorstCheck", worst.Id, worst.ErrorMm, fit.Map.ToleranceMm);
            }
        }
        else if (_scaraFit is { } scara)
        {
            var guidanceRows = ScaraLimitGuidance(scara.BoardValidationRmsPixels, scara.Contacts,
                Number(MaxPixels.Text, double.NaN), Number(MaxMm.Text, double.NaN), Number(MaxDegrees.Text, double.NaN));
            PlaneResult.Text = string.Join("\n", guidanceRows.Prepend(FormatScaraResult(scara)));
        }
        else PlaneResult.Text = "";
        _refreshingPlane = true;
        try { if (PlanePhotos.SelectedItem != Selected) PlanePhotos.SelectedItem = Selected; }
        finally { _refreshingPlane = false; }
        RefreshImportTarget();
    }

    private string PlaneSuccessMessage => double.IsFinite(PlaneZ) ? "PlaneVerified" : "PlaneSetOutputZ";

    private void DrawPlaneOverlay()
    {
        if (!IsPlane || _preview is not { } image || _displayed is not { } sample || sample != Selected)
        { PlaneViewport.RecognitionOverlays = null; return; }
        var space = image.CoordinateSpace.Id;
        var overlays = new List<RecognitionOverlay>();
        if (sample.Observation is { Found: true } observation)
            overlays.Add(new(RecognitionOverlayKind.Points, "", observation.Corners.Points, space));
        foreach (var row in CurrentPlaneInputs.Where(row => row.Photo == sample))
            overlays.Add(new(RecognitionOverlayKind.Label, row.Correspondence.Id, [row.Correspondence.Pixel], space));
        var heading = UseScaraContacts.IsChecked == true
            ? _scaraHeadingPhoto == sample ? _scaraHeading : null
            : _planeProductPhoto == sample ? _planeProductHead : null;
        if (heading is { } head)
        {
            overlays.Add(new(RecognitionOverlayKind.Label, T("PlaneHeadLabel"), [head], space));
            if (_planePixel is { } center && center != head && _planePixelSample == sample)
                overlays.Add(new(RecognitionOverlayKind.Polyline, "", [center, head], space));
        }
        if (_planePixel is { } pixel && _planePixelSample == sample)
            overlays.Add(new(RecognitionOverlayKind.Points, "", [pixel], space));
        PlaneViewport.RecognitionOverlays = overlays;
    }

    private sealed record PlaneInput(Sample Photo, CalibrationReference Reference, PlaneCorrespondence Correspondence,
        double PlaneHeight, string BaseFrame, int ImageWidth, int ImageHeight, ScaraContact? Contact);
    private sealed record PlaneRow(PlaneInput Input, string Group, string Error)
    {
        public string Id => Input.Correspondence.Id;
        public double U => Input.Correspondence.Pixel.X;
        public double V => Input.Correspondence.Pixel.Y;
        public double X => Input.Correspondence.BaseXY.X;
        public double Y => Input.Correspondence.BaseXY.Y;
    }
}

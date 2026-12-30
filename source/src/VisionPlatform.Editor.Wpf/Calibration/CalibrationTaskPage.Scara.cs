using System.Windows;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private Point2D? _scaraHeading;
    private Sample? _scaraHeadingPhoto;
    private ScaraPlaneFit? _scaraFit;

    private void ScaraMarkHeading_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || Selected is null || _planePixelSample != Selected || _planePixel is not { } pixel) return;
        _scaraHeading = pixel;
        _scaraHeadingPhoto = Selected;
        PlaneTrial.Text = "";
        RefreshPlane();
        DrawPlaneOverlay();
    }

    private void PresentScaraTrial(Point2D center)
    {
        if (_scaraFit is not { } fit || _intrinsics is not { } camera || _preview is not { } image ||
            !MatchesOriginalGeometry(image, camera) || Selected != _scaraHeadingPhoto || _scaraHeading is not { } heading ||
            heading == center) return;
        try
        {
            var result = ScaraPlaneCalibration.Project(fit, camera, center, heading);
            PlaneTrial.Text = T("CalScaraProjection", result.Position.Xmm, result.Position.Ymm, result.Position.Zmm, result.AngleDegrees);
        }
        catch (ArgumentException ex) { PlaneTrial.Text = ex.Message; }
    }

    private Sample[] ScaraBoardSamples() => EffectiveSamples.Where(s => s.Observation?.Found == true && s.Confirmed &&
        s.Pair?.BaseFromEnd is not null && s.Pair.Provenance != RobotPoseProvenance.Target && PlaneSampleMatches(s)).ToArray();

    private string? ScaraBlocker()
    {
        if (EffectiveConvention().BaseFrame != PlaneBaseFrame) return "CalScaraCommonFrame";
        if (ScaraBoardSamples().Length < 6) return "CalScaraBoardsNeeded";
        var inputs = _planeInputs.Where(p => p.Contact is not null).ToArray();
        if (inputs.Any(input => !IsCurrent(input))) return "PlaneStalePoints";
        return inputs.Count(p => p.Contact!.Group == CalibrationGroup.Fit) < 2 ||
            !inputs.Any(p => p.Contact!.Group == CalibrationGroup.Validation) ? "CalScaraContactsNeeded" : null;
    }

    private async Task SolveScaraAsync()
    {
        var camera = _intrinsics!;
        var height = PlaneZ;
        var rows = ScaraBoardSamples();
        var boards = GroupScaraBoardSamples(rows);
        var inputs = _planeInputs.Where(p => p.Contact is not null).ToArray();
        var references = inputs.Select(p => p.Reference).Concat(rows.Select(row => row.Reference))
            .Append(_intrinsicReference).Append(_poseReference).OfType<CalibrationReference>().Distinct().ToArray();
        ResetPlaneResult();
        await RunJob("CalSolving", ct =>
        {
            CheckReferences(references, ct);
            return ScaraPlaneCalibration.Solve(boards, inputs.Select(p => p.Contact!).ToArray(), camera, height, ct);
        }, fit =>
        {
            _scaraFit = fit;
            Status("CalScaraSolved");
        });
    }

    private static HandEyeSample[] GroupScaraBoardSamples(Sample[] rows)
    {
        var held = Math.Clamp(rows.Length / 4, 1, 5);
        var indices = Enumerable.Range(0, held).Select(i => (2 * i + 1) * rows.Length / (2 * held)).ToHashSet();
        return rows.Select((row, i) => new HandEyeSample(row.SolveName, row.Observation!, row.Orientation,
            row.Pair!.BaseFromEnd!, indices.Contains(i) ? CalibrationGroup.Validation : CalibrationGroup.Fit, true)).ToArray();
    }

    private static string FormatScaraResult(ScaraPlaneFit fit) => T("CalScaraMetrics", fit.AngleOffsetDegrees,
        fit.BoardFitRmsPixels, fit.BoardValidationRmsPixels) + "\n" + string.Join("\n", fit.Contacts.Select(c =>
        T("CalScaraResultRow", c.Id, T("CalGroup" + c.Group), c.Position.Xmm, c.Position.Ymm, c.Position.Zmm,
            c.AngleDegrees, c.ErrorMm, c.ErrorDegrees)));

    private async void ScaraSaveReport_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || _scaraFit is not { } fit || _intrinsics is not { } camera ||
            SelectOutputPath("four-axis-contact-diagnostic.json") is not { } path) return;
        var continuation = _lastScaraContinuation;
        var contacts = continuation?.Contacts ?? _planeInputs.Select(row => row.Contact).OfType<ScaraContact>().ToArray();
        var references = continuation is null ? _planeInputs.Where(row => row.Contact is not null)
            .ToDictionary(row => row.Contact!.Id, row => row.Reference, StringComparer.OrdinalIgnoreCase) : continuation.ContactPhotoReferences;
        await SaveDocumentAsync(path, new
        {
            Type = "visionforge.scara-contact-diagnostic", Verified = false, BaseFrame = IsPlane ? PlaneBaseFrame : EffectiveConvention().BaseFrame,
            IntrinsicsFingerprint = camera.GeometryId, fit.PlaneZmm, fit.AngleOffsetDegrees,
            BaseFromCameraMetres = fit.BaseFromCamera.Rows(), fit.BoardFitRmsPixels, fit.BoardValidationRmsPixels,
            SameBaseConfirmed = continuation?.SameBaseConfirmed, ExcludedBoardPhotos = continuation?.ExcludedBoardPhotos,
            ContactPhotoReferences = references,
            ResultHint = ScaraResultHint(), InputContacts = contacts,
            fit.Contacts
        });
    }
}

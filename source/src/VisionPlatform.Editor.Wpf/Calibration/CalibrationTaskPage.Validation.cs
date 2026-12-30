using System.IO;
using System.Windows;
using System.Windows.Controls;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private readonly record struct PhotoSize(int Width, int Height)
    {
        public override string ToString() => $"{Width}×{Height}";
    }

    private sealed record ResolutionChoice(PhotoSize Size, string Label);
    private PhotoSize? _resolution;
    private bool _explicitResolution;
    private bool MustChooseResolution => Resolution.Visibility == Visibility.Visible && _resolution is null;

    private bool CaptureFieldsReady => new[] { CameraName, LensName, CaptureNotes }.All(field => CaptureError(field) is null);
    private Sample[] _repeatedViews = [];
    private bool PairingReady => GeometryIsConfirmed && (!UsesTcpOffset || _flangeFromTcp is not null) && EffectiveSamples.All(s => s.Pair?.BaseFromEnd is not null &&
        (s.Capture is null || s.MatchedManualPose?.SettledConfirmed == true));
    private bool HasExportableResult => IsPlane ? _planeFit?.Passed == true && double.IsFinite(PlaneZ) :
        _intrinsicFit is not null || _externalFit is { Passed: true, DiagnosticOnly: false };

    internal bool HasWork => _edited || _samples.Count > 0 || _intrinsicReference is not null || _poseReference is not null;

    private static string? CaptureError(TextBox field) => field.Text.Trim().Length switch
    {
        0 => "CalRequiredField",
        > 1024 => "CalFieldLength",
        _ => null
    };

    private bool BoardIsValid()
    {
        try { _ = ReadBoard(); return true; }
        catch (ArgumentException) { return false; }
    }

    private string? SolveBlocker()
    {
        var included = EffectiveSamples;
        if (!BoardIsValid()) return "CalBoardInput";
        if (!_external && !CaptureFieldsReady) return "CalRecordCapture";
        if (_external && _intrinsics is null) return "CalNoIntrinsics";
        if (_external && !GeometryIsConfirmed) return "CalGeometryMissing";
        if (_external && !PairingReady) return "CalPairingIncomplete";
        if (MustChooseResolution) return "CalChooseResolution";
        if (included.Length < 5) return "CalTooFewSamples";
        if (included.Any(s => !s.Detected)) return "CalDetectBeforeSolve";
        if (included.Any(s => s.Observation?.Found != true || s.ReferenceState != CalibrationReferenceState.Matched))
            return "CalReviewFailedSamples";
        if (!_external && _repeatedViews.Length > 0) return "CalRepeatedViews";
        if (!_external) return null;
        if (!GroupsValid) return "CalInvalidGroups";
        if (included.Any(s => !s.Confirmed)) return "CalCheckOrientation";
        try { ReadLimits().Validate(); }
        catch (ArgumentException) { return "CalInvalidLimits"; }
        return null;
    }

    private void UpdateInputHints()
    {
        SetFieldError(CameraName, CameraNameError);
        SetFieldError(LensName, LensNameError);
        SetFieldError(CaptureNotes, CaptureNotesError);
        BoardError.Text = BoardIsValid() ? "" : T("CalBoardInput");
        BoardError.Visibility = Show(BoardError.Text.Length > 0);
        GeometryError.Text = !_external || GeometryIsConfirmed ? "" : T("CalGeometryMissing");
        GeometryError.Visibility = Show(GeometryError.Text.Length > 0);
        ValidationHint.Text = _samples.Count > 0 && !Busy && SolveBlocker() is { } reason ? T(reason) : "";
        if (!_external && !Busy && _repeatedViews.Length > 0)
            ValidationHint.Text = T("CalRepeatedPhoto", _repeatedViews.Length, _repeatedViews[0].Name);
        ValidationHint.Visibility = Show(ValidationHint.Text.Length > 0);
        var kind = Value<CalibrationBoardKind>(BoardKind);
        var circles = kind != CalibrationBoardKind.Chessboard;
        var nominal = UseNominal.IsChecked == true;
        ColumnsLabel.Text = T(circles ? "CalDotColumns" : "CalColumns");
        RowsLabel.Text = T(circles ? "CalDotRows" : "CalRows");
        ColumnsLabel.ToolTip = RowsLabel.ToolTip = T(circles ? "CalTipDots" : "CalTipCorners");
        var tip = T("CalBoardHelp" + kind);
        NominalLabel.Text = T(kind == CalibrationBoardKind.AsymmetricCircles ? "CalNominalHalfStep" : circles ? "CalNominalSpacing" : "CalNominal") + (nominal ? " *" : "");
        MeasuredLabel.Text = T(kind == CalibrationBoardKind.AsymmetricCircles ? "CalMeasuredHalfStep" : circles ? "CalMeasuredSpacing" : "CalMeasured") + (!nominal ? " *" : "");
        NominalLabel.ToolTip = T("CalTipNominal") + " " + tip;
        MeasuredLabel.ToolTip = T("CalTipMeasured") + " " + tip;
        NominalPitch.IsEnabled = nominal;
        MeasuredPitch.IsEnabled = !nominal;
    }

    private static void SetFieldError(TextBox field, TextBlock error)
    {
        var key = CaptureError(field);
        error.Text = key is null ? "" : T(key);
        error.Visibility = Show(key is not null);
    }

    private async Task<bool> InspectImageSizesAsync()
    {
        var pending = _samples.Where(s => !s.Excluded && s.Size is null).ToArray();
        if (pending.Length > 0)
        {
            var completed = false;
            await RunJob("CalLoading", ct => pending.Select(s =>
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var frame = ImageFile.Load(s.Path);
                    return (Sample: s, Size: (PhotoSize?)new PhotoSize(frame.Width, frame.Height));
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or OpenCvSharp.OpenCVException)
                {
                    return (Sample: s, Size: (PhotoSize?)null);
                }
            }).ToArray(), sizes =>
            {
                foreach (var (sample, size) in sizes) sample.Size = size;
                RefreshResolution();
                completed = true;
            });
            if (!completed) return false;
        }
        if (!MustChooseResolution) return true;
        Status("CalChooseResolution");
        Resolution.Focus();
        return false;
    }

    private void ResetResolution(bool keepSelection = false)
    {
        if (!keepSelection) { _resolution = null; _explicitResolution = false; }
        RefreshResolution();
    }

    private void RefreshResolution()
    {
        if (_external) return;
        var sizes = _samples.Where(s => !s.Excluded && s.Size.HasValue).GroupBy(s => s.Size!.Value)
            .OrderBy(group => group.Key.Width).ThenBy(group => group.Key.Height)
            .Select(group => new ResolutionChoice(group.Key, T("CalResolutionCount", group.Key, group.Count()))).ToArray();
        if (sizes.Length <= 1 || !_explicitResolution || !sizes.Any(choice => choice.Size == _resolution))
        {
            _explicitResolution = false;
            _resolution = sizes.Length == 1 ? sizes[0].Size : null;
        }
        var previous = _changing;
        _changing = true;
        try
        {
            Resolution.DisplayMemberPath = nameof(ResolutionChoice.Label);
            Resolution.ItemsSource = sizes;
            Resolution.SelectedItem = sizes.FirstOrDefault(choice => choice.Size == _resolution);
            Resolution.Visibility = Show(sizes.Length > 1);
            ResolutionSummary.Text = sizes.Length > 1
                ? T("CalResolutionOptions", string.Join(" · ", sizes.Select(choice => choice.Label))) : "";
            ResolutionSummary.Visibility = Show(sizes.Length > 1);
        }
        finally { _changing = previous; }
        UpdateResolutionState();
    }

    private void UpdateResolutionState()
    {
        foreach (var sample in _samples)
        {
            sample.OtherSize = _resolution is not null && sample.Size is not null && sample.Size != _resolution;
            sample.LanguageChanged();
        }
    }
}

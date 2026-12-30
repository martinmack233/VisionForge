using System.Windows;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private CartesianPoseEditor _offsetEditor = null!;
    private RigidCalibrationPose? _flangeFromTcp;
    private RobotPoseConvention? _poseFileConvention;
    private bool UsesTcpOffset => Value<RobotEndKind>(EndKind) == RobotEndKind.Flange && UseTcpOffset.IsChecked == true;
    private bool CanUseFilePoses(RobotPoseConvention convention) => _poseFileConvention == convention;

    private string? FeedbackToolId(RobotPoseConvention convention) => convention.EndKind == RobotEndKind.FixedTcp &&
        CanUseFilePoses(convention) && _poses is not null
        ? _poses.Values.Where(p => !p.ToolConflict).Select(p => p.ToolId).OfType<string>().FirstOrDefault() : null;

    private bool ManualToolMatches(CalibrationManualPose pose, RobotPoseConvention convention) =>
        pose.ToolId is null || FeedbackToolId(convention) is not { } tool || pose.ToolId == tool;

    private static bool ManualFramesMatch(CalibrationManualPose pose, RobotPoseConvention convention) =>
        (pose.BaseFrame is null || pose.BaseFrame == convention.BaseFrame) &&
        (pose.EndFrame is null || pose.EndFrame == convention.EndFrame) &&
        (pose.EndKind is null || pose.EndKind == convention.EndKind);

    private RobotPoseConvention EffectiveConvention()
    {
        var feedback = ReadConvention();
        return UsesTcpOffset ? new(RobotMatrixDirection.BaseFromEnd, CalibrationLengthUnit.Metres,
            feedback.BaseFrame, RobotEndKind.FixedTcp, OffsetTcpFrame.Text.Trim()) : feedback;
    }

    private void FeedbackEndChanged()
    {
        if (!CanChange) return;
        var kind = Value<RobotEndKind>(EndKind);
        var manual = _samples.Select(sample => sample.ManualPose).LastOrDefault(pose => pose?.EndKind == kind);
        _changing = true;
        try
        {
            EndFrame.Text = _poseFileConvention is { } file && file.EndKind == kind ? file.EndFrame :
                manual?.EndFrame ?? (kind == RobotEndKind.FixedTcp ? "tcp" : "flange");
        }
        finally { _changing = false; }
        ConventionChanged();
    }

    private void OffsetChanged()
    {
        if (!CanChange) return;
        _edited = true;
        AssignPoses();
        Invalidate(false);
    }

    private void ReadToolTransform()
    {
        _flangeFromTcp = null;
        if (!UsesTcpOffset || _offsetEditor.Read(showError: false) is not { } offset) return;
        try
        {
            var target = EffectiveConvention();
            target.Validate();
            if (target.EndFrame != EndFrame.Text.Trim()) _flangeFromTcp = offset.ToBaseFromEnd();
        }
        catch (ArgumentException) { }
    }

    private void RefreshTcpPanel()
    {
        var flange = Value<RobotEndKind>(EndKind) == RobotEndKind.Flange;
        UseTcpOffset.Visibility = Show(flange);
        TcpOffsetPanel.Visibility = Show(UsesTcpOffset);
        var toolId = FeedbackToolId(ReadConvention());
        FeedbackHint.Text = flange ? T("CalFlangeFeedback") : T("CalFixedTcpFeedback") +
            (toolId is null ? "" : " " + T("CalPoseToolId", toolId));
        TcpOffsetError.Text = UsesTcpOffset && _flangeFromTcp is null ? T("CalTcpOffsetIncomplete") : "";
        TcpOffsetError.Visibility = Show(TcpOffsetError.Text.Length > 0);
    }

    private void OpenPoseReview_Click(object sender, RoutedEventArgs e) => Step(ReviewTab);

    private void UpdateSelectedPoseIssue(Sample? sample)
    {
        var orientation = sample is { Observation.Found: true, Confirmed: false };
        var text = sample?.Pair switch
        {
            { Error: { } error } => CalibrationMessage.Resolve(error),
            { Provenance: RobotPoseProvenance.Target or RobotPoseProvenance.Unverified } => T("CalDiagnosticPoseSource"),
            _ when sample?.Capture is not null && sample.MatchedManualPose?.SettledConfirmed != true => T("CalSelectedPoseTimePending"),
            { Provenance: RobotPoseProvenance.Unknown } when PoseSourceUnknown(sample!) => T("CalSelectedPoseSourcePending"),
            _ => ""
        };
        if (orientation) text = text.Length == 0 ? T("CalCheckOrientation") : text + "\n" + T("CalCheckOrientation");
        SelectedPoseIssueText.Text = text;
        SelectedPoseIssue.Visibility = Show(_external && text.Length != 0);
        OpenPoseReview.Visibility = Show(orientation);
    }

    private void ShowPoseMetadataFields(IEnumerable<string> fields)
    {
        var needed = fields.ToHashSet(StringComparer.Ordinal);
        PoseDirectionField.Visibility = Show(needed.Contains("matrix_direction"));
        PoseUnitField.Visibility = Show(needed.Contains("translation_unit"));
        PoseBaseField.Visibility = Show(needed.Contains("base_frame"));
        PoseAdvanced.IsExpanded = needed.Count != 0;
    }

    internal RigidCalibrationPose? PairedPose(string name) => _samples.Single(sample => sample.Name == name).Pair?.BaseFromEnd;
}

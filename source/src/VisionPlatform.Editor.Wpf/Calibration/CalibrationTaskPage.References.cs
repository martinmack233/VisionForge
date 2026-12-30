using System.IO;
using System.Text.Json;
using VisionPlatform.Algorithms.CameraCalibration;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private sealed record CheckedInputs(CameraCalibrationResource? Intrinsics, IReadOnlyDictionary<string, RobotPoseEntry>? Poses,
        ReferenceLabel IntrinsicState, ReferenceLabel PoseState, List<CalibrationIssue> Problems);

    // Status arguments are formatted again on a live language switch.
    private readonly record struct ReferenceLabel(string Key)
    {
        public override string ToString() => T(Key);
    }

    private static CheckedInputs CheckInputs(CalibrationReference? intrinsic, string? fingerprint, CalibrationReference? pose,
        RobotPoseConvention? convention, CancellationToken ct, CameraCalibrationResource? memory = null)
    {
        var problems = new List<CalibrationIssue>();
        var camera = intrinsic is null && memory?.GeometryId == fingerprint ? memory : null;
        IReadOnlyDictionary<string, RobotPoseEntry>? poses = null;
        var cameraState = camera is null ? "CalReferenceUnused" : "CalReferenceInMemory";
        var poseState = "CalReferenceUnused";
        if (intrinsic is null && camera is null && !string.IsNullOrEmpty(fingerprint))
        {
            cameraState = "CalReferenceMissing";
            problems.Add(new("intrinsics_reference", null, null, "Missing", "same intrinsics fingerprint", "CalActionIntrinsics"));
        }
        if (intrinsic is not null)
        {
            var state = intrinsic.Check(ct);
            cameraState = "CalReference" + state;
            if (state == CalibrationReferenceState.Matched)
            {
                try
                {
                    var loaded = CameraCalibrationStore.Load(intrinsic.Path, ct, intrinsic.Sha256);
                    if (loaded.GeometryId == fingerprint) camera = loaded;
                    else
                    {
                        cameraState = "CalReferenceChanged";
                        problems.Add(new("intrinsics_reference", null, null, $"{intrinsic.Path}: Changed", "same intrinsics fingerprint", "CalActionIntrinsics"));
                    }
                }
                catch (Exception ex) when (IsInputError(ex))
                {
                    cameraState = "CalPairInvalid";
                    problems.Add(new("intrinsics_reference", null, null, $"{intrinsic.Path}: {ex.Message}", "valid intrinsics JSON", "CalActionIntrinsics"));
                }
            }
            if (state != CalibrationReferenceState.Matched)
                problems.Add(new("intrinsics_reference", null, null, $"{intrinsic.Path}: {state}", "same intrinsics fingerprint", "CalActionRecoverFile"));
        }
        if (pose is not null)
        {
            var state = pose.Check(ct);
            if (state == CalibrationReferenceState.Matched)
            {
                try
                {
                    if (convention is null) throw new InvalidDataException(T("CalPoseConventionMissing"));
                    poses = RobotPoseFile.Load(pose.Path, convention, ct);
                    state = pose.Check(ct);
                    if (state != CalibrationReferenceState.Matched) poses = null;
                }
                catch (Exception ex) when (IsInputError(ex))
                {
                    problems.Add(new("pose_reference", null, pose.Path, ex.Message, "valid pose JSON", "CalActionPose"));
                }
            }
            if (state != CalibrationReferenceState.Matched)
                problems.Add(new("pose_reference", null, pose.Path, state.ToString(), "same pose file SHA-256", "CalActionRecoverFile"));
            poseState = state == CalibrationReferenceState.Matched && poses is null ? "CalPairInvalid" : "CalReference" + state;
        }
        return new(camera, poses, new(cameraState), new(poseState), problems);
    }

    private static bool IsInputError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or FormatException;

    private void ApplyInputs(CheckedInputs inputs)
    {
        _intrinsics = inputs.Intrinsics;
        _poses = inputs.Poses;
        if (_intrinsics is not null) _wrongIntrinsicFile = null;
        _inputIssues.RemoveAll(i => i.Code is "pose_reference" or "intrinsics_reference");
        _inputIssues.AddRange(inputs.Problems);
    }

    private void ShowInputStatus(CheckedInputs inputs)
    {
        var matched = _samples.Count(s => s.ReferenceState == CalibrationReferenceState.Matched);
        if (_external) Status("CalTaskInputs", matched, _samples.Count, inputs.IntrinsicState, inputs.PoseState);
        else Status("CalTaskPhotos", matched, _samples.Count);
    }

    // Files whose hashes match but whose calibration data are invalid need a new import.
    // Offering the same file from a different directory would not fix those errors.
    private bool NeedsFileRecovery(string code) => _inputIssues.Any(i => i.Code == code && i.Action == "CalActionRecoverFile");

    internal string[] ProblemFolders()
    {
        var files = _samples.Where(s => s.ReferenceState != CalibrationReferenceState.Matched).Select(s => s.Path);
        if (_intrinsicReference is not null && NeedsFileRecovery("intrinsics_reference")) files = files.Append(_intrinsicReference.Path);
        if (_poseReference is not null && NeedsFileRecovery("pose_reference")) files = files.Append(_poseReference.Path);
        return files.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

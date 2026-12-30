using System.Security.Cryptography;
using System.Text.Json;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Algorithms.CameraCalibration;

public enum CalibrationTaskMode { Intrinsics, EyeToHand }
public enum CalibrationReviewState { NotSolved, SolveFailed, VerificationFailed, Verified, IntrinsicsSolved, DiagnosticOnly }
public enum CalibrationReferenceState { Matched, Missing, Changed, Unreadable }

public sealed record CalibrationReference(string Path, string Sha256)
{
    public static CalibrationReference Read(string file, CancellationToken ct = default) => new(System.IO.Path.GetFullPath(file), Hash(file, ct));

    public CalibrationReferenceState Check(CancellationToken ct = default)
    {
        try { return Sha256.Equals(Hash(Path, ct), StringComparison.OrdinalIgnoreCase) ? CalibrationReferenceState.Matched : CalibrationReferenceState.Changed; }
        catch (FileNotFoundException) { return CalibrationReferenceState.Missing; }
        catch (DirectoryNotFoundException) { return CalibrationReferenceState.Missing; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return CalibrationReferenceState.Unreadable; }
    }

    private static string Hash(string file, CancellationToken ct)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        if (stream.Length > 128 * 1024 * 1024) throw new IOException("标定输入文件超过 128 MiB。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int n;
        while ((n = stream.Read(buffer)) > 0) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, n); }
        ct.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

public sealed record CalibrationCaptureSource(string DeviceId, CameraFrameInfo Frame, string? StoredPixelFormat = null);
public sealed record CalibrationManualPose(double[][] BaseFromEndMetres, string Source, DateTimeOffset? Time, string ConventionSource,
    bool SettledConfirmed = false, string? BaseFrame = null, string? EndFrame = null, RobotEndKind? EndKind = null,
    RobotPoseProvenance Provenance = RobotPoseProvenance.Unknown)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RobotCartesianPose? CartesianInput { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolId { get; init; }
}
public sealed record CalibrationTaskSample(CalibrationReference Image, CalibrationGroup Group, BoardOrientation Orientation,
    bool OrientationConfirmed, string Exclusion, CalibrationCaptureSource? Capture = null, CalibrationManualPose? ManualPose = null,
    bool RequireExplicitPairing = false, bool? Excluded = null);
public sealed record CalibrationToolOffset(bool Enabled, string TcpFrame, RobotCartesianPose? CartesianInput);
public sealed record CalibrationTaskDocument(int Version, CalibrationTaskMode Mode, BoardDetectionOptions Board,
    double NominalPitch, double MeasuredPitch, CameraCaptureConditions Conditions, CalibrationTaskSample[] Samples,
    CalibrationReference? Intrinsics, string? IntrinsicsFingerprint, CalibrationReference? Poses, RobotPoseConvention? Convention,
    string? ConventionSource, HandEyeLimits Limits, string GeometryNotes, bool GeometryConfirmed,
    CameraMount Mount = CameraMount.EyeToHand, bool LegacyFeedbackConfirmed = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CalibrationToolOffset? ToolOffset { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RobotPoseConvention? PoseFileConvention { get; init; }
}
public sealed record CalibrationIssue(string Code, string? Photo, string? PoseRecord, string? Actual, string Expected, string Action);
public sealed record CalibrationDiagnosticSample(string Photo, string ImagePath, CalibrationGroup Group, BoardOrientation Orientation,
    bool OrientationConfirmed, string Exclusion, string? PoseSource, DateTimeOffset? PoseTime, CalibrationCaptureSource? Capture,
    double? ReprojectionPx, double? TranslationMm, double? RotationDegrees, bool Excluded = false)
{
    public string ReprojectionState => ReprojectionPx is null ? "not_calculated" : "calculated";
    public string VerificationState => TranslationMm is null || RotationDegrees is null ? "not_calculated" : "calculated";
}
public sealed record CalibrationDiagnostics(int Version, CalibrationTaskMode Mode, CalibrationReviewState State, DateTimeOffset CreatedAt,
    RobotPoseConvention? Convention, string? ConventionSource, string? IntrinsicsFingerprint, CalibrationIssue[] Issues,
    CalibrationDiagnosticSample[] Samples, HandEyeLimits Limits, HandEyeGroupMetrics? Fit, HandEyeGroupMetrics? Validation, string? SolveError)
{
    public double? IntrinsicsMaximumViewNormalAngle { get; init; }
    public CalibrationTiltSpan? IntrinsicsTiltSpan { get; init; }
    public CalibrationCoverage? IntrinsicsPositionCoverage { get; init; }
}

public static class CalibrationTaskStore
{
    /// <summary>Write a new self-contained folder. Keep image names intact for pose pairing.</summary>
    public static void SavePortable(string destination, CalibrationTaskDocument task,
        CameraCalibrationResource? memoryIntrinsics = null, CancellationToken ct = default)
    {
        Validate(task);
        ct.ThrowIfCancellationRequested();
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (Path.Exists(target)) throw new IOException("请选择新目录，不能覆盖已有标定任务。");
        var staging = Path.Combine(Parent(target), ".calibration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            CalibrationReference Copy(CalibrationReference reference, string folder, bool photo = false)
            {
                ct.ThrowIfCancellationRequested();
                var path = reference.Path;
                var extension = Path.GetExtension(path).ToLowerInvariant();
                if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path).Contains(':') ||
                    (photo ? extension is not (".png" or ".bmp" or ".jpg" or ".jpeg" or ".tif" or ".tiff") : extension != ".json"))
                    throw new InvalidDataException($"不支持的标定输入文件：{path}");
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"标定输入不能是符号链接：{path}");
                var output = Path.Combine(Directory.CreateDirectory(Path.Combine(staging, folder)).FullName, Path.GetFileName(path));
                using (var input = File.OpenRead(path))
                using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (input.Length is < 1 or > 128 * 1024 * 1024)
                        throw new InvalidDataException($"标定文件为空或超过 128 MiB：{path}");
                    var buffer = new byte[128 * 1024];
                    int read;
                    while ((read = input.Read(buffer)) != 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        file.Write(buffer, 0, read);
                    }
                }
                var copied = reference with { Path = output };
                if (copied.Check(ct) != CalibrationReferenceState.Matched)
                    throw new InvalidDataException($"文件已变化，请重新核对标定输入：{path}");
                return copied;
            }

            var camera = task.Intrinsics is { } original ? Copy(original, "camera") : null;
            if (camera is null && memoryIntrinsics is not null)
            {
                var path = Path.Combine(staging, "intrinsics.json");
                CameraCalibrationStore.Save(path, memoryIntrinsics, ct);
                camera = CalibrationReference.Read(path, ct);
            }
            if (camera is null ? !string.IsNullOrEmpty(task.IntrinsicsFingerprint) :
                CameraCalibrationStore.Load(camera.Path, ct, camera.Sha256).GeometryId != task.IntrinsicsFingerprint)
                throw new InvalidDataException("内参缺失或与任务不匹配，请重新选择内参。");
            var poses = task.Poses is { } poseFile ? Copy(poseFile, "poses") : null;
            if (poses is not null && (task.PoseFileConvention ?? task.Convention) is { } convention)
                _ = RobotPoseFile.Load(poses.Path, convention, ct);
            var portable = task with
            {
                Intrinsics = camera, Poses = poses,
                Samples = task.Samples.Select((s, i) => s with { Image = Copy(s.Image, $"photos/{i + 1:D3}", true) }).ToArray()
            };
            var taskFile = Path.Combine(staging, "task.json");
            Save(taskFile, portable, ct);
            _ = Load(taskFile, ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public static void Save(string path, CalibrationTaskDocument task, CancellationToken ct = default)
    {
        Validate(task);
        var folder = Parent(path);
        CalibrationReference? MakeRelative(CalibrationReference? value)
        {
            if (value is null) return null;
            var relative = Path.GetRelativePath(folder, Path.GetFullPath(value.Path));
            return value with { Path = relative };
        }
        var portable = task with
        {
            Samples = task.Samples.Select(s => s with { Image = MakeRelative(s.Image)! }).ToArray(),
            Intrinsics = MakeRelative(task.Intrinsics), Poses = MakeRelative(task.Poses)
        };
        EyeToHandCalibration.WriteJson(path, portable, ct);
    }

    public static CalibrationTaskDocument Load(string path, CancellationToken ct = default)
    {
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > CameraCalibrationStore.MaximumResourceBytes)
            throw new InvalidDataException("标定任务文件须在 1 MiB 内。");
        ct.ThrowIfCancellationRequested();
        var task = JsonSerializer.Deserialize<CalibrationTaskDocument>(file, JsonDefaults.Options)
            ?? throw new InvalidDataException("标定任务为空。");
        Validate(task);
        var root = Parent(path);
        CalibrationReference? Resolve(CalibrationReference? reference) => reference is null ? null :
            reference with { Path = Path.GetFullPath(reference.Path, root) };
        return task with
        {
            Samples = task.Samples.Select(s => s with { Image = Resolve(s.Image)! }).ToArray(),
            Intrinsics = Resolve(task.Intrinsics), Poses = Resolve(task.Poses)
        };
    }

    public static CalibrationTaskDocument Relocate(CalibrationTaskDocument task, string oldFolder, string newFolder)
    {
        oldFolder = Path.GetFullPath(oldFolder);
        newFolder = Path.GetFullPath(newFolder);
        CalibrationReference? Move(CalibrationReference? value)
        {
            if (value is null) return null;
            var relative = Path.GetRelativePath(oldFolder, value.Path);
            if (Path.IsPathFullyQualified(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return value;
            return value with { Path = Path.GetFullPath(relative, newFolder) };
        }
        return task with { Samples = task.Samples.Select(s => s with { Image = Move(s.Image)! }).ToArray(),
            Intrinsics = Move(task.Intrinsics), Poses = Move(task.Poses) };
    }

    public static void SaveDiagnostics(string path, CalibrationDiagnostics report, CancellationToken ct = default) =>
        EyeToHandCalibration.WriteJson(path, report, ct);

    private static string Parent(string path) => Path.GetDirectoryName(Path.GetFullPath(path))!;

    private static void Validate(CalibrationTaskDocument task)
    {
        static bool ReferenceValid(CalibrationReference? r) => r is null ||
            r.Path is { Length: > 0 and <= 4096 } && r.Sha256 is { Length: 64 } && r.Sha256.All(Uri.IsHexDigit);
        if (task.Version != 1 || !Enum.IsDefined(task.Mode) || !Enum.IsDefined(task.Mount) || task.Board is null || task.Conditions is null ||
            task.Samples is not { Length: <= 120 } || task.Limits is null || task.GeometryNotes is null || !ReferenceValid(task.Intrinsics) ||
            !ReferenceValid(task.Poses) || task.Samples.Any(s => s is null || s.Image is null || !ReferenceValid(s.Image) ||
                !Enum.IsDefined(s.Group) || !Enum.IsDefined(s.Orientation) || s.Exclusion is not { Length: <= 1024 }))
            throw new InvalidDataException("标定任务格式或引用无效。");
        task.Board.Validate();
        task.Convention?.Validate();
        task.PoseFileConvention?.Validate();
        foreach (var sample in task.Samples)
            if (sample.ManualPose is not null) _ = RigidCalibrationPose.Read(sample.ManualPose.BaseFromEndMetres);
    }
}

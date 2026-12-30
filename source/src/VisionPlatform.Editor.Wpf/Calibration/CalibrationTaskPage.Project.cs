using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    internal static readonly RoutedUICommand ImportCurrentProject = new("Import calibration", nameof(ImportCurrentProject), typeof(CalibrationTaskPage));
    private IEditorSession? _projectSession;
    private bool CanImportResult => !Busy && HasExportableResult && _projectSession is { IsBusy: false, ProjectPath: not null };

    internal void UseProject(IEditorSession session)
    {
        _projectSession = session;
        session.PropertyChanged += ProjectChanged;
        RefreshImportTarget();
    }

    private void ProjectChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IEditorSession.ProjectName) or nameof(IEditorSession.ProjectPath) or nameof(IEditorSession.IsBusy))
            RefreshImportTarget();
    }

    private void RefreshImportTarget()
    {
        DestinationText.Text = _projectSession is { ProjectPath: not null } session
            ? T("CalImportProjectTarget", session.ProjectName) : T("CalImportNoProject");
        PlaneDestination.Text = DestinationText.Text;
        PlaneImportProject.IsEnabled = CanImportResult;
        RefreshPlaneProduct();
        ImportHint.Text = Busy || _projectSession?.IsBusy == true ? T("CalImportBusy") :
            _externalFit is { DiagnosticOnly: true } ? T("CalDiagnosticPoseSource") :
            _externalFit is { Passed: false } ? T("CalImportValidationNeeded") :
            !HasExportableResult ? T("CalImportResultNeeded") : "";
        CommandManager.InvalidateRequerySuggested();
    }

    internal async Task ImportCurrentProjectAsync()
    {
        if (!CanImportResult || _projectSession is not { ProjectPath: { } projectPath } session) return;
        var projectId = session.SnapshotProject().ProjectId;
        var root = session.ResourceRoot;
        var folder = Path.Combine(root, "resources", "calibration");
        var temporary = Path.Combine(folder, ".calibration-" + Guid.NewGuid().ToString("N") + ".tmp");
        var type = IsPlane ? "LoadPlanarCalibration" : _external ? "LoadEyeToHandCalibration" : "LoadCameraCalibration";
        var stem = IsPlane ? "planar" : _external ? Mount == CameraMount.EyeInHand ? "eye-in-hand" : "eye-to-hand" : "intrinsics";
        var write = CaptureResultWriter();
        try
        {
            await RunJob("CalSaving", ct =>
            {
                Directory.CreateDirectory(folder);
                write(temporary, ct);
                return ProjectPackageStore.HashFile(temporary);
            }, hash =>
            {
                if (session.IsBusy || session.ProjectPath != projectPath || session.SnapshotProject().ProjectId != projectId)
                    throw new InvalidOperationException(T("CalImportProjectChanged"));
                var path = Path.Combine(folder, stem + "-" + hash.ToLowerInvariant() + ".json");
                if (File.Exists(path) && !ProjectPackageStore.HashFile(path).Equals(hash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(T("CalImportResourceConflict", path));
                var existing = session.Nodes.FirstOrDefault(node => node.TypeId == type && ReferencesResource(node.Parameters, path, root));
                if (existing is not null && File.Exists(path))
                {
                    session.SelectedNode = existing;
                    Status("CalImportAlreadyPresent", session.ProjectName);
                    return;
                }
                if (!File.Exists(path)) File.Move(temporary, path);
                if (existing is null)
                {
                    using var edit = session.BeginEdit(T("CalImportProject"));
                    var x = session.Nodes.Count == 0 ? 0 : session.Nodes.Max(node => node.X) + 330;
                    session.AddNode(type, x, 0);
                    session.CommitParameters(session.SelectedNode!, JsonDefaults.Element(new
                    {
                        Path = Path.GetRelativePath(root, path),
                        ExpectedSha256 = hash
                    }));
                }
                Status(_external ? "CalImportedExtrinsics" : "CalImportedIntrinsics", session.ProjectName);
                if (!_external) IntrinsicsSaved?.Invoke(path);
            });
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error("CalFileError", ex); }
        }
    }

    private static bool ReferencesResource(JsonElement parameters, string path, string root) =>
        parameters.TryGetProperty("Path", out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString()) &&
        ProjectStore.ResolveResourcePath(root, value.GetString()!).Equals(path, StringComparison.OrdinalIgnoreCase);
}

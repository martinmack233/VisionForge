using System.IO;
using System.Windows;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Algorithms.Matching;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Wpf.Imaging;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private RotatedRectRoi? _planeProductRoi;
    private Point2D? _planeProductHead;
    private Sample? _planeProductPhoto;
    private ProductTeaching? _lastProductTeaching;
    private static readonly TemplateMatchOptions ProductMatchOptions = new()
    {
        MinimumScore = ScaraPlaneCalibration.RecommendedProductScore,
        AngleMinDegrees = -180, AngleMaxDegrees = 180, AngleStepDegrees = 5,
        ScaleMin = .95, ScaleMax = 1.05, CoarseScale = .35
    };

    private void ResetPlaneProductTeaching()
    {
        _planeProductPhoto = null;
        _planeProductRoi = null;
        _planeProductHead = null;
        PlaneProductAngle.Clear();
        PlaneToolX.Text = PlaneToolY.Text = "0";
        PlaneViewport.EditableRoi = null;
        PlaneViewport.IsRoiEditingEnabled = false;
    }

    private void PlaneProductDraw_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || Selected is not { } sample || sample != _displayed || _planeFit is not { Passed: true }) return;
        ResetPlaneSelection();
        _planeProductPhoto = sample;
        PlaneViewport.IsRoiEditingEnabled = true;
        PlaneViewport.InteractionMode = ImageInteractionMode.Rectangle;
        RefreshPlane();
        DrawPlaneOverlay();
    }

    internal void CommitPlaneProductRoi(RotatedRectRoi roi)
    {
        if (Busy || !IsPlane || _planeFit is not { Passed: true } || _planeProductPhoto != Selected || Selected != _displayed ||
            Math.Abs(roi.AngleDegrees) > 1e-8 || roi.Width < 8 || roi.Height < 8) return;
        _planeProductRoi = roi;
        PlaneViewport.EditableRoi = roi;
        PlaneViewport.IsRoiEditingEnabled = false;
        RefreshPlaneProduct();
    }

    private void PlaneProductMarkHead_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || _planeProductPhoto != Selected || _planePixelSample != Selected || _planePixel is not { } head) return;
        _planeProductHead = head;
        RefreshPlaneProduct();
        DrawPlaneOverlay();
    }

    private string? ProductTeachingBlocker(out ProductTeaching? teaching)
    {
        teaching = null;
        if (_planeFit is not { Passed: true } fit || Selected is not { } sample || sample != _displayed ||
            sample.Reference is not { } source || !PlaneSampleMatches(sample)) return "PlaneProductChoosePhoto";
        if (_planeProductPhoto != sample || _planeProductRoi is not { } roi) return "PlaneProductNeedTemplate";
        if (_planeProductHead is not { } head) return "PlaneProductNeedHeading";
        if (_planePixelSample != sample || _planePixelReference != source || _planePixel is not { } center ||
            double.Hypot(head.X - center.X, head.Y - center.Y) < 2)
            return "PlaneProductNeedCenter";
        var angleText = PlaneProductAngle.Text.Trim();
        double? angle = angleText.Length == 0 ? null : Number(angleText, double.NaN);
        if (angle.HasValue && !double.IsFinite(angle.Value)) return "PlaneProductNeedAngle";
        var eccentricity = new Point2D(Number(PlaneToolX.Text, double.NaN), Number(PlaneToolY.Text, double.NaN));
        if (!double.IsFinite(eccentricity.X) || !double.IsFinite(eccentricity.Y) ||
            (eccentricity != default && angle is null)) return "PlaneToolNeedOffset";
        if (!double.IsFinite(PlaneZ)) return "PlaneSetOutputZ";
        if (_projectSession?.ProjectPath is null) return "CalImportNoProject";
        try
        {
            if (!fit.Map.TryProjectHeading(center, head, out var product)) return "PlaneProductNeedCoverage";
            var zero = angle is { } r ? ScaraPlaneCalibration.Wrap(r - product.AngleDegrees) : 0;
            if (!fit.Map.TryLocateTool(product, zero, angle ?? 0, eccentricity, out var tool))
                return "PlaneToolOutside";
            teaching = new(fit.Map, source, roi, center, head, angle, zero, eccentricity, tool, PlaneZ, _projectSession.ProjectGeneration);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OpenCvSharp.OpenCVException)
        { return "PlaneProductNeedCoverage"; }
        return null;
    }

    private void RefreshPlaneProduct()
    {
        if (!_ready) return;
        var visible = IsPlane && UseScaraContacts.IsChecked != true && _planeFit is { Passed: true };
        PlaneProductSetup.Visibility = Show(visible);
        if (!visible)
        {
            PlaneViewport.IsRoiEditingEnabled = false;
            return;
        }
        var blocker = ProductTeachingBlocker(out var teaching);
        var created = teaching is not null && teaching == _lastProductTeaching;
        PlaneProductDraw.IsEnabled = !Busy && Selected is not null && Selected == _displayed;
        PlaneProductMarkHead.IsEnabled = !Busy && _planeProductPhoto == Selected && _planeProductRoi is not null && _planePixelSample == Selected;
        PlaneProductAngle.IsEnabled = PlaneToolX.IsEnabled = PlaneToolY.IsEnabled = !Busy && _planeProductRoi is not null;
        PlaneProductCreate.IsEnabled = !Busy && CanImportResult && blocker is null && !created;
        PlaneProductStatus.Text = blocker is not null ? T(blocker) : created ? T("PlaneProductCreated") :
            teaching is { } t ? T("PlaneToolPreview", t.Tool.Position.Xmm, t.Tool.Position.Ymm,
                t.OutputZ, t.Tool.AngleDegrees, t.Zero) : "";
    }

    private async void PlaneProductCreate_Click(object sender, RoutedEventArgs e) => await CreatePlaneProductFlowAsync();

    internal async Task CreatePlaneProductFlowAsync()
    {
        if (!CanImportResult || ProductTeachingBlocker(out var teaching) is not null || teaching is null ||
            teaching == _lastProductTeaching || _projectSession is not { ProjectPath: { } projectPath } session) return;
        var root = session.ResourceRoot;
        var folder = Path.Combine(root, "resources", "product-location-" + Guid.NewGuid().ToString("N"));
        var mapPath = Path.Combine(folder, "plane.json");
        var templatePath = Path.Combine(folder, "product-template.json");
        var imagePath = Path.Combine(folder, "reference" + Path.GetExtension(teaching.Source.Path));
        var references = PlaneReferences().Append(teaching.Source).Distinct().ToArray();
        var committed = false;
        try
        {
            await RunJob("CalSaving", ct =>
            {
                CheckReferences(references, ct);
                using var image = ImageFile.Load(teaching.Source.Path);
                teaching.Map.RequireOriginalImage(image);
                using var template = TeachProductTemplate(image, teaching.Roi, ProductMatchOptions, out var templateCenter, ct);
                Directory.CreateDirectory(folder);
                teaching.Map.WithOutputZ(teaching.OutputZ).Save(mapPath, ct);
                TemplateResourceStore.Save(templatePath, template);
                File.Copy(teaching.Source.Path, imagePath);
                CheckReferences([teaching.Source], ct);
                var options = new PlanarProjectionOptions
                {
                    ExpectedBaseFrame = teaching.Map.BaseFrame,
                    ProductCenterOffsetX = teaching.Center.X - templateCenter.X, ProductCenterOffsetY = teaching.Center.Y - templateCenter.Y,
                    ProductHeadingOffsetX = teaching.Head.X - templateCenter.X, ProductHeadingOffsetY = teaching.Head.Y - templateCenter.Y,
                    RobotAngleOffsetDegrees = teaching.Zero,
                    RobotAngleReferenceDegrees = teaching.RobotAngle ?? 0,
                    AxisToCenterXmm = teaching.Eccentricity.X, AxisToCenterYmm = teaching.Eccentricity.Y
                };
                return (Options: options, Hash: ProjectPackageStore.HashFile(mapPath));
            }, result =>
            {
                if (session.IsBusy || session.ProjectPath != projectPath || session.ProjectGeneration != teaching.ProjectGeneration)
                    throw new InvalidOperationException(T("CalImportProjectChanged"));
                using var edit = session.BeginEdit(T("PlaneProductCreate"));
                var added = new List<EditorNode>();
                var left = session.Nodes.Count == 0 ? 0 : session.Nodes.Max(node => node.X) + 340;
                EditorNode Add<TOptions>(string type, string title, TOptions parameters, double x, double y)
                {
                    session.AddNode(type, left + x, y);
                    var node = session.SelectedNode!;
                    added.Add(node);
                    session.RenameNode(node, T(title));
                    session.CommitParameters(node, JsonDefaults.Element(parameters));
                    return node;
                }
                void Connect(EditorNode from, string output, EditorNode to, string input)
                {
                    if (!session.TryConnect(from.Outputs.Single(port => port.Name == output),
                        to.Inputs.Single(port => port.Name == input), out var reason)) throw new InvalidOperationException(reason);
                }
                try
                {
                    var image = Add("ImageInput", "PlaneProductReadNode", new ImageInputParameters { Path = Path.GetRelativePath(root, imagePath) }, 0, 0);
                    var template = Add("TemplateMatching", "PlaneProductMatchNode", new TemplateMatchingParameters
                    { TemplatePath = Path.GetRelativePath(root, templatePath), Options = ProductMatchOptions }, 330, 0);
                    var map = Add("LoadPlanarCalibration", "PlaneProductBoardNode", new PlanarCalibrationResourceOptions
                    { Path = Path.GetRelativePath(root, mapPath), ExpectedSha256 = result.Hash }, 330, 285);
                    var output = Add("PixelToCalibratedPlane", "PlaneProductPoseNode", result.Options, 660, 0);
                    Connect(image, "Image", template, "Image");
                    Connect(image, "Image", output, "Image");
                    Connect(template, "MatchResult", output, "MatchResult");
                    Connect(map, "PlaneCalibration", output, "PlaneCalibration");
                    session.SelectedNode = output;
                    committed = true;
                    _lastProductTeaching = teaching;
                    Status("PlaneProductCreated");
                }
                catch
                {
                    foreach (var node in added.AsEnumerable().Reverse()) session.RemoveNode(node);
                    throw;
                }
            });
        }
        finally
        {
            if (!committed && Directory.Exists(folder))
            {
                try
                {
                    foreach (var file in new[] { mapPath, templatePath, imagePath }) File.Delete(file);
                    var assets = Path.Combine(folder, "product-template.templates");
                    if (Directory.Exists(assets))
                    {
                        foreach (var file in Directory.GetFiles(assets, "*.png")) File.Delete(file);
                        Directory.Delete(assets);
                    }
                    Directory.Delete(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error("CalFileError", ex); }
            }
        }
    }

    private static TemplateModel TeachProductTemplate(ImageFrame image, RotatedRectRoi roi, TemplateMatchOptions options,
        out Point2D origin, CancellationToken ct)
    {
        var x = Math.Max(0, (int)Math.Floor(roi.CenterX - roi.Width / 2));
        var y = Math.Max(0, (int)Math.Floor(roi.CenterY - roi.Height / 2));
        var right = Math.Min(image.Width, (int)Math.Ceiling(roi.CenterX + roi.Width / 2));
        var bottom = Math.Min(image.Height, (int)Math.Ceiling(roi.CenterY + roi.Height / 2));
        using var crop = image.CreateView(x, y, right - x, bottom - y);
        using var local = new TemplateModel(crop);
        origin = new(x + local.ReferenceX, y + local.ReferenceY);
        var match = new CvInspectTemplateMatcher().Match(image, local, options, ct);
        if (!match.Success || double.Hypot(match.CenterX - origin.X, match.CenterY - origin.Y) > 3 ||
            Math.Abs(Math.IEEERemainder(match.AngleDegrees, 360)) > 2 || Math.Abs(match.Scale - 1) > .025)
            throw new InvalidOperationException(T("PlaneProductUnstableTemplate"));
        return new TemplateModel(crop);
    }

    private sealed record ProductTeaching(PlanarCalibration Map, CalibrationReference Source, RotatedRectRoi Roi,
        Point2D Center, Point2D Head, double? RobotAngle, double Zero, Point2D Eccentricity, PlaneHeadingProjection Tool,
        double OutputZ, long ProjectGeneration);
}

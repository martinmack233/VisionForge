using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Algorithms.Matching;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Editor.Wpf.Imaging;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private void ScaraConvertPhotos_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || _scaraFit is not { } fit || _lastScaraContinuation is not { } continuation || _intrinsics is not { } camera)
            return;
        var folder = _datasetRoot ?? Path.GetDirectoryName(_poseReference?.Path ?? Selected?.Path) ??
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        ConvertScaraProductPhotos(folder, fit, camera, continuation);
    }

    private void ConvertScaraProductPhotos(string folder, ScaraPlaneFit fit, CameraCalibrationResource camera, ScaraContinuation continuation)
    {
        var photos = new ObservableCollection<ScaraPositionPhoto>(continuation.Contacts.Select(contact =>
        {
            var reference = continuation.ContactPhotoReferences?.GetValueOrDefault(contact.Id);
            return new ScaraPositionPhoto(reference?.Path ?? Path.Combine(folder, contact.Id), reference)
            {
                Center = contact.Center, Heading = contact.Heading
            };
        }));
        var photoList = new ListBox { Width = 257, ItemsSource = photos, DisplayMemberPath = nameof(ScaraPositionPhoto.Name),
            Margin = new(0, 0, 10, 0) };
        AutomationProperties.SetName(photoList, T("CalScaraProductPhotos"));
        using var preview = new ScaraPhotoPreview(camera);
        using var lifetime = new CancellationTokenSource();
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 2) };
        note.SetResourceReference(ForegroundProperty, "StudioWarning");
        var output = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
        AutomationProperties.SetAutomationId(output, "ScaraPositionOutput");
        var add = new Button { Content = T("CalScaraAddPhotos") };
        AutomationProperties.SetAutomationId(add, "ScaraAddConversionPhotos");
        var repick = new Button { Content = T("CalScaraRepick") };
        var teach = new Button { Content = T("CalScaraDrawProductFeature") };
        var recognize = new Button { Content = T("CalScaraRecognizePhoto") };
        var toolbar = new WrapPanel { Margin = new(0, 4, 0, 4) };
        foreach (var button in new[] { add, repick, teach, recognize }) toolbar.Children.Add(button);
        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = T("CalScaraConversionHint", fit.PlaneZmm), TextWrapping = TextWrapping.Wrap });
        top.Children.Add(toolbar);
        var bottom = new StackPanel();
        bottom.Children.Add(output);
        bottom.Children.Add(note);
        var panel = new DockPanel { Margin = new(14) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        DockPanel.SetDock(photoList, Dock.Left);
        panel.Children.Add(top);
        panel.Children.Add(bottom);
        panel.Children.Add(photoList);
        panel.Children.Add(preview);
        var dialog = ScaraWorkspaceWindow("CalScaraConvertPhotos", "ScaraProductConversionDialog", panel);
        dialog.Closed += (_, _) => lifetime.Cancel();

        var matchOptions = ProductMatchOptions;
        TemplateModel? template = null;
        Point2D centerOffset = default, headingOffset = default;
        var matching = false;
        void RefreshActions()
        {
            add.IsEnabled = photoList.IsEnabled = preview.IsEnabled = !matching;
            repick.IsEnabled = !matching && preview.Frame is not null;
            teach.IsEnabled = repick.IsEnabled && preview.Heading is not null && !preview.Viewer.IsRoiEditingEnabled;
            recognize.IsEnabled = repick.IsEnabled && template is not null && !preview.Viewer.IsRoiEditingEnabled;
        }
        void UpdatePose(Point2D? center, Point2D? heading)
        {
            output.Clear();
            if (center is not { } c || heading is not { } h) return;
            try
            {
                var pose = ScaraPlaneCalibration.Project(fit, camera, c, h);
                output.Text = T("CalScaraProjection", pose.Position.Xmm, pose.Position.Ymm, pose.Position.Zmm, pose.AngleDegrees);
            }
            catch (Exception ex) when (ScaraPhotoLoadError(ex)) { note.Text = ex.Message; }
        }
        async Task RecognizeAsync()
        {
            if (matching || template is null || preview.Frame is not { } photo) return;
            var ct = lifetime.Token;
            using var image = photo.Share();
            using var model = new TemplateModel(template.Image);
            preview.SetPoints(null, null, notify: true);
            note.Text = T("CalScaraRecognizing");
            matching = true;
            RefreshActions();
            try
            {
                var match = await Task.Run(() => new CvInspectTemplateMatcher().Match(image, model, matchOptions, ct), ct);
                if (ct.IsCancellationRequested) return;
                if (match.Pose is not { } pose || !ScaraPhotoPreview.InImage(pose.MapOffset(centerOffset), camera) ||
                    !ScaraPhotoPreview.InImage(pose.MapOffset(headingOffset), camera))
                {
                    note.Text = T("CalScaraNoProductMatch");
                    return;
                }
                preview.SetPoints(pose.MapOffset(centerOffset), pose.MapOffset(headingOffset), notify: true);
                note.Text = T("CalScaraProductMatchScore", match.Score);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ScaraPhotoLoadError(ex)) { if (!ct.IsCancellationRequested) note.Text = ex.Message; }
            finally { matching = false; if (!ct.IsCancellationRequested) RefreshActions(); }
        }
        preview.PointsChanged += (center, heading) =>
        {
            if (photoList.SelectedItem is not ScaraPositionPhoto photo) return;
            photo.Center = center;
            photo.Heading = heading;
            note.Text = "";
            UpdatePose(center, heading);
            RefreshActions();
        };
        photoList.SelectionChanged += async (_, _) =>
        {
            if (matching || lifetime.IsCancellationRequested) return;
            preview.Viewer.IsRoiEditingEnabled = false;
            preview.Viewer.EditableRoi = null;
            preview.Clear();
            output.Clear();
            note.Text = "";
            try
            {
                if (photoList.SelectedItem is not ScaraPositionPhoto photo) return;
                photo.Reference = preview.Load(photo.Path, photo.Reference, photo.Center, photo.Heading);
                UpdatePose(preview.Center, preview.Heading);
                if (preview.Center is null && template is not null) await RecognizeAsync();
            }
            catch (Exception ex) when (ScaraPhotoLoadError(ex)) { note.Text = ex.Message; }
            finally { if (!lifetime.IsCancellationRequested) RefreshActions(); }
        };
        add.Click += (_, _) =>
        {
            var paths = ChooseScaraProductPhotos(dialog, folder);
            if (paths.Length == 0) return;
            var byPath = photos.ToDictionary(photo => photo.Path, StringComparer.OrdinalIgnoreCase);
            ScaraPositionPhoto? selected = null;
            foreach (var path in paths)
            {
                if (!byPath.TryGetValue(path, out var photo))
                {
                    if (photos.Count >= 120) break;
                    photo = new ScaraPositionPhoto(path, null);
                    photos.Add(photo);
                    byPath.Add(path, photo);
                }
                selected ??= photo;
            }
            if (selected is null) { note.Text = T("PlanePointLimit"); return; }
            photoList.SelectedItem = selected;
            photoList.ScrollIntoView(selected);
        };
        repick.Click += (_, _) =>
        {
            preview.Viewer.IsRoiEditingEnabled = false;
            preview.Viewer.EditableRoi = null;
            preview.SetPoints(null, null, notify: true);
        };
        teach.Click += (_, _) =>
        {
            preview.Viewer.EditableRoi = null;
            preview.Viewer.IsRoiEditingEnabled = true;
            preview.Viewer.InteractionMode = ImageInteractionMode.Rectangle;
            note.Text = T("CalScaraDrawProductFeatureHint");
            RefreshActions();
        };
        preview.Viewer.RoiChanged += async roi =>
        {
            if (matching || preview.Frame is not { } photo || preview.Center is not { } center || preview.Heading is not { } heading ||
                roi.Width < 8 || roi.Height < 8 || Math.Abs(roi.AngleDegrees) > 1e-8) return;
            preview.Viewer.IsRoiEditingEnabled = false;
            preview.Viewer.EditableRoi = roi;
            matching = true;
            RefreshActions();
            note.Text = T("CalScaraRecognizing");
            var ct = lifetime.Token;
            using var image = photo.Share();
            try
            {
                var trained = await Task.Run(() =>
                {
                    var model = TeachProductTemplate(image, roi, matchOptions, out var origin, ct);
                    return (Model: model, Origin: origin);
                }, ct);
                if (ct.IsCancellationRequested) { trained.Model.Dispose(); return; }
                template?.Dispose();
                template = trained.Model;
                centerOffset = new(center.X - trained.Origin.X, center.Y - trained.Origin.Y);
                headingOffset = new(heading.X - trained.Origin.X, heading.Y - trained.Origin.Y);
                note.Text = T("CalScaraProductFeatureReady");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ScaraPhotoLoadError(ex)) { if (!ct.IsCancellationRequested) note.Text = ex.Message; }
            finally { matching = false; if (!ct.IsCancellationRequested) RefreshActions(); }
        };
        recognize.Click += async (_, _) => await RecognizeAsync();
        RefreshActions();
        photoList.SelectedIndex = 0;
        try { Themes.ThemeResources.ShowToolWindow(this, dialog); }
        finally { template?.Dispose(); }
    }

    private sealed class ScaraPositionPhoto(string path, CalibrationReference? reference)
    {
        public string Name => System.IO.Path.GetFileName(Path);
        public string Path { get; } = path;
        public CalibrationReference? Reference { get; set; } = reference;
        public Point2D? Center { get; set; }
        public Point2D? Heading { get; set; }
    }
}

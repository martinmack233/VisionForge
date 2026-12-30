using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Wpf.Imaging;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private static string[] ChooseScaraProductPhotos(Window owner, string folder)
    {
        var picker = new OpenFileDialog { Title = T("CalScaraAddPhotos"), Filter = T("CalImageFilter"),
            InitialDirectory = folder, Multiselect = true, CheckFileExists = true };
        return picker.ShowDialog(owner) == true ? picker.FileNames : [];
    }

    private static Window ScaraWorkspaceWindow(string title, string automationId, FrameworkElement content)
    {
        var area = SystemParameters.WorkArea;
        var window = new Window { Title = T(title), Width = Math.Min(1120, area.Width), Height = Math.Min(710, area.Height),
            MinWidth = Math.Min(760, area.Width), MinHeight = Math.Min(530, area.Height),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content };
        AutomationProperties.SetAutomationId(window, automationId);
        window.SetResourceReference(BackgroundProperty, "StudioBackground");
        return window;
    }

    private static bool ScaraPhotoLoadError(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or NotSupportedException or OpenCvSharp.OpenCVException;

    private sealed class ScaraPhotoPreview : DockPanel, IDisposable
    {
        private readonly CameraCalibrationResource _camera;
        private readonly TextBlock _instructions = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 5) };

        public ScaraPhotoPreview(CameraCalibrationResource camera)
        {
            _camera = camera;
            AutomationProperties.SetAutomationId(Viewer, "ScaraProductPhotoPreview");
            DockPanel.SetDock(_instructions, Dock.Top);
            Children.Add(_instructions);
            Children.Add(Viewer);
            Viewer.PointPicked += (frameId, pixel) =>
            {
                if (Frame?.FrameId != frameId || Heading is not null) return;
                if (Center is not { } center) SetPoints(pixel, null, notify: true);
                else if (double.Hypot(center.X - pixel.X, center.Y - pixel.Y) >= 2) SetPoints(center, pixel, notify: true);
            };
            SetPoints(null, null);
        }

        public ImageViewportControl Viewer { get; } = new() { IsRoiEditingEnabled = false };
        public ImageFrame? Frame { get; private set; }
        public Point2D? Center { get; private set; }
        public Point2D? Heading { get; private set; }
        public event Action<Point2D?, Point2D?>? PointsChanged;

        public CalibrationReference Load(string path, CalibrationReference? reference = null,
            Point2D? center = null, Point2D? heading = null)
        {
            Clear();
            reference ??= CalibrationReference.Read(path);
            CheckReferences([reference], CancellationToken.None);
            var next = ImageFile.Load(path);
            try
            {
                if (!MatchesOriginalGeometry(next, _camera))
                    throw new InvalidDataException(T("CalScaraWrongPhoto", Path.GetFileName(path)));
                CheckReferences([reference], CancellationToken.None);
                Frame = next;
                Viewer.SourceImage = next;
                Viewer.FitToWindow();
                SetPoints(center, heading);
                return reference;
            }
            catch
            {
                Viewer.SourceImage = null;
                Frame = null;
                next.Dispose();
                throw;
            }
        }

        public void SetPoints(Point2D? center, Point2D? heading, bool notify = false)
        {
            Center = Frame is not null && center is { } c && InImage(c, _camera) ? center : null;
            Heading = Center is { } origin && heading is { } tip && InImage(tip, _camera) &&
                double.Hypot(origin.X - tip.X, origin.Y - tip.Y) >= 2 ? heading : null;
            _instructions.Text = T(Frame is null ? "CalScaraChooseProductPhoto" :
                Center is null ? "CalScaraPickCenter" : Heading is null ? "CalScaraPickHead" : "CalScaraPointsReady");
            var space = Frame?.CoordinateSpace.Id;
            var markers = new List<RecognitionOverlay>();
            if (space is not null && Center is { } from)
            {
                markers.Add(new(RecognitionOverlayKind.Label, T("CalScaraCenterLabel"), [from], space));
                if (Heading is { } to)
                {
                    markers.Add(new(RecognitionOverlayKind.Polyline, "", [from, to], space));
                    markers.Add(new(RecognitionOverlayKind.Label, T("CalScaraHeadLabel"), [to], space));
                }
            }
            Viewer.RecognitionOverlays = markers;
            if (notify) PointsChanged?.Invoke(Center, Heading);
        }

        public void Clear()
        {
            Viewer.SourceImage = null;
            Frame?.Dispose();
            Frame = null;
            SetPoints(null, null);
        }

        public static bool InImage(Point2D point, CameraCalibrationResource camera) =>
            point.X >= 0 && point.Y >= 0 && point.X < camera.Width && point.Y < camera.Height;

        public void Dispose() => Clear();
    }
}

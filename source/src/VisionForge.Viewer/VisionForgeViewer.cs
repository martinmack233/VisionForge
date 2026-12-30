using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VisionForge.SDK;

namespace VisionForge.Viewer;

/// <summary>Independent WPF viewer. Coordinates refer to original image pixels. Bayer previews show raw samples.</summary>
public sealed class VisionForgeViewer : FrameworkElement
{
    private sealed record Layer(BitmapSource Image, Rect Source);
    private sealed record Shape(StreamGeometry Path, string Label, bool Ng, bool Ok);

    private static readonly Brush Surface = Frozen("#111C2D"), Ok = Frozen("#39E5AC"), Ng = Frozen("#FF635F"),
        Other = Frozen("#BFA5FF"), Selected = Frozen("#FFD15C");
    private static readonly Typeface LabelFace = new("Microsoft YaHei UI");
    private CameraFrame? _frame;
    private long _sequence;
    private Layer? _layer;
    private Shape[] _shapes = [];
    private CancellationTokenSource? _pending;
    private Task _rendered = Task.CompletedTask;
    private int _selected = -1;
    private double _zoom = 1;
    private Vector _offset;
    private Point _grab;
    private bool _autoFit = true;

    public VisionForgeViewer()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = Cursors.Hand;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        SizeChanged += (_, _) => { if (_autoFit) Fit(); else UpdateLayer(); };
        Loaded += (_, _) => { if (_autoFit) Fit(); else UpdateLayer(); };
        Unloaded += (_, _) => { _pending?.Cancel(); _layer = null; };
    }

    public double Zoom => _zoom;
    public int GraphicCount => _shapes.Length;
    public string? PreviewError { get; private set; }
    public Task PreviewReady => _rendered;

    /// <summary>Borrow immutable, application-owned pixels until Clear or replacement and completion of PreviewReady.
    /// A frame number must be unique for the lifetime of this viewer. Never pass an unleased SDK callback buffer.</summary>
    public void ShowFrame(CameraFrame frame, long sequence)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(frame);
        if (StationProtocol.FrameBytes(frame.Width, frame.Height, frame.Stride, frame.Format) != frame.Pixels.Length)
            throw new ArgumentException("The camera buffer length differs from the declared frame size.", nameof(frame));
        var reset = _frame?.Width != frame.Width || _frame.Height != frame.Height || _autoFit;
        Clear();
        _frame = frame;
        _sequence = sequence;
        if (reset) Fit(); else UpdateLayer();
    }

    /// <summary>Reject stale replies. Return false for a failed inspection and remove any existing overlays.</summary>
    public bool TryShowResult(InspectionResult result)
    {
        VerifyAccess();
        if (_frame is null || result.Sequence != _sequence || result.Width != _frame.Width || result.Height != _frame.Height)
            return false;
        _selected = -1;
        IEnumerable<InspectionGraphic> graphics = result.Graphics.Length > 0 ? result.Graphics : result.Boxes.Select(AsGraphic);
        _shapes = result.Success
            ? graphics.Where(g => g.Points.Length != 0 && g.Points.All(IsValid)).Select(CreateShape).ToArray()
            : [];
        InvalidateVisual();
        return result.Success;
    }

    public void Clear()
    {
        VerifyAccess();
        _pending?.Cancel();
        _layer = null;
        _frame = null;
        _selected = -1;
        _shapes = [];
        PreviewError = null;
        InvalidateVisual();
    }

    public void Fit()
    {
        VerifyAccess();
        _autoFit = true;
        if (_frame is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        var factor = Math.Min(Math.Max(1, ActualWidth - 24) / _frame.Width, Math.Max(1, ActualHeight - 24) / _frame.Height);
        Center(new Point(_frame.Width / 2d, _frame.Height / 2d), factor);
    }

    public void ActualSize()
    {
        VerifyAccess();
        if (_frame is null) return;
        _autoFit = false;
        Center(ToImage(new Point(ActualWidth / 2, ActualHeight / 2)), 1 / VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    public bool FocusNextNg()
    {
        VerifyAccess();
        for (int step = 1; step <= _shapes.Length; step++)
        {
            int i = (_selected + step) % _shapes.Length;
            if (!_shapes[i].Ng) continue;
            _selected = i;
            _autoFit = false;
            Rect box = _shapes[i].Path.Bounds;
            Center(new Point(box.X + box.Width / 2, box.Y + box.Height / 2),
                Math.Min(ActualWidth / Math.Max(20, box.Width), ActualHeight / Math.Max(20, box.Height)) * .55);
            return true;
        }
        return false;
    }

    private static bool IsValid(GraphicPoint p) => double.IsFinite(p.X) && double.IsFinite(p.Y);

    // Segment positions and rotations refer to image coordinates (positive Y down).
    private static InspectionGraphic AsGraphic(Segment segment)
    {
        var (sin, cos) = Math.SinCos(segment.Angle * Math.PI / 180);
        GraphicPoint PointAt(double x, double y) => new(segment.X + x * cos - y * sin, segment.Y + x * sin + y * cos);
        double w = segment.W / 2, h = segment.H / 2;
        return new($"#{segment.Index} {segment.Side} {segment.Zone}", segment.Alarm ? "Ng" : "Ok",
            [PointAt(-w, -h), PointAt(w, -h), PointAt(w, h), PointAt(-w, h)]);
    }
    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static Shape CreateShape(InspectionGraphic g)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            var first = g.Points[0];
            ctx.BeginFigure(new Point(first.X, first.Y), false, g.Closed);
            if (g.Points.Length == 1) ctx.LineTo(new Point(first.X + 1, first.Y + 1), true, false);
            foreach (var p in g.Points.Skip(1)) ctx.LineTo(new Point(p.X, p.Y), true, false);
        }
        geometry.Freeze();
        return new Shape(geometry, g.Label, string.Equals(g.State, "Ng", StringComparison.OrdinalIgnoreCase),
            string.Equals(g.State, "Ok", StringComparison.OrdinalIgnoreCase));
    }

    private Point ToImage(Point point) => new((point.X - _offset.X) / _zoom, (point.Y - _offset.Y) / _zoom);
    private Point ToScreen(Point point) => new(point.X * _zoom + _offset.X, point.Y * _zoom + _offset.Y);
    private void Center(Point anchor, double zoom)
    {
        _zoom = Math.Clamp(zoom, .00001, 64);
        _offset = new Vector(ActualWidth / 2 - anchor.X * _zoom, ActualHeight / 2 - anchor.Y * _zoom);
        UpdateLayer();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_frame is null) return;
        _autoFit = false;
        var point = e.GetPosition(this);
        var anchor = ToImage(point);
        _zoom = Math.Clamp(_zoom * Math.Pow(1.25, e.Delta / 120d), .00001, 64);
        _offset = new Vector(point.X - anchor.X * _zoom, point.Y - anchor.Y * _zoom);
        UpdateLayer();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_frame is null) return;
        Focus();
        if (e.ClickCount == 2) Fit();
        else { _grab = e.GetPosition(this); CaptureMouse(); }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured || _frame is null) return;
        var point = e.GetPosition(this);
        _autoFit = false;
        _offset += point - _grab;
        _grab = point;
        UpdateLayer();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var bounds = new Rect(RenderSize);
        dc.DrawRectangle(Surface, null, bounds);
        if (_layer is not { } layer || _frame is null) return;
        var image = new Rect(ToScreen(new Point()), ToScreen(new Point(_frame.Width, _frame.Height)));
        dc.PushClip(new RectangleGeometry(Rect.Intersect(bounds, image)));
        dc.DrawImage(layer.Image, new Rect(ToScreen(layer.Source.TopLeft), ToScreen(layer.Source.BottomRight)));
        var visible = new Rect(ToImage(bounds.TopLeft), ToImage(bounds.BottomRight));
        dc.PushTransform(new MatrixTransform(_zoom, 0, 0, _zoom, _offset.X, _offset.Y));
        var standard = new Pen(Ok, 1.25 / _zoom);
        var alarm = new Pen(Ng, 2.5 / _zoom);
        var unknown = new Pen(Other, 1.5 / _zoom);
        foreach (var shape in _shapes)
            if (visible.IntersectsWith(shape.Path.Bounds))
                dc.DrawGeometry(null, shape.Ng ? alarm : shape.Ok ? standard : unknown, shape.Path);
        if (_selected >= 0) dc.DrawGeometry(null, new Pen(Selected, 3 / _zoom), _shapes[_selected].Path);
        dc.Pop();
        int labels = 0;
        foreach (var shape in _shapes)
        {
            if (!visible.IntersectsWith(shape.Path.Bounds) || string.IsNullOrEmpty(shape.Label)) continue;
            if (_selected >= 0 ? shape != _shapes[_selected] : ++labels > 32) continue;
            var text = new FormattedText(shape.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                LabelFace, 12, shape.Ng ? Ng : shape.Ok ? Ok : Other, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            var at = ToScreen(shape.Path.Bounds.TopLeft);
            at.Y = Math.Max(Math.Max(0, image.Top), at.Y - text.Height - 2);
            dc.DrawRectangle(Surface, null, new Rect(at, new Size(text.Width + 4, text.Height + 2)));
            dc.DrawText(text, new Point(at.X + 2, at.Y + 1));
        }
        dc.Pop();
    }

    private void UpdateLayer()
    {
        _pending?.Cancel();
        InvalidateVisual();
        if (_frame is not { } frame || ActualWidth <= 0 || ActualHeight <= 0) return;
        double margin = Math.Min(16, Math.Min(ActualWidth, ActualHeight) / 2);
        _offset.X = Math.Clamp(_offset.X, margin - frame.Width * _zoom, ActualWidth - margin);
        _offset.Y = Math.Clamp(_offset.Y, margin - frame.Height * _zoom, ActualHeight - margin);
        var tl = ToImage(new Point());
        var br = ToImage(new Point(ActualWidth, ActualHeight));
        int x = Math.Max(0, (int)Math.Floor(tl.X)), y = Math.Max(0, (int)Math.Floor(tl.Y));
        int right = Math.Min(frame.Width, (int)Math.Ceiling(br.X)), bottom = Math.Min(frame.Height, (int)Math.Ceiling(br.Y));
        if (right <= x || bottom <= y) return;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int step = Math.Max(1, (int)Math.Floor(1 / (_zoom * dpi)));
        step = Math.Max(step, (int)Math.Ceiling(Math.Max(right - x, bottom - y) / 4096d));
        var cts = _pending = new CancellationTokenSource();
        _rendered = RefreshAsync(_rendered, frame, x, y, right - x, bottom - y, step, cts);
    }

    private async Task RefreshAsync(Task previous, CameraFrame frame, int x, int y, int width, int height,
        int step, CancellationTokenSource source)
    {
        try
        {
            await previous;
            var token = source.Token;
            token.ThrowIfCancellationRequested();
            var layer = await Task.Run(() => Sample(frame, x, y, width, height, step, token), token);
            if (_pending == source && !token.IsCancellationRequested)
            {
                PreviewError = null; _layer = layer; InvalidateVisual();
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_pending == source && !source.IsCancellationRequested)
            {
                _layer = null; PreviewError = ex.Message; InvalidateVisual();
            }
        }
        finally
        {
            if (_pending == source) _pending = null;
            source.Dispose();
        }
    }

    private static Layer Sample(CameraFrame f, int x, int y, int width, int height, int step, CancellationToken ct)
    {
        int w = (width + step - 1) / step, h = (height + step - 1) / step;
        int channels = f.Format is FrameFormat.BGR8 or FrameFormat.RGB8 ? 3 : 1;
        int stride = w * channels;
        var pixels = new byte[stride * h];
        for (int i = 0; i < h; i++)
        {
            ct.ThrowIfCancellationRequested();
            int row = Math.Min(f.Height - 1, y + i * step + step / 2);
            var src = f.Pixels.Span.Slice(row * f.Stride, f.Width * channels);
            var dst = pixels.AsSpan(i * stride, stride);
            if (step == 1) src.Slice(x * channels, stride).CopyTo(dst);
            else for (int j = 0; j < w; j++)
            {
                int col = Math.Min(f.Width - 1, x + j * step + step / 2);
                src.Slice(col * channels, channels).CopyTo(dst.Slice(j * channels, channels));
            }
        }
        var format = f.Format switch
        {
            FrameFormat.BGR8 => PixelFormats.Bgr24, FrameFormat.RGB8 => PixelFormats.Rgb24, _ => PixelFormats.Gray8
        };
        var bitmap = BitmapSource.Create(w, h, 96, 96, format, null, pixels, stride);
        bitmap.Freeze();
        return new Layer(bitmap, new Rect(x, y, w * step, h * step));
    }
}

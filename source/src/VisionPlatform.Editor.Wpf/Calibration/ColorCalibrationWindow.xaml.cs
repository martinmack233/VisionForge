using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using VisionPlatform.Algorithms.ColorCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Editor.Wpf.Imaging;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class ColorCalibrationWindow : Window
{
    private readonly OpenCvPreviewProvider _preview = new();
    private readonly List<Point2D> _corners = [];
    private readonly Stack<(Point2D[] Corners, ChartPlacement? Placement)> _undo = new();
    private ImageFrame? _image;
    private ColorReference24? _reference;
    private ChartPlacement? _placement;
    private ColorCalibrationFit? _fit;
    private CancellationTokenSource? _task;
    private bool _closing;
    private bool _acceptCorners;
    private bool _applyingPlacement;
    private int? _adjustPatch;

    public ColorCalibrationWindow()
    {
        InitializeComponent();
        SourceViewport.SizeChanged += (_, _) => DrawPlacement();
        SampleSize.TextChanged += (_, _) => ParametersChanged();
        Saturation.TextChanged += (_, _) => ParametersChanged();
        Neutral.Checked += (_, _) => InvalidateFit();
        Neutral.Unchecked += (_, _) => InvalidateFit();
        EstimateConfirmation.Unchecked += (_, _) => InvalidateFit();
        Closing += CloseSafely;
        Closed += (_, _) => _image?.Dispose();
    }

    private async void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "RGB 8-bit images|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) await OpenImageAsync(dialog.FileName);
    }

    public Task OpenImageAsync(string path) => RunAsync("正在读取原图及生成预览…", async ct =>
    {
        _image?.Dispose();
        _image = null;
        Before.Source = null;
        _corners.Clear(); _undo.Clear(); _acceptCorners = false;
        SetPlacement(null);
        using var loaded = await Task.Run(() => ImageFile.Load(path));
        if (loaded.PixelFormat is not (Contracts.Images.PixelFormat.BGR8 or Contracts.Images.PixelFormat.RGB8))
            throw new NotSupportedException("色卡原图须为 8 位 RGB/BGR，不能用灰度图替代。");
        if ((long)loaded.Width * loaded.Height > ColorCorrectionProcessor.MaximumPixels)
            throw new InvalidOperationException("原图超过颜色校准 1 亿像素预算。");
        var preview = await _preview.CreateAsync(loaded, 1500, 9 * 1024 * 1024, ct);
        ct.ThrowIfCancellationRequested();
        _image = loaded.Share();
        Before.Source = preview.Bitmap;
        Status.Text = $"{loaded.Width}×{loaded.Height}。可手动选取四角，或生成自动采样候选。";
    });

    private async void OpenReference_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "24 patch reference|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) await OpenReferenceAsync(dialog.FileName);
    }

    public Task OpenReferenceAsync(string path) => RunAsync("正在读取参考表…", async ct =>
    {
        var reference = await ColorCalibrationFiles.LoadReferenceAsync(path, ct);
        ct.ThrowIfCancellationRequested();
        _reference = reference;
        InvalidateFit();
        ReferenceText.Text = $"参考来源：{reference.Source} · 再分发：{reference.Redistribution}";
        Status.Text = "24 色参考表已读取。";
    });

    private async void Detect_Click(object sender, RoutedEventArgs e) => await DetectAsync();

    public Task DetectAsync() => RunAsync("正在计算亮度投影候选…", async ct =>
    {
        var image = RequireImage();
        var candidate = await Task.Run(() => ColorChartSampling.DetectCandidate(image, ct));
        ct.ThrowIfCancellationRequested();
        Remember();
        _corners.Clear();
        _acceptCorners = false;
        SetPlacement(candidate, updateSampleSize: true);
        Status.Text = candidate.Kind == ChartPlacementKind.EstimatedGrid
            ? "未找到可靠投影候选，当前为固定网格估算。核对并确认采样范围，或改用手动四角。"
            : "已显示原工具投影法的候选。请核对编号及范围，必要时手动定位。";
    });

    private void Manual_Click(object sender, RoutedEventArgs e)
    {
        if (_task is not null || _image is null) return;
        Remember();
        _corners.Clear();
        _acceptCorners = true;
        SetPlacement(null);
        Status.Text = "请依次点击左上、右上、右下、左下。";
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_task is not null || !_undo.TryPop(out var previous)) return;
        _corners.Clear(); _corners.AddRange(previous.Corners);
        _acceptCorners = _corners.Count is > 0 and < 4 || previous.Placement is null;
        SetPlacement(previous.Placement, updateSampleSize: true);
        Status.Text = "已撤销上一次布置。";
    }

    private void Adjust_Click(object sender, RoutedEventArgs e)
    {
        if (_task is not null || _placement is null || PatchTable.SelectedItem is not PatchRow selected)
        { Status.Text = "请先读取采样，并在表格中选择要调整的编号。"; return; }
        _adjustPatch = selected.Number - 1;
        Status.Text = $"在左侧原图中点击第 {selected.Number:D2} 个新采样中心。";
    }

    private void SourceViewport_Click(object sender, MouseButtonEventArgs e)
    {
        if (_task is not null || _image is null || !_acceptCorners && _adjustPatch is null) return;
        var fit = ImageFit();
        var click = e.GetPosition(SourceViewport);
        if (fit.Scale <= 0) return;
        var pixel = new Point2D((click.X - fit.X) / fit.Scale, (click.Y - fit.Y) / fit.Scale);
        if (pixel.X < 0 || pixel.Y < 0 || pixel.X >= _image.Width || pixel.Y >= _image.Height) return;
        Remember();
        try
        {
            if (_adjustPatch is { } patch && _placement is { } placement)
            {
                var centers = placement.Centers.ToArray();
                centers[patch] = pixel;
                SetPlacement(placement with { Centers = Array.AsReadOnly(centers) });
                Status.Text = $"采样框 {patch + 1:D2} 已移动。请重新读取采样。";
            }
            else
            {
                if (_corners.Count == 4) _corners.RemoveAt(3);
                _corners.Add(pixel);
                if (_corners.Count == 4)
                {
                    SetPlacement(ColorChartSampling.FromCorners(_corners, _image.Width, _image.Height, ReadSampleSize()));
                    _acceptCorners = false;
                    Status.Text = "24 个采样框已布置。检查原图、调整采样框后读取采样。";
                }
                else { DrawPlacement(); Status.Text = $"已选 {_corners.Count}/4 个角点。"; }
            }
        }
        catch (Exception ex) { DrawPlacement(); Status.Text = ex.Message; }
    }

    private async void Sample_Click(object sender, RoutedEventArgs e) => await ReviewAsync(false);
    private async void Solve_Click(object sender, RoutedEventArgs e) => await ReviewAsync(true);

    public Task ReviewAsync(bool fit) => RunAsync("正在读取原图采样框…", async ct =>
    {
        var image = RequireImage();
        var placement = _placement ?? throw new InvalidOperationException("请先布置色块采样框。");
        placement = placement with { SampleSize = ReadSampleSize() };
        var reference = _reference;
        if (fit && reference is null) throw new InvalidOperationException("计算 CCM 需要先导入 24 色参考表。");
        if (!double.TryParse(Saturation.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) ||
            !double.IsFinite(percent) || percent is < 0 or > 100)
            throw new InvalidOperationException("饱和上限须为 0–100%。");
        var confirmed = EstimateConfirmation.IsChecked == true;
        var preserve = Neutral.IsChecked == true;
        InvalidateFit();
        var samples = await Task.Run(() => ColorChartSampling.Sample(image, placement, confirmed, percent / 100, ct));
        ct.ThrowIfCancellationRequested();
        PatchTable.ItemsSource = samples.Select(sample => PatchRow.FromSample(sample, reference)).ToArray();
        var valid = samples.Count(sample => sample.IsValid);
        Status.Text = $"有效采样 {valid}/24。";
        if (!fit) return;
        Status.Text = $"有效采样 {valid}/24，正在拟合 ΔE94 与生成校正图…";
        var result = await Task.Run(() => ColorChartSampling.Fit(samples, reference!, preserve, ct));
        using var corrected = await Task.Run(() => ColorCorrectionProcessor.Apply(image, result.Calibration, ct: ct));
        var preview = await _preview.CreateAsync(corrected, 1500, 9 * 1024 * 1024, ct);
        ct.ThrowIfCancellationRequested();
        _fit = result;
        After.Source = preview.Bitmap;
        PatchTable.ItemsSource = result.Patches.Select(PatchRow.FromFit).ToArray();
        Status.Text = $"有效采样 {valid}/24 · 拟合样本平均 ΔE94 {result.MeanDeltaE94Before:F3} → {result.MeanDeltaE94After:F3}。";
    });

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_fit is not { } fit) return;
        var dialog = new SaveFileDialog { FileName = "calibration.ccm.json", Filter = "VisionForge CCM|*.ccm.json|JSON|*.json" };
        if (dialog.ShowDialog(this) == true)
            await RunAsync("正在保存颜色校准资源…", async ct =>
            {
                await ColorCalibrationFiles.SaveAsync(fit.Calibration, dialog.FileName, ct);
                Status.Text = "已保存。可在流程中使用“加载颜色校准”与“颜色校正”。";
            });
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _task?.Cancel();
        if (_task is not null) Status.Text = "取消中，正在等待当前操作安全退出…";
    }

    private async Task RunAsync(string status, Func<CancellationToken, Task> action)
    {
        if (_task is not null || _closing) return;
        using var task = new CancellationTokenSource();
        _task = task;
        Tools.IsEnabled = false;
        Progress.IsIndeterminate = CancelButton.IsEnabled = true;
        Status.Text = status;
        try { await action(task.Token); }
        catch (OperationCanceledException) { Status.Text = "已取消。"; }
        catch (Exception ex) { Status.Text = ex.GetBaseException().Message; }
        finally
        {
            _task = null;
            Tools.IsEnabled = true;
            Progress.IsIndeterminate = CancelButton.IsEnabled = false;
            SaveButton.IsEnabled = _fit is not null;
            if (_closing) Close();
        }
    }

    private void CloseSafely(object? sender, CancelEventArgs e)
    {
        if (_task is null) return;
        _closing = true;
        _task.Cancel();
        e.Cancel = true;
        Status.Text = "正在等待当前颜色校准任务退出…";
    }

    private ImageFrame RequireImage() => _image ?? throw new InvalidOperationException("请先打开色卡原图。");
    private int ReadSampleSize() => int.TryParse(SampleSize.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var size) &&
        size is >= ColorChartSampling.MinimumSampleSize and <= ColorChartSampling.MaximumSampleSize ? size :
        throw new InvalidOperationException("采样框边长须为 4 到 512 像素。");

    private void Remember()
    {
        if (_undo.Count >= 48) _undo.Clear();
        _undo.Push((_corners.ToArray(), _placement));
    }
    private void SetPlacement(ChartPlacement? placement, bool updateSampleSize = false)
    {
        _placement = placement;
        _adjustPatch = null;
        _applyingPlacement = true;
        try
        {
            if (updateSampleSize && placement is not null) SampleSize.Text = placement.SampleSize.ToString(CultureInfo.InvariantCulture);
            EstimateConfirmation.IsEnabled = placement?.Kind == ChartPlacementKind.EstimatedGrid;
            EstimateConfirmation.IsChecked = false;
        }
        finally { _applyingPlacement = false; }
        InvalidateFit();
        DrawPlacement();
    }
    private void ParametersChanged()
    {
        if (_applyingPlacement) return;
        if (_placement is not null && int.TryParse(SampleSize.Text, out var size) &&
            size is >= ColorChartSampling.MinimumSampleSize and <= ColorChartSampling.MaximumSampleSize)
            _placement = _placement with { SampleSize = size };
        EstimateConfirmation.IsChecked = false;
        InvalidateFit();
        DrawPlacement();
    }
    private void InvalidateFit()
    {
        _fit = null; SaveButton.IsEnabled = false; After.Source = null;
        PatchTable.ItemsSource = _placement?.Centers.Select((_, index) => new PatchRow(index + 1, "", "", "", null, null, null, "未采样")).ToArray();
    }

    private (double Scale, double X, double Y) ImageFit()
    {
        if (_image is null) return default;
        var width = SourceViewport.ActualWidth;
        var height = SourceViewport.ActualHeight;
        var scale = Math.Min(width / _image.Width, height / _image.Height);
        return (scale, (width - _image.Width * scale) / 2, (height - _image.Height * scale) / 2);
    }
    private void DrawPlacement()
    {
        Patches.Children.Clear();
        var fit = ImageFit();
        if (fit.Scale <= 0) return;
        for (var i = 0; i < _corners.Count; i++) DrawMarker(_corners[i], 10, (i + 1).ToString(), Brushes.DeepSkyBlue);
        if (_placement is not { } placement) return;
        var brush = placement.Kind == ChartPlacementKind.EstimatedGrid ? Brushes.Gold : Brushes.White;
        for (var i = 0; i < placement.Centers.Count; i++)
            DrawMarker(placement.Centers[i], placement.SampleSize * fit.Scale, (i + 1).ToString("D2"), brush);

        void DrawMarker(Point2D center, double size, string text, Brush brush)
        {
            var x = fit.X + center.X * fit.Scale - size / 2;
            var y = fit.Y + center.Y * fit.Scale - size / 2;
            var box = new Rectangle { Width = size, Height = size, Stroke = brush, StrokeThickness = 1 };
            Canvas.SetLeft(box, x); Canvas.SetTop(box, y); Patches.Children.Add(box);
            var label = new TextBlock { Text = text, Foreground = brush, Background = Brushes.Black };
            Canvas.SetLeft(label, x); Canvas.SetTop(label, y - 16); Patches.Children.Add(label);
        }
    }

    public sealed record PatchRow(int Number, string Measured, string Reference, string Corrected,
        double? Before, double? After, double? Saturation, string Status)
    {
        private static string Paint(ColorRgb? sample) => sample is { } value ? $"{value.R:F2}, {value.G:F2}, {value.B:F2}" : "";
        private static string Target(ColorRgb? rgb, ColorLab lab) => rgb is null
            ? $"Lab {lab.L:F2}, {lab.A:F2}, {lab.B:F2}" : $"RGB {Paint(rgb)}";
        internal static PatchRow FromSample(ColorPatchSample sample, ColorReference24? reference) =>
            new(sample.Number, Paint(sample.Measured), reference is null ? "" : Target(reference.Srgb[sample.Number - 1], reference.Lab[sample.Number - 1]),
                "", null, null, sample.SaturatedFraction, sample.InvalidReason ?? "有效");
        internal static PatchRow FromFit(ColorPatchReport fit) =>
            new(fit.Number, Paint(fit.Sample.Measured), Target(fit.ReferenceRgb, fit.ReferenceLab), Paint(fit.Corrected),
                fit.DeltaE94Before, fit.DeltaE94After, fit.Sample.SaturatedFraction, fit.Sample.InvalidReason ?? "有效");
    }
}

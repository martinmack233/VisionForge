using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Algorithms.Utilities;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Imaging;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.Devices;

public partial class DevicesPage : UserControl
{
    private readonly Ros2RobotPage _robot = new();
    private readonly CancellationTokenSource _lifetime = new();
    private DevicesViewModel? _bound;
    private IEditorSession? _session;
    private bool _closed, _compact, _exporting;
    private string? _lastFolder;
    private Task _currentExport = Task.CompletedTask;
    private DeviceMessage? _frameSaveMessage;
    internal Func<CalibrationTaskMode, string, CalibrationCaptureSource, Task<bool>>? CalibrationCapture { get; set; }
    internal Func<CalibrationTaskMode?> ChooseTask { get; set; }
    internal Func<CameraFrameInfo, string, (string Path, bool Overwrite)?> ChooseFrameDestination { get; set; }
    internal string CaptureFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionStudio", "calibration-frames");

    public DevicesPage()
    {
        InitializeComponent();
        RobotPanel.Content = _robot;
        DevicePreview.StableCameraPreview = true;
        DevicePreview.PresentationChanged += RefreshButtons;
        DataContextChanged += OnDataContextChanged;
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        ChooseTask = ChooseCalibrationTarget;
        ChooseFrameDestination = ChooseDestination;
        SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width is > 0 and < 980;
            if (compact == _compact || e.NewSize.Width <= 0) return;
            _compact = compact;
            ShowConfiguration.IsChecked = !compact;
        };
    }

    public ImageViewportControl PreviewViewport => DevicePreview;
    internal CalibrationManualPose? LatestRobotPose() => _robot.ReadPoseForCalibration();

    internal void BindSession(IEditorSession session)
    {
        _session = session;
        _session.PropertyChanged += SessionChanged;
    }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IEditorSession.AcquisitionRevision)) _robot.Disconnect();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_bound is not null) _bound.WaitForPreviewAsync = null;
        _bound = e.NewValue as DevicesViewModel;
        if (_bound is not null) _bound.WaitForPreviewAsync = DevicePreview.WaitForDisplayAsync;
        RefreshButtons();
    }

    private void SwitchDevice(object sender, RoutedEventArgs e)
    {
        if (CameraPanel is null || RobotPanel is null) return;
        var showRobot = ReferenceEquals(sender, RobotTab);
        CameraPanel.Visibility = showRobot ? Visibility.Collapsed : Visibility.Visible;
        RobotPanel.Visibility = showRobot ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleConfiguration(object sender, RoutedEventArgs e)
    {
        if (DeviceConfiguration is null) return;
        var visible = ShowConfiguration.IsChecked == true;
        DeviceConfiguration.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        DeviceConfigWidth.Width = new GridLength(visible ? (_compact ? 230 : 320) : 0);
        DeviceConfigGap.Width = new GridLength(visible ? 10 : 0);
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not DevicesViewModel { CanEditConnection: true } model) return;
        var dialog = new OpenFolderDialog { Title = UiText.Current["ChooseFolder"] };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) model.FolderPath = dialog.FolderName;
    }

    private void RefreshButtons()
    {
        var ready = !_closed && !_exporting && DevicePreview.PresentedFrameId is { } id && _bound?.FindFrameInfo(id) is not null;
        SaveFrameButton.IsEnabled = ready;
        AddToCalibrationButton.IsEnabled = ready && CalibrationCapture is not null;
    }

    private async void SaveFrame_Click(object sender, RoutedEventArgs e) => await ExportAsync(toCalibration: false);
    private async void AddCalibrationFrame_Click(object sender, RoutedEventArgs e) => await ExportAsync(toCalibration: true);

    internal async Task ExportAsync(bool toCalibration)
    {
        if (_closed || _exporting || _bound is not { } device) return;
        using var frame = DevicePreview.SharePresentedFrame();
        if (frame is null || device.FindFrameInfo(frame.FrameId) is not { } info)
        {
            SetFrameSaveMessage("CameraFrameUnavailable");
            return;
        }
        var identity = device.CaptureDeviceId;
        _exporting = true;
        RefreshButtons();
        try
        {
            var token = _lifetime.Token;
            _currentExport = ExportCoreAsync(frame, info, identity, toCalibration, token);
            await _currentExport;
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { SetFrameSaveMessage("CameraFrameSaveError", new DeviceDiagnostic(ex.GetBaseException())); }
        finally { _exporting = false; RefreshButtons(); }
    }

    private async Task ExportCoreAsync(ImageFrame frame, CameraFrameInfo info, string identity, bool toCalibration, CancellationToken ct)
    {
        if (!toCalibration)
        {
            if (ChooseFrameDestination(info, identity) is not { } selected) return;
            var folder = Path.GetDirectoryName(selected.Path)!;
            var name = AtomicOutputFile.FileName(Path.GetFileName(selected.Path), ".png");
            var saved = await Task.Run(() => Save(frame, folder, name, selected.Overwrite, ct), ct);
            _lastFolder = Path.GetDirectoryName(saved);
            SetFrameSaveMessage("CameraFrameSaved", saved);
            return;
        }
        if (CalibrationCapture is not { } receiver || ChooseTask() is not { } mode) return;
        var folderForTask = CaptureFolder;
        var nameForTask = FileStem(Path.GetFileNameWithoutExtension(info.SourceName), "frame") + "_" + info.FrameId.ToString("N") + ".png";
        var path = await Task.Run(() =>
        {
            using var conversion = frame.PixelFormat.IsBayer() ? PixelFormatConverter.Convert(frame, PixelFormat.RGB8) : null;
            return Save(conversion?.Image ?? frame, folderForTask, nameForTask, false, ct);
        }, ct);
        var added = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            added = await receiver(mode, path, new(identity, info, (frame.PixelFormat.IsBayer() ? PixelFormat.RGB8 : frame.PixelFormat).ToString()));
            if (added) SetFrameSaveMessage("CameraCalibrationAdded", info.Sequence);
            else SetFrameSaveMessage("CameraCalibrationNotAdded", Path.GetFileName(path));
        }
        finally { if (!added) File.Delete(path); }
    }

    private static string Save(ImageFrame frame, string folder, string name, bool overwrite, CancellationToken ct)
    {
        if ((long)frame.Width * frame.Height > ImageFile.DefaultMaximumPixels) throw DeviceMessage.InvalidInput("CameraSavePixelBudget");
        return AtomicOutputFile.Write(folder, folder, name, overwrite ? FileCollisionPolicy.Overwrite : FileCollisionPolicy.Fail,
            stream => ImageFile.Save(frame, stream, ".png", ct: ct), ct);
    }

    private (string, bool)? ChooseDestination(CameraFrameInfo info, string camera)
    {
        var stem = FileStem(camera, "camera");
        var name = FormattableString.Invariant($"frame_{stem}_{info.Timestamp.ToLocalTime():yyyyMMdd_HHmmss_fff}_{info.Sequence}.png");
        var dialog = new SaveFileDialog { Title = UiText.Current["CameraSaveFrame"], FileName = name, Filter = UiText.Current["CameraPngFilter"],
            DefaultExt = ".png", AddExtension = true, OverwritePrompt = false, InitialDirectory = _lastFolder ?? "" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return null;
        var exists = File.Exists(dialog.FileName);
        if (exists && MessageBox.Show(Window.GetWindow(this), Format("CameraConfirmOverwrite", dialog.FileName),
                UiText.Current["CameraSaveFrame"], MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return null;
        return (dialog.FileName, exists);
    }

    private CalibrationTaskMode? ChooseCalibrationTarget()
    {
        CalibrationTaskMode? chosen = null;
        var options = new StackPanel { Margin = new(15) };
        var window = new Window { Owner = Window.GetWindow(this), Title = UiText.Current["CameraCalibrationTarget"],
            Width = 355, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = options };
        foreach (var mode in Enum.GetValues<CalibrationTaskMode>())
        {
            var button = new Button { Content = UiText.Current[mode == CalibrationTaskMode.Intrinsics ? "CameraIntrinsicCalibration" : "CalExtrinsics"], Margin = new(0, 0, 0, 6) };
            button.Click += (_, _) => { chosen = mode; window.DialogResult = true; };
            options.Children.Add(button);
        }
        return window.ShowDialog() == true ? chosen : null;
    }

    private static string FileStem(string? value, string fallback)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string((value ?? "").Take(65).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return sanitized.Length == 0 ? fallback : sanitized;
    }

    private static string Format(string key, object value) => string.Format(UiText.Current[key], value);

    private void SetFrameSaveMessage(string key, params object?[] args)
    {
        _frameSaveMessage = new(key, args);
        FrameSaveStatus.Text = _frameSaveMessage.ToString();
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_frameSaveMessage is not null) FrameSaveStatus.Text = _frameSaveMessage.ToString();
    }

    public async Task CloseAsync()
    {
        if (_closed) return;
        _closed = true;
        _lifetime.Cancel();
        if (_session is not null) _session.PropertyChanged -= SessionChanged;
        DataContextChanged -= OnDataContextChanged;
        PropertyChangedEventManager.RemoveHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        DevicePreview.PresentationChanged -= RefreshButtons;
        if (_bound is not null) _bound.WaitForPreviewAsync = null;
        DevicePreview.Dispose();
        try { await _currentExport; } catch (Exception) { /* The export handler reports file errors. */ }
        await Task.WhenAll(DevicePreview.DrainAsync(), _robot.CloseAsync());
        _lifetime.Dispose();
        _bound = null;
    }
}

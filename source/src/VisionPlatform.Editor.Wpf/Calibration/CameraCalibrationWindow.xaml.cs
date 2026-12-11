using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using VisionPlatform.Algorithms.CameraCalibration;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CameraCalibrationWindow : Window
{
    private bool _closing;
    private bool _closedTasks;
    private bool _disposeRequested;
    private bool _suppressProjectOffer;
    private readonly KeyBinding _importShortcut = new(CalibrationTaskPage.ImportCurrentProject, Key.I,
        ModifierKeys.Control | ModifierKeys.Shift);

    public CameraCalibrationWindow()
    {
        InitializeComponent();
        Intrinsic = new CalibrationTaskPage(false);
        EyeToHand = new CalibrationTaskPage(true) { Visibility = Visibility.Collapsed };
        Tasks.Children.Add(Intrinsic);
        Tasks.Children.Add(EyeToHand);
        _importShortcut.CommandTarget = Intrinsic;
        InputBindings.Add(_importShortcut);
        Intrinsic.IntrinsicsSaved += EyeToHand.OfferIntrinsics;
        Intrinsic.ContinueWithIntrinsics += calibration =>
        {
            EyeToHand.UseIntrinsicResult(calibration);
            SelectTask(CalibrationTaskMode.EyeToHand);
        };
    }

    internal CalibrationTaskPage Intrinsic { get; }
    internal CalibrationTaskPage EyeToHand { get; }
    internal bool HasWork => Intrinsic.HasWork || EyeToHand.HasWork;

    internal CalibrationTaskPage SelectTask(CalibrationTaskMode mode, bool offerProjectIntrinsics = true)
    {
        _suppressProjectOffer = !offerProjectIntrinsics;
        try
        {
            if (mode == CalibrationTaskMode.EyeToHand) { EyeToHandTab.IsChecked = true; return EyeToHand; }
            IntrinsicTab.IsChecked = true;
            return Intrinsic;
        }
        finally { _suppressProjectOffer = false; }
    }

    internal async Task CloseWorkbenchAsync()
    {
        if (_closedTasks) return;
        _disposeRequested = true;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Closed += (_, _) => completed.TrySetResult();
        Close();
        await completed.Task;
    }

    private void SwitchTask(object sender, RoutedEventArgs e)
    {
        if (Intrinsic is null) return;
        var eye = ReferenceEquals(sender, EyeToHandTab);
        Intrinsic.Visibility = eye ? Visibility.Collapsed : Visibility.Visible;
        EyeToHand.Visibility = eye ? Visibility.Visible : Visibility.Collapsed;
        _importShortcut.CommandTarget = eye ? EyeToHand : Intrinsic;
        if (eye && !_suppressProjectOffer) EyeToHand.OfferProjectIntrinsics();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closedTasks) return;
        e.Cancel = true;
        if (!_disposeRequested && Owner is not null && IsVisible)
        {
            _ = Dispatcher.BeginInvoke(() => { if (!_disposeRequested && IsVisible) Hide(); }, DispatcherPriority.Normal);
            return;
        }
        if (_closing) return;
        _closing = true;
        await Task.WhenAll(Intrinsic.CloseAsync(), EyeToHand.CloseAsync());
        await Dispatcher.InvokeAsync(() => { _closedTasks = true; Close(); }, DispatcherPriority.Background);
    }
}

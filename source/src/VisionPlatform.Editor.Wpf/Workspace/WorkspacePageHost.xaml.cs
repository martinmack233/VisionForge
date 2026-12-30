using System.Windows;
using System.Windows.Controls;
namespace VisionPlatform.Editor.Wpf.Workspace;
public partial class WorkspacePageHost : UserControl
{
    public WorkspacePageHost() => InitializeComponent();
    public event RoutedEventHandler? PracticeRequested;
    private void Practice_Click(object sender, RoutedEventArgs e) => PracticeRequested?.Invoke(sender, e);
    public event EventHandler? SetupRequested;
    public event RoutedEventHandler? GuideRequested;
    private void Guide_Click(object sender, RoutedEventArgs e) => GuideRequested?.Invoke(this, e);
    public event EventHandler? PackagesRequested;
    public event EventHandler? CalibrationRequested;
    private void Setup_Click(object sender, RoutedEventArgs e) => SetupRequested?.Invoke(this, EventArgs.Empty);
    private void Packages_Click(object sender, RoutedEventArgs e) => PackagesRequested?.Invoke(this, EventArgs.Empty);
    private void ColorCalibration_Click(object sender, RoutedEventArgs e) =>
        Themes.ThemeResources.ShowToolWindow(this, new Calibration.ColorCalibrationWindow());
    private void CameraCalibration_Click(object sender, RoutedEventArgs e) => CalibrationRequested?.Invoke(this, EventArgs.Empty);
    public void SetDevicesPage(FrameworkElement page) => DevicesContent.Content = page;
    public void SetExamplesPage(FrameworkElement page) => ExamplesContent.Content = page;
    public void SetAiPage(FrameworkElement page) => AiContent.Content = page;
}

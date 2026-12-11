using System.Windows;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Devices;

public sealed class Ros2RobotWindow : Window
{
    public Ros2RobotWindow()
    {
        SetBinding(TitleProperty, UiText.LabelBinding("Ros2PageTitle"));
        Width = 830; Height = 650; MinWidth = 480; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var page = new Ros2RobotPage();
        Content = page;
        Closed += async (_, _) => await page.CloseAsync();
    }
}

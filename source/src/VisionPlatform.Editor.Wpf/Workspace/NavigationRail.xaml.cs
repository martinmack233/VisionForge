using System.Windows;
using System.Windows.Controls;
namespace VisionPlatform.Editor.Wpf.Workspace;
public partial class NavigationRail : UserControl
{
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(nameof(IsCompact), typeof(bool), typeof(NavigationRail));
    public bool IsCompact { get => (bool)GetValue(IsCompactProperty); set => SetValue(IsCompactProperty, value); }
    public NavigationRail() => InitializeComponent();
}

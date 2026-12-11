using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Editor.Wpf.Devices;
using VisionPlatform.Editor.Wpf.Localization;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class Ros2RobotWindowTests
{
    [Fact]
    public void WindowStartsDisconnectedAndChecksExplicitConfiguration() => RunSta(async () =>
    {
        var window = new Ros2RobotWindow();
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        try
        {
            UiText.Current.SetLanguage("zh-CN");
            window.Show();
            var connect = Find<Button>(window, "Ros2Connect");
            var read = Find<Button>(window, "Ros2Read");
            var disconnect = Find<Button>(window, "Ros2Disconnect");
            var simulation = Find<CheckBox>(window, "Ros2Simulation");
            var status = Find<TextBlock>(window, "Ros2StateStatus");
            Assert.True(connect.IsEnabled);
            Assert.False(read.IsEnabled);
            Assert.False(disconnect.IsEnabled);
            Assert.False(simulation.IsChecked);
            var host = Find<TextBox>(window, "Ros2Host");
            Assert.Equal("连接", connect.Content);
            Assert.Equal("尚未连接", status.Text);
            host.Text = "not-loopback";
            Click(connect);
            await UntilAsync(() => status.Text.Contains("环回"));
            Assert.False(read.IsEnabled);
            UiText.Current.SetLanguage("en-US");
            window.UpdateLayout();
            Assert.Equal("Connect", connect.Content);
            Assert.Equal("Read joints and TF", read.Content);
            Assert.Equal("Connect to simulation gateway", simulation.Content);
            Assert.Contains("numeric loopback address", status.Text);
            Assert.Equal("not-loopback", host.Text);
            Assert.DoesNotMatch(@"\p{IsCJKUnifiedIdeographs}", string.Join(" ", Descendants(window).OfType<TextBlock>().Select(label => label.Text)));
            Assert.Contains(Descendants(window).OfType<Label>(), label => Equals(label.Content, "Gateway address"));
            UiText.Current.SetLanguage("zh-CN");
            Assert.Contains("环回", status.Text);

            // Release acceptance can explicitly point this same window at an existing local mock.
            var port = Environment.GetEnvironmentVariable("VISIONFORGE_ROS2_WPF_PORT");
            if (port is null) return;
            Assert.InRange(int.Parse(port, System.Globalization.CultureInfo.InvariantCulture), 1, 65535);
            host.Text = "127.0.0.1";
            Find<TextBox>(window, "Ros2Port").Text = port;
            simulation.IsChecked = true;
            Click(connect);
            await UntilAsync(() => read.IsEnabled);
            Click(read);
            var result = Find<TextBox>(window, "Ros2StateResult");
            await UntilAsync(() => result.Text.Contains("Synthetic joint state"));
            Assert.Contains("Synthetic transform", result.Text);
            Assert.Equal("模拟 · 状态可用", status.Text);
            var json = result.Text;
            UiText.Current.SetLanguage("en-US");
            window.UpdateLayout();
            Assert.Equal("Simulation · State available", status.Text);
            Assert.Equal(json, result.Text);
            Assert.True(read.IsEnabled);
            var evidence = Environment.GetEnvironmentVariable("VISIONFORGE_ROS2_WPF_EVIDENCE");
            if (!string.IsNullOrEmpty(evidence)) Capture(window, evidence);
            Click(disconnect);
            Assert.Empty(result.Text);
            Assert.Equal("Disconnected", status.Text);
            Assert.False(read.IsEnabled);
        }
        finally { window.Close(); UiText.Current.SetLanguage("zh-CN"); }
    });

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!condition()) await Task.Delay(15, timeout.Token);
    }

    private static T Find<T>(DependencyObject node, string id) where T : DependencyObject =>
        Descendants(node).OfType<T>().Single(item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        yield return parent;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    internal static void Capture(Window window, string path)
    {
        var visual = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        encoder.Save(stream);
    }

    private static void RunSta(Func<Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await test(); }
                catch (Exception ex) { failure = ex; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(25)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

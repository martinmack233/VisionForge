using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using VisionForge.Viewer;
using static StationExample.SampleStation;

namespace StationExample;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var app = new Application();
        var view = new VisionForgeViewer();
        var station = new SampleStation(view);
        var surface = new DockPanel { Margin = new Thickness(16) };
        var toolbar = new WrapPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        surface.Children.Add(toolbar);
        var status = new TextBlock { Text = T("先选择一张标准图预热。", "Select a reference image to warm up."),
            TextWrapping = TextWrapping.Wrap, FontSize = 15, Foreground = Brushes.MidnightBlue, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(status, Dock.Bottom);
        surface.Children.Add(status);
        surface.Children.Add(view);
        var window = new Window { Content = surface, Title = T("VisionForge   /   工位测试", "VisionForge   /   Station test"), Width = 1040, Height = 720,
            MinWidth = 520, MinHeight = 360, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        Button Add(string text, Action? click = null)
        {
            var b = new Button { Content = text, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 12) };
            if (click != null) b.Click += (_, _) => click();
            toolbar.Children.Add(b);
            return b;
        }
        var start = Add(T("选择标准图预热", "Warm up"));
        var inspect = Add(T("选图检测", "Inspect image"));
        var cancel = Add(T("取消", "Cancel"), station.Cancel);
        start.Click += (_, _) => Run(true);
        inspect.Click += (_, _) => Run(false);
        Add(T("适应", "Fit"), view.Fit);
        Add("1:1", view.ActualSize);
        Add(T("定位下一个 NG", "Next NG"), () =>
        {
            if (!view.FocusNextNg()) status.Text = T("当前没有可定位的 NG 图形。", "No NG graphic to locate.");
        });
        cancel.IsEnabled = inspect.IsEnabled = false;
        async void Run(bool warm)
        {
            var picker = new OpenFileDialog { Filter = "PNG / BMP / JPEG / TIFF|*.png;*.bmp;*.jpg;*.jpeg;*.tif;*.tiff" };
            if (picker.ShowDialog(window) != true) return;
            inspect.IsEnabled = start.IsEnabled = false;
            cancel.IsEnabled = true;
            status.Text = warm ? T("正在预热…", "Warming up…") : T("正在检测…", "Inspecting…");
            try { status.Text = await station.RunAsync(picker.FileName, warm); }
            catch (OperationCanceledException) { status.Text = T("已取消。", "Cancelled."); }
            catch (Exception ex) { status.Text = ex.Message; }
            finally
            {
                cancel.IsEnabled = false;
                start.IsEnabled = true;
                inspect.IsEnabled = station.Ready;
            }
        }
        bool shutdown = false;
        window.Closing += async (_, e) =>
        {
            if (shutdown) return;
            e.Cancel = true;
            if (!window.IsEnabled) return;
            window.IsEnabled = false;
            await System.Threading.Tasks.Task.Yield();
            await station.DisposeAsync();
            shutdown = true;
            window.Close();
        };
        app.Run(window);
    }
}

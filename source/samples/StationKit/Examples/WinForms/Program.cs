using System;
using System.Drawing;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using VisionForge.Viewer;
using static StationExample.SampleStation;

namespace StationExample;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var form = new Form { Text = "VisionForge   /   WinForms", Size = new Size(1040, 720),
            MinimumSize = new Size(520, 360), Padding = new Padding(14), StartPosition = FormStartPosition.CenterScreen };
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 8) };
        var status = new Label { Text = T("先选择一张标准图预热。", "Select a reference image to warm up."),
            Dock = DockStyle.Bottom, Height = 64, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.MidnightBlue };
        var view = new VisionForgeViewer();
        var station = new SampleStation(view);
        form.Controls.Add(new ElementHost { Child = view, Dock = DockStyle.Fill });
        form.Controls.Add(status);
        form.Controls.Add(toolbar);
        Button Add(string text, Action? click = null)
        {
            var b = new Button { Text = text, AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
            if (click != null) b.Click += (_, _) => click();
            toolbar.Controls.Add(b);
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
        cancel.Enabled = inspect.Enabled = false;
        async void Run(bool warm)
        {
            using var picker = new OpenFileDialog { Filter = "PNG / BMP / JPEG / TIFF|*.png;*.bmp;*.jpg;*.jpeg;*.tif;*.tiff" };
            if (picker.ShowDialog(form) != DialogResult.OK) return;
            inspect.Enabled = start.Enabled = false;
            cancel.Enabled = true;
            status.Text = warm ? T("正在预热…", "Warming up…") : T("正在检测…", "Inspecting…");
            try { status.Text = await station.RunAsync(picker.FileName, warm); }
            catch (OperationCanceledException) { status.Text = T("已取消。", "Cancelled."); }
            catch (Exception ex) { status.Text = ex.Message; }
            finally
            {
                cancel.Enabled = false;
                start.Enabled = true;
                inspect.Enabled = station.Ready;
            }
        }
        bool shutdown = false;
        form.FormClosing += async (_, e) =>
        {
            if (shutdown) return;
            e.Cancel = true;
            if (!form.Enabled) return;
            form.Enabled = false;
            await System.Threading.Tasks.Task.Yield();
            await station.DisposeAsync();
            shutdown = true;
            form.Close();
        };
        Application.Run(form);
    }
}

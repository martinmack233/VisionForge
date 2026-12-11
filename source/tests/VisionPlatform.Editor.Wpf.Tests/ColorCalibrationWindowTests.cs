using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Editor.Wpf.Calibration;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class ColorCalibrationWindowTests
{
    [Fact]
    public void WpfWindowDisplaysSyntheticPatchesAndActualCorrectedPreview()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var window = new ColorCalibrationWindow { Width = 1100, Height = 680 };
                try
                {
                    window.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml")
                    });
                    window.Show();
                    window.UpdateLayout();
                    var sample = SampleDirectory();
                    await window.OpenImageAsync(Path.Combine(sample, "chart.png")).WaitAsync(cancellation.Token);
                    await window.OpenReferenceAsync(Path.Combine(sample, "reference-fit.json")).WaitAsync(cancellation.Token);
                    await window.DetectAsync().WaitAsync(cancellation.Token);
                    var confirm = Assert.IsType<CheckBox>(window.FindName("EstimateConfirmation"));
                    if (confirm.IsEnabled) confirm.IsChecked = true;
                    await window.ReviewAsync(fit: true).WaitAsync(cancellation.Token);
                    var status = Assert.IsType<TextBlock>(window.FindName("Status"));
                    Assert.True(Assert.IsType<Button>(window.FindName("SaveButton")).IsEnabled, status.Text);
                    var rows = Assert.IsType<DataGrid>(window.FindName("PatchTable")).Items.Cast<ColorCalibrationWindow.PatchRow>().ToArray();
                    Assert.Equal(24, rows.Length);
                    Assert.All(rows, row => Assert.NotNull(row.After));
                    Assert.NotNull(Assert.IsType<Image>(window.FindName("After")).Source);
                    Assert.NotNull(Assert.IsType<Image>(window.FindName("Before")).Source);
                    if (Environment.GetEnvironmentVariable("VISIONFORGE_COLOR_WPF_CAPTURE") is { Length: > 0 } outputPath)
                    {
                        window.UpdateLayout();
                        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth),
                            (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(window);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var file = File.Open(outputPath, FileMode.CreateNew, FileAccess.Write);
                        encoder.Save(file);
                    }
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    window.Close();
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static string SampleDirectory()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            var sample = Path.Combine(current.FullName, "Examples", "calibration-color");
            if (File.Exists(Path.Combine(sample, "chart.png"))) return sample;
        }
        throw new DirectoryNotFoundException("Examples/calibration-color");
    }
}

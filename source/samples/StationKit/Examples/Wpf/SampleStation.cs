using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VisionForge.SDK;
using VisionForge.Viewer;

namespace StationExample;

// Shared by the WPF and WinForms examples. No references to the VF solution or camera vendor libraries.
internal sealed class SampleStation(VisionForgeViewer viewer) : IAsyncDisposable
{
    private readonly StationClient _client = new();
    private CancellationTokenSource? _active;
    private long _sequence;
    private bool _closed;
    private bool _warmed;
    public bool Ready => _warmed && _client.State == StationState.Ready;
    public bool Busy => _active is not null;
    public static string T(string zh, string en) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? zh : en;

    private static string FindKit()
    {
        // The project builds in Examples/<UI>/bin/<configuration>/net10.0-windows.
        // For a relocated application pass the kit directory as the first command-line argument.
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1) return Path.GetFullPath(args[1]);
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "station.json")) &&
                File.Exists(Path.Combine(dir.FullName, "CuttingWorker.exe"))) return dir.FullName;
        throw new FileNotFoundException(T("请指定已导出的 SDK 目录。", "Pass the exported SDK folder as the first argument."));
    }

    public void Cancel() => _active?.Cancel();

    public async Task<string> RunAsync(string path, bool warm)
    {
        if (Busy || _closed) throw new InvalidOperationException(T("工位不可用。", "Station unavailable."));
        if (warm) _warmed = false;
        else if (!Ready) throw new InvalidOperationException(T("请先预热。", "Please warm up first."));
        using var cancel = _active = new CancellationTokenSource();
        try
        {
            viewer.Clear();
            // Replace this file picker input with an immutable CameraFrame supplied by your camera SDK.
            var frame = await Task.Run(() => ReadFile(path, cancel.Token), cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            long sequence = ++_sequence;
            viewer.ShowFrame(frame, sequence);
            if (warm)
            {
                var report = await _client.InitializePackageAsync(FindKit(), frame, cancel.Token);
                _warmed = report.Stable;
                return T("就绪", "Ready") + $"   ·   {frame.Width} × {frame.Height}   ·   " +
                    report.TimesMs.Length + T(" 次预热", " warm-up runs");
            }
            var result = await _client.InspectAsync(sequence, frame, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (!result.Success) throw new InvalidOperationException(result.Error);
            if (!viewer.TryShowResult(result)) throw new InvalidDataException(T("帧号不符。", "Mismatched frame."));
            string verdict = result.IsOk switch { true => "OK", false => "NG", null => T("无判定", "No decision") };
            string label = result.Rms.HasValue ? T("报警段数", "Alarm segments") : T("缺陷数", "Defects");
            string count = result.DefectCount.HasValue ? $"   ·   {label} {result.DefectCount}" : "";
            if (result.Rms is double rms) count += $"   ·   RMS {rms:F2} px";
            string clipped = result.GraphicsTruncated ? T("   ·   部分图形已省略", "   ·   Graphics truncated") : "";
            string fields = "";
            if (result.Outputs is { Count: > 0 } outputs)
            {
                fields = "   ·   " + string.Join("   ·   ", outputs.Take(4).Select(x => $"{x.Key} = {x.Value.FormatValue()}"));
                if (outputs.Count > 4) fields += "   …";
            }
            return $"{verdict}   ·   #{result.Sequence}   ·   {frame.Width} × {frame.Height}   ·   {result.TotalMs:F1} ms" +
                count + clipped + fields;
        }
        finally { _active = null; }
    }

    // WIC reads visible pixel rows into one application-owned buffer. No image is saved.
    internal static CameraFrame ReadFile(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        BitmapSource image = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None).Frames[0];
        int w = image.PixelWidth, h = image.PixelHeight;
        bool mono = image.Format == PixelFormats.Gray8;
        if (!mono && image.Format != PixelFormats.Bgr24 && image.Format != PixelFormats.Rgb24)
            throw new NotSupportedException(T("请选择 8 位灰度或 24 位彩色图片。", "Choose an 8-bit grayscale or 24-bit color image."));
        int stride = checked(w * (mono ? 1 : 3));
        var format = mono ? FrameFormat.Mono8 : image.Format == PixelFormats.Rgb24 ? FrameFormat.RGB8 : FrameFormat.BGR8;
        var pixels = new byte[StationProtocol.FrameBytes(w, h, stride, format)];
        for (int y = 0; y < h; y += 512)
        {
            token.ThrowIfCancellationRequested();
            image.CopyPixels(new Int32Rect(0, y, w, Math.Min(512, h - y)), pixels, stride, y * stride);
        }
        return new CameraFrame(pixels, w, h, stride, format);
    }

    public async ValueTask DisposeAsync()
    {
        _closed = true;
        Cancel();
        viewer.Clear();
        await _client.DisposeAsync();
    }
}

using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionPlatform.Plugins.Builtin;

/// <summary>Windows Unicode text in a label-sized top-down DIB. No WPF dispatcher or frame-sized GDI copy.</summary>
internal static class GeometryOverlayText
{
    public static void Draw(Mat canvas, string text, int x, int y, bool centered, int fontSize, Scalar ink)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length > 320 || text.Any(char.IsControl)) throw new ArgumentException("无效的测量标注。");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("文字标注需要 Windows。");
        var dc = CreateCompatibleDC(0);
        nint font = 0, bitmap = 0, oldFont = 0, oldBitmap = 0;
        try
        {
            Check(dc != 0);
            font = CreateFontW(-fontSize, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 4, 0, "Microsoft YaHei UI");
            Check(font != 0);
            oldFont = SelectObject(dc, font);
            Check(oldFont != 0);
            Check(GetTextExtentPoint32W(dc, text, text.Length, out var size));
            var info = new BitmapHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = size.Width + 6,
                Height = -(size.Height + 4), Planes = 1, BitsPerPixel = 24
            };
            bitmap = CreateDIBSection(dc, ref info, 0, out var data, 0, 0);
            Check(bitmap != 0 && data != 0);
            oldBitmap = SelectObject(dc, bitmap);
            Check(oldBitmap != 0);
            using var label = Mat.FromPixelData(-info.Height, info.Width, MatType.CV_8UC3, data, (info.Width * 3 + 3) & ~3);
            var lightInk = ink.Val0 * .114 + ink.Val1 * .587 + ink.Val2 * .299 > 125;
            label.SetTo(Scalar.All(lightInk ? 20 : 245));
            Check(SetBkMode(dc, 1) != 0);
            var rgb = (uint)ink.Val2 | (uint)ink.Val1 << 8 | (uint)ink.Val0 << 16;
            Check(SetTextColor(dc, rgb) != uint.MaxValue);
            Check(TextOutW(dc, 3, 2, text, text.Length));
            Check(GdiFlush());

            // Never clip off the final digit or unit at an image edge.
            var scale = Math.Min(1d, Math.Min((double)canvas.Width / label.Width, (double)canvas.Height / label.Height));
            int w = Math.Max(1, (int)(label.Width * scale)), h = Math.Max(1, (int)(label.Height * scale));
            var left = Math.Clamp(centered ? x - w / 2 : x, 0, canvas.Width - w);
            var top = Math.Clamp(y, 0, canvas.Height - h);
            using var target = new Mat(canvas, new Rect(left, top, w, h));
            if (scale == 1) label.CopyTo(target);
            else Cv2.Resize(label, target, new Size(w, h), interpolation: InterpolationFlags.Area);
        }
        finally
        {
            if (oldBitmap != 0) SelectObject(dc, oldBitmap);
            if (oldFont != 0) SelectObject(dc, oldFont);
            if (bitmap != 0) DeleteObject(bitmap);
            if (font != 0) DeleteObject(font);
            if (dc != 0) DeleteDC(dc);
        }
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("无法绘制标注文字，请检查系统字体。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitsPerPixel;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header,
        uint usage, out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetTextExtentPoint32W(nint dc, string text, int count, out Size size);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool TextOutW(nint dc, int x, int y, string text, int count);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strike, uint charset, uint outputPrecision, uint clippingPrecision,
        uint quality, uint pitch, string family);
}

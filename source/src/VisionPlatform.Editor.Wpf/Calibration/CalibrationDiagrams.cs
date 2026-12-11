using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using VisionPlatform.Algorithms.CameraCalibration;

namespace VisionPlatform.Editor.Wpf.Calibration;

internal static class CalibrationDiagrams
{
    internal static FrameworkElement Board(CalibrationBoardKind kind, double pitch)
    {
        var canvas = new Canvas { Width = 272, Height = 111 };
        if (kind == CalibrationBoardKind.Chessboard)
        {
            for (var y = 0; y < 5; y++)
            for (var x = 0; x < 8; x++)
                Box(canvas, 18+x*16, 10+y*16, 16, 16, ((x+y)%2 == 0) ? "StudioForeground" : "StudioPanel");
            for (var y = 1; y < 5; y++)
            for (var x = 1; x < 8; x++) Dot(canvas, 18+x*16, 10+y*16, 5, "StudioPrimary");
            Line(canvas, 34, 95, 50, 95, "StudioPrimary");
            Label(canvas, 57, 86, $"s = {pitch:G5} mm");
            Label(canvas, 160, 31, CalibrationTaskPage.T("CalDiagramInner"));
            Label(canvas, 155, 54, "O = (0, 0)");
        }
        else
        {
            var staggered = kind == CalibrationBoardKind.AsymmetricCircles;
            for (var y = 0; y < 4; y++)
            for (var x = 0; x < 4; x++)
                Dot(canvas, 22 + x * (staggered ? 32 : 26) + (staggered ? y % 2 * 16 : 0), 16+y*21, 11,
                    x == 0 && y == 0 ? "StudioSuccess" : "StudioForeground");
            Line(canvas, 22, 16, staggered ? 54 : 48, 16, "StudioPrimary");
            Line(canvas, 22, 16, 22, staggered ? 58 : 37, "StudioSuccess");
            if (staggered)
            {
                Line(canvas, 22, 16, 38, 37, "StudioWarning");
                Label(canvas, 158, 5, "O = (0, 0)");
                Label(canvas, 158, 26, "(2s, 0)");
                Label(canvas, 158, 47, "(s, s)");
                Label(canvas, 158, 68, $"s = {pitch:G5} mm");
            }
            else
            {
                Label(canvas, 141, 9, "O = (0, 0)");
                Label(canvas, 141, 31, "(s, 0)   (0, s)");
                Label(canvas, 141, 55, $"s = {pitch:G5} mm");
            }
        }
        return new Viewbox { Child = canvas, StretchDirection = StretchDirection.DownOnly };
    }

    internal static FrameworkElement Robot(CameraMount mount)
    {
        var c = new Canvas { Width = 272, Height = 132 };
        if (mount == CameraMount.EyeInHand)
        {
            Box(c, 18, 60, 14, 35, "StudioForeground");
            Label(c, 8, 42, CalibrationTaskPage.T("CalDiagramBoard") + " · board");
            Line(c, 32, 60, 149, 45, "StudioBorder");
            Line(c, 32, 94, 149, 48, "StudioBorder");
            Box(c, 147, 37, 34, 23, "StudioPrimary");
            Label(c, 115, 15, "camera_optical");
            Line(c, 180, 48, 215, 40, "StudioPrimary");
            Line(c, 215, 40, 242, 73, "StudioPrimary");
            Line(c, 242, 73, 228, 106, "StudioPrimary");
            Dot(c, 180, 48, 8, "StudioSuccess");
            Dot(c, 215, 40, 9, "StudioPrimary");
            Dot(c, 242, 73, 9, "StudioPrimary");
            Label(c, 146, 66, CalibrationTaskPage.T("CalDiagramEnd") + " · end");
            Line(c, 140, 107, 256, 107, "StudioForeground");
            Label(c, 154, 111, CalibrationTaskPage.T("CalDiagramBase") + " · base");
            return new Viewbox { Child = c, StretchDirection = StretchDirection.DownOnly };
        }
        Box(c, 12, 20, 35, 24, "StudioForeground");
        Box(c, 44, 25, 9, 14, "StudioPrimary");
        Line(c, 31, 44, 31, 71, "StudioForeground");
        Line(c, 53, 31, 171, 56, "StudioBorder");
        Line(c, 53, 34, 171, 85, "StudioBorder");
        Label(c, 9, 75, CalibrationTaskPage.T("CalDiagramCamera"));
        Label(c, 10, 92, "camera");
        Box(c, 171, 54, 14, 31, "StudioPrimary");
        Label(c, 120, 31, CalibrationTaskPage.T("CalDiagramBoard") + " · board");
        Line(c, 184, 68, 215, 40, "StudioPrimary");
        Line(c, 215, 40, 242, 73, "StudioPrimary");
        Line(c, 242, 73, 228, 106, "StudioPrimary");
        Dot(c, 184, 68, 8, "StudioSuccess");
        Dot(c, 215, 40, 9, "StudioPrimary");
        Dot(c, 242, 73, 9, "StudioPrimary");
        Label(c, 153, 80, CalibrationTaskPage.T("CalDiagramEnd") + " · end");
        Line(c, 140, 107, 256, 107, "StudioForeground");
        Label(c, 154, 111, CalibrationTaskPage.T("CalDiagramBase") + " · base");
        return new Viewbox { Child = c, StretchDirection = StretchDirection.DownOnly };
    }

    private static void Box(Canvas c, double x, double y, double w, double h, string brush)
    {
        var box = new Rectangle { Width = w, Height = h };
        box.SetResourceReference(Shape.FillProperty, brush);
        Place(c, box, x, y);
    }

    private static void Dot(Canvas c, double x, double y, double size, string brush)
    {
        var dot = new Ellipse { Width = size, Height = size };
        dot.SetResourceReference(Shape.FillProperty, brush);
        Place(c, dot, x-size/2, y-size/2);
    }

    private static void Line(Canvas c, double x, double y, double xx, double yy, string brush)
    {
        var line = new Line { X1 = x, Y1 = y, X2 = xx, Y2 = yy, StrokeThickness = 1.8 };
        line.SetResourceReference(Shape.StrokeProperty, brush);
        c.Children.Add(line);
    }

    private static void Label(Canvas c, double x, double y, string text)
    {
        var label = new TextBlock { Text = text, FontSize = 11 };
        label.SetResourceReference(TextBlock.ForegroundProperty, "StudioForeground");
        Place(c, label, x, y);
    }

    private static void Place(Canvas c, UIElement item, double x, double y)
    {
        Canvas.SetLeft(item, x);
        Canvas.SetTop(item, y);
        c.Children.Add(item);
    }
}

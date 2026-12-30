using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Parameters;

internal sealed class RoiSamplingHint(IEditorSession session, EditorNode node) : IMultiValueConverter
{
    public static TextBlock Create(IEditorSession session, EditorNode node)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        AutomationProperties.SetAutomationId(text, "RoiSamplingHint");
        var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = new RoiSamplingHint(session, node) };
        binding.Bindings.Add(new Binding(nameof(session.CurrentOutputs)) { Source = session });
        binding.Bindings.Add(new Binding(nameof(session.Revision)) { Source = session });
        binding.Bindings.Add(new Binding(nameof(UiText.Language)) { Source = UiText.Current });
        text.SetBinding(TextBlock.TextProperty, binding);
        return text;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var outputs = session.CurrentOutputs;
        object? Input(string port)
        {
            var source = session.Connections.FirstOrDefault(c => c.Target.Node == node && c.Target.Name == port)?.Source;
            return source is not null && outputs.TryGetValue(source.Node.NodeId, out var fields)
                ? fields.GetValueOrDefault(source.Name) : null;
        }
        var hasRoi = session.Connections.Any(c => c.Target.Node == node && c.Target.Name == "ROI");
        return Describe(node.TypeId, node.Parameters, hasRoi, Input("ROI") as RotatedRectRoi,
            Input("Image") as ImageFrame, outputs.GetValueOrDefault(node.NodeId));
    }

    internal static string Describe(string type, JsonElement parameters, bool hasRoi, RotatedRectRoi? roi,
        ImageFrame? image, IReadOnlyDictionary<string, object>? results)
    {
        static string T(string key, params object[] args) => string.Format(UiText.Current[key], args);
        var resample = hasRoi && parameters.ValueKind == JsonValueKind.Object && parameters.EnumerateObject().Any(p =>
            p.Name.Equals("ResampleRoi", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.True);
        var lines = new List<string>
        {
            T(type switch
            {
                "BlobDetection" => "SamplingBlob",
                "RotatedCrop" => "SamplingCrop",
                _ => resample ? "SamplingResampled" : "SamplingEnvelope"
            })
        };
        if (roi is not null)
        {
            lines.Add(T("SamplingRoi", roi.CenterX, roi.CenterY, roi.Width, roi.Height, roi.AngleDegrees));
            if (type == "RegionStatistics" && !resample && Math.Abs(Math.IEEERemainder(roi.AngleDegrees, 180)) > 1e-8)
                lines.Insert(0, T("SamplingRequiresConversion"));
        }
        else if (hasRoi) lines.Add(T("SamplingPending"));
        else if (image is not null && type != "RotatedCrop") lines.Add(T("SamplingFull", image.Width, image.Height));
        if (results?.GetValueOrDefault("BlobResults") is BlobResults { SamplePixelCount: int count })
            lines.Add(T("SamplingCount", count));
        if (results?.GetValueOrDefault("Statistics") is RegionStatistics statistics)
            lines.Add(T("SamplingCount", statistics.PixelCount));
        if (results?.GetValueOrDefault("CroppedImage") is ImageFrame crop)
            lines.Add(T("SamplingCropCount", crop.Width, crop.Height, (long)crop.Width * crop.Height));
        return string.Join(Environment.NewLine, lines);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

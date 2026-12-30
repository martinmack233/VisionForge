using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Markup;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Workspace;
using VisionPlatform.Plugins.Samples;

namespace VisionPlatform.Editor.Wpf.Examples;

internal static class ExampleText
{
    // Replace only documented operator names in bundled guidance. Never translate file paths,
    // CLI arguments, case-sensitive node IDs, arbitrary manifests or captured text.
    private static readonly Regex GuideTerms = new(
        @"(?<![a-zA-Z0-9_])(ThresholdValue|Success|True|False|Boolean|Text|Result|Image|CoordinateTransform|OffsetX|OffsetY|CroppedImage|Pose|Area|Complete|Number|Blob|Index|IterationOutput|BlobDetection|DistanceMeasure|ForEach|RoiCollection|Preview|Skipped|Path|ProcessedImage|Derivative|FileValue|InverseTransform|Loopback|ModelPath|PythonExecutable|YoloStudioRoot|Tiled|Tile|Overlay)(?![a-zA-Z0-9_])",
        RegexOptions.CultureInvariant);

    internal static string Guide(string text, bool english)
    {
        var translated = UiText.GetEnglishExact(text);
        if (english || translated == text) return translated;
        if (UiText.HasTerm(text)) return UiText.Term(text, false);
        if (text.Contains(" --project ", StringComparison.Ordinal)) return text;
        return GuideTerms.Replace(text.Replace("当前Item", "当前项").Replace("Loopback Host", "本机回环服务"),
            match => UiText.Term(match.Value, false));
    }

    internal static string Tags(string text)
    {
        // Only translate known built-in tag sets. A user-supplied tag list can contain identifiers.
        if (UiText.Current.Language == "en-US") return UiText.Get(text);
        return text switch
        {
            "BarcodeReader · 第四阶段B" => UiText.Current["DeployLocTagBarcode"],
            "新手 · 离线 · 显示 Display" => UiText.Current["DeployLocTagDisplay"],
            "新手 · 离线 · 裁切 Crop" => UiText.Current["DeployLocTagCrop"],
            "新手 · 离线 · 循环 ForEach" => UiText.Current["DeployLocTagLoop"],
            "只读集合 · 逐项 · Blob · 合成样本" => UiText.Current["DeployLocTagBlob"],
            "RuntimeHost · TCP · 第四阶段C" => UiText.Current["DeployLocTagHost"],
            "QRCodeReader · 第四阶段B" => UiText.Current["DeployLocTagQr"],
            "VirtualCamera · 模板匹配 · ROI · 第四阶段C" => UiText.Current["DeployLocTagCamera"],
            "YoloInference · 第四阶段B" => UiText.Current["DeployLocTagYolo"],
            _ => text
        };
    }

    private static string Field(string token) => token switch
    {
        "$status" => UiText.Current["DeployLocExampleResultStatus"],
        _ when token.StartsWith("Pixel[", StringComparison.Ordinal) => UiText.Term("Pixel") + token["Pixel".Length..],
        _ => UiText.Term(token)
    };

    private static string Value(string port, string text) => port == "$status"
        ? WorkspaceRunStatusExtension.Status(text.Trim('"')) : text;

    // The first segment is the node ID. Port/property labels can change language, identifiers and
    // literal string results (including OCR text which happens to read "Success") must not change.
    internal static string Expected(ExampleCheck check)
    {
        var path = check.NodeId + " · " + Field(check.Port);
        if (check.Property.Length != 0) path += " · " + string.Join(" · ", check.Property.Split('.').Select(Field));
        var value = check.Expected.ValueKind switch
        {
            JsonValueKind.True => UiText.Term("True"),
            JsonValueKind.False => UiText.Term("False"),
            _ => Value(check.Port, check.Expected.GetRawText())
        };
        return path + " = " + value + (check.Tolerance > 0 ? $" ± {check.Tolerance}" : "");
    }

    internal static string Message(string text)
    {
        const string failed = "未通过 · ";
        if (text.StartsWith(failed, StringComparison.Ordinal))
            return string.Format(UiText.Current["DeployLocExampleFailed"], Detail(text[failed.Length..]));
        return Detail(text);
    }

    private static string Detail(string text)
    {
        const string wrongState = "流程执行状态不符合预期：";
        if (text.StartsWith(wrongState, StringComparison.Ordinal))
            return string.Format(UiText.Current["DeployLocExampleState"], WorkspaceRunStatusExtension.Status(text[wrongState.Length..]));
        const string actual = " 实际=", expected = "，预期=";
        var first = text.IndexOf(actual, StringComparison.Ordinal);
        var second = first > 0 ? text.IndexOf(expected, first + actual.Length, StringComparison.Ordinal) : -1;
        if (second > first && first > 0)
        {
            var location = text[..first].Split('.');
            if (location.Length > 1)
            {
                var label = location[0] + " · " + string.Join(" · ", location.Skip(1).Select(Field));
                return string.Format(UiText.Current["DeployLocExampleMismatch"], label,
                    Value(location[1], text[(first + actual.Length)..second]), Value(location[1], text[(second + expected.Length)..]));
            }
        }
        var translated = UiText.Message(text);
        if (translated != text) return translated;
        var index = text.IndexOf('：');
        if (index > 0)
        {
            var detail = UiText.Message(text[(index + 1)..]);
            if (detail != text[(index + 1)..]) return text[..index] + " · " + detail;
        }
        return text;
    }
}

public sealed class ExampleLabelExtension(string path) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        UiValueExtension.CreateBinding(new Binding(path), label: (text, english) =>
            path == "Selected.TagsText" ? ExampleText.Tags(text) :
            path.Contains("Manifest.", StringComparison.Ordinal) || path == "Name"
                ? ExampleText.Guide(text, english) : ExampleText.Message(text)).ProvideValue(serviceProvider);
}

public sealed class ExampleExpectedExtension : MarkupExtension, IMultiValueConverter
{
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = this };
        binding.Bindings.Add(new Binding(nameof(ExamplesViewModel.ExpectedChecks)));
        binding.Bindings.Add(new Binding(nameof(UiText.Language)) { Source = UiText.Current });
        return binding.ProvideValue(serviceProvider);
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values[0] is IEnumerable<ExampleCheck> checks ? string.Join('\n', checks.Select(ExampleText.Expected)) : "";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

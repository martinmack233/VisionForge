using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.AI;

// UI boundary only. Keep protocol values in selections and compare them verbatim.
internal static class AiDisplay
{
    internal static string Token(string code)
    {
        var key = "AiLocToken_" + code;
        var value = UiText.Current[key];
        return value == key ? code : value;
    }

    internal static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, UiText.Current["AiLoc" + key], args);

    internal static string Quality(string code) => code switch
    {
        "OK" or "NG" => code,
        "" => UiText.Current["AnalysisUnknown"],
        _ => Token(code)
    };

    internal static string ReviewEntry(JsonElement item)
    {
        string Get(string key) => AiJson.Text(item, key);
        var action = Get("action") switch
        {
            "OK" => UiText.Current["AiLocTrueOK"],
            "NG" => UiText.Current["AiLocTrueNG"],
            var code => Token(code)
        };
        var values = new[] { Get("time"), Token(Get("source")), action, Quality(Get("quality")), Get("reason") };
        return string.Join(" · ", values.Where(value => value.Length > 0));
    }

    internal static string Dataset(string value)
    {
        var position = value.LastIndexOf(" · ", StringComparison.Ordinal);
        if (position < 0) return value;
        var split = value[(position + 3)..];
        return split is "test" or "train" or "val" ? value[..(position + 3)] + Token(split) : value;
    }

    internal static string History(string value)
    {
        // Only the first two fields are program-owned. The path may contain the same separator.
        var parts = value.Split(" · ", 3, StringSplitOptions.None);
        return parts.Length == 3 ? $"{Token(parts[0])} · {Token(parts[1])} · {parts[2]}" : value;
    }

    internal static string DeploymentDifferences(string differences)
    {
        var fields = System.ComponentModel.TypeDescriptor.GetProperties(typeof(YoloInferenceOptions));
        return string.Join("\n", differences.Split('\n').Select(line =>
        {
            var end = line.IndexOf("  ", StringComparison.Ordinal);
            if (end < 1 || fields[line[..end]] is not { } field) return line;
            var name = UiText.Current.Language == "en-US" ? UiText.EnglishLabel(field.Name) : field.DisplayName;
            return name + line[end..];
        }));
    }

    internal static string Outcome(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "—";
        var key = "Analysis_" + code;
        var label = UiText.Current[key];
        return label == key ? Token(code) : label;
    }

    internal static string TaskProgress(AiTaskItem task)
    {
        var count = task.Total > 0 ? $"{task.Current} / {task.Total}" : UiText.Current["AiLocWait"];
        var suffix = task.Kind is "slices" or "dataset" ? UiText.Current["AiLocNonTraining"] : "";
        return $"{Token(task.Kind)} · {count}{suffix}";
    }
}

// Re-evaluate when the UI language changes, including columns not in the visual tree.
public sealed class AiTextExtension(string path) : MarkupExtension, IMultiValueConverter
{
    public string? Format { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new MultiBinding { Converter = this, Mode = BindingMode.OneWay };
        binding.Bindings.Add(new Binding(path));
        binding.Bindings.Add(new Binding(nameof(UiText.Language)) { Source = UiText.Current });
        return binding.ProvideValue(serviceProvider);
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values[0] switch
    {
        AiTaskItem task => AiDisplay.TaskProgress(task),
        AnalysisRun run when Format == "Short" => AiDisplay.Dataset(run.ShortLabel),
        AnalysisRun run => run.LocalizedLabel,
        string text when Format == "Dataset" => AiDisplay.Dataset(text),
        string text when Format == "History" => AiDisplay.History(text),
        string text => AiDisplay.Token(text),
        _ => ""
    };

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

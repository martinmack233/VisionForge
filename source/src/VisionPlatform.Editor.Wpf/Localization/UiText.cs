using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace VisionPlatform.Editor.Wpf.Localization;

/// <summary>Localizes presentation strings without changing project data or runtime culture.</summary>
public sealed class UiText : INotifyPropertyChanged
{
    private sealed record Translation(string Chinese, string English);

    private static readonly IReadOnlyDictionary<string, Translation> Catalog = LoadCatalog();
    private static readonly IReadOnlyDictionary<string, string> EnglishByChinese = Catalog.Values
        .GroupBy(value => value.Chinese, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First().English, StringComparer.Ordinal);
    private static readonly Translation[] MessagePrefixes = Catalog
        .Where(row => row.Key.StartsWith("StatusPrefix", StringComparison.Ordinal))
        .Select(row => row.Value).OrderByDescending(value => value.Chinese.Length).ToArray();

    public static UiText Current { get; } = new();
    public string Language { get; private set; } = "zh-CN";
    public event PropertyChangedEventHandler? PropertyChanged;
    public string this[string key] => Catalog.TryGetValue(key, out var entry)
        ? Language == "en-US" ? entry.English : entry.Chinese
        : key;

    public void SetLanguage(string language)
    {
        if (language == Language) return;
        Language = language;
        PropertyChanged?.Invoke(this, new(nameof(Language)));
        PropertyChanged?.Invoke(this, new(Binding.IndexerName));
    }

    public static string Get(string text)
    {
        if (Current.Language != "en-US") return text;
        return GetEnglish(text);
    }

    internal static string GetEnglish(string text)
    {
        if (EnglishByChinese.TryGetValue(text, out var english)) return english;
        foreach (var prefix in MessagePrefixes)
            if (text.StartsWith(prefix.Chinese, StringComparison.Ordinal))
                return prefix.English + text[prefix.Chinese.Length..];
        return text;
    }

    internal static string GetEnglishExact(string text) => EnglishByChinese.GetValueOrDefault(text, text);

    internal static string EnglishLabel(string identifier) =>
        Regex.Replace(identifier, @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");

    internal static Binding LabelBinding(string key) => new($"[{key}]")
        { Source = Current, Mode = BindingMode.OneWay };

    internal static MultiBinding TextBinding(string text, string? english = null) =>
        UiValueExtension.CreateBinding(new Binding { Source = text },
            english: english is null ? null : new Binding { Source = english });

    private static Dictionary<string, Translation> LoadCatalog()
    {
        var rows = new Dictionary<string, Translation>(StringComparer.Ordinal);
        foreach (var resource in new[] { "VisionStudio.UiStrings", "VisionStudio.ExampleStrings" })
        {
            using var stream = typeof(UiText).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"The translation catalog {resource} is missing.");
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0 || line[0] == '#') continue;
                var fields = line.Split('\t');
                if (fields.Length != 3) throw new InvalidDataException("Invalid interface translation row.");
                rows.Add(fields[0], new(Unescape(fields[1]), Unescape(fields[2])));
            }
        }
        return rows;
    }

    private static string Unescape(string value) => value.Replace(@"\n", "\n", StringComparison.Ordinal);
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class UiExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        UiText.LabelBinding(key).ProvideValue(serviceProvider);
}

/// <summary>Localizes UI metadata and formats values when either the data or language changes.</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class UiValueExtension(string path) : MarkupExtension
{
    public string? Key { get; set; }
    public bool WhenEmpty { get; set; }
    public string? EnglishPath { get; set; }
    public bool SplitEnglishIdentifier { get; set; }
    public bool SingleLine { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
        => CreateBinding(new Binding(path), Key, WhenEmpty,
            EnglishPath is null ? null : new Binding(EnglishPath), SplitEnglishIdentifier, singleLine: SingleLine).ProvideValue(serviceProvider);

    internal static MultiBinding CreateBinding(Binding value, string? key = null,
        bool whenEmpty = false, Binding? english = null, bool splitEnglishIdentifier = false,
        Func<string, bool, string>? label = null, bool singleLine = false)
    {
        var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = new ValueConverter(key, whenEmpty, splitEnglishIdentifier, label, singleLine) };
        binding.Bindings.Add(value);
        binding.Bindings.Add(new Binding(nameof(UiText.Language)) { Source = UiText.Current });
        if (english is not null) binding.Bindings.Add(english);
        return binding;
    }

    private sealed class ValueConverter(string? key, bool whenEmpty, bool splitEnglishIdentifier,
        Func<string, bool, string>? label, bool singleLine) : IMultiValueConverter
    {
        public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            var value = values[0] == DependencyProperty.UnsetValue ? null : values[0];
            if (key is not null)
                return whenEmpty ? value ?? UiText.Current[key] :
                    string.Format(culture, UiText.Current[key], value);

            if (value is not string text) return value;
            if (label is not null) return Format(label(text, UiText.Current.Language == "en-US"));
            if (values.Length == 3 && UiText.Current.Language == "en-US" &&
                values[2] is string { Length: > 0 } english)
                return Format(splitEnglishIdentifier ? UiText.EnglishLabel(english) : english);
            return Format(UiText.Get(text));
        }

        private string Format(string text) => singleLine ? text.ReplaceLineEndings(" · ") : text;

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

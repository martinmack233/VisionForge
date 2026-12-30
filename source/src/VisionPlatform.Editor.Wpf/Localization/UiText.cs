using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using VisionPlatform.Editor.Core.Models;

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

    // Only use these lookups for program-owned labels and diagnostics. A project name,
    // path, OCR result, or an editable value can legitimately contain the same words.
    private static readonly IReadOnlyDictionary<string, string> Diagnostics = Catalog
        .Where(pair => pair.Key.Contains("Message", StringComparison.Ordinal) && pair.Value.English.Length != 0)
        .GroupBy(pair => pair.Value.English, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First().Value.Chinese, StringComparer.Ordinal);
    private static readonly Translation[] DiagnosticPrefixes = Catalog
        .Where(pair => pair.Key.Contains("MessagePrefix", StringComparison.Ordinal) && pair.Value.English.Length != 0)
        .Select(pair => pair.Value).OrderByDescending(t => t.English.Length).ToArray();

    public static string Message(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (text.StartsWith("CircleFitA: ", StringComparison.Ordinal) || text.StartsWith("CircleFitB: ", StringComparison.Ordinal))
        {
            int split = text.IndexOf(':');
            var detail = text[(split + 2)..];
            if (Current.Language == "zh-CN" && Diagnostics.TryGetValue(detail, out var cause))
                return Term(text[..split]) + " · " + cause;
        }
        if (Current.Language == "en-US")
        {
            var english = GetEnglish(text);
            if (english != text) return english;
            foreach (var prefix in DiagnosticPrefixes)
                if (prefix.Chinese.Length > 0 && text.StartsWith(prefix.Chinese, StringComparison.Ordinal))
                    return prefix.English + text[prefix.Chinese.Length..];
        }
        else
        {
            if (Diagnostics.TryGetValue(text, out var translated)) return translated;
            // Runtime diagnostics quote a single node ID or port name. Only translate a known
            // template, never an arbitrary substring in an exception or externally supplied ID.
            var start = text.IndexOf('\'');
            var end = text.LastIndexOf('\'');
            if (start > 0 && end > start)
            {
                const string expected = "; expected ";
                var suffix = text[(end + 1)..];
                var hasType = suffix.StartsWith(expected, StringComparison.Ordinal) &&
                    suffix.Length > expected.Length && suffix.EndsWith('.');
                var template = text[..start] + "'{0}'" + (hasType ? expected + "{1}." : suffix);
                if (Diagnostics.TryGetValue(template, out var format))
                {
                    var id = text[(start + 1)..end];
                    var isPort = template.StartsWith("Required ", StringComparison.Ordinal) || hasType;
                    return string.Format(format, isPort ? Term(id) : id, hasType ? Term(suffix[expected.Length..^1]) : "");
                }
            }
            foreach (var prefix in DiagnosticPrefixes)
                if (text.StartsWith(prefix.English, StringComparison.Ordinal))
                    return prefix.Chinese + text[prefix.English.Length..];
        }
        return text;
    }

    internal static string Chinese(string key, string fallback) =>
        Catalog.TryGetValue(key, out var row) ? row.Chinese : fallback;

    internal static bool HasTerm(string text) => Catalog.ContainsKey("Term_" + text);
    internal static string Term(string text, bool english)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (text.StartsWith("▶ ", StringComparison.Ordinal) && HasTerm(text[2..])) return "▶ " + Term(text[2..], english);
        return Catalog.TryGetValue("Term_" + text, out var row)
            ? (english ? row.English : row.Chinese)
            : english ? GetEnglish(text) : text;
    }
    public static string Term(string text) => Term(text, Current.Language == "en-US");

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
        // Prefer established translations when modules share Chinese wording.
        var assembly = typeof(UiText).Assembly;
        var modules = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("VisionStudio.", StringComparison.Ordinal) && name.EndsWith("Strings", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        foreach (var resource in new[] { "VisionStudio.UiStrings", "VisionStudio.ExampleStrings" }.Union(modules))
        {
            using var stream = assembly.GetManifestResourceStream(resource)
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
    public bool Term { get; set; }
    public bool Message { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
        => CreateBinding(new Binding(path), Key, WhenEmpty,
            EnglishPath is null ? null : new Binding(EnglishPath), SplitEnglishIdentifier, singleLine: SingleLine, term: Term, message: Message).ProvideValue(serviceProvider);

    internal static MultiBinding CreateBinding(Binding value, string? key = null,
        bool whenEmpty = false, Binding? english = null, bool splitEnglishIdentifier = false,
        Func<string, bool, string>? label = null, bool singleLine = false, bool term = false, bool message = false)
    {
        var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = new ValueConverter(key, whenEmpty, splitEnglishIdentifier, label, singleLine, term, message) };
        binding.Bindings.Add(value);
        binding.Bindings.Add(new Binding(nameof(UiText.Language)) { Source = UiText.Current });
        if (english is not null) binding.Bindings.Add(english);
        return binding;
    }

    private sealed class ValueConverter(string? key, bool whenEmpty, bool splitEnglishIdentifier,
        Func<string, bool, string>? label, bool singleLine, bool term, bool message) : IMultiValueConverter
    {
        public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            var value = values[0] == DependencyProperty.UnsetValue ? null : values[0];
            if (term && value is OutputDetailField field) return Format(EditorResultText.Detail(field));
            if (term && value is OutputValueRow output) return Format(EditorResultText.Summary(output));
            if (term && value is not null)
                value = UiText.Term(value.ToString() ?? "");
            if (message && value is string diagnostic)
                value = UiText.Message(diagnostic);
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

using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Markup;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Workspace;

internal sealed class WorkspaceDetailTextConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        parameter switch
        {
            "Project" => FormatProject(values[0] as RecentProjectEntry, culture),
            "Directory" => FormatDirectory(values[0] as ExamplesDirectoryState, culture),
            _ => throw new ArgumentOutOfRangeException(nameof(parameter))
        };

    private static string FormatProject(RecentProjectEntry? project, CultureInfo culture) =>
        project is null ? UiText.Current["SelectRecentProjectForDetails"] :
            string.Format(culture, UiText.Current["ProjectInformationFormat"], project.Name, project.Path,
                project.LastOpened.LocalDateTime, UiText.Current[project.Exists ? "Available" : "MissingFile"]);

    private static string FormatDirectory(ExamplesDirectoryState? state, CultureInfo culture)
    {
        if (state is null) return "";
        var active = state.Active ?? UiText.Current["NoActiveExampleDirectory"];
        var key = state.Pending ? "ExampleDirectoryPending" :
            state.Error is null ? "ExampleDirectoryActive" : "ExampleDirectoryLoadFailed";
        return string.Format(culture, UiText.Current[key], active, state.Requested,
            state.Error is null ? "" : Examples.ExampleText.Message(state.Error));
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}


[MarkupExtensionReturnType(typeof(object))]
public sealed class WorkspaceRunStatusExtension(string path) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        UiValueExtension.CreateBinding(new Binding(path), label: (status, _) => Status(status)).ProvideValue(serviceProvider);

    internal static string Status(string status) => status switch
    {
        "Success" => UiText.Current["WorkspaceRunSucceeded"],
        "Failed" => UiText.Current["ExecutionFailed"],
        "Cancelled" => UiText.Current["Cancelled"],
        _ => UiText.Term(status)
    };
}

/// <summary>Translate only the display fields of runtime records. Retain recorded names, times and log text.</summary>
public sealed class WorkspaceDisplayExtension(string path) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        UiValueExtension.CreateBinding(new Binding(path), label: (value, _) => Format(path, value)).ProvideValue(serviceProvider);

    internal static string Format(string field, string value)
    {
        switch (field)
        {
            case "CommunicationStatus":
                var separator = value.IndexOf(" · ", StringComparison.Ordinal);
                if (separator < 0) return UiText.Get(value);
                var state = value[..separator];
                var resource = "DeployLocConnection" + state;
                var caption = UiText.Current[resource];
                return (caption == resource ? state : caption) + " · " + UiText.Message(value[(separator + 3)..]);
            case "Message":
                var match = Regex.Match(value, @"^(.*) · (Pending|Running|Success|Failed|Cancelled|Skipped) · (\d+[.,]\d{3} ms) · (OK|NG|UNKNOWN|尚无判定输出)(?: · (.*))?$",
                    RegexOptions.Singleline | RegexOptions.NonBacktracking);
                if (!match.Success) return value;
                var parts = match.Groups;
                var header = string.Join(" · ", parts[1].Value, WorkspaceRunStatusExtension.Status(parts[2].Value),
                    parts[3].Value, parts[4].Value == "UNKNOWN" ? UiText.Term("UNKNOWN") : UiText.Get(parts[4].Value));
                if (!parts[5].Success) return header;
                var detail = parts[5].Value;
                var nodeEnd = detail.IndexOf(": ", StringComparison.Ordinal);
                return header + " · " + (nodeEnd < 0 ? UiText.Message(detail) :
                    detail[..(nodeEnd + 2)] + UiText.Message(detail[(nodeEnd + 2)..]));
            case "Version":
                var lines = value.Split('\n');
                if (lines.Length != 5) return value;
                if (lines[0].StartsWith("视构 VisionForge ", StringComparison.Ordinal))
                    lines[0] = UiText.Current["ProductBrand"] + lines[0]["视构 VisionForge".Length..];
                lines[2] = string.Join(" · ", lines[2].Split(" · ").Select(BuildValue));
                if (lines[3].StartsWith("源码清单 SHA256：", StringComparison.Ordinal))
                    lines[3] = UiText.Current["DeployLocAboutSource"] + " · " + BuildValue(lines[3]["源码清单 SHA256：".Length..]);
                if (lines[4].StartsWith("程序目录：", StringComparison.Ordinal))
                    lines[4] = UiText.Current["DeployLocAboutDirectory"] + " · " + lines[4]["程序目录：".Length..];
                return string.Join('\n', lines);
            case "Components":
                const string suffix = "：未随本宿主提供";
                return string.Join('\n', value.Split('\n').Select(line => line.EndsWith(suffix, StringComparison.Ordinal)
                    ? line[..^suffix.Length] + " · " + UiText.Current["DeployLocAboutUnbundled"] : line));
            default:
                return string.Join('\n', value.Split('\n').Select(UiText.Message));
        }
    }

    private static string BuildValue(string value) => value switch
    {
        "unknown" or "unidentified" => UiText.Current["DeployLocAboutUnknown"],
        "clean" => UiText.Current["DeployLocAboutClean"],
        "dirty" => UiText.Current["DeployLocAboutDirty"],
        "not-generated" => UiText.Current["DeployLocAboutNotGenerated"],
        _ => value
    };
}

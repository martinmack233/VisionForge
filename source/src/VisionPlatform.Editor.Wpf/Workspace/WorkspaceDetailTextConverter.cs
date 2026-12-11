using System.Globalization;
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
            state.Error is null ? "" : UiText.Get(state.Error));
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}


[MarkupExtensionReturnType(typeof(object))]
public sealed class WorkspaceRunStatusExtension(string path) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        UiValueExtension.CreateBinding(new Binding(path), label: (status, _) => status switch
        {
            "Success" => UiText.Current["WorkspaceRunSucceeded"],
            "Failed" => UiText.Current["ExecutionFailed"],
            "Cancelled" => UiText.Current["Cancelled"],
            _ => UiText.Get(status)
        }).ProvideValue(serviceProvider);
}

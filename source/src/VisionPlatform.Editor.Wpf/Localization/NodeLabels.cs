using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using VisionPlatform.Editor.Core.Catalog;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;

namespace VisionPlatform.Editor.Wpf.Localization;

internal static class NodeLabels
{
    internal static string Chinese(string name, string typeId, string? defaultName) =>
        name == typeId || name == defaultName ? UiText.Term(defaultName ?? name, false) : name;

    internal static string English(string name, string typeId, string? defaultName)
    {
        if (name == typeId || name == defaultName) return UiText.EnglishLabel(typeId);
        var translated = UiText.GetEnglishExact(name);
        if (translated != name) return translated;
        // External projects can supply arbitrary names. Show the English operator label if the
        // caption has no translation. The original remains in tooltips, Rename and project data.
        foreach (var rune in name.EnumerateRunes())
            if (rune.Value is >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af)
                return UiText.EnglishLabel(typeId);
        return name;
    }

    internal static string? DefaultName(NodeAuthoringCatalog catalog, string typeId)
    {
        try { return catalog.Get(typeId).DisplayName; }
        catch (KeyNotFoundException) { return null; }
    }

    internal static MultiBinding Bind(EditorNode node, NodeAuthoringCatalog catalog)
    {
        var defaultName = DefaultName(catalog, node.TypeId);
        return UiValueExtension.CreateBinding(new Binding(nameof(EditorNode.Name)) { Source = node },
            label: (name, english) => english
                ? English(name, node.TypeId, defaultName)
                : Chinese(name, node.TypeId, defaultName));
    }
}

public sealed class ResultNodeLabelExtension : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = new ResultNodeConverter() };
        binding.Bindings.Add(new Binding(nameof(NodeResultRow.Name)));
        binding.Bindings.Add(new Binding(nameof(NodeResultRow.NodeId)));
        binding.Bindings.Add(new Binding(nameof(MainWindow.Session))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(MainWindow), 1)
        });
        binding.Bindings.Add(new Binding(nameof(UiText.Language)) { Source = UiText.Current });
        return binding.ProvideValue(serviceProvider);
    }

    private sealed class ResultNodeConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values[0] is not string name) return "";
            if (values[1] is not string id || values[2] is not IEditorSession session) return name;
            var node = session.Nodes.FirstOrDefault(node => node.NodeId == id);
            if (node is null) return name;
            var defaultName = NodeLabels.DefaultName(session.Catalog, node.TypeId);
            return values[3] is "en-US"
                ? NodeLabels.English(name, node.TypeId, defaultName)
                : NodeLabels.Chinese(name, node.TypeId, defaultName);
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

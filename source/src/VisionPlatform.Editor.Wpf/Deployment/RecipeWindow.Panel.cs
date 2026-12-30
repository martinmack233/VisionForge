using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using VisionPlatform.Plugins.Deployment.Panel;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal partial class RecipeWindow
{
    private PanelDraft? _draft;
    private readonly Dictionary<string, TextBox[]> _thresholds = new();
    private void ShowThresholds(PanelDraft? draft)
    {
        _draft = draft;
        WaveRows.Children.Clear();
        _thresholds.Clear();
        PanelOptions.Visibility = draft == null ? Visibility.Collapsed : Visibility.Visible;
        if (draft == null) return;
        foreach (var (id,wave) in draft.Waves)
        {
            var grid = new UniformGrid { Columns=5 };
            var label = "Recipe" + string.Concat(id.Split('-').Select(s => char.ToUpperInvariant(s[0]) + s[1..]));
            grid.Children.Add(new TextBlock { Text=L(label), ToolTip=id, VerticalAlignment=VerticalAlignment.Center });
            var fields = _thresholds[id] = new[] {wave.MinMeanV,wave.MaxMeanV,wave.BrightDelta,wave.SmallBlackDelta}
                .Select(v=>new TextBox { Text=v.ToString(CultureInfo.InvariantCulture), Margin=new Thickness(0,2,5,2), Padding=new Thickness(4,3,4,3) }).ToArray();
            foreach(var entry in fields) grid.Children.Add(entry);
            WaveRows.Children.Add(grid);
        }
    }

    private Dictionary<string,Wave> ReadThresholds()
    {
        var values = new Dictionary<string,Wave>();
        foreach (var (id,fields) in _thresholds)
        {
            if (!double.TryParse(fields[0].Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var min) ||
                !double.TryParse(fields[1].Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var max) ||
                !int.TryParse(fields[2].Text,out var bright) || !int.TryParse(fields[3].Text,out var dark) ||
                !(min>=30 && min<max && max<=255) || bright is <1 or >254 || dark is <1 or >254)
                throw new FormatException(L("RecipeBadWave") + "  " + id);
            values.Add(id,new Wave(min,max,bright,dark));
        }
        return values;
    }
}

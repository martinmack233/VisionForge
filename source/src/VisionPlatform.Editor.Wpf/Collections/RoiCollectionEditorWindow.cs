using VisionPlatform.Editor.Wpf.Localization;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using VisionPlatform.Contracts.Geometry;

namespace VisionPlatform.Editor.Wpf.Collections;
public sealed class RoiCollectionEditorWindow : Window
{
    public sealed class Row
    {
        public string X { get; set; } = "100"; public string Y { get; set; } = "100";
        public string Width { get; set; } = "100"; public string Height { get; set; } = "40";
        public string Angle { get; set; } = "0"; public string Space { get; set; } = "image";
        public RotatedRectRoi Build()
        {
            double Parse(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : throw new ArgumentException(UiText.Current["EditorRoiCoordinates"]);
            var roi = new RotatedRectRoi(Parse(X), Parse(Y), Parse(Width), Parse(Height), Parse(Angle), Space); roi.Validate(); return roi;
        }
        public static Row From(RotatedRectRoi r) => new() { X = r.CenterX.ToString("G17", CultureInfo.InvariantCulture), Y = r.CenterY.ToString("G17", CultureInfo.InvariantCulture),
            Width = r.Width.ToString("G17", CultureInfo.InvariantCulture), Height = r.Height.ToString("G17", CultureInfo.InvariantCulture), Angle = r.AngleDegrees.ToString("G17", CultureInfo.InvariantCulture), Space = r.CoordinateSpaceId };
    }
    public List<RotatedRectRoi>? Result { get; private set; }
    public RoiCollectionEditorWindow(IEnumerable<RotatedRectRoi> rois, RotatedRectRoi? current)
    {
        Title = UiText.Current["EditorRoiTitle"]; Width = 820; Height = 500; MinWidth = 650; MinHeight = 350;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        var rows = new ObservableCollection<Row>(rois.Select(Row.From));
        var grid = new DataGrid { ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false, Margin = new(12), EnableRowVirtualization = true };
        foreach (var (field, label) in new[] { ("X", UiText.Current["EditorRoiCenterX"]), ("Y", UiText.Current["EditorRoiCenterY"]), ("Width", UiText.Current["EditorRoiWidth"]), ("Height", UiText.Current["EditorRoiHeight"]), ("Angle", UiText.Current["EditorRoiAngle"]), ("Space", UiText.Current["EditorRoiSpace"]) })
            grid.Columns.Add(new DataGridTextColumn { Header = label, Binding = new Binding(field) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = new(1, DataGridLengthUnitType.Star) });
        var root = new DockPanel(); var bar = new WrapPanel { Margin = new(12, 8, 12, 0) }; var error = new TextBlock { Margin = new(12), TextWrapping = TextWrapping.Wrap };
        void Button(string label, Action action) { var b = new Button { Content = label, Margin = new(3), Padding = new(10, 6, 10, 6) }; b.Click += (_, _) => { try { grid.CommitEdit(); action(); } catch (Exception ex) { error.Text = ex.Message; } }; bar.Children.Add(b); }
        Button(UiText.Current["EditorRoiAdd"], () => rows.Add(new())); Button(UiText.Current["EditorRoiUseCurrent"], () => { if (current is null) throw new ArgumentException(UiText.Current["EditorRoiDraw"]); rows.Add(Row.From(current)); });
        Button(UiText.Current["EditorRoiRemove"], () => { if (grid.SelectedItem is Row row) rows.Remove(row); });
        Button(UiText.Current["EditorRoiSave"], () => { Result = rows.Select(r => r.Build()).ToList(); if (Result.Count > 10000) throw new ArgumentException(UiText.Current["EditorRoiLimit"]); DialogResult = true; });
        DockPanel.SetDock(bar, Dock.Top); root.Children.Add(bar); DockPanel.SetDock(error, Dock.Bottom); root.Children.Add(error); root.Children.Add(grid); Content = root;
    }
}

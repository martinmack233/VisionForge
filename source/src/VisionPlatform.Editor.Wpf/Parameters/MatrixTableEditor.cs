using VisionPlatform.Editor.Wpf.Localization;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using VisionPlatform.Editor.Core.Parameters;

namespace VisionPlatform.Editor.Wpf.Parameters;

/// <summary>Finite numeric cells only. No expressions; detached until an explicit confirmation.</summary>
public sealed class MatrixTableDraft
{
    public int Rows { get; }
    public int Columns { get; }
    public string[][] Cells { get; }
    public MatrixTableDraft(int rows, int columns, string text)
    {
        if (rows is < 1 or > 32 || columns is < 1 or > 32) throw new ArgumentException(UiText.Current["EditorMatrixLimit"]);
        var lines = text.Split([';', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length > rows) throw new ArgumentException(UiText.Current["EditorMatrixRows"]);
        Rows = rows; Columns = columns; Cells = new string[rows][];
        for (var row = 0; row < rows; row++)
        {
            var fields = row < lines.Length ? lines[row].Split([',', ' ', '\t', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [];
            if (fields.Length > columns) throw new ArgumentException(string.Format(UiText.Current["EditorMatrixTooMany"], row+1));
            Cells[row] = Enumerable.Range(0, columns).Select(column => column < fields.Length ? fields[column] : "").ToArray();
        }
    }
    public bool TryBuild(out string text, out string? error, out int badRow, out int badColumn)
    {
        var lines = new string[Rows];
        for (var row = 0; row < Rows; row++)
        {
            var fields = new string[Columns];
            for (var column = 0; column < Columns; column++)
            {
                if (!double.TryParse(Cells[row][column], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                { text = ""; error = string.Format(UiText.Current["EditorMatrixFinite"], row+1, column+1, row, column); badRow = row; badColumn = column; return false; }
                fields[column] = value.ToString("G17", CultureInfo.InvariantCulture);
            }
            lines[row] = string.Join(", ", fields);
        }
        text = string.Join(Environment.NewLine, lines); error = null; badRow = badColumn = -1; return true;
    }
}

/// <summary>One reusable editor for MatrixCreate.ValuesText / TransformCreate.MatrixText.</summary>
public sealed class MatrixTableEditor : UserControl
{
    private readonly ParameterValue _field;
    private readonly ParameterDraft _draft;
    private readonly string _nodeTypeId;
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
    public TextBox TextEditor { get; } = new() { AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 60, MaxHeight = 150, Padding = new(7) };
    public Button OpenTableButton { get; } = new() { HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 6, 0, 4), MinHeight = 32 };
    public MatrixTableEditor(ParameterValue field, ParameterDraft draft, string nodeTypeId)
    {
        _field = field; _draft = draft; _nodeTypeId = nodeTypeId;
        var panel = new StackPanel(); Content = panel;
        TextEditor.SetBinding(TextBox.TextProperty, new Binding(nameof(ParameterValue.Text)) { Source = field, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        OpenTableButton.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("EditorMatrixOpen"));
        panel.Children.Add(TextEditor); panel.Children.Add(OpenTableButton);
        var instructions = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 3) };
        instructions.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("EditorMatrixHelp"));
        panel.Children.Add(instructions);
        _error.SetResourceReference(TextBlock.ForegroundProperty, "StudioFailure"); panel.Children.Add(_error);
        System.Windows.Automation.AutomationProperties.SetAutomationId(OpenTableButton, "Matrix.OpenTable." + field.Descriptor.Path);
        OpenTableButton.Click += (_, _) => OpenTable();
    }
    public MatrixTableDraft CreateTableDraft()
    {
        var rows = 0; var columns = 0;
        if (_nodeTypeId == "TransformCreate")
        {
            var kind = _draft.Fields.Single(f => f.Descriptor.Path == "Kind").Text;
            rows = kind == "Affine" ? 2 : kind == "Perspective" ? 3 : throw new ArgumentException(UiText.Current["EditorMatrixKind"]); columns = 3;
        }
        else if (_nodeTypeId == "MatrixCreate")
        {
            if (!int.TryParse(_draft.Fields.Single(f => f.Descriptor.Path == "Rows").Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out rows) ||
                !int.TryParse(_draft.Fields.Single(f => f.Descriptor.Path == "Columns").Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out columns))
                throw new ArgumentException(UiText.Current["EditorMatrixSize"]);
        }
        else throw new ArgumentException(UiText.Current["EditorMatrixOnly"]);
        return new(rows, columns, _field.Text);
    }
    public bool ApplyTableDraft(MatrixTableDraft table)
    {
        if (!table.TryBuild(out var text, out var error, out _, out _)) { _error.Text = error; return false; }
        _field.Text = text; _error.Text = UiText.Current["EditorMatrixWritten"]; return true;
    }
    private void OpenTable()
    {
        try
        {
            var table = CreateTableDraft(); var dialog = new TableDialog(table); var owner = Window.GetWindow(this); if (owner is not null) dialog.Owner = owner;
            if (dialog.ShowDialog() == true) ApplyTableDraft(table);
        }
        catch (Exception ex) { _error.Text = ex.Message; }
    }
    private sealed record TableRow(string[] Cells);
    private sealed class TableDialog : Window
    {
        private readonly DataGrid _grid = new() { AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false, IsReadOnly = false, EnableRowVirtualization = true, EnableColumnVirtualization = true, RowHeight = 32, HeadersVisibility = DataGridHeadersVisibility.All, Margin = new(0, 10, 0, 8) };
        public TableDialog(MatrixTableDraft draft)
        {
            Title = string.Format(UiText.Current["EditorMatrixTitle"], draft.Rows, draft.Columns); Width = Math.Clamp(draft.Columns * 120 + 90, 440, 1080); Height = Math.Clamp(draft.Rows * 32 + 180, 290, 760); MinWidth = 400; MinHeight = 260; WindowStartupLocation = WindowStartupLocation.CenterOwner;
            SetResourceReference(BackgroundProperty, "StudioBackground"); var panel = new DockPanel { Margin = new(16) }; Content = panel;
            var hint = new TextBlock { Text = UiText.Current["EditorMatrixGuide"], TextWrapping = TextWrapping.Wrap }; DockPanel.SetDock(hint, Dock.Top); panel.Children.Add(hint);
            var bottom = new StackPanel(); var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) }; error.SetResourceReference(TextBlock.ForegroundProperty, "StudioFailure"); bottom.Children.Add(error);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; var confirm = new Button { Content = UiText.Current["EditorMatrixConfirm"], MinHeight = 32, Margin = new(0, 0, 8, 0) }; var cancel = new Button { Content = UiText.Current["EditorMatrixCancel"], IsCancel = true, MinHeight = 32 }; buttons.Children.Add(confirm); buttons.Children.Add(cancel); bottom.Children.Add(buttons); DockPanel.SetDock(bottom, Dock.Bottom); panel.Children.Add(bottom);
            var rows = draft.Cells.Select(cells => new TableRow(cells)).ToArray(); _grid.ItemsSource = rows;
            for (var column = 0; column < draft.Columns; column++) _grid.Columns.Add(new DataGridTextColumn { Header = UiText.Current["EditorMatrixColumn"] + column, Binding = new Binding($"Cells[{column}]") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = 120, MinWidth = 95 });
            _grid.LoadingRow += (_, e) => e.Row.Header = UiText.Current["EditorMatrixRow"] + e.Row.GetIndex(); panel.Children.Add(_grid);
            confirm.Click += (_, _) =>
            {
                _grid.CommitEdit(DataGridEditingUnit.Cell, true); _grid.CommitEdit(DataGridEditingUnit.Row, true);
                if (draft.TryBuild(out _, out var message, out var badRow, out var badColumn)) { DialogResult = true; return; }
                error.Text = message; _grid.ScrollIntoView(rows[badRow], _grid.Columns[badColumn]); _grid.CurrentCell = new(rows[badRow], _grid.Columns[badColumn]); _grid.Focus(); _grid.BeginEdit();
            };
        }
    }
}

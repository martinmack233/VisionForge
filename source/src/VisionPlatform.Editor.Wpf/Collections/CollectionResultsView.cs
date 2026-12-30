using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Runtime.Execution;

namespace VisionPlatform.Editor.Wpf.Collections;
public sealed record CollectionTableRow(int Index, VisionItem Item, string State, IReadOnlyDictionary<string, string> Values)
{ public string Source => Item.Origin.Key; }
public sealed class CollectionResultsView : UserControl
{
    public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(nameof(Session), typeof(IEditorSession), typeof(CollectionResultsView), new PropertyMetadata(null, Changed));
    public IEditorSession? Session { get => (IEditorSession?)GetValue(SessionProperty); set => SetValue(SessionProperty, value); }
    public event Action<RotatedRectRoi>? FocusRequested;
    private readonly DataGrid _table = new() { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, EnableRowVirtualization = true,
        EnableColumnVirtualization = true, SelectionMode = DataGridSelectionMode.Single, HeadersVisibility = DataGridHeadersVisibility.Column, MinHeight = 90 };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6) };
    private readonly TextBox _details = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 70, MaxHeight = 150 };
    private readonly ComboBox _iteration = new() { MinWidth = 100, Margin = new(0, 3, 0, 3), DisplayMemberPath = "Index" };
    private readonly ComboBox _node = new() { Margin = new(0, 3, 0, 3), DisplayMemberPath = "NodeId" };
    private readonly ComboBox _port = new() { Margin = new(0, 3, 0, 3) };
    private readonly Button _copy = new() { Margin = new(0, 3, 6, 5) };
    private readonly Button _local = new() { Margin = new(0, 3, 0, 5), IsEnabled = false };
    private CollectionDisplayResult? _report;
    private bool _updating;
    private Func<string>? _detailText;
    public DataGrid ResultTable => _table;
    public CollectionResultsView()
    {
        _copy.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("CollectionCopy"));
        _local.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("CollectionViewRegion"));
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        var grid = new Grid { Margin = new(12), MinHeight = 600 }; grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 90 }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.Children.Add(_summary); var actions = new WrapPanel(); actions.Children.Add(_copy); actions.Children.Add(_local); Grid.SetRow(actions, 1); grid.Children.Add(actions);
        Grid.SetRow(_table, 2); grid.Children.Add(_table); Grid.SetRow(_details, 3); grid.Children.Add(_details);
        var debug = new StackPanel { Margin = new(0, 8, 0, 0) };
        var header = new TextBlock { FontWeight = FontWeights.SemiBold }; header.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("CollectionDebug")); debug.Children.Add(header);
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, UiValueExtension.CreateBinding(new Binding("."), term: true));
        _port.ItemTemplate = new DataTemplate { VisualTree = label };
        debug.Children.Add(_iteration); debug.Children.Add(_node); debug.Children.Add(_port);
        var inspect = new Button { Margin = new(0, 4, 0, 3) }; inspect.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("CollectionInspectPort")); debug.Children.Add(inspect);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap }; hint.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("CollectionDebugHint")); debug.Children.Add(hint);
        Grid.SetRow(debug, 4); grid.Children.Add(debug); _table.Height = 240; Content = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _copy.Click += (_, _) => { if (_report is not null) Clipboard.SetText(_report.CopyText()); };
        _local.Click += (_, _) => { if (FocusBounds((_table.SelectedItem as CollectionTableRow)?.Item) is { } roi) FocusRequested?.Invoke(roi); };
        _table.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            var row = _table.SelectedItem as CollectionTableRow; (Session as EditorSession)?.SelectCollectionItem(row?.Item); _local.IsEnabled = FocusBounds(row?.Item) is not null;
            SetDetails(() => row is null ? UiText.Current["CollectionPickItem"] : string.Format(UiText.Current["CollectionItemDetails"],
                row.Index, row.Item.Origin.Key, row.Item.Origin.FrameId?.ToString() ?? UiText.Current["CollectionMissingFrame"], row.Item.Origin.CoordinateSpaceId) +
                "\n" + string.Join("\n", row.Item.Fields.Select(p => UiText.Term(p.Key) + " = " + p.Value.Format(12))));
        };
        _iteration.SelectionChanged += (_, _) => { if (!_updating) { _node.ItemsSource = (_iteration.SelectedItem as IterationTrace)?.Nodes; _node.SelectedIndex = 0; } };
        _node.SelectionChanged += (_, _) => { _port.ItemsSource = (_node.SelectedItem as NodeExecutionResult)?.Outputs.Keys; _port.SelectedIndex = 0; };
        inspect.Click += (_, _) =>
        {
            if (Session is EditorSession session && _iteration.SelectedItem is IterationTrace trace && _node.SelectedItem is NodeExecutionResult node && _port.SelectedItem is string port)
            {
                session.InspectIterationOutput(trace.Index, node.NodeId, port);
                var fields = session.SelectedOutputInspection?.Fields;
                SetDetails(() => string.Format(UiText.Current["CollectionDebugDetails"], trace.Index, trace.RunId, node.NodeId, UiText.Term(node.Status.ToString()), node.ExecutionTime.TotalMilliseconds) +
                    "\n" + UiText.Message(node.ErrorMessage ?? "") + "\n" + string.Join("\n", fields?.Select(f => UiText.Term(f.Name) + ": " + EditorResultText.Detail(f)) ?? []));
            }
        };
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.InvokeAsync(() => LanguageChanged(sender, e));
            return;
        }
        RefreshSummary();
        _details.Text = _detailText?.Invoke() ?? "";
    }
    private void SetDetails(Func<string> format) { _detailText = format; _details.Text = format(); }
    private void RefreshSummary() => _summary.Text = _report is { } report
        ? string.Format(UiText.Current["CollectionSummary"], UiText.Term(report.Collection.Kind.ToString()), report.Collection.Count, report.VisibleItems.Count(), report.Options.MaximumOverlays)
        : UiText.Current["CollectionRunHelp"];

    private static RotatedRectRoi? FocusBounds(VisionItem? item)
    {
        if (item?.Region is { } region) return region;
        var circle = item switch { CircleItem c => c.Circle, ContourEnvelopeItem c => c.Circle, _ => null };
        return circle is { Radius: > 0 }
            ? new(circle.Center.X, circle.Center.Y, circle.Radius * 2, circle.Radius * 2, 0, circle.CoordinateSpaceId)
            : null;
    }
    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (CollectionResultsView)d; if (e.OldValue is IEditorSession old) old.PropertyChanged -= view.SessionChanged;
        if (e.NewValue is IEditorSession current) current.PropertyChanged += view.SessionChanged; view.Refresh();
    }
    private void SessionChanged(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName is "CollectionDisplay" or "IterationTraces" or nameof(IEditorSession.Revision)) Refresh(); }
    public void Refresh()
    {
        _updating = true;
        try
        {
            _report = (Session as EditorSession)?.CollectionDisplay; _table.ItemsSource = null; _table.Columns.Clear();
            RefreshSummary();
            AddColumn("CollectionIndex", "Index", 50);
            AddColumn("CollectionBusinessState", "State", 90);
            if (_report is { } report)
            {
                var available = report.Collection.Items.SelectMany(i => i.Fields.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var field in report.Options.Fields.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(f => available.Contains(f, StringComparer.OrdinalIgnoreCase))
                    .Concat(available).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !f.Equals("Index", StringComparison.OrdinalIgnoreCase) && !f.Equals("State", StringComparison.OrdinalIgnoreCase)).Take(128))
                {
                    var column = new DataGridTextColumn { Binding = new Binding("Values[" + field + "]"), Width = 115 };
                    BindingOperations.SetBinding(column, DataGridColumn.HeaderProperty,
                        UiValueExtension.CreateBinding(new Binding { Source = field }, term: true));
                    _table.Columns.Add(column);
                }
                _table.ItemsSource = report.VisibleItems.Select(p => new CollectionTableRow(p.Index, p.Item, p.Item.State.ToString(),
                    p.Item.Fields.ToDictionary(f => f.Key, f => f.Value.Format(report.Options.DecimalPlaces), StringComparer.OrdinalIgnoreCase))).ToArray();
            }
            SetDetails(() => UiText.Current[_report?.Collection.Count == 0 ? "CollectionEmpty" : "CollectionSelectHelp"]);
            _copy.IsEnabled = _report is not null; _local.IsEnabled = false;
            _iteration.ItemsSource = (Session as EditorSession)?.IterationTraces; _iteration.SelectedIndex = 0;
            _node.ItemsSource = (_iteration.SelectedItem as IterationTrace)?.Nodes; _node.SelectedIndex = 0;
        }
        finally { _updating = false; }
    }
    private void AddColumn(string key, string path, double width)
    {
        var column = new DataGridTextColumn { Binding = UiValueExtension.CreateBinding(new Binding(path), term: path == "State"), Width = width };
        BindingOperations.SetBinding(column, DataGridColumn.HeaderProperty, UiText.LabelBinding(key));
        _table.Columns.Add(column);
    }
}

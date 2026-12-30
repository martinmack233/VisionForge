using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using VisionForge.SDK;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal partial class StationWindow
{
    private sealed record FieldRow(StationOutput Field, TextBox Name, TextBox Unit, CheckBox Required);
    private bool _dirty;
    private bool _discard;
    private static readonly JsonSerializerOptions PreviewFormat = new(StationProtocol.Json)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private StationPort[] _ports = [];
    private readonly List<FieldRow> _fields = [];
    private StationOptions? _published;
    private byte[]? _settingsBytes;

    private void LoadOutputs(string? initialNode, string? initialPort)
    {
        var saved = StationProjectSettings.Read(_projectPath, _graph.ProjectId, out _settingsBytes);
        if (saved != null)
        {
            var options = saved.Options;
            _published = saved.Published;
            SelectChoice(Input, options.InputId);
            SelectChoice(Decision, options.DecisionId);
            SelectChoice(Overlay, options.OverlayId);
            if (Input.SelectedIndex < 0 || Decision.SelectedIndex < 0 || Overlay.SelectedIndex < 0)
            {
                SourcesPanel.Visibility = Visibility.Visible;
                if (Decision.SelectedIndex < 0) DecisionLabel.Visibility = Decision.Visibility = Visibility.Visible;
                if (Overlay.SelectedIndex < 0) OverlayLabel.Visibility = Overlay.Visibility = Visibility.Visible;
                Tell(T("ChooseAgain"), "StudioWarning");
            }
            WarmCount.Text = options.WarmUpCount.ToString(CultureInfo.CurrentCulture);
            GuardFrames.IsChecked = options.GuardFrames;
            Deadline.Text = options.TimeoutMs.ToString(CultureInfo.CurrentCulture);
            Target.Text = options.TargetMs?.ToString(CultureInfo.CurrentCulture) ?? "";
            foreach (var field in options.Outputs ?? []) AddRow(field);
            if (_fields.Any(row => !_ports.Any(port => port.NodeId == row.Field.NodeId &&
                port.Port == row.Field.Port && port.Type == row.Field.Type)))
                Tell(T("Gone"), "StudioWarning");
        }
        if (initialNode != null && initialPort != null)
        {
            if (_settingsBytes == null && !_ports.Any(p => p.NodeId == initialNode && p.Port == initialPort))
            {
                var matching = Input.Items.OfType<Choice>().FirstOrDefault(c =>
                    c.Id != null && StationPolicy.Reachable(_graph, c.Id).Contains(initialNode));
                if (matching != null) Input.SelectedItem = matching;
            }
            SelectChoice(OutputNode, initialNode);
            SelectChoice(OutputPort, initialPort);
            AddField(initialNode, initialPort);
        }
    }

    private static void SelectChoice(ComboBox box, string? id) =>
        box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => c.Id == id);

    private void RefreshPorts(string input)
    {
        _ports = StationPorts.Available(_graph, _session.Registry, input).ToArray();
        var ids = _ports.Select(p => p.NodeId).ToHashSet();
        OutputNode.ItemsSource = _graph.Nodes.Where(n => ids.Contains(n.NodeId)).Select(Option).ToList();
        OutputNode.SelectedIndex = OutputNode.Items.Count > 0 ? 0 : -1;
        AddOutput.IsEnabled = _ports.Length > 0;
        NoFields.Text = T(_ports.Length > 0 ? "NoFields" : "EmptySource");
        foreach (var row in _fields) LabelSource(row);
    }

    private void OutputNodeChanged(object sender, SelectionChangedEventArgs e)
    {
        OutputPort.ItemsSource = _ports.Where(p => p.NodeId == Id(OutputNode))
            .Select(p => new Choice(p.Port, UiText.Term(p.Port) == p.Port ? p.Port : $"{UiText.Term(p.Port)} · {p.Port}")).ToList();
        OutputPort.SelectedIndex = OutputPort.Items.Count > 0 ? 0 : -1;
    }

    private void AddOutput_Click(object sender, RoutedEventArgs e)
    {
        if (Id(OutputNode) is string node && Id(OutputPort) is string port) AddField(node, port);
    }

    internal void AddField(string node, string port)
    {
        var source = _ports.FirstOrDefault(p => p.NodeId == node && p.Port == port);
        if (source == null) { Tell(T("BadPort"), "StudioWarning"); return; }
        if (_fields.FirstOrDefault(r => r.Field.NodeId == node && r.Field.Port == port) is { } existing)
        {
            existing.Name.BringIntoView();
            existing.Name.Focus();
            existing.Name.SelectAll();
            Tell(T("DuplicateOutput"), "StudioWarning");
            return;
        }
        var stem = string.Concat(port.Where(c => char.IsLetterOrDigit(c) || c == '_'));
        if (stem.Length == 0 || char.IsDigit(stem[0])) stem = "field" + stem;
        stem = char.ToLowerInvariant(stem[0]) + stem[1..Math.Min(stem.Length, 56)];
        string name = stem;
        for (int i = 2; _fields.Any(r => string.Equals(r.Name.Text, name, StringComparison.OrdinalIgnoreCase)); i++)
            name = stem + i;
        var row = AddRow(new StationOutput(node, port, name, source.Type, source.Unit) { AffectsDecision = false });
        row.Name.BringIntoView();
        row.Name.Focus();
        row.Name.SelectAll();
        SettingsChanged();
    }

    private FieldRow AddRow(StationOutput field)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        foreach (ColumnDefinition column in FieldHeaders.ColumnDefinitions)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = column.Width });
        var caption = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 5, 0)
        };
        var name = new TextBox { Text = field.Name, MaxLength = 64, Margin = new Thickness(0, 0, 6, 0) };
        var unit = new TextBox { Text = field.Unit ?? "", MaxLength = 24, ToolTip = T("UnitHint") };
        var remove = new Button { Content = "×", ToolTip = T("DropOutput"), Margin = new Thickness(5, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(remove, T("DropOutput"));
        var required = new CheckBox
        {
            IsChecked = field.Required, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, ToolTip = T("AffectsHelp")
        };
        System.Windows.Automation.AutomationProperties.SetName(required, T("Affects") + " " + field.Name);
        var row = new FieldRow(field, name, unit, required);
        foreach (var control in new FrameworkElement[] { caption, name, unit, required, remove })
        {
            Grid.SetColumn(control, grid.Children.Count);
            grid.Children.Add(control);
        }
        OutputRows.Children.Add(grid);
        _fields.Add(row);
        LabelSource(row);
        name.TextChanged += (_, _) => SettingsChanged();
        unit.TextChanged += (_, _) => SettingsChanged();
        required.Checked += (_, _) => SettingsChanged();
        required.Unchecked += (_, _) => SettingsChanged();
        remove.Click += (_, _) =>
        {
            _fields.Remove(row);
            OutputRows.Children.Remove(grid);
            UpdateHeaders();
            SettingsChanged();
        };
        UpdateHeaders();
        return row;
    }

    private void UpdateHeaders()
    {
        FieldHeaders.Visibility = _fields.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoFields.Visibility = _fields.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LabelSource(FieldRow row)
    {
        var field = row.Field;
        var source = _ports.FirstOrDefault(p => p.NodeId == field.NodeId && p.Port == field.Port && p.Type == field.Type);
        var node = _graph.Nodes.FirstOrDefault(n => n.NodeId == field.NodeId);
        var caption = (TextBlock)((Grid)row.Name.Parent).Children[0];
        caption.Text = source == null ? T("Gone") : $"{node!.Name} · {UiText.Term(field.Port)}";
        caption.ToolTip = $"{field.NodeId}.{field.Port}  ({field.Type})";
        caption.SetResourceReference(ForegroundProperty, source == null ? "StudioFailure" : "StudioForeground");
        row.Unit.IsReadOnly = source?.Unit != null || field.Type is "Boolean" or "Text";
    }

    private StationOutput[]? ReadFields()
    {
        if (_fields.Count == 0) return null;
        return _fields.Select(row => row.Field with
        {
            Name = row.Name.Text.Trim(),
            Unit = string.IsNullOrWhiteSpace(row.Unit.Text) ? null : row.Unit.Text.Trim(),
            AffectsDecision = row.Required.IsChecked == row.Field.Required ? row.Field.AffectsDecision : row.Required.IsChecked
        }).ToArray();
    }

    private void SettingsChanged()
    {
        _dirty = true;
        SaveBindingsButton.Visibility = Visibility.Visible;
        DiscardBindings.Visibility = Visibility.Collapsed;
        ResetReport();
        InvalidatePreviewWorker();
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        _discard = true;
        Close();
    }

    private void SaveBindings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Changed) throw new InvalidOperationException(UiText.Current["PackageSaveBeforeExport"]);
            SaveBindings(ReadOptions(), false);
            Tell(T("SettingsSaved"), "StudioSuccess");
        }
        catch (Exception ex) { Tell(ex.Message, "StudioFailure"); }
    }

    private void SaveBindings(StationOptions options, bool published)
    {
        var last = published ? options : _published;
        var settings = new StationProjectSettings(_graph.ProjectId, options with { ReleaseId = null }, last);
        _settingsBytes = settings.Save(_projectPath, _settingsBytes);
        _published = last;
        _dirty = false;
        SaveBindingsButton.Visibility = DiscardBindings.Visibility = Visibility.Collapsed;
        _session.SetStationSettings(settings);
    }

    internal static IEnumerable<string> ChangedFields(StationOptions previous, StationOptions next)
    {
        if (previous.InputId != next.InputId) yield return "Input";
        if (previous.DecisionId != next.DecisionId) yield return "IsOk";
        if (previous.OverlayId != next.OverlayId) yield return "Graphics";
        if (previous.Outputs == null && next.Outputs != null) yield return "Outputs";
        foreach (var old in previous.Outputs ?? [])
        {
            var field = next.Outputs?.FirstOrDefault(f => f.Name == old.Name);
            if (field == null || field.Type != old.Type || field.Unit != old.Unit || field.Required != old.Required ||
                field.NodeId != old.NodeId || field.Port != old.Port)
                yield return old.Name;
        }
    }

    private static string FailureText(string error)
    {
        // VF may join diagnostics from several nodes. Keep IDs and wire data intact.
        var first = error.Split("; ", 2)[0];
        var message = UiText.Message(first);
        if (message != first) return message;
        int split = first.IndexOf(": ", StringComparison.Ordinal);
        if (split > 0)
        {
            var translated = UiText.Message(first[(split + 2)..]);
            if (translated != first[(split + 2)..]) return first[..(split + 2)] + translated;
        }
        return DeploymentText.Detail(UiText.Message(error));
    }

    private void ShowPreview(InspectionResult? result)
    {
        OutputPreview.Visibility = result == null ? Visibility.Collapsed : Visibility.Visible;
        JsonDetails.IsExpanded = false;
        PreviewJson.Text = result == null ? "" : JsonSerializer.Serialize(result, PreviewFormat);
        PreviewValues.Text = result?.Outputs == null ? "" : string.Join(Environment.NewLine,
            result.Outputs.Select(pair => pair.Value.Valid
                ? $"{pair.Key}   {pair.Value.FormatValue()}"
                : $"{pair.Key}   {T("MissingValue")}" +
                  (result.Success && pair.Value.Reason != null ? $" · {FailureText(pair.Value.Reason)}" : "")));
        PreviewValues.Visibility = PreviewValues.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}

using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Wpf.Themes;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Parameters;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.AI;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Parameters;

public sealed class ParameterPanel : UserControl
{
    public static readonly DependencyProperty SessionProperty=DependencyProperty.Register(nameof(Session),typeof(IEditorSession),typeof(ParameterPanel),new PropertyMetadata(null,OnSessionChanged));
    public IEditorSession? Session {get=>(IEditorSession?)GetValue(SessionProperty);set=>SetValue(SessionProperty,value);}
    private readonly StackPanel _fields=new() {Margin=new Thickness(12)};
    private readonly TextBlock _yoloHint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 10) };
    private readonly TextBlock _title=new() {FontSize=17,FontWeight=FontWeights.SemiBold,Text="选择节点编辑参数"};
    private readonly TextBlock _message=new() {TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,8)};
    private readonly TextBlock _draftStatus = new() { Visibility = Visibility.Collapsed, Margin = new(0, 0, 0, 4) };
    private readonly Button _apply=new() {Content="应用参数",Margin=new Thickness(0,4,6,4),Padding=new Thickness(14,7,14,7)};
    private readonly Dictionary<string,FrameworkElement> _fieldContainers=new();
    private readonly Dictionary<string, DraftState> _drafts = new(StringComparer.Ordinal);
    private EditorNode? _node;
    private DraftState? _activeDraft;
    public ParameterDraft? Draft => _activeDraft?.Draft;
    public bool HasUnappliedDraft => _activeDraft?.IsDirty == true;
    public bool HasAnyUnappliedDraft => Session?.Nodes.Any(node => _drafts.TryGetValue(node.NodeId, out var draft) &&
        draft.IsDirty && draft.Matches(node)) == true;

    private sealed class DraftState(ParameterDraft draft, EditorNode node)
    {
        public ParameterDraft Draft { get; } = draft;
        private readonly string _type = node.TypeId;
        private readonly JsonElement _source = node.Parameters.Clone();
        public bool Matches(EditorNode current) => _type == current.TypeId && JsonElement.DeepEquals(_source, current.Parameters);
        private readonly (string, bool)[] _fields = draft.Fields.Select(field => (field.Text, field.UseValue)).ToArray();
        private readonly bool[] _sections = draft.Sections.Select(section => section.Enabled).ToArray();
        public bool IsDirty => !_fields.SequenceEqual(Draft.Fields.Select(field => (field.Text, field.UseValue))) ||
            !_sections.SequenceEqual(Draft.Sections.Select(section => section.Enabled));
    }

    public void DiscardDraft()
    {
        if (_node is not null) _drafts.Remove(_node.NodeId);
        Rebuild();
    }
    public ParameterPanel()
    {
        PropertyChangedEventManager.AddHandler(UiText.Current, OnLanguageChanged, nameof(UiText.Language));
        var layout=new DockPanel(); var header=new StackPanel {Margin=new Thickness(12,12,12,0)};
        _title.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("SelectNodeToEdit"));
        header.Children.Add(_title);
        var hint = new TextBlock { Foreground = ThemeResources.Brush(this, "StudioMutedForeground"), Margin = new(0,5,0,4), TextWrapping = TextWrapping.Wrap };
        hint.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("ParameterDraftHint"));
        header.Children.Add(hint);
        _draftStatus.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("ParameterDraftPending"));
        _draftStatus.SetResourceReference(TextBlock.ForegroundProperty, "StudioWarning");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_draftStatus, "ParameterDraftStatus");
        header.Children.Add(_draftStatus);
        DockPanel.SetDock(header,Dock.Top);layout.Children.Add(header);
        var footer=new StackPanel {Margin=new Thickness(12,0,12,10)};
        var actions=new WrapPanel(); actions.Children.Add(_apply);
        var defaults=new Button {Content="恢复默认",Padding=new Thickness(10,7,10,7),Margin=new Thickness(0,4,0,4)};
        _apply.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("ApplyParameters"));
        defaults.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("ResetDefaults"));
        defaults.Click += (_, _) =>
        {
            var backend = _node?.TypeId == "YoloInference"
                ? Draft?.Fields.Single(f => f.Descriptor.Path == nameof(YoloInferenceOptions.ExecutionBackend))
                : null;
            var selectedBackend = backend?.Text;
            Draft?.ResetDefaults();
            if (backend is not null) backend.Text = selectedBackend!;
            _message.Text = UiText.Current["DraftDefaultsRestored"];
        };
        actions.Children.Add(defaults);footer.Children.Add(actions);footer.Children.Add(_message);DockPanel.SetDock(footer,Dock.Bottom);layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer {VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=_fields});Content=layout;
        _apply.Click+=(_,_)=>ApplyChanges();
    }
    private static void OnSessionChanged(DependencyObject d,DependencyPropertyChangedEventArgs e)
    {
        var panel=(ParameterPanel)d;
        if(e.OldValue is IEditorSession old){old.PropertyChanged-=panel.SessionChanged;old.Nodes.CollectionChanged-=panel.NodesChanged;}
        if(e.NewValue is IEditorSession current){current.PropertyChanged+=panel.SessionChanged;current.Nodes.CollectionChanged+=panel.NodesChanged;}
        panel._drafts.Clear();
        panel.Rebuild();
    }
    private void NodesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is { } removed)
            foreach (var node in removed.OfType<EditorNode>()) _drafts.Remove(node.NodeId);
    }
    private void SessionChanged(object? sender,PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IEditorSession.ProjectGeneration)) _drafts.Clear();
        else if(e.PropertyName==nameof(IEditorSession.SelectedNode))Rebuild();
        else if(e.PropertyName==nameof(IEditorSession.IsBusy))_apply.IsEnabled=Session is {IsBusy:false} && Draft is not null;
        else if(e.PropertyName is nameof(IEditorSession.Revision) or nameof(IEditorSession.CurrentOutputs))
        {
            RefreshYoloPlan();
            if (e.PropertyName == nameof(IEditorSession.Revision) && _drafts.Count > 0 && Session is { } session)
            {
                // Undo/redo reconstructs the graph. Compare drafts only after the replacement nodes are in place.
                var nodes = session.Nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
                foreach (var (id, state) in _drafts.ToArray())
                    if (!nodes.TryGetValue(id, out var node) || !state.Matches(node)) _drafts.Remove(id);
            }
            foreach(var element in _fields.Children.OfType<Panel>().SelectMany(p=>p.Children.OfType<UIElement>())){if(element is DisplayFieldSelector display)display.Refresh();else if(element is JsonFieldEditor json)json.Refresh();else if(element is SingleFieldSelector selector)selector.Refresh();}
        }
    }
    private void NodeChanged(object? sender,PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorNode.Parameters) && _node is not null && _activeDraft is { } active &&
            !active.Matches(_node)) Rebuild();
    }
    private void Rebuild()
    {
        if(_node is not null)_node.PropertyChanged-=NodeChanged;
        _node=Session?.SelectedNode;if(_node is not null)_node.PropertyChanged+=NodeChanged;
        if (Draft is { } previous)
        {
            foreach (var old in previous.Fields) old.PropertyChanged -= DraftValueChanged;
            foreach (var old in previous.Sections) old.PropertyChanged -= DraftValueChanged;
        }
        foreach (var editor in _fieldContainers.Values.OfType<Panel>().SelectMany(field => field.Children.OfType<IDraftFieldEditor>()))
            editor.Detach();
        _fieldContainers.Clear();_fields.Children.Clear();_message.Text="";_activeDraft=null;
        _draftStatus.Visibility=Visibility.Collapsed;
        _apply.IsEnabled=Session is {IsBusy:false} && _node is not null;
        if(_node is null){_title.ClearValue(ToolTipProperty);_title.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("SelectNodeToEdit"));return;}
        _title.SetBinding(TextBlock.TextProperty, NodeLabels.Bind(_node, Session!.Catalog));
        _title.SetBinding(ToolTipProperty, new Binding(nameof(EditorNode.Name)) { Source = _node });
        try
        {
            if (!_drafts.TryGetValue(_node.NodeId, out var state) || !state.Matches(_node))
                _drafts[_node.NodeId] = state = new(new ParameterDraft(Session!.Catalog.Get(_node.TypeId), _node.Parameters), _node);
            _activeDraft = state;
            if (_node.TypeId is "YoloInference" or "ImageInput") _fields.Children.Add(_yoloHint);
            if (_node.TypeId is "RegionStatistics" or "BlobDetection" or "RotatedCrop")
                _fields.Children.Add(RoiSamplingHint.Create(Session!, _node));
            foreach(var section in state.Draft.Sections.Where(s=>s.Descriptor.Optional))
            {
                var check=new CheckBox {DataContext=section,Margin=new Thickness(0,7,0,7)};
                check.SetBinding(ContentControl.ContentProperty, UiText.TextBinding("启用 "+section.Descriptor.Label, "Enable " + section.Descriptor.Path));
                check.SetBinding(CheckBox.IsCheckedProperty,new Binding(nameof(ParameterSection.Enabled)){Mode=BindingMode.TwoWay});_fields.Children.Add(check);
                section.PropertyChanged += DraftValueChanged;
            }
            foreach(var field in state.Draft.Fields){AddField(field);field.PropertyChanged+=DraftValueChanged;}
            DraftValueChanged(null, new PropertyChangedEventArgs(null));
            AddCollectionEditors();
        }
        catch(Exception ex){_message.Text=ex.Message;_apply.IsEnabled=false;}
    }
    private void DraftValueChanged(object? sender,PropertyChangedEventArgs e)
    {
        RefreshApplicableFields();
        RefreshYoloPlan();
        _draftStatus.Visibility = HasUnappliedDraft ? Visibility.Visible : Visibility.Collapsed;
    }
    private void RefreshApplicableFields(){if(Draft is null)return;foreach(var field in Draft.Fields)if(_fieldContainers.TryGetValue(field.Descriptor.Path,out var ui))ui.Visibility=Draft.IsApplicable(field)?Visibility.Visible:Visibility.Collapsed;}
    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => RefreshYoloPlan();
    private void RefreshYoloPlan()
    {
        if (_node?.TypeId is not ("YoloInference" or "ImageInput") || Session is null || Draft is null) return;
        if (_node.TypeId == "ImageInput")
        {
            _yoloHint.Text = "";
            try
            {
                if (YoloImagePlan.Read(ProjectStore.ResolveResourcePath(Session.ResourceRoot, Value("Path"))) is { } input)
                {
                    var count=(long)input.Width * input.Height;
                    _yoloHint.Text = $"{input.Width} × {input.Height} · {count / 1_000_000d:0.##} MP";
                    if (count > 25_000_000)
                        _yoloHint.Text += "\n" + UiText.Current[count > 100_000_000 ? "AiSizeCrop" : "AiSizeInput"];
                }
            }
            catch (Exception e) when (e is ArgumentException or System.IO.IOException or NotSupportedException) { }
            return;
        }
        string Value(string key) => Draft.Fields.FirstOrDefault(f => f.Descriptor.Path == key)?.Text ?? "";
        bool Flag(string key) => bool.TryParse(Value(key), out var v) && v;
        double Number(string key) => double.TryParse(Value(key), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
        var source = Session.Connections.FirstOrDefault(e => e.Target.Node == _node && e.Target.Name == "Image")?.Source;
        var port = Session.Connections.FirstOrDefault(e => e.Target.Node == _node && e.Target.Name == "ROI")?.Source;
        (int Width, int Height)? size = null;
        double ox = 0, oy = 0;
        if (source is not null && Session.CurrentOutputs.TryGetValue(source.Node.NodeId, out var ports) &&
            ports.TryGetValue(source.Name, out var frame) && frame is ImageFrame image)
        {
            size = (image.Width, image.Height);
            ox = image.CoordinateSpace.OriginX;
            oy = image.CoordinateSpace.OriginY;
        }
        else if (source?.Node.TypeId == "ImageInput" && source.Node.Parameters.TryGetProperty("Path", out var file) &&
                 file.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(file.GetString()))
        {
            try { size = YoloImagePlan.Read(ProjectStore.ResolveResourcePath(Session.ResourceRoot, file.GetString()!)); }
            catch (Exception e) when (e is ArgumentException or System.IO.IOException or NotSupportedException) { }
        }
        var hint = UiText.Current[port is not null ? "AiRoiPort" : Flag("UseRoi") ? "AiRoiParameter" : "AiRoiWhole"];
        if (port is not null || Flag("UseRoi"))
        {
            if (size is { } src) hint = $"{src.Width} × {src.Height} · " + hint;
            double x = Number("RoiX"), y = Number("RoiY"), w = Number("RoiWidth"), h = Number("RoiHeight");
            if (port is not null)
            {
                if (Session.CurrentOutputs.TryGetValue(port.Node.NodeId, out var outputs) &&
                    outputs.TryGetValue(port.Name, out var result) && result is RotatedRectRoi roi)
                {
                    w = roi.Width; h = roi.Height; x = roi.CenterX - w / 2; y = roi.CenterY - h / 2;
                }
                else w = double.NaN;
            }
            x -= ox; y -= oy;
            if (double.IsFinite(x + y + w + h) && w is > 0 and <= 1000000 && h is > 0 and <= 1000000)
            {
                if (size is { } input && (x < 0 || y < 0 || x+w > input.Width || y+h > input.Height))
                    hint += " " + UiText.Current["AiRoiOutside"];
                size = ((int)(Math.Ceiling(x+w)-Math.Floor(x)), (int)(Math.Ceiling(y+h)-Math.Floor(y)));
            }
            else size = null;
        }
        _yoloHint.Text = hint + "\n" + YoloImagePlan.Describe(size, Value("ExecutionBackend") == YoloExecutionBackends.ExternalCpu,
            Flag("Tiled"), Value("TileWidth"), Value("TileHeight"), Value("Overlap"), maxDet: int.TryParse(Value("MaxDetections"), out var max) ? max : 300);
    }
    private void AddCollectionEditors()
    {
        if (_node is null || Session is null) return;
        if (_node.TypeId == "ForEach")
        {
            var edit = new Button { Margin = new Thickness(0, 8, 0, 12), MinHeight = 34 };
            edit.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("EditSubflow"));
            edit.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "EditSubflow");
            edit.Click += async (_, _) =>
            {
                try
                {
                    if (HasUnappliedDraft && !ApplyChanges()) return;
                    var node = _node!; var p = System.Text.Json.JsonSerializer.Deserialize<VisionPlatform.Contracts.Collections.ForEachOptions>(node.Parameters, VisionPlatform.Contracts.Nodes.JsonDefaults.Options)!;
                    var window = new VisionPlatform.Editor.Wpf.Collections.SubflowEditorWindow(Session.Registry, Session.ResourceRoot) { Owner = Window.GetWindow(this) };
                    await window.LoadBodyAsync(p.Body);
                    if (window.ShowDialog() == true && window.Result is { } body) Session.CommitParameters(node, VisionPlatform.Contracts.Nodes.JsonDefaults.Element(p with { Body = body }));
                }
                catch (Exception ex) { _message.Text = ex.Message; }
            };
            _fields.Children.Insert(0, edit);
        }
        if (_node.TypeId == "RoiCollection")
        {
            var edit = new Button { Margin = new Thickness(0, 8, 0, 12), MinHeight = 34 };
            edit.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("EditorRoiEdit"));
            edit.Click += (_, _) =>
            {
                try
                {
                    var node = _node!; var p = System.Text.Json.JsonSerializer.Deserialize<VisionPlatform.Plugins.Builtin.RoiCollectionOptions>(node.Parameters, VisionPlatform.Contracts.Nodes.JsonDefaults.Options)!;
                    var dialog = new VisionPlatform.Editor.Wpf.Collections.RoiCollectionEditorWindow(p.Regions, Session.EditedRoi) { Owner = Window.GetWindow(this) };
                    if (dialog.ShowDialog() == true && dialog.Result is { } regions) Session.CommitParameters(node, VisionPlatform.Contracts.Nodes.JsonDefaults.Element(p with { Regions = regions }));
                }
                catch (Exception ex) { _message.Text = ex.Message; }
            };
            _fields.Children.Add(edit);
        }
        if (_node.TypeId == "OCR")
        {
            var help = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            help.SetBinding(TextBlock.TextProperty, UiText.TextBinding(
                "离线支持英文、简体中文和混排。中文识别请检查是否仍启用了英文或数字白名单。输入需要 Mono8。",
                "Offline English, Simplified Chinese and mixed text. Check any English/digit whitelist before using Chinese. Input must be Mono8."));
            _fields.Children.Insert(0, help);
        }
    }
    private void AddField(ParameterValue field)
    {
        var container=new StackPanel {DataContext=field,Margin=new Thickness(0,0,0,11)};
        var label = new TextBlock { Margin = new Thickness(0,0,0,4), TextWrapping = TextWrapping.Wrap };
        var displayFields = _node?.TypeId == "CollectionDisplay" && field.Descriptor.Path == "Fields";
        label.SetBinding(TextBlock.TextProperty, displayFields
            ? UiText.LabelBinding("DisplayFieldOrder")
            : UiText.TextBinding(UiText.Term(field.Descriptor.Label, false), field.Descriptor.Kind == ParameterKind.Enum
                ? EnumPresentation.EnglishLabel(field.Descriptor.Label, field.Descriptor.Path)
                : UiText.EnglishLabel(field.Descriptor.Path)));
        var translatedHint = UiText.GetEnglishExact(field.Descriptor.Description);
        label.SetBinding(ToolTipProperty, UiText.TextBinding(UiText.Term(field.Descriptor.Description, false),
            translatedHint != field.Descriptor.Description ? translatedHint : UiText.EnglishLabel(field.Descriptor.Path)));
        container.Children.Add(label);
        if(field.Descriptor.Nullable)
        {
            var use=new CheckBox {Margin=new Thickness(0,0,0,4)};
            use.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("EnableOptionalValue"));
            use.SetBinding(CheckBox.IsCheckedProperty,new Binding(nameof(ParameterValue.UseValue)){Mode=BindingMode.TwoWay});container.Children.Add(use);
        }
        FrameworkElement editor;
        if (_node?.TypeId == "CollectionDisplay" && field.Descriptor.Path == "Fields")
            editor = new DisplayFieldSelector(field, Session!, _node);
        else if (_node?.TypeId == "GenerateExcel" && field.Descriptor.Path == "Fields")
            editor = new DisplayFieldSelector(field, () =>
            {
                var headers = new VisionPlatform.Plugins.Builtin.ExcelHeaders();
                return VisionPlatform.Plugins.Builtin.GenerateExcelNode.FieldKeys.Select(key =>
                    new DisplayFieldChoice(key, headers.For(key))).ToArray();
            }, "EditorColumnHint");
        else if (_node?.TypeId == "OCR" && field.Descriptor.Path == "Language") editor = new OcrLanguageEditor(field);
        else if (_node?.TypeId == "YoloInference" && field.Descriptor.Path == nameof(YoloInferenceOptions.ModelPath))
            editor = new LocalFilePathEditor(field, Session!.ResourceRoot, onnx: true);
        else if (_node?.TypeId == "YoloInference" && field.Descriptor.Path == nameof(YoloInferenceOptions.ExecutionBackend))
            editor = CreateYoloBackendEditor(field);
        else if(_node?.TypeId is "CollectionFilter" or "CollectionSort"&&field.Descriptor.Path=="Field")editor=new SingleFieldSelector(field,Session!,_node);
        else if(field.Descriptor.Path.EndsWith("Delimiter",StringComparison.Ordinal)&&field.Descriptor.ValueType==typeof(string))editor=new DelimiterEditor(field);
        else if(_node?.TypeId=="ModbusCommunication"&&field.Descriptor.Path is "CoilValues" or "RegisterValues")editor=new ModbusValuesEditor(field,field.Descriptor.Path=="CoilValues");
        else if(_node?.TypeId=="FileRead"&&field.Descriptor.Path=="Path")editor=new LocalFilePathEditor(field,Session!.ResourceRoot);
        else if (_node?.TypeId == "ImageInput" && field.Descriptor.Path == "Path")
        {
            var node = _node;
            var session = Session!;
            var draft = Draft!;
            editor = new LocalFilePathEditor(field, session.ResourceRoot, image: true, fileSelected: async () =>
            {
                if (!draft.TryBuild(out var parameters, out var errors))
                {
                    _message.Text = string.Join("\n", errors);
        Session?.SetStatus($"{UiText.Current["ParameterFixRequired"]} · {_node?.Name} · {_message.Text}");
                    return;
                }
                try { await session.SelectImageFileAsync(node, parameters); }
                catch (Exception ex)
                {
                    if (ReferenceEquals(_node, node) && ReferenceEquals(Draft, draft)) _message.Text = ex.Message;
                }
            });
        }
        else if(_node?.TypeId is ("LoadColorCalibration" or "LoadCameraCalibration" or "LoadEyeToHandCalibration" or "LoadPlanarCalibration" or "LoadFrameRobotPose") && field.Descriptor.Path=="Path")
            editor=new LocalFilePathEditor(field,Session!.ResourceRoot,calibration:true);
        else if(_node?.TypeId=="FileValue"&&field.Descriptor.Path=="Pointer")editor=new JsonFieldEditor(field,Session!,_node);
        else if(field.Descriptor.Path is "ValuesText" or "MatrixText")editor=new MatrixTableEditor(field,Draft!,_node!.TypeId);
        else if (field.Descriptor.Kind == ParameterKind.String && field.Descriptor.Path.EndsWith("Color", StringComparison.Ordinal))
            editor = new ColorParameterEditor(field);
        else if (_node?.TypeId == "CollectionDisplay" && field.Descriptor.Kind is ParameterKind.Integer or ParameterKind.Number)
            editor = new DisplayNumberEditor(field);
        else if(field.Descriptor.Kind==ParameterKind.Boolean)
        {
            var flag=new CheckBox {Padding=new Thickness(3)};
            flag.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("EnableValue"));
            flag.SetBinding(CheckBox.IsCheckedProperty,new Binding(nameof(ParameterValue.BooleanValue)){Mode=BindingMode.TwoWay});editor=flag;
        }
        else if(field.Descriptor.Kind==ParameterKind.Enum)
        {
            var choiceText = new FrameworkElementFactory(typeof(TextBlock));
            choiceText.SetBinding(TextBlock.TextProperty, UiValueExtension.CreateBinding(new Binding("Label"), english: new Binding(nameof(EnumChoice.EnglishLabel))));
            choiceText.SetBinding(ToolTipProperty, UiValueExtension.CreateBinding(new Binding("Description")));
            var list=new ComboBox {ItemsSource=EnumPresentation.Choices(field.Descriptor),ItemTemplate=new DataTemplate { VisualTree = choiceText },SelectedValuePath="Key",MinWidth=130,Padding=new Thickness(5),HorizontalAlignment=HorizontalAlignment.Stretch};
            TextSearch.SetTextPath(list, "Label");
            list.SetBinding(ComboBox.SelectedValueProperty,new Binding(nameof(ParameterValue.Text)){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged});
            list.SetBinding(ToolTipProperty, UiValueExtension.CreateBinding(
                new Binding("SelectedItem.Description") { Source = list },
                english: new Binding("SelectedItem.EnglishLabel") { Source = list }));
            editor=list;
        }
        else
        {
            var text=new TextBox {Padding=new Thickness(7,5,7,5),MinWidth=120,ToolTip=field.Descriptor.Path};
            text.SetBinding(TextBox.TextProperty,new Binding(nameof(ParameterValue.Text)){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged});editor=text;
        }
        editor.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty,"Parameter."+field.Descriptor.Path);
        if(field.Descriptor.Nullable)editor.SetBinding(IsEnabledProperty,new Binding(nameof(ParameterValue.UseValue)));
        container.Children.Add(editor);
        if (field.RangeHint is { Length: > 0 } range)
        {
            var hint = new TextBlock { FontSize=11, Foreground=ThemeResources.Brush(this,"StudioMutedForeground"), TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,3,0,0) };
            hint.SetBinding(TextBlock.TextProperty, UiText.TextBinding(range, "Range" + range["范围".Length..]));
            container.Children.Add(hint);
        }
        _fieldContainers[field.Descriptor.Path]=container;
        _fields.Children.Add(container);
    }
    private static ComboBox CreateYoloBackendEditor(ParameterValue field)
    {
        var choices = new[]
        {
            new { Key = YoloExecutionBackends.BuiltInCpu, Zh = "内置 ONNX CPU", En = "Built-in ONNX CPU" },
            new { Key = YoloExecutionBackends.ExternalCpu, Zh = "外部 YOLOStudio CPU", En = "External YOLOStudio CPU" }
        };
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, UiValueExtension.CreateBinding(new Binding("Zh"), english: new Binding("En")));
        var editor = new ComboBox { ItemsSource = choices, SelectedValuePath = "Key",
            ItemTemplate = new DataTemplate { VisualTree = label } };
        editor.SetBinding(ComboBox.SelectedValueProperty,
            new Binding(nameof(ParameterValue.Text)) { Source = field, Mode = BindingMode.TwoWay });
        return editor;
    }

    private static JsonElement UpdateYoloModelBinding(JsonElement current, JsonElement draft)
    {
        var previous = current.Deserialize<YoloInferenceOptions>(JsonDefaults.Options)!;
        var options = draft.Deserialize<YoloInferenceOptions>(JsonDefaults.Options)!;
        if (options.ExecutionBackend != YoloExecutionBackends.BuiltInCpu) return draft;
        var changedModel = !string.Equals(previous.ModelPath, options.ModelPath, StringComparison.Ordinal);
        if (!changedModel && previous.ExecutionBackend == options.ExecutionBackend) return draft;
        return JsonDefaults.Element(options with
        {
            ExpectedModelSha256 = changedModel ? "" : options.ExpectedModelSha256,
            ExpectedDeploymentSha256 = "", DeploymentContractJson = "", ExpectedClassNamesJson = "",
            AIProjectId = changedModel ? "" : options.AIProjectId,
            AIWorkspaceId = changedModel ? "" : options.AIWorkspaceId,
            ModelRecordId = changedModel ? "" : options.ModelRecordId,
            Tiled = false, BatchSize = 1
        });
    }

    public bool ApplyChanges()
    {
        if(Draft is null||_node is null||Session is null)return false;
        if (!TryPrepare(_node, Draft, out var parameters, out var errors))
        {
            ShowDraftError(errors);
            return false;
        }
        try
        {
            var node = _node;
            Session.CommitParameters(node,parameters);
            // An explicit apply also clears a draft whose text normalizes to the same parameter value.
            if (HasUnappliedDraft) DiscardDraft();
            _message.Text=UiText.Get("参数已应用；旧执行结果已失效。");return true;
        }
        catch(Exception ex){_message.Text=ex.Message;return false;}
    }

    // Validate every changed operator first, including those outside the active inspector.
    // A failed validation must leave both the project file and the other operators untouched.
    public bool ApplyPendingChanges()
    {
        if (Session is not { IsBusy: false } session || !TryCollectDraftParameters(out var values)) return false;
        if (values.Count == 0) return true;
        using var edit = session.BeginEdit("应用参数");
        foreach (var node in session.Nodes)
        {
            if (!values.TryGetValue(node.NodeId, out var parameters)) continue;
            try
            {
                if (!JsonElement.DeepEquals(node.Parameters, parameters)) session.CommitParameters(node, parameters);
                // A text-only change such as 05 → 5 may raise no parameter change.
                if (_drafts.TryGetValue(node.NodeId, out var draft) && draft.IsDirty)
                {
                    _drafts.Remove(node.NodeId);
                    if (node == _node) Rebuild();
                }
            }
            catch (Exception ex)
            {
                session.SelectedNode = node;
                ShowDraftError([ex.Message]);
                return false;
            }
        }
        _message.Text = UiText.Current["ParameterCommitDone"];
        return true;
    }

    internal bool TryCollectDraftParameters(out Dictionary<string, JsonElement> parameters)
    {
        parameters = new(StringComparer.Ordinal);
        if (Session is not { } session) return false;
        foreach (var node in session.Nodes)
        {
            if (!_drafts.TryGetValue(node.NodeId, out var state) || !state.IsDirty) continue;
            if (!state.Matches(node))
            {
                session.SelectedNode = node;
                ShowDraftError([UiText.Current["ParameterSourceChanged"]]);
                parameters.Clear();
                return false;
            }
            if (TryPrepare(node, state.Draft, out var value, out var errors))
            {
                parameters.Add(node.NodeId, value);
                continue;
            }
            session.SelectedNode = node;
            ShowDraftError(errors);
            parameters.Clear();
            return false;
        }
        return true;
    }

    private bool TryPrepare(EditorNode node, ParameterDraft draft, out JsonElement parameters, out IReadOnlyList<string> errors)
    {
        parameters = default;
        try
        {
            if (!draft.TryBuild(out parameters, out errors)) return false;
            if (node.TypeId == "YoloInference") parameters = UpdateYoloModelBinding(node.Parameters, parameters);
            errors = Session!.Registry.Create(node.TypeId).ValidateParameters(parameters);
            return errors.Count == 0;
        }
        catch (Exception ex)
        {
            errors = [ex.Message];
            return false;
        }
    }

    private void ShowDraftError(IReadOnlyList<string> errors)
    {
        _message.Text = string.Join("\n", errors);
        Session?.SetStatus($"{UiText.Current["ParameterFixRequired"]} · {_node?.Name} · {_message.Text}");
        var field = _fieldContainers.FirstOrDefault(pair => errors.Any(error => error.StartsWith(pair.Key + ":", StringComparison.Ordinal))).Value;
        if (field is null) return;
        field.BringIntoView();
        field.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
    }
}

using System.Windows;
using VisionPlatform.Editor.Wpf.Localization;
using System.Windows.Controls;
using System.Windows.Data;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Parameters;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Plugins.Builtin;

namespace VisionPlatform.Editor.Wpf.Parameters;
/// <summary>Chinese field picker with stable persisted keys. Never silently changes an existing selection.</summary>
public sealed class SingleFieldSelector:UserControl
{
    private readonly ParameterValue _field;private readonly IEditorSession _session;private readonly EditorNode _node;private readonly ComboBox _choices=new();private bool _refreshing;
    public SingleFieldSelector(ParameterValue field,IEditorSession session,EditorNode node)
    {_field=field;_session=session;_node=node;var panel=new StackPanel();Content=panel;var item = new FrameworkElementFactory(typeof(TextBlock));
        item.SetBinding(TextBlock.TextProperty, UiValueExtension.CreateBinding(new Binding("Label"), english: new Binding("Key"), splitEnglishIdentifier: true, term: true));
        _choices.ItemTemplate = new DataTemplate { VisualTree = item };
        panel.Children.Add(_choices);var text=new TextBox{DataContext=field,Margin=new(0,4,0,0)};text.SetBinding(ToolTipProperty, UiText.LabelBinding("EditorStableKey"));text.SetBinding(TextBox.TextProperty,new Binding(nameof(ParameterValue.Text)){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged});panel.Children.Add(text);_choices.DropDownOpened+=(_,_)=>Refresh();_choices.SelectionChanged+=(_,_)=>{if(!_refreshing&&_choices.SelectedItem is DisplayFieldChoice choice)_field.Text=choice.Key;};Refresh();}
    public void Refresh()
    {
        _refreshing=true;try
        {
            var edge=_session.Connections.FirstOrDefault(c=>c.Target.Node==_node&&c.Target.Name=="Collection");IEnumerable<string>? fields=null;
            if(edge is not null&&_session.CurrentOutputs.TryGetValue(edge.Source.Node.NodeId,out var ports)&&ports.TryGetValue(edge.Source.Name,out var value))
            {var collection=value as VisionCollection??(value as CollectionDisplayResult)?.Collection;if(collection is not null)fields=CollectionFields.Supported(collection).Where(k=>collection.Items.All(i=>i.Fields.ContainsKey(k)));}
            var choices=fields is not null?fields.Distinct(StringComparer.OrdinalIgnoreCase).Select(k=>new DisplayFieldChoice(k,DisplayFieldCatalog.Label(k))).ToArray():DisplayFieldCatalog.Available(_session,_node).Where(f=>f.Key!="State").ToArray();
            _choices.ItemsSource=choices;_choices.SelectedItem=choices.FirstOrDefault(c=>c.Key.Equals(_field.Text,StringComparison.OrdinalIgnoreCase));_choices.SetBinding(ToolTipProperty, UiText.LabelBinding("EditorNoneFound"));
        }
        finally{_refreshing=false;}
    }
}
public sealed class DelimiterEditor:UserControl
{
    public sealed record Choice(string Value,string Label);
    public DelimiterEditor(ParameterValue field)
    {
        var panel = new StackPanel();
        Content = panel;
        Choice[] options = [new("\\n","Lf"), new("\\r\\n","CrLf"), new("\\r","Cr"), new("\\t","Tab")];
        var list = new ComboBox { ItemsSource = options, SelectedItem = options.FirstOrDefault(c => c.Value == field.Text) };
        var item = new FrameworkElementFactory(typeof(TextBlock));
        item.SetBinding(TextBlock.TextProperty, UiValueExtension.CreateBinding(new Binding("Label"),
            label: (id, _) => UiText.Current["Editor" + id]));
        list.ItemTemplate = new DataTemplate { VisualTree = item };
        list.SelectionChanged += (_,_) => { if (list.SelectedItem is Choice c) field.Text = c.Value; };
        panel.Children.Add(list);
        var text = new TextBox { DataContext=field, Margin=new(0,4,0,0) };
        text.SetBinding(ToolTipProperty, UiText.LabelBinding("EditorCustomDelimiter"));
        text.SetBinding(TextBox.TextProperty, new Binding(nameof(ParameterValue.Text))
            { Mode=BindingMode.TwoWay, UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged });
        panel.Children.Add(text);
    }
}

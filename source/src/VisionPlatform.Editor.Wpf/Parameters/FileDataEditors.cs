using VisionPlatform.Editor.Wpf.Localization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using VisionPlatform.Contracts.Data;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Parameters;
using VisionPlatform.Editor.Core.Session;

namespace VisionPlatform.Editor.Wpf.Parameters;
public sealed class LocalFilePathEditor:UserControl
{
    public LocalFilePathEditor(ParameterValue field,string resourceRoot,bool calibration = false,bool image = false,bool onnx = false,
        Func<Task>? fileSelected = null)
    {
        var row=new DockPanel();Content=row;var browse=new Button{MinHeight=30,Margin=new(5,0,0,0)};browse.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("EditorFileOpen")); DockPanel.SetDock(browse,Dock.Right);row.Children.Add(browse);
        var text=new TextBox{DataContext=field,MinWidth=80};text.SetBinding(ToolTipProperty, UiText.LabelBinding("EditorFileLocation"));text.SetBinding(TextBox.TextProperty,new Binding(nameof(ParameterValue.Text)){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged});row.Children.Add(text);
        browse.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog
            {
                Title = onnx ? Localization.UiText.Get("选择 ONNX 模型") : calibration ? UiText.Current["EditorChooseCalibration"] : image ? UiText.Current["EditorChooseImage"] : UiText.Current["EditorChooseFile"],
                Filter = onnx ? "ONNX (*.onnx)|*.onnx" : calibration ? UiText.Current["EditorCalibrationFiles"] : image ? UiText.Current["EditorImages"] :
                    UiText.Current["EditorDataFiles"],
                CheckFileExists = true,
                InitialDirectory = Directory.Exists(resourceRoot) ? resourceRoot : null
            };
            if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
            var fullPath = Path.GetFullPath(picker.FileName);
            var path = fullPath;
            if (calibration || image || onnx)
            {
                var relative = Path.GetRelativePath(resourceRoot, fullPath);
                if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    path = relative;
            }
            field.Text = path;
            if (fileSelected is not null) await fileSelected();
        };
    }
}

public sealed class OcrLanguageEditor : ComboBox
{
    public OcrLanguageEditor(ParameterValue field)
    {
        SetResourceReference(StyleProperty, typeof(ComboBox));
        var choices = new Dictionary<string, string>(StringComparer.Ordinal) { ["eng"] = "英文",
            ["chi_sim"] = "简体中文", ["chi_sim+eng"] = "简体中文＋英文" };
        if (!choices.ContainsKey(field.Text)) choices.Add(field.Text, field.Text);
        ItemsSource = choices.Select(p => new { p.Key, p.Value, English = p.Key switch
        {
            "eng" => "English", "chi_sim" => "Simplified Chinese",
            "chi_sim+eng" => "Simplified Chinese + English", _ => p.Key
        }}).ToArray();
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, Localization.UiValueExtension.CreateBinding(new Binding("Value"), english: new Binding("English")));
        ItemTemplate = new DataTemplate { VisualTree = label };
        SelectedValuePath = "Key";
        SetBinding(SelectedValueProperty, new Binding(nameof(ParameterValue.Text)) { Source = field, Mode = BindingMode.TwoWay });
    }
}
public sealed record JsonFieldChoice(string Pointer,string Label);
/// <summary>Reads only an already executed bounded snapshot. Selecting parameters never reads the disk.</summary>
public sealed class JsonFieldEditor:UserControl
{
    private readonly ParameterValue _field;private readonly IEditorSession _session;private readonly EditorNode _node;private readonly ComboBox _choices=new(){DisplayMemberPath="Label",MinHeight=28};private bool _refreshing;
    public JsonFieldEditor(ParameterValue field,IEditorSession session,EditorNode node)
    {
        _field=field;_session=session;_node=node;var panel=new StackPanel();Content=panel;var prompt=new TextBlock{TextWrapping=TextWrapping.Wrap}; prompt.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("EditorJsonPick")); panel.Children.Add(prompt);panel.Children.Add(_choices);
        var text=new TextBox{DataContext=field,Margin=new(0,5,0,0)};text.SetBinding(TextBox.TextProperty,new Binding(nameof(ParameterValue.Text)){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged});panel.Children.Add(text);
        _choices.DropDownOpened+=(_,_)=>Refresh();_choices.SelectionChanged+=(_,_)=>{if(!_refreshing&&_choices.SelectedItem is JsonFieldChoice choice)_field.Text=choice.Pointer;};Refresh();
    }
    public void Refresh()
    {
        _refreshing=true;try
        {
            var connection=_session.Connections.SingleOrDefault(c=>c.Target.Node==_node&&c.Target.Name=="Result");var choices=new List<JsonFieldChoice>();
            if(connection is not null&&_session.CurrentOutputs.TryGetValue(connection.Source.Node.NodeId,out var ports)&&ports.TryGetValue(connection.Source.Name,out var result)&&result is FileReadResult{Json:{}json})
            {
                void Walk(JsonElement e,string pointer,int depth)
                {if(choices.Count>=256||depth>32)return;choices.Add(new(pointer,(pointer.Length==0?UiText.Current["EditorJsonRoot"]:pointer)+" · "+UiText.Term(e.ValueKind.ToString())));if(e.ValueKind==JsonValueKind.Object)foreach(var p in e.EnumerateObject()){if(choices.Count>=256)break;Walk(p.Value,pointer+"/"+p.Name.Replace("~","~0").Replace("/","~1"),depth+1);}else if(e.ValueKind==JsonValueKind.Array){var i=0;foreach(var item in e.EnumerateArray()){if(choices.Count>=256)break;Walk(item,pointer+"/"+i++,depth+1);}}}
                Walk(json,"",0);
            }
            _choices.ItemsSource=choices;_choices.IsEnabled=choices.Count>0;_choices.SelectedItem=choices.FirstOrDefault(c=>c.Pointer==_field.Text);_choices.ToolTip=choices.Count==0?UiText.Current["EditorJsonFirst"]:UiText.Current["EditorJsonChoose"];
        }
        finally{_refreshing=false;}
    }
}

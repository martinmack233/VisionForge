using System.Windows;
using System.Windows.Input;

namespace VisionPlatform.Editor.Wpf.AI;

public partial class ThresholdWindow : Window
{
    private readonly AiWorkspaceViewModel _vm;
    public ThresholdWindow(AiWorkspaceViewModel vm)
    {
        InitializeComponent(); DataContext=_vm=vm;
        Height=Math.Min(Height,SystemParameters.WorkArea.Height-32);
        Width=Math.Min(Width,SystemParameters.WorkArea.Width-32);
    }
    private async void Run_Click(object sender,RoutedEventArgs e)=>await _vm.RunUiAsync(_vm.RunSweepAsync);
    private async void Cancel_Click(object sender,RoutedEventArgs e)=>await _vm.RunUiAsync(_vm.CancelProjectTaskAsync);
    private async void Apply_Click(object sender,RoutedEventArgs e)=>await _vm.RunUiAsync(_vm.ApplyThresholdAsync);
    private async void Undo_Click(object sender,RoutedEventArgs e)=>await _vm.RunUiAsync(()=>{_vm.UndoThreshold();return Task.CompletedTask;});
    private async void Open_Click(object sender,MouseButtonEventArgs e)
    {
        if(ChangedImages.SelectedItem is not StudyItem item) return;
        Close(); await _vm.RunUiAsync(()=>_vm.FocusObservationAsync(item));
    }
}

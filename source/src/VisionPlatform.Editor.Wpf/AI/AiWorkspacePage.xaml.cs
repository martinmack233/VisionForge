using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using VisionPlatform.AI;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.AI;

public partial class AiWorkspacePage : UserControl, IAsyncDisposable
{
    public AiWorkspaceViewModel ViewModel { get; }
    public bool HasRunningTasks => ViewModel.HasRunningTasks;
    public AiWorkspacePage(IEditorSession session, IAiWorkspaceClient client, AiServiceSettings settings)
    {
        ViewModel = new(session, client, settings); InitializeComponent(); DataContext = ViewModel;
        // Bound the tabs for gallery virtualization. Expanded guides grow the
        // outer scroll area once the tabs reach their minimum usable height.
        foreach (var element in new FrameworkElement[] { AiPageScroll, AiHeader, AiControls, AiFooter })
            element.SizeChanged += (_, _) => FitTabs();
        AiTabs.SelectionChanged += (_, args) =>
        {
            if (!ReferenceEquals(args.OriginalSource, AiTabs)) return;
            FitWorkspaceHeader();
            if (TrainTab.IsSelected && ViewModel.HasProject && ViewModel.CanOperate)
                Run(async () => { await ViewModel.FlushAnnotationsAsync(); await ViewModel.RefreshClassesAsync(); });
        };
        ViewModel.ProjectContextLoaded += () =>
        {
            if (AnalysisTab.IsSelected) Run(() => ViewModel.RefreshAnalysisAsync());
        };
        ViewModel.PresentAnalysisPreviewAsync = AnalysisCanvas.ShowAnalysisPreviewAsync;
        ViewModel.PresentAnalysisTileAsync = AnalysisCanvas.SetNativeTileAsync;
        ViewModel.LocateAnalysis += AnalysisCanvas.CenterOn;
        AnalysisCanvas.NativeRegionRequested += rect => _ = ViewModel.RequestAnalysisRegionAsync(rect);
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModel.HasProject)) FitWorkspaceHeader();
            if (args.PropertyName == nameof(ViewModel.IsConnected))
            {
                if (ViewModel.IsConnected) ConnectWorkspaceButton.ClearValue(StyleProperty);
                else ConnectWorkspaceButton.SetResourceReference(StyleProperty, "StudioPrimaryButton");
                // A dropped service must leave a way to recover a pending review.
                AiHeader.IsEnabled = !ViewModel.ReviewEditing || !ViewModel.IsConnected;
            }
            if (args.PropertyName == nameof(ViewModel.AnalysisPath) && ViewModel.AnalysisPath.Length == 0)
                AnalysisCanvas.ClearAnalysisPreview();
            if (args.PropertyName == nameof(ViewModel.SelectedAnalysisRow) && ViewModel.SelectedAnalysisRow is { } row)
                AnalysisStrip.ScrollIntoView(row);
        };
        AnnotationCanvas.EditStarted += ViewModel.BeginAnnotationEdit;
        AnnotationCanvas.Edited += ViewModel.AnnotationEdited;
        AnnotationCanvas.UndoRequested += ViewModel.UndoAnnotation;
        AnnotationCanvas.DeleteRequested += ViewModel.DeleteAnnotation;
        AnnotationCanvas.ClassRequested += id => ViewModel.SelectedClass = ViewModel.Classes.FirstOrDefault(c => c.Id == id);
        AnnotationCanvas.ImageNavigationRequested += delta => { if (!ViewModel.ReviewEditing) Run(() => ViewModel.NavigateImageAsync(delta)); };
        ViewModel.ReviewEditorRequested += SwitchReviewEditor;
        AnnotationCanvas.CoordinateChanged += text => AnnotationCoordinates.Text = text;
        AnnotationCanvas.PreviewError += text => _ = ViewModel.RunUiAsync(() => throw new InvalidOperationException(text));
        AnnotationCanvas.NativeRegionRequested += region => _ = ViewModel.RequestNativeTileAsync(region.X, region.Y, region.Width, region.Height);
        ViewModel.PresentNativeTileAsync = AnnotationCanvas.SetNativeTileAsync;
        ViewModel.TrainingValidationFailed += field => Dispatcher.BeginInvoke(new Action(() =>
        {
            AiTabs.SelectedIndex = 3;
            if (field is "Settings" or "Model") TrainOptions.IsExpanded=true;
            FrameworkElement target = field switch { "Model" => TrainingModelInput, "Dataset" => TrainingDatasetInput, "Settings" => TrainingEpochsInput, _ => ConnectWorkspaceButton };
            target.BringIntoView(); target.Focus(); if (target is TextBox box) box.SelectAll();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
        ViewModel.TestPageRequested += () => AiTabs.SelectedIndex = 4;
        ViewModel.StarterProjectReady += () =>
        {
            AiTabs.SelectedIndex = 0;
            StarterGuide.IsExpanded = false;
            AiPageScroll.ScrollToTop();
        };
        ViewModel.TrainingPageRequested += () => { AiTabs.SelectedIndex = 3; Dispatcher.BeginInvoke(new Action(() => TrainingDatasetInput.BringIntoView()), System.Windows.Threading.DispatcherPriority.Loaded); };
    }
    private void FitWorkspaceHeader()
    {
        var compact = ViewModel.HasProject && (AnalysisTab.IsSelected || PrepareTab.IsSelected || TrainTab.IsSelected);
        AiHeader.Visibility = EnvironmentOptions.Visibility = ProjectActions.Visibility =
            compact ? Visibility.Collapsed : Visibility.Visible;
        StarterGuide.Visibility = compact || AnalysisTab.IsSelected ? Visibility.Collapsed : Visibility.Visible;
        ProjectSelector.Visibility = AnalysisTab.IsSelected && !ViewModel.IsConnected ? Visibility.Collapsed : Visibility.Visible;
        AiControls.Visibility = compact && AnalysisTab.IsSelected ? Visibility.Collapsed : Visibility.Visible;
        if (compact) AiPageScroll.ScrollToTop();
        FitTabs();
    }
    private void FitTabs()
    {
        static double HeightWithMargin(FrameworkElement element) =>
            element.Visibility == Visibility.Collapsed ? 0 : element.ActualHeight + element.Margin.Top + element.Margin.Bottom;
        var available = AiPageScroll.ActualHeight - AiPageBody.Margin.Top - AiPageBody.Margin.Bottom
            - HeightWithMargin(AiHeader) - HeightWithMargin(AiControls) - HeightWithMargin(AiFooter);
        var height = Math.Max(AiTabs.MinHeight, Math.Floor(available));
        if (AiTabs.Height != height) AiTabs.Height = height;
    }
    public Task InitializeAsync() => ViewModel.InitializeAsync();
    public Task<bool> PrepareCloseAsync(Func<string, Task<AiCloseChoice>> confirm) => ViewModel.PrepareCloseAsync(confirm);
    public ValueTask DisposeAsync() => ViewModel.DisposeAsync();
    private async void Run(Func<Task> action) => await ViewModel.RunUiAsync(action);
    private Window? Owner => Window.GetWindow(this);
    private void Connect_Click(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (ViewModel.IsConnected)
        {
            await ViewModel.DisconnectAsync();
            EnvironmentOptions.IsExpanded = true;
            return;
        }
        await ViewModel.CheckLocalAsync(false);
        if (ViewModel.LocalProblem.Length != 0) { ShowLocalIssue(); return; }
        try { await ViewModel.ConnectAsync(); }
        finally { EnvironmentOptions.IsExpanded = !ViewModel.IsConnected; }
    });
    private void Diagnose_Click(object sender, RoutedEventArgs e) => Run(async () =>
    {
        await ViewModel.DiagnoseAsync();
        EnvironmentOptions.IsExpanded = true;
        EnvironmentAdvanced.IsExpanded = ViewModel.IsConnected;
        if (ViewModel.LocalProblem.Length != 0) ShowLocalIssue();
    });
    private void ShowLocalIssue()
    {
        EnvironmentOptions.IsExpanded = true;
        var field = !ViewModel.HasRoot ? YoloSource : !ViewModel.HasPython ? PythonInput :
            !File.Exists(ViewModel.ServiceScript) ? ServiceScriptInput :
            !Path.IsPathFullyQualified(ViewModel.TransferRoot) || File.Exists(ViewModel.TransferRoot) ? TransferInput : DataFolderInput;
        EnvironmentAdvanced.IsExpanded = field == ServiceScriptInput || field == TransferInput;
        Dispatcher.BeginInvoke(() => { field.BringIntoView(); field.Focus(); field.SelectAll(); },
            System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => Run(async () => { await ViewModel.RefreshProjectsAsync(); if (ViewModel.HasProject) { await ViewModel.RefreshImagesAsync(); await ViewModel.RefreshModelsAsync(); await ViewModel.RefreshHistoryAsync(); } });
    private void CreateProject_Click(object sender, RoutedEventArgs e) => Run(ViewModel.CreateProjectAsync);
    private void RenameProject_Click(object sender, RoutedEventArgs e) => Run(ViewModel.RenameProjectAsync);
    private void DeleteProject_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedProject is not { } project) return;
        if (MessageBox.Show(Owner, AiDisplay.Format("DeleteProject", project.Name, project.Id), UiText.Current["DeleteAIProject"], MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (MessageBox.Show(Owner, UiText.Get("请再次确认已备份需要的AI数据。此操作不可撤销。"), UiText.Get("再次确认AI项目身份"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) Run(ViewModel.DeleteProjectAsync);
    }
    private void LinkProject_Click(object sender, RoutedEventArgs e) => Run(ViewModel.LinkProjectToInspectionAsync);
    private void ChooseYoloRoot_Click(object sender, RoutedEventArgs e) => ChooseFolder(ViewModel.ChooseSource);
    private void ChoosePython_Click(object sender, RoutedEventArgs e) => ChooseFile(UiText.Current["AiPythonPickerFilter"], path => ViewModel.PythonPath = path);
    private void ChooseDataHome_Click(object sender, RoutedEventArgs e) => ChooseFolder(path => ViewModel.DataHome = path);
    private void ChooseFolder(Action<string> accept)
    { var dialog = new OpenFolderDialog { Title = UiText.Current["AiFolderPicker"], Multiselect = false }; if (dialog.ShowDialog(Owner) == true) { accept(dialog.FolderName); RefreshEditableBindings(); } }
    private void ChooseFile(string filter, Action<string> accept)
    { var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true }; if (dialog.ShowDialog(Owner) == true) { accept(Path.GetFullPath(dialog.FileName)); RefreshEditableBindings(); } }
    private void RefreshEditableBindings() { var context = DataContext; DataContext = null; DataContext = context; }
    private void ImportFiles_Click(object sender, RoutedEventArgs e)
    { var dialog = ImageDialog(true); if (dialog.ShowDialog(Owner) == true) Run(() => ViewModel.ImportAsync(dialog.FileNames, false)); }
    private void ImportFolder_Click(object sender, RoutedEventArgs e)
    { var dialog = new OpenFolderDialog { Title = UiText.Current["AiImportFolderPicker"] }; if (dialog.ShowDialog(Owner) == true) Run(() => ViewModel.ImportAsync([dialog.FolderName], RecursiveImport.IsChecked == true)); }
    private static OpenFileDialog ImageDialog(bool multi) => new() { Title = UiText.Current["AiImagePicker"], Multiselect = multi, Filter = UiText.Current["ImageFileFilter"] };
    private AiImageItem[] GallerySelection() => ImageGallery.SelectedItems.Cast<AiImageItem>().ToArray();
    private void ImageSelection_Changed(object sender, SelectionChangedEventArgs e)
    { if (ImageGallery.SelectedItem is AiImageItem image) ViewModel.SelectedImage = image; }
    private void Filter_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.RefreshImagesAsync());
    private void PreviousPage_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.RefreshImagesAsync(-1));
    private void NextPage_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.RefreshImagesAsync(1));
    private void MarkReviewed_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.ReviewAsync(GallerySelection(), true));
    private void MarkUnreviewed_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.ReviewAsync(GallerySelection(), false));
    private void AssignBatch_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.AssignBatchAsync(GallerySelection()));
    private void DeleteImages_Click(object sender, RoutedEventArgs e)
    { var selected = GallerySelection(); if (selected.Length > 0 && MessageBox.Show(Owner, AiDisplay.Format("DeleteImages", selected.Length), UiText.Get("删除图片记录"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) Run(() => ViewModel.DeleteImagesAsync(selected)); }
    private void AnnotateSelected_Click(object sender, RoutedEventArgs e) { if (ImageGallery.SelectedItem is AiImageItem image) ViewModel.SelectedImage = image; AiTabs.SelectedIndex = 1; }
    private void ReviewCurrent_Click(object sender, RoutedEventArgs e) => Run(ViewModel.MarkCurrentNormalAsync);
    private void AddClass_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.SaveClassAsync(true));
    private void SaveClass_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.SaveClassAsync(false));
    private void DrawAnnotation_Click(object sender, RoutedEventArgs e) { AnnotationCanvas.DrawMode = true; AnnotationCanvas.Focus(); }
    private void SelectAnnotation_Click(object sender, RoutedEventArgs e) { AnnotationCanvas.DrawMode = false; AnnotationCanvas.Focus(); }
    private void AnnotationFit_Click(object sender, RoutedEventArgs e) => AnnotationCanvas.Fit();
    private void AnnotationOneToOne_Click(object sender, RoutedEventArgs e) => AnnotationCanvas.OneToOne();
    private void UndoAnnotation_Click(object sender, RoutedEventArgs e) => ViewModel.UndoAnnotation();
    private void DeleteAnnotation_Click(object sender, RoutedEventArgs e) => ViewModel.DeleteAnnotation();
    private void ApplyCoordinates_Click(object sender, RoutedEventArgs e) => ViewModel.ApplyAnnotationCoordinates();
    private void SaveAnnotations_Click(object sender, RoutedEventArgs e) => Run(ViewModel.FlushAnnotationsAsync);
    public void OpenStarterGuide() { AiTabs.SelectedIndex = 0; StarterGuide.IsExpanded = true; StarterGuide.BringIntoView(); }
    private void PrepareStarter_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.PrepareStarterExampleAsync(false));
    private void NewStarter_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.PrepareStarterExampleAsync(true));
    private void OpenStarterResources_Click(object sender, RoutedEventArgs e) => OpenLocation(ViewModel.StarterResourceDirectory);
    private void UseDatasetForTraining_Click(object sender, RoutedEventArgs e) => Run(() => { ViewModel.UsePreparedDatasetForTraining(); return Task.CompletedTask; });
    private void PreviewSlices_Click(object sender, RoutedEventArgs e) => Run(ViewModel.PreviewSlicesAsync);
    private void StartSlices_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.StartSlicesAsync(false));
    private void BuildDataset_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.StartSlicesAsync(true));
    private void SavePreprocessing_Click(object sender, RoutedEventArgs e) => Run(ViewModel.SavePreprocessingAsync);
    private void ImportLabels_Click(object sender, RoutedEventArgs e) => ChooseFolder(path => Run(() => ViewModel.TransferLabelsAsync(path, true)));
    private void ExportLabels_Click(object sender, RoutedEventArgs e) => ChooseFolder(path => Run(() => ViewModel.TransferLabelsAsync(path, false)));
    private void Analyze_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.AnalyzeAsync());
    private void ResetSplit_Click(object sender, RoutedEventArgs e) => ViewModel.ResetSplit();
    private void ResetTraining_Click(object sender, RoutedEventArgs e) => ViewModel.ResetTrainingDefaults();
    private void ChooseTrainingDataset_Click(object sender, RoutedEventArgs e) => ChooseFile(UiText.Current["AiDatasetPickerFilter"], path => ViewModel.TrainingDataset = path);
    private void ChooseTrainingModel_Click(object sender, RoutedEventArgs e) =>
        ChooseFile(UiText.Current["AiWeightsPickerFilter"], path =>
        {
            ViewModel.TrainingModel=path;
            if(ViewModel.IsIncremental) Run(ViewModel.ReadParentAsync);
        });
    private void ModelIncremental_Click(object sender,RoutedEventArgs e)=>Run(()=>ViewModel.OpenIncrementalAsync(true));
    private void QueueIncremental_Click(object sender,RoutedEventArgs e)=>Run(()=>ViewModel.OpenIncrementalAsync(false));
    private void CandidateSource_Click(object sender,RoutedEventArgs e)=>Run(ViewModel.ReadParentAsync);
    private void Train_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.StartTrainingAsync(ViewModel.TrainingMode==2,
        text=>ShowReport(UiText.Current["CandidateConfirm"],text,UiText.Current["StartTraining"])));
    private void StopTraining_Click(object sender, RoutedEventArgs e) => Run(ViewModel.StopTrainingAsync);
    private void ResumeTraining_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.StartTrainingAsync(true));
    private void ChooseTestModel_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = UiText.Current["AiModelPicker"], Filter = UiText.Current["AiModelPickerFilter"], CheckFileExists = true,
            InitialDirectory = ViewModel.ModelBrowseDirectory, ClientGuid = new Guid("caef8179-d4c1-435d-985f-07d69ab56ce1") };
        if (dialog.ShowDialog(Owner) == true) Run(async () => { ViewModel.TestModelPath = Path.GetFullPath(dialog.FileName); ViewModel.TestBackend = Path.GetExtension(dialog.FileName).Equals(".onnx", StringComparison.OrdinalIgnoreCase) ? "onnx" : "pt"; await ViewModel.InspectTestModelAsync(); });
    }
    private void UseModelForTest_Click(object sender, RoutedEventArgs e) => Run(ViewModel.UseSelectedModelForTestAsync);
    private void InspectTestInput_Click(object sender, RoutedEventArgs e) => Run(ViewModel.InspectTestModelAsync);
    private void ChooseTestImages_Click(object sender, RoutedEventArgs e)
    { var dialog = ImageDialog(true); if (dialog.ShowDialog(Owner) == true) { ViewModel.TestInputsText = JoinInputs(ViewModel.TestInputsText, dialog.FileNames); RefreshEditableBindings(); } }
    private void ChooseTestFolder_Click(object sender, RoutedEventArgs e) => ChooseFolder(path => ViewModel.TestInputsText = JoinInputs(ViewModel.TestInputsText, [path]));
    private static string JoinInputs(string current, IEnumerable<string> paths) => string.Join(Environment.NewLine, current.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase));
    private void UseProjectImages_Click(object sender, RoutedEventArgs e) { ViewModel.TestInputsText = string.Join(Environment.NewLine, ViewModel.Images.Select(i => i.Path)); RefreshEditableBindings(); }
    private void Infer_Click(object sender, RoutedEventArgs e) => Run(ViewModel.StartInferenceAsync);
    private void RefreshResults_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.RefreshInferenceResultsAsync());
    private void PreviousResultPage_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.RefreshInferenceResultsAsync(pageDelta: -1));
    private void NextResultPage_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.RefreshInferenceResultsAsync(pageDelta: 1));
    private bool _returningFromReview;
    private void SwitchReviewEditor(bool active)
    {
        _returningFromReview = !active;
        AiControls.IsEnabled = !active;
        AiHeader.IsEnabled = !active || !ViewModel.IsConnected;
        foreach (var item in AiTabs.Items.OfType<TabItem>()) item.IsEnabled = !active || item == AnnotationTab;
        ReviewEditTools.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        NormalAnnotationTools.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        ReviewNormal.Visibility = NormalAnnotationTools.Visibility;
        AiTabs.SelectedItem = active ? AnnotationTab : AnalysisTab;
        AnnotationCanvas.LocateOnLoad = active;
        AnnotationCanvas.DrawMode = active && ViewModel.Boxes.Count == 0;
        _returningFromReview = false;
        if (!active && ViewModel.SelectedAnalysisRow is { } row) AnalysisStrip.ScrollIntoView(row);
    }
    private void ReviewCommand(string action)
    {
        if (action == "edit") Run(ViewModel.BeginReviewEditAsync);
        else if (action == "promote")
        {
            if (MessageBox.Show(Owner,UiText.Current["ReviewPromotion"],UiText.Current["ReviewProtected"],
                MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
                Run(() => ViewModel.SubmitReviewAsync(action,true));
        }
        else Run(() => ViewModel.SubmitReviewAsync(action));
    }
    private void ReviewAction_Click(object sender, RoutedEventArgs e) => ReviewCommand((string)((Button)sender).Tag);
    private void ReviewReturn_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.EndReviewEditAsync(((Button)sender).Tag as string == "save"));
    private void ReviewSuggest_Click(object sender, RoutedEventArgs e) => ViewModel.SuggestReviewBoxes();
    private void Reanalyze_Click(object sender, RoutedEventArgs e) => Run(ViewModel.ReanalyzeAsync);
    private void Field_Click(object sender, RoutedEventArgs e)
    {
        var dialog = ImageDialog(true);
        if (dialog.ShowDialog(Owner)==true) Run(() => ViewModel.ImportFieldAsync(dialog.FileNames));
    }
    private void ReviewCsv_Click(object sender, RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog { Filter="CSV|*.csv", Title=UiText.Current["ReviewCsvHelp"] };
        if (dialog.ShowDialog(Owner)==true) Run(() => ViewModel.ImportDecisionsAsync(dialog.FileName,
            text => ShowReport(UiText.Current["ReviewCsv"],text,UiText.Current["ReviewConfirm"])));
    }
    private void CancelProjectTask_Click(object sender, RoutedEventArgs e) => Run(ViewModel.CancelProjectTaskAsync);
    private void Queue_Click(object sender, RoutedEventArgs e) =>
        Run(() => ViewModel.ShowQueueAsync(text => ShowReport(UiText.Current["VersionQueue"],text)));
    private void Version_Click(object sender, RoutedEventArgs e) =>
        Run(() => ViewModel.PreviewVersionAsync(text => ShowReport(UiText.Current["VersionPreview"],text,UiText.Current["VersionBuild"])));
    private void Management_Selected(object sender,RoutedEventArgs e)
    {
        if(ReferenceEquals(sender,e.OriginalSource) && ViewModel.HasProject) Run(ViewModel.RefreshStudyRunsAsync);
    }
    private void OpenExample_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string example }) return;
        var dialog = new InspectionWindow(ViewModel) { Owner = Owner };
        dialog.ContentRendered += LoadExample;
        dialog.ShowDialog();

        async void LoadExample(object? source, EventArgs args)
        {
            dialog.ContentRendered -= LoadExample;
            await dialog.OpenAsync(null, example);
        }
    }
    private void Inspection_Click(object sender,RoutedEventArgs e) => new InspectionWindow(ViewModel){Owner=Owner}.ShowDialog();
    private void Report_Click(object sender,RoutedEventArgs e)=>ChooseFolder(path=>Run(async ()=>{
        await ViewModel.ExportAnalysisAsync(path);
        if(ViewModel.ExportedWorkbook!=null) ShowReport(UiText.Current["ReportExcel"],ViewModel.Status);
    }));
    private void Threshold_Click(object sender,RoutedEventArgs e)
    {
        ViewModel.SelectValidationRun();
        new ThresholdWindow(ViewModel){Owner=Owner}.ShowDialog();
    }
    private void StudyRefresh_Click(object sender,RoutedEventArgs e)=>Run(ViewModel.RefreshStudyRunsAsync);
    private void StudyLive_Click(object sender,RoutedEventArgs e)=>Run(()=>ViewModel.CompareRunsAsync(true));
    private void StudyCompare_Click(object sender,RoutedEventArgs e)=>Run(()=>ViewModel.CompareRunsAsync(false));
    private void StudyOpen_Click(object sender,RoutedEventArgs e)
    {
        if (StudyList.SelectedItem is not StudyItem row) return;
        _returningFromReview=true; AiTabs.SelectedItem=AnalysisTab; _returningFromReview=false;
        Run(()=>ViewModel.FocusObservationAsync(row));
    }
    private bool ConfirmModelWrite(string title, string diff, StackPanel? panel = null)
    {
        var warning = ViewModel.PendingModelWarning;
        if (warning.Length > 0)
        {
            panel ??= new StackPanel();
            var risk = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
            risk.SetResourceReference(TextBlock.ForegroundProperty, "StudioWarning");
            panel.Children.Add(risk);
        }
        return ShowReport(title, AiDisplay.DeploymentDifferences(diff),
            UiText.Current[warning.Length > 0 ? "AiDeployWrite" : "ConfirmNode"], panel);
    }
    internal bool ConfirmChange(string title,string diff)=>ConfirmModelWrite(title, diff);
    internal bool ConfirmCreation(string project, string diff, IEditorSession session, out EditorPort? source)
    {
        var text = UiText.Current;
        var ports = session.Nodes.Where(n => n.IsEnabled).SelectMany(n => n.Outputs)
            .Where(p => p.Definition.DataType == typeof(VisionPlatform.Contracts.Images.ImageFrame)).ToArray();
        var options = new ComboBox { Margin = new Thickness(0, 4, 0, 12), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        System.Windows.Automation.AutomationProperties.SetName(options, text["AiChooseImage"]);
        options.Items.Add(text["AiWireManually"]);
        foreach (var p in ports)
            options.Items.Add($"{p.Node.Name}  ·  {p.Name}  ({p.Node.NodeId})");
        var inputs = ports.Where(p => p.Node.TypeId == "ImageInput" && p.Name == "Image").ToArray();
        options.SelectedIndex = inputs.Length == 1 ? Array.IndexOf(ports, inputs[0]) + 1 : 0;
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = text["AiChooseImage"], TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(options);
        var result = ConfirmModelWrite(project + " · " + text["CreateYOLODetectionNode"], diff, panel);
        source = result && options.SelectedIndex > 0 ? ports[options.SelectedIndex - 1] : null;
        return result;
    }
    private void Restore_Click(object sender,RoutedEventArgs e)=>Run(ViewModel.RollbackAsync);
    private bool ShowReport(string title,string text,string? confirm=null, FrameworkElement? header=null)
    {
        var window=new Window { Owner=Owner, Title=title,Width=760,Height=520,WindowStartupLocation=WindowStartupLocation.CenterOwner };
        window.SetResourceReference(BackgroundProperty,"StudioPanel");
        var body=new DockPanel { Margin=new Thickness(14) };
        if (header != null) { DockPanel.SetDock(header, Dock.Top); body.Children.Add(header); }
        var actions=new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right };
        if (confirm!=null)
        {
            var accept=new Button { Content=confirm };
            accept.Click+=(_,_)=>window.DialogResult=true; actions.Children.Add(accept);
        }
        actions.Children.Add(new Button { Content=UiText.Current["Cancel"],IsCancel=true });
        DockPanel.SetDock(actions,Dock.Bottom); body.Children.Add(actions);
        body.Children.Add(new TextBox { Text=text,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto });
        window.Content=body;
        return window.ShowDialog()==true;
    }
    private bool _fromTest;
    private void ShowAnalysis_Click(object sender, RoutedEventArgs e)
    {
        _fromTest = true;
        AiTabs.SelectedItem = AnalysisTab;
    }
    private void AnalysisTab_Selected(object sender, RoutedEventArgs e)
    {
        if (_returningFromReview || !ReferenceEquals(e.OriginalSource, sender) || !ViewModel.HasProject) return;
        var fromTest = _fromTest; _fromTest = false;
        Run(() => ViewModel.RefreshAnalysisAsync(fromTest));
    }
    private void RefreshAnalysis_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.RefreshAnalysisAsync());
    private void GoToTest_Click(object sender, RoutedEventArgs e) => AiTabs.SelectedIndex = 4;
    private void AnalysisMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }
    private void ResetAnalysis_Click(object sender, RoutedEventArgs e) => ViewModel.ResetAnalysisView();
    private void PreviousAnalysis_Click(object sender, RoutedEventArgs e) => ViewModel.MoveAnalysis(-1);
    private void NextAnalysis_Click(object sender, RoutedEventArgs e) => ViewModel.MoveAnalysis(1);
    private void FitAnalysis_Click(object sender, RoutedEventArgs e) => AnalysisCanvas.Fit();
    private void LocateAnalysis_Click(object sender, RoutedEventArgs e) => ViewModel.LocateNextError();
    private void Analysis_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox or ComboBox || e.OriginalSource is ComboBox or TextBox) return;
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            var action = e.Key switch { Key.O => "OK", Key.N => "NG", Key.Q => "queue", Key.Z => "undo", Key.E => "edit", _ => "" };
            if (action.Length > 0 && ViewModel.ReviewReady) { ReviewCommand(action); e.Handled = true; }
            return;
        }
        if (e.Key is Key.Left or Key.Right) ViewModel.MoveAnalysis(e.Key == Key.Left ? -1 : 1);
        else if (e.Key == Key.Home) AnalysisCanvas.Fit();
        else return;
        e.Handled = true;
    }
    private void EvaluationBrowse_Click(object sender, RoutedEventArgs e) => ChooseFile(UiText.Current["AiDatasetPickerFilter"], path => ViewModel.EvaluationDataset = path);
    private void Official_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.StartEvaluationAsync(false, true));
    private void Evaluate_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.StartEvaluationAsync(false));
    private void Compare_Click(object sender, RoutedEventArgs e) => Run(() => ViewModel.StartEvaluationAsync(true));
    private void RefreshModels_Click(object sender, RoutedEventArgs e) => Run(ViewModel.RefreshModelsAsync);
    private void ExportModel_Click(object sender, RoutedEventArgs e) => Run(ViewModel.ExportModelAsync);
    private void InspectDeployment_Click(object sender, RoutedEventArgs e) => Run(async () =>
    {
        await ViewModel.InspectDeploymentAsync();
        DeploymentValidation.IsExpanded = true;
        DeploymentValidation.BringIntoView();
    });
    private void DeployModel_Click(object sender, RoutedEventArgs e) =>
        Run(() => ViewModel.DeployAsync(AiTabs.SelectedIndex == 4));
    private void CancelTask_Click(object sender, RoutedEventArgs e) => Run(ViewModel.CancelTaskAsync);
    private void OpenImageLocation_Click(object sender, RoutedEventArgs e) => OpenLocation(ViewModel.SelectedImage?.Path);
    private void OpenModelLocation_Click(object sender, RoutedEventArgs e) => OpenLocation(ViewModel.SelectedModel?.Path);
    private void OpenTrainingOutput_Click(object sender, RoutedEventArgs e) => OpenLocation(ViewModel.OutputFolder);
    private void OpenLocation(string? path) => Run(() =>
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("尚无可打开的输出位置。");
        var location = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (location is null || !Directory.Exists(location)) throw new DirectoryNotFoundException("位置不存在：" + path);
        Process.Start(new ProcessStartInfo(location) { UseShellExecute = true }); return Task.CompletedTask;
    });
    private void DetectionSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.SelectedDetection is not { } detection) return;
        TestCanvas.SelectedBox = ViewModel.DetectionBoxes.FirstOrDefault(b => b.ClassId == detection.ClassId && Math.Abs(b.X - detection.X) < .001 && Math.Abs(b.Y - detection.Y) < .001);
    }
}

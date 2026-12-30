using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using PixelFormat = VisionPlatform.Contracts.Images.PixelFormat;
using System.Windows.Controls.Primitives;
using VisionPlatform.Editor.Wpf.Workspace;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Graph;
using Microsoft.Win32;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Examples;
using VisionPlatform.Editor.Wpf.Devices;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using System.Text.Json;
using VisionPlatform.AI;
using VisionPlatform.AI.Deployment;
using VisionPlatform.Editor.Wpf.AI;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    public IEditorSession Session {get;}
    public WorkspaceViewModel Workspace {get;}
    public ExamplesViewModel Examples {get;private set;}=null!;
    public DevicesViewModel Devices {get;private set;}=null!;
    public DevicesPage DevicePage {get;private set;}=null!;
    private Calibration.CameraCalibrationWindow? _calibration;
    private readonly string? _workspaceStateDirectory;
    internal Calibration.CameraCalibrationWindow? ActiveCalibration => _calibration;
    public Task WorkspaceReady {get;}
    public AiWorkspacePage AiPage { get; private set; } = null!;
    private readonly AiWorkspaceClient _aiClient = new();
    private readonly AiServiceSettingsStore _aiSettingsStore;
    private bool _aiClosePrepared;
    private bool _closing,_closed;
    private readonly EditorWorkspaceLayoutStore _editorLayoutStore;
    private readonly UiLanguageStore _languageStore;
    private readonly Func<string?, string?> _chooseProjectSavePath;
    private bool _languageReady, _changingLanguage;
    public WorkspaceCommand SwitchLanguageCommand { get; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public string ProjectDisplayName
    {
        get => Session.ProjectPath is null && Session.ProjectName == "新建工程"
            ? UiText.Current["NewProject"] : Session.ProjectName;
        set
        {
            if (value != ProjectDisplayName) Session.ProjectName = value;
        }
    }
    private EditorWorkspaceLayout _editorLayout = new();
    private bool _layoutLoaded;
    private void FullText_Click(object sender, RoutedEventArgs e)
    {
        var text = Session.SelectedOutputInspection?.FullText;
        if (text is null) { Session.SetStatus("请选择本次执行的文本或OCR结果端口。"); return; }
        new Collections.TextDetailsWindow(text) { Owner = this }.ShowDialog();
    }
    public MainWindow(IEditorSession session) : this(session,null) { }
    public MainWindow(IEditorSession session,string? stateDirectory) : this(session, stateDirectory, null) { }
    internal MainWindow(IEditorSession session, string? stateDirectory, Func<string?, string?>? chooseProjectSavePath)
    {
        _chooseProjectSavePath = chooseProjectSavePath ?? ChooseProjectSavePath;
        _workspaceStateDirectory = stateDirectory;
        Session=session;Workspace=new(session,stateDirectory,ConfirmDiscard);
        _editorLayoutStore=new(stateDirectory);_aiSettingsStore=new(stateDirectory);
        _languageStore = new(stateDirectory);
        SwitchLanguageCommand = new(async _ => await ToggleLanguageAsync(), () => _languageReady && !_changingLanguage);
        InitializeComponent();DataContext=Session;
        WorkspacePages.SetupRequested += (_, _) => ShowSetup();
        WorkspacePages.GuideRequested += Guide_Click;
        WorkspacePages.PracticeRequested += Practice_Click;
        WorkspacePages.PackagesRequested += (_, _) => ShowProjectPackages();
        WorkspacePages.CalibrationRequested += (_, _) => ShowCalibration();
        InitializeShellCommands();
        CollectionsView.FocusRequested += roi => { Viewport.FocusRegion(roi); };
        InitializeResponsiveLayout();
        Workspace.OpenDialogAction=OpenProjectDialogAsync;
        GraphView.NodeInspectionRequested += (_, _) => ShowInspector(0);
        GraphView.OutputInspectionRequested += (_, _) => ShowInspector(Session.SelectedOutputs.Any(o => o.Value is VisionPlatform.Contracts.Collections.VisionCollection or VisionPlatform.Contracts.Collections.CollectionDisplayResult or VisionPlatform.Runtime.Execution.IterationTraceStore) ? 2 : 1);
        GraphView.StationOutputRequested += async (node, port) => await OpenDeliveryAsync(true, node, port);
        GraphView.RunRequested += async (_, mode) => await RunCurrentAsync(mode);
        var outputView = CollectionViewSource.GetDefaultView(Session.SelectedOutputs);
        if (outputView.CanGroup && outputView.GroupDescriptions.Count == 0) outputView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(OutputValueRow.Category)));
        Viewport.RoiChanged+=roi=>{try {Session.UpdateRoi(roi);}catch(Exception ex){Session.SetStatus(ex.Message);}};
        Closing+=OnClosing;
        Session.PropertyChanged+=SessionPropertyChanged;
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        RefreshProjectTitle();
        WorkspaceReady=InitializeWorkspaceAsync();
    }
    private async Task InitializeWorkspaceAsync()
    {
        try { UiText.Current.SetLanguage(await _languageStore.LoadAsync()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            UiText.Current.SetLanguage("zh-CN");
            Session.SetStatus(UiText.Current["LanguageLoadError"] + ex.Message);
        }
        _languageReady = true;
        SwitchLanguageCommand.Refresh();
        await Workspace.InitializeAsync();
        AiServiceSettings aiSettings;
        try { aiSettings = await _aiSettingsStore.LoadAsync(); }
        catch (Exception ex) { aiSettings = AiServiceSettings.Discover(); Session.SetStatus("AI 工作区设置未恢复：" + ex.Message); }
        // LoadAsync already uses the optional machine defaults on first use.
        // An explicitly connected workspace takes precedence on subsequent launches.
        AiPage = new AiWorkspacePage(Session, _aiClient, aiSettings);
        AiPage.ViewModel.LinkProjectAsync = selection =>
        {
            Session.SetAiProjectLink(new AiProjectLink(selection.ProjectId, selection.WorkspaceId, selection.DataHome));
            return Task.CompletedTask;
        };
        AiPage.ViewModel.ApplyModelAsync = ApplyAiModelAsync;
        AiPage.ViewModel.RestoreModelAsync = RestoreAiModelAsync;
        AiPage.ViewModel.SaveSettingsAsync = settings => _aiSettingsStore.SaveAsync(settings);
        WorkspacePages.SetAiPage(AiPage);
        await AiPage.InitializeAsync();
        Examples=new(Session,Workspace.Settings.ExamplesDirectory,()=>Workspace.Settings.DefaultProjectDirectory,ConfirmDiscard,()=>FitEditorViews());
        var examplesPage = new ExamplesPage {DataContext=Examples};
        examplesPage.AiStarterRequested += (_, _) => { Navigate(WorkspacePage.AI); AiPage.OpenStarterGuide(); };
        WorkspacePages.SetExamplesPage(examplesPage);
        Devices=new(Session,ConfigureCameraNode); Devices.ConfigureDeviceNode=ConfigureCameraDeviceNode;
        DevicePage=new DevicesPage {DataContext=Devices, CalibrationCapture = AddCalibrationCaptureAsync};
        if (_workspaceStateDirectory is not null)
            DevicePage.CaptureFolder = Path.Combine(_workspaceStateDirectory, "calibration-frames");
        DevicePage.BindSession(Session);
        WorkspacePages.SetDevicesPage(DevicePage);
        Workspace.PrepareOpenProject=Examples.CopyProjectPathAsync;
        Workspace.AdditionalTemplatePathCheck=path=>path.StartsWith(Path.GetFullPath(Examples.CatalogRoot).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        Workspace.ExamplesDirectoryChanged+=ExamplesDirectoryChanged;
        Examples.PropertyChanged+=ExamplesPropertyChanged;
        // Device discovery may load a vendor SDK and send network discovery packets.
        // The explicit device-page Refresh command owns that action, never application startup.
        try {await Examples.InitializeAsync();}catch(Exception ex){Session.SetStatus("示例目录未加载："+ex.Message);}
    }
    private Calibration.CameraCalibrationWindow CalibrationWindow()
    {
        if (_calibration is not null) return _calibration;
        var window = new Calibration.CameraCalibrationWindow { Owner = this };
        window.EyeToHand.UseDevicePose(() => DevicePage?.LatestRobotPose());
        window.Intrinsic.UseProject(Session);
        window.EyeToHand.UseProject(Session);
        if (Application.Current is null)
            window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/VisionStudio;component/Themes/LightBlue.xaml") });
        window.Closed += (_, _) => { if (ReferenceEquals(_calibration, window)) _calibration = null; };
        return _calibration = window;
    }

    private void ShowCalibration()
    {
        var window = CalibrationWindow();
        if (window.IsVisible) window.Activate(); else window.ShowDialog();
    }

    internal async Task ResumeCalibrationAsync(string path)
    {
        var document = await Task.Run(() => Algorithms.CameraCalibration.CalibrationTaskStore.Load(path));
        var window = CalibrationWindow();
        var task = window.SelectTask(document.Mode, offerProjectIntrinsics: false);
        if (!window.IsVisible) window.Show();
        await task.OpenTaskAsync(path);
        await task.DetectAsync();
    }

    private async Task<bool> AddCalibrationCaptureAsync(Algorithms.CameraCalibration.CalibrationTaskMode mode, string path,
        Algorithms.CameraCalibration.CalibrationCaptureSource source)
    {
        var window = CalibrationWindow();
        var task = window.SelectTask(mode, offerProjectIntrinsics: false);
        if (!window.IsVisible) window.Show();
        var added = await task.AddCapturedAsync(path, source);
        if (added && mode == Algorithms.CameraCalibration.CalibrationTaskMode.EyeToHand)
            task.OfferProjectIntrinsics();
        return added;
    }

    private async Task ToggleLanguageAsync()
    {
        _changingLanguage = true;
        SwitchLanguageCommand.Refresh();
        try
        {
            var next = UiText.Current.Language == "zh-CN" ? "en-US" : "zh-CN";
            await _languageStore.SaveAsync(next);
            UiText.Current.SetLanguage(next);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, UiText.Current["LanguageSaveError"] + ex.Message,
                UiText.Current["AppearanceAndLanguage"], MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _changingLanguage = false;
            SwitchLanguageCommand.Refresh();
        }
    }
    private void ExamplesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExamplesViewModel.CatalogStatus) && Examples.CatalogStatus is { } status)
            Workspace.ReportExamplesDirectory(status);
    }

    private async void ExamplesDirectoryChanged(object? sender,EventArgs e)
    {try {if(!_closed)await Examples.ReloadAsync(Workspace.Settings.ExamplesDirectory);}catch(Exception ex){Session.SetStatus(ex.Message);}}
    private void ConfigureCameraNode(string cameraId,CameraOpenOptions options)
    {
        if(Session.IsBusy)throw new InvalidOperationException("运行中，请先停止运行再配置相机节点。");
        using var edit=Session.BeginEdit("绑定文件夹相机");
        var node=Session.SelectedNode is {TypeId:"VirtualCamera"} selected?selected:Session.Nodes.FirstOrDefault(n=>n.TypeId=="VirtualCamera");
        if(node is null){Session.AddNode("VirtualCamera",60,60);node=Session.SelectedNode!;}
        Session.CommitParameters(node,JsonDefaults.Element(new VirtualCameraParameters {CameraId=cameraId,FolderPath=options.FolderPath,
            FrameRate=options.FrameRate,Loop=options.Loop,PixelFormat=options.PixelFormat}));
        var input=Session.Nodes.FirstOrDefault(n=>n.TypeId=="ImageInput");
        if(input is not null&&!Session.Connections.Any(c=>c.Target.Node==input&&c.Target.Name=="Image"))
        {
            if(!Session.TryConnect(node.Outputs.Single(p=>p.Name=="Image"),input.Inputs.Single(p=>p.Name=="Image"),out var reason))
                throw new InvalidOperationException("相机节点参数已写入，连接ImageInput失败："+reason);
        }
        Session.SelectedNode=node;FitEditorViews();
        Session.SetStatus("相机配置已写入正式节点参数；运行流程将采集下一帧，预览帧不会冒充新检测。");
    }

    private void ConfigureCameraDeviceNode(string cameraId,string providerId,string deviceId,CameraOpenOptions options)
    {
        if(providerId==VisionPlatform.Acquisition.VirtualCameraProvider.Id){ConfigureCameraNode(cameraId,options);return;}
        if(Session.IsBusy)throw new InvalidOperationException("请先停止运行再绑定相机节点。");
        using var edit=Session.BeginEdit("绑定相机设备");
        var node=Session.SelectedNode is {TypeId:"CameraInput"} selected?selected:Session.Nodes.FirstOrDefault(n=>n.TypeId=="CameraInput");
        if(node is null){Session.AddNode("CameraInput",60,60);node=Session.SelectedNode!;}
        Session.CommitParameters(node,JsonDefaults.Element(new CameraInputParameters{CameraId=cameraId,ProviderId=providerId,DeviceId=deviceId,Options=options}));
        var input=Session.Nodes.FirstOrDefault(n=>n.TypeId=="ImageInput");
        if(input is not null&&!Session.Connections.Any(c=>c.Target.Node==input&&c.Target.Name=="Image"))
            if(!Session.TryConnect(node.Outputs.Single(p=>p.Name=="Image"),input.Inputs.Single(p=>p.Name=="Image"),out var reason))
                throw new InvalidOperationException("设备参数已写入；连接图像输入失败："+reason);
        Session.SelectedNode=node;FitEditorViews();Session.SetStatus("设备已绑定到工程节点；请连接检测流程并保存。绑定不会采集或发送数据。");
    }

    public void Navigate(WorkspacePage page)=>Workspace.CurrentPage=page;
    public async Task OpenProjectAsync(string path,bool discardChanges=false)
    {
        await WorkspaceReady;
        if (Path.GetExtension(path).Equals(".vspkg", StringComparison.OrdinalIgnoreCase))
        {
            if (CreatePackageWindow() is { } packages) await packages.PreflightAsync(path);
            return;
        }
        if(discardChanges)
        {
            var full=Path.GetFullPath(path);
            if(Workspace.IsExamplePath(full))full=await Examples.CopyProjectPathAsync(full);
            await Session.OpenAsync(full);
            if (!string.Equals(Session.ProjectPath, full, StringComparison.OrdinalIgnoreCase)) return;
            await Workspace.RememberProjectAsync(full,Session.ProjectName);Navigate(WorkspacePage.Editor);
        }
        else await Workspace.OpenProjectAsync(path);
        if (Workspace.CurrentPage != WorkspacePage.Editor) return;
        FitEditorViews();
        GraphView.FocusAfterMenuEdit();
    }
    private void LanguageChanged(object? sender, PropertyChangedEventArgs e) => RefreshProjectTitle();
    private void SessionPropertyChanged(object? sender,PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IEditorSession.ProjectName) or nameof(IEditorSession.ProjectPath) or nameof(IEditorSession.HasChanges))
            RefreshProjectTitle();
        if (e.PropertyName == nameof(IEditorSession.IsBusy)) CommandManager.InvalidateRequerySuggested();
    }
    private void RefreshProjectTitle()
    {
        Title = $"{ProjectDisplayName}{(Session.HasChanges ? " *" : "")} · {UiText.Current["ProductBrand"]}";
        PropertyChanged?.Invoke(this, new(nameof(ProjectDisplayName)));
    }
    private async Task Execute(Func<Task> action)
    {try {await action();}catch(Exception ex){Session.SetStatus(ex.Message);}}
    private async void New_Click(object sender,RoutedEventArgs e) {await Execute(Workspace.NewProjectAsync);if(Workspace.CurrentPage==WorkspacePage.Editor)FitEditorViews();}
    private async void Open_Click(object sender,RoutedEventArgs e)=>await Execute(OpenProjectDialogAsync);
    private async Task OpenProjectDialogAsync()
    {
        var dialog=new OpenFileDialog {Title=UiText.Current["OpenProject"],Filter=UiText.Current["OpenProjectFileFilter"],CheckFileExists=true,InitialDirectory=Directory.Exists(Workspace.Settings.DefaultProjectDirectory)?Workspace.Settings.DefaultProjectDirectory:null};
        if(dialog.ShowDialog(this)==true)await OpenProjectAsync(dialog.FileName);
    }
    private async void Save_Click(object sender,RoutedEventArgs e)=>await SaveProject(false);
    private async void SaveAs_Click(object sender,RoutedEventArgs e)=>await SaveProject(true);
    private bool PrepareOperatorParameters()
    {
        if (ParametersView.ApplyPendingChanges()) return true;
        Navigate(WorkspacePage.Editor);
        ShowInspector(0);
        return false;
    }

    private async Task<bool> SaveProject(bool choosePath, bool prepareAi = true)
    {
        if (!PrepareOperatorParameters()) return false;
        string? path=Session.ProjectPath;
        if(choosePath||path is null||Workspace.IsTemplateProject||VisionPlatform.Plugins.Deployment.RecipeChannel.IsManagedPath(path))
        {
            path = _chooseProjectSavePath(path);
            if (path is null) return false;
        }
        if (VisionPlatform.Plugins.Deployment.RecipeChannel.IsManagedPath(path))
        {
            Session.SetStatus(UiText.Current["RecipeProtected"]);
            return false;
        }
        if(Workspace.IsExamplePath(path)){Session.SetStatus("内置示例是只读模板，请保存到默认工程目录或其他用户目录。");return false;}
        var firstSave = !File.Exists(path);
        try { await Session.SaveAsync(path); }
        catch (Exception ex) { Session.SetStatus(ex.Message); return false; }
        var generation = Session.ProjectGeneration;
        var savedPath = Session.ProjectPath;
        if (prepareAi && firstSave && savedPath is not null) await PrepareLocalAiAsync(savedPath, automatic: true);
        if (Session.ProjectGeneration != generation || Session.ProjectPath != savedPath) return false;
        try { await Workspace.RememberProjectAsync(path, Session.ProjectName); }
        catch (Exception ex) { Session.SetStatus("工程已保存，最近工程记录未保存：" + ex.Message); }
        return true;
    }
    private string? ChooseProjectSavePath(string? path)
    {
        var dialog = new SaveFileDialog { Title = UiText.Current["ProjectJsonSaveTitle"], Filter = UiText.Current["ProjectFileFilter"],
            DefaultExt = ".json", FileName = Path.GetFileName(path) is { Length: > 0 } name ? name : "inspection.json" };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }
    private async void Import_Click(object sender,RoutedEventArgs e)
    {
        var sources = Session.Nodes.Where(n => n.TypeId == "ImageInput").ToArray();
        var input = Session.SelectedNode is { TypeId: "ImageInput" } selected ? selected : sources.FirstOrDefault();
        if (sources.Length > 1 && Session.SelectedNode != input)
        {
            Session.SetStatus("有多个图像输入，请先选中需要换图的输入节点。");
            return;
        }
        var dialog=new OpenFileDialog {Title=UiText.Current["ImportImage"],Filter=UiText.Current["ImageFileFilter"]};
        if(dialog.ShowDialog(this)!=true)return;
        var text=(ImportFormat.SelectedItem as ComboBoxItem)?.Tag as string;
        if (text == "Auto" && input is { } node)
        {
            var previous = node.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options) ?? new();
            await Execute(() => Session.SelectImageFileAsync(node,
                JsonDefaults.Element(previous with { Path = dialog.FileName, PixelFormat = null })));
            return;
        }
        PixelFormat? format=Enum.TryParse<PixelFormat>(text,out var parsed) ? parsed : null;
        await Execute(()=>Session.ImportImageAsync(dialog.FileName,format));
    }
    private async void Demo_Click(object sender,RoutedEventArgs e)
    {
        if(!await ConfirmDiscard())return;
        var directory = Workspace.Settings.DefaultProjectDirectory;
        if (Workspace.IsExamplePath(Path.Combine(directory, "flow-b.json")))
        {
            Session.SetStatus("示例工程副本不能写入只读示例目录，请更改默认工程目录。");
            return;
        }
        await Execute(async () =>
        {
            await Session.CreateDemoAsync(directory);
            FitEditorViews();
        });
    }
    private async void Run_Click(object sender,RoutedEventArgs e) => await RunCurrentAsync(EditorRunMode.All);
    private async void Single_Click(object sender,RoutedEventArgs e) => await RunCurrentAsync(EditorRunMode.Single);
    private async void Prefix_Click(object sender,RoutedEventArgs e) => await RunCurrentAsync(EditorRunMode.ToSelected);
    private void Cancel_Click(object sender,RoutedEventArgs e)=>Session.Cancel();
    private void CompleteDecisionBranch_Click(object sender, RoutedEventArgs e)
    {
        if (Session is not EditorSession editor || Session.IsBusy || !PrepareOperatorParameters()) return;
        try { editor.CompleteDecisionBranch(); FitEditorViews(); GraphView.FocusAfterMenuEdit(); }
        catch (Exception ex) { Session.SetStatus(ex.Message); }
    }
    private void BindRoi_Click(object sender, RoutedEventArgs e)
    {
        try { Session.BindRoiToSelectedNode(); GraphView.FocusAfterMenuEdit(); }
        catch (Exception ex) { Session.SetStatus(ex.Message); }
    }
    private async void Teach_Click(object sender,RoutedEventArgs e)=>await Execute(Session.TeachTemplateAsync);
    private void ResultSelection_Changed(object sender,SelectionChangedEventArgs e)
    {if((sender as DataGrid)?.SelectedItem is NodeResultRow result)Session.SelectedNode=Session.Nodes.FirstOrDefault(n=>n.NodeId==result.NodeId);}
    private void OutputSelection_Changed(object sender,SelectionChangedEventArgs e)
    {if((sender as ListBox)?.SelectedItem is OutputValueRow output)Session.SelectOutput(output);}
    private async Task<bool> ConfirmDiscard()
    {
        if (!Session.HasChanges && !ParametersView.HasAnyUnappliedDraft) return true;
        var message = UiText.Current["SaveUnsavedChanges"];
        var result=MessageBox.Show(this,message,UiText.Current["SaveProjectDialog"],MessageBoxButton.YesNoCancel,MessageBoxImage.Question);
        return result==MessageBoxResult.No || result==MessageBoxResult.Yes && await SaveProject(false);
    }
    private async void OnClosing(object? sender,CancelEventArgs e)
    {
        if(_closed)return;e.Cancel=true;if(_closing)return;_closing=true;
        try
        {
            if (_calibration is { HasWork: true } &&
                MessageBox.Show(this, UiText.Current["CalExitWorkingBatch"], UiText.Current["VisualCalibration"],
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            { _closing = false; return; }
            if(!await ConfirmDiscard()){_closing=false;return;}
            await CloseEditorAsync(true);
        }
        catch(Exception ex)
        {
            _closing=false;
            Session.SetStatus("尚未关闭："+ex.Message);
            MessageBox.Show(this, ex.Message, "任务尚未安全结束", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    public async Task CloseEditorAsync(bool discardChanges=false)
    {
        if(_closed)return;
        if(!discardChanges&&!await ConfirmDiscard())return;
        if (AiPage is not null && !_aiClosePrepared)
        {
            if (!await AiPage.PrepareCloseAsync(ConfirmAiCloseAsync)) { _closing = false; return; }
            _aiClosePrepared = true;
        }
        try
        {
            try {await WorkspaceReady;await Devices.StopAsync();await Examples.StopAsync();await SaveEditorLayoutAsync();await Workspace.FlushAsync();}
            finally {await Session.CloseAsync();}
        }
        finally
        {
            Session.PropertyChanged-=SessionPropertyChanged;
            PropertyChangedEventManager.RemoveHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
            Devices?.Dispose(); if(DevicePage is not null)await DevicePage.CloseAsync();
            if (_calibration is { } window) await window.CloseWorkbenchAsync();
            if (AiPage is not null) await AiPage.DisposeAsync();
            await _aiClient.DisposeAsync();
            Examples?.Dispose();
            if (Examples is not null) Examples.PropertyChanged-=ExamplesPropertyChanged;
            Workspace.ExamplesDirectoryChanged-=ExamplesDirectoryChanged;Workspace.PropertyChanged-=WorkspaceLayoutChanged;Workspace.Dispose();
            ParametersView.Session=null;GraphView.Dispose();
            Viewport.Dispose();await Viewport.DrainAsync();
            Session.Dispose();_closed=true;_closing=false;
            // Closing can complete synchronously. Queue the final Close so the initial Closing event
            // has returned before WPF receives another close request.
            await Dispatcher.InvokeAsync(Close,System.Windows.Threading.DispatcherPriority.Normal);
        }
    }

    private void InitializeShellCommands()
    {
        Bind(StudioCommands.New,async()=>{await Workspace.NewProjectAsync();if(Workspace.CurrentPage==WorkspacePage.Editor)FitEditorViews();});
        Bind(StudioCommands.Open,OpenProjectDialogAsync);
        Bind(StudioCommands.Save,async()=>{await SaveProject(false);});
        Bind(StudioCommands.SaveAs,async()=>{await SaveProject(true);});
        Bind(StudioCommands.Run,()=>RunCurrentAsync(EditorRunMode.All));
        Bind(StudioCommands.RunSingle,()=>RunCurrentAsync(EditorRunMode.Single),()=>Session.SelectedNode is {Specification.IsEnabled:true});
        Bind(StudioCommands.RunTo,()=>RunCurrentAsync(EditorRunMode.ToSelected),()=>Session.SelectedNode is {Specification.IsEnabled:true});
        Bind(StudioCommands.Cancel,()=>{Session.Cancel();return Task.CompletedTask;},()=>Session.IsBusy,allowBusy:true);
        void Bind(RoutedUICommand command,Func<Task> action,Func<bool>? available=null,bool allowBusy=false)
        {
            CommandBindings.Add(new CommandBinding(command,async(_,e)=>{e.Handled=true;await Execute(action);},(_,e)=>
            {e.CanExecute=!_closed&&(allowBusy||!Session.IsBusy)&&(available?.Invoke()??true);e.Handled=true;}));
        }
    }
    private async Task RunCurrentAsync(EditorRunMode mode)
    {
        if (!PrepareOperatorParameters()) return;
        try
        {
            await WorkspaceReady;
            await Devices.StopAsync();
            await Session.RunAsync(mode);
        }
        catch (VisionPlatform.Runtime.Graph.GraphValidationException ex)
        {
            Navigate(WorkspacePage.Editor);
            var problem = ex.Errors.FirstOrDefault() ?? ex.Message;
            var node = Session.Nodes.FirstOrDefault(n => problem.Contains($"'{n.NodeId}.", StringComparison.Ordinal) ||
                problem.Contains($"'{n.NodeId}'", StringComparison.Ordinal) || problem.Contains($"({n.NodeId})", StringComparison.Ordinal));
            if (node != null)
            {
                GraphView.FocusNode(node);
                var port = node.Inputs.FirstOrDefault(p => problem.Contains($"'{node.NodeId}.{p.Name}'", StringComparison.Ordinal));
                if (port != null)
                {
                    var example = Session.Nodes.Where(n => n.IsEnabled && n != node && n.TypeId is "ImageInput" or "GenerateImage")
                        .SelectMany(n => n.Outputs).FirstOrDefault(o => NodePorts.Compatible(o.Definition, port.Definition));
                    var message = string.Format(UiText.Current["MissingPortHint"], node.Name, port.Name);
                    if (example != null) message += " " + string.Format(UiText.Current["DragPortHint"], example.Node.Name, example.Name, port.Name);
                    node.ErrorMessage = message + " · " + problem;
                    Session.SetStatus(message);
                    return;
                }
                node.ErrorMessage = problem;
            }
            Session.SetStatus(problem);
            return;
        }
        catch (Exception ex) { Session.SetStatus(ex.Message); }
        Navigate(WorkspacePage.Editor);ShowInspector(1);
        if (Session.Results.FirstOrDefault(r => r.Status == "Failed") is { } failure &&
            Session.Nodes.FirstOrDefault(n => n.NodeId == failure.NodeId) is { } failed) GraphView.FocusNode(failed);
    }
    public static bool IsTextEditing(DependencyObject? target) => GraphEditorView.IsTextEditingFocus(target);
    public void FitEditorViews()
    {
        Navigate(WorkspacePage.Editor);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,new Action(()=>{GraphView.FitToContent();Viewport.FitToWindow();}));
    }
}


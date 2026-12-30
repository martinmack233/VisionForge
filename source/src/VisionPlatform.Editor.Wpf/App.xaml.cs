using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Plugins.Builtin;

namespace VisionPlatform.Editor.Wpf;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        // A customer bundle must never fall through to the editor, setup wizard, or command-line workers.
        if (StandaloneRuntime.IsCustomerHost(AppContext.BaseDirectory, Environment.ProcessPath))
        {
            base.OnStartup(e);
            ShowStandalone();
            return;
        }
        if (e.Args is [AI.ReplayWorker.Switch])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Task.Run(AI.ReplayWorker.RunAsync));
            return;
        }
        base.OnStartup(e);
        var machineIndex = Array.IndexOf(e.Args, "--machine-config");
        if (machineIndex >= 0 && machineIndex + 1 < e.Args.Length) Environment.SetEnvironmentVariable("VISIONSTUDIO_MACHINE_CONFIG", System.IO.Path.GetFullPath(e.Args[machineIndex + 1]));
        var stateIndex=Array.IndexOf(e.Args,"--workspace-state");
        var stateDirectory=stateIndex>=0&&stateIndex+1<e.Args.Length?System.IO.Path.GetFullPath(e.Args[stateIndex+1]):null;
        WorkspaceSettings settings=new();string? settingsError=null;
        try {settings=(await new WorkspaceStateStore(stateDirectory).LoadAsync()).Settings;}catch(Exception ex){settingsError=ex.Message;}
        var session=new EditorSession(BuiltinRegistration.CreateRegistry(),settings.ResultImageBudgetMiB*1048576L);
        var window=new MainWindow(session,stateDirectory);MainWindow=window;window.Show();
        try
        {
            var index=Array.IndexOf(e.Args,"--project");
            await window.WorkspaceReady;
            if(index>=0 && index+1<e.Args.Length)await window.OpenProjectAsync(System.IO.Path.GetFullPath(e.Args[index+1]));
            else {await session.NewAsync();window.Navigate(WorkspacePage.Dashboard);}
            if(settingsError is not null)session.SetStatus("使用默认工作区设置："+settingsError);
            var calibrationIndex = Array.IndexOf(e.Args, "--calibration-task");
            if (calibrationIndex >= 0 && calibrationIndex + 1 < e.Args.Length)
                await window.ResumeCalibrationAsync(System.IO.Path.GetFullPath(e.Args[calibrationIndex + 1]));
            else window.ShowFirstSetupIfNeeded();
        }
        catch(Exception ex){session.SetStatus(ex.Message);}
    }

    private void ShowStandalone()
    {
        try
        {
            var runtime = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            var root = Directory.GetParent(runtime)!.FullName;
            var language = File.ReadAllText(Path.Combine(runtime, StandaloneRuntime.LanguageFile)).Trim();
            UiText.Current.SetLanguage(language == "en-US" ? "en-US" : "zh-CN");
            var project = Path.Combine(root, "Project", "project.json");
            if (!File.Exists(project)) throw new FileNotFoundException(UiText.Current["StandaloneMissingProject"]);
            // Resolve native dependencies from the exported runtime even when the working directory is unrelated.
            foreach (var name in StandaloneRuntime.CrtLibraries) NativeLibrary.Load(Path.Combine(runtime, name));
            MainWindow = new StandaloneRunWindow(project);
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(UiText.Current["StandaloneStartFailed"] + Environment.NewLine + ex.Message,
                UiText.Current["RunWindowTitle"], MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Plugins.Deployment;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal partial class RecipeWindow : Window
{
    private readonly ProjectDocument _project;
    private readonly string _path, _preference;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly CancellationTokenSource _closed = new();
    private RecipeChannel? _channel;
    private ChannelState? _state;
    private string? _sidecar;
    private bool _refreshing, _busy;
    private string? _notice, _recipeError;

    private static string L(string key) => UiText.Current[key];
    private static string Short(string? revision) => revision == null ? "—" :
        revision == RecipeChannel.Factory ? L("RecipeFactory") : revision[..Math.Min(12, revision.Length)];

    public RecipeWindow(ProjectDocument project, string path, string settings)
    {
        InitializeComponent();
        _project = project;
        _path = Path.GetFullPath(path);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        _preference = Path.Combine(settings, "recipe-targets", key + ".txt");
        Draft.Text = project.ProjectName;
        Draft.ToolTip = path;
        Loaded += async (_, _) => await ConnectAsync(null);
        _timer.Tick += async (_, _) => await RefreshAsync();
        Closed += (_, _) => { _timer.Stop(); _closed.Cancel(); };
    }

    internal static string? Suggest(string path)
    {
        var parent = Directory.GetParent(path);
        return parent?.Parent?.Name == "调试" && parent.Parent.Parent is { } kit
            ? Path.Combine(kit.FullName, "后端", parent.Name) : null;
    }

    private async Task ConnectAsync(string? selected)
    {
        _timer.Stop();
        _busy = true;
        _channel = null;
        ShowThresholds(null);
        _recipeError = null;
        _state = null;
        _notice = null;
        Versions.Text = Inputs.Text = Profile.Text = Folder.Text = "";
        Message.Text = L("RecipeBrowseHint");
        EnableActions();
        try
        {
            var root = selected ?? (File.Exists(_preference) ? File.ReadAllText(_preference) : Suggest(_path));
            if (root == null) return;
            Folder.ToolTip = Folder.Text = root;
            var channel = await Task.Run(() => new RecipeChannel(root));
            if (_closed.IsCancellationRequested) return;
            if (channel.Target.ProjectId != _project.ProjectId || channel.Contains(_path))
                throw new InvalidDataException(L("RecipeMismatch"));
            _sidecar = channel.Target.Profile == RecipeChannel.Panel ?
                Path.Combine(Path.GetDirectoryName(_path)!, "panel-v1.json") : null;
            if (_sidecar != null)
            {
                try
                {
                    var draft = await Task.Run(() => new VisionPlatform.Plugins.Deployment.Panel.PanelDraft(_sidecar));
                    if (_closed.IsCancellationRequested) return;
                    ShowThresholds(draft);
                }
                catch (Exception ex) { _recipeError = L("RecipeMissing") + "  " + ex.Message; }
            }
            if (selected != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_preference)!);
                File.WriteAllText(_preference, channel.Root);
            }
            _channel = channel;
        }
        catch (Exception ex) { Message.Text = L("RecipeBrowseHint") + "  " + ex.Message; }
        finally { _busy = false; EnableActions(); }
        if (_channel == null || _closed.IsCancellationRequested) return;
        await RefreshAsync();
        if (!_closed.IsCancellationRequested) _timer.Start();
    }

    private void EnableActions()
    {
        Choose.IsEnabled = !_busy;
        PanelOptions.IsEnabled = !_busy && _state is { Pending: null };
        Publish.IsEnabled = !_busy && _state is { Pending: null } && (_sidecar == null || _draft != null && File.Exists(_sidecar));
        Rollback.IsEnabled = !_busy && _state is { Pending: null, Previous: not null };
        UndoPending.IsEnabled = !_busy && _state?.Pending != null;
    }

    private async Task RefreshAsync()
    {
        if (_busy || _refreshing || _channel is not { } channel) return;
        _refreshing = true;
        var before = _state;
        try
        {
            var (state, online) = await Task.Run(() => (channel.State(), channel.WorkerRunning()));
            if (_closed.IsCancellationRequested || _busy || channel != _channel || before != _state) return;
            if (before != state)
            {
                _notice = before?.Pending is { } p0 && p0.Revision == state.Active && state.Pending == null
                    ? string.Format(L("RecipeActivated"), Short(state.Active)) : null;
            }
            _state = state;
            Profile.Text = channel.Target.Profile + "   ·   " + L(online ? "RecipeOnline" : "RecipeOffline");
            Versions.Text = string.Format(L("RecipeVersions"), Short(state.Active), Short(state.Previous));
            Inputs.Text = _recipeError ?? L(_sidecar == null ? "RecipeFilm" : File.Exists(_sidecar) ? "RecipePanel" : "RecipeMissing");
            Inputs.ToolTip = _sidecar;
            Message.Text = _notice ?? (state.Pending is { } p ?
                string.Format(L(online ? "RecipeChecking" : "RecipeQueued"), Short(p.Revision)) :
                state.Error != null ? L("RecipeFailed") + "  " + state.Error :
                L(state.Changed == null ? "RecipeReady" : "RecipeSettled"));
            Message.ToolTip = state.Active;
        }
        catch (Exception ex)
        {
            if (!_busy && channel == _channel) { _state = null; Message.Text = ex.Message; }
        }
        finally { _refreshing = false; EnableActions(); }
    }

    private async Task RequestAsync(Func<RecipeChannel, long, Task<ChannelState>> action)
    {
        if (_busy || _channel == null || _state == null) return;
        _busy = true;
        _timer.Stop();
        EnableActions();
        var generation = _state.Generation;
        var channel = _channel;
        try
        {
            Message.Text = L("RecipeVerifying");
            Message.BringIntoView();
            var next = await Task.Run(() => action(channel, generation));
            bool switching = next.Pending != null && channel.Target.Profile == RecipeChannel.Panel;
            if (switching)
            {
                _state = next;
                Message.Text = string.Format(L("RecipeChecking"), Short(next.Pending!.Revision));
                next = await Task.Run(() => channel.ConfirmPanelAsync(next, _closed.Token));
            }
            _notice = next.Generation == generation ? L("RecipeSame") : null;
            if (switching) _notice = string.Format(L("RecipeActivated"), Short(next.Active));
            else if (next.Pending == null && next.Generation != generation) _notice = L("RecipeCanceled");
            _state = next;
        }
        catch (Exception ex) { _notice = ex.Message; }
        finally
        {
            _busy = false;
            if (!_closed.IsCancellationRequested) { await RefreshAsync(); if (!_closed.IsCancellationRequested) _timer.Start(); }
        }
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = L("RecipeBrowseHint") };
        if (dialog.ShowDialog(this) == true) await ConnectAsync(dialog.FolderName);
    }
    private async void Publish_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var edits = ReadThresholds();
            var draft = _draft;
            await RequestAsync((c, g) =>
            {
                draft?.Save(edits,_closed.Token);
                return c.PublishAsync(_project, g, _sidecar, _closed.Token);
            });
        }
        catch (Exception ex) { Message.Text = _notice = ex.Message; Message.BringIntoView(); }
    }
    private async void Cancel_Click(object sender, RoutedEventArgs e) => await RequestAsync((c, g) => Task.FromResult(c.Cancel(g)));
    private async void Rollback_Click(object sender, RoutedEventArgs e) => await RequestAsync((c, g) =>
    {
        if (c.Target.Profile == RecipeChannel.Panel) c.VerifyPanelRuntime();
        return Task.FromResult(c.Rollback(g));
    });
}

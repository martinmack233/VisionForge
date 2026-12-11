using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VisionPlatform.Communication.Ros2;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Devices;

/// <summary>Configuration and live inspection for one explicit gateway session.</summary>
public sealed class Ros2RobotPage : UserControl
{
    private readonly Ros2RobotSession _session = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 8) };
    private readonly TextBox _result = new() { IsReadOnly = true, FontFamily = new("Consolas"), TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 120 };
    private readonly CheckBox _simulation = new() { Margin = new(0, 12, 0, 0) };
    private readonly WrapPanel _configuration = new();
    private readonly Dictionary<string, TextBox> _fields = new(StringComparer.Ordinal);
    private readonly Button _connect, _disconnect, _read, _wait;
    private RobotState? _lastState;
    private DeviceMessage _message = new("DeviceDisconnected");
    private bool _busy, _closed;
    private int _generation;

    public Ros2RobotPage()
    {
        SetResourceReference(BackgroundProperty, "StudioBackground");
        SetResourceReference(ForegroundProperty, "StudioForeground");
        var root = new DockPanel { Margin = new(16) };
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top); root.Children.Add(_result);
        var title = new TextBlock { FontSize = 22, FontWeight = FontWeights.SemiBold };
        title.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("Ros2PageTitle"));
        top.Children.Add(title);
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 8) };
        description.SetBinding(TextBlock.TextProperty, UiText.LabelBinding("Ros2PageDescription"));
        top.Children.Add(description);

        var configuration = new StackPanel(); configuration.Children.Add(_configuration); configuration.Children.Add(_simulation);
        top.Children.Add(new ScrollViewer { Content = configuration, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 184 });
        var defaults = new Ros2RobotOptions();
        Field("Host", defaults.Host);
        Field("Port", defaults.Port.ToString(CultureInfo.InvariantCulture));
        Field("Namespace", defaults.Namespace);
        Field("JointTopic", defaults.JointTopic);
        Field("BaseFrame", defaults.BaseFrame);
        Field("ToolFrame", defaults.ToolFrame);
        Field("Timeout", defaults.TimeoutMilliseconds.ToString(CultureInfo.InvariantCulture));
        Field("Wait", "1000");
        _simulation.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("Ros2SimulationOnly"));
        AutomationProperties.SetAutomationId(_simulation, "Ros2Simulation");

        var actions = new WrapPanel { Margin = new(0, 12, 0, 0) }; top.Children.Add(actions);
        _connect = Button(actions, "Ros2Connect", async () =>
        {
            var options = Options();
            var errors = options.Validate();
            if (errors.Count > 0) return new("Ros2InvalidConfiguration", new DeviceDiagnostic(errors));
            await _session.ConnectAsync(options);
            return new("Ros2Connected");
        });
        _connect.SetResourceReference(StyleProperty, "StudioPrimaryButton");
        _disconnect = new() { Margin = new(0, 0, 6, 0) };
        _disconnect.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("Ros2Disconnect"));
        AutomationProperties.SetAutomationId(_disconnect, "Ros2Disconnect");
        _disconnect.Click += (_, _) => Disconnect(); actions.Children.Add(_disconnect);
        _read = Button(actions, "Ros2Read", async () => Present(await _session.ReadStateAsync()));
        _wait = Button(actions, "Ros2Wait", async () => Present(await _session.WaitStateAsync(_lastState, Number("Wait"))));
        top.Children.Add(_status);
        AutomationProperties.SetAutomationId(_result, "Ros2StateResult");
        AutomationProperties.SetAutomationId(_status, "Ros2StateStatus");
        _result.SetBinding(ToolTipProperty, UiText.LabelBinding("Ros2ResultHint"));
        var panel = new Border { Child = root };
        panel.SetResourceReference(Border.BackgroundProperty, "StudioBackground");
        Content = panel;
        _status.Text = _message.ToString();
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        UpdateButtons();

    }

    private void Field(string id, string value)
    {
        var group = new StackPanel { Width = 185, Margin = new(0, 0, 8, 7) };
        var box = new TextBox { Text = value, Margin = new(0, 3, 0, 0) };
        AutomationProperties.SetAutomationId(box, "Ros2" + id);
        var label = new Label { Target = box, Padding = new(0) };
        label.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding("Ros2Field" + id));
        group.Children.Add(label); group.Children.Add(box);
        _configuration.Children.Add(group); _fields.Add(id, box);
    }

    private Button Button(Panel panel, string id, Func<Task<DeviceMessage>> operation)
    {
        var button = new Button { Margin = new(0, 0, 6, 0) };
        button.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding(id));
        AutomationProperties.SetAutomationId(button, id);
        button.Click += async (_, _) => await RunAsync(operation);
        panel.Children.Add(button);
        return button;
    }

    private int Number(string field) => int.TryParse(_fields[field].Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        ? value : throw DeviceMessage.InvalidInput("Ros2IntegerRequired", new DeviceMessage("Ros2Field" + field));

    private Ros2RobotOptions Options() => new()
    {
        Host = _fields["Host"].Text.Trim(), Port = Number("Port"), Namespace = _fields["Namespace"].Text.Trim(),
        JointTopic = _fields["JointTopic"].Text.Trim(), BaseFrame = _fields["BaseFrame"].Text.Trim(),
        ToolFrame = _fields["ToolFrame"].Text.Trim(), TimeoutMilliseconds = Number("Timeout"), Simulation = _simulation.IsChecked == true
    };

    private DeviceMessage Present(RobotState state)
    {
        if (_closed || !_session.IsConnected) return new("DeviceDisconnected");
        _lastState = state;
        _result.Text = JsonSerializer.Serialize(state, JsonDefaults.Options);
        var mode = new DeviceMessage(state.Mode == "simulation" ? "Ros2ModeSimulation" : "Ros2ModeReadOnly");
        var availability = new DeviceMessage(state.WaitExpired ? "Ros2NoNewState" : state.Available ? "Ros2StateAvailable" : "Ros2StateUnavailable");
        return new("Ros2Readout", mode, availability);
    }

    private async Task RunAsync(Func<Task<DeviceMessage>> operation)
    {
        if (_busy || _closed) return;
        _busy = true;
        var generation = ++_generation;
        SetStatus(new("Ros2Pending")); UpdateButtons();
        try
        {
            var message = await operation();
            if (!_closed && generation == _generation) SetStatus(message);
        }
        catch (Exception ex)
        {
            if (!_closed && generation == _generation)
            {
                if (!_session.IsConnected) { _lastState = null; _result.Clear(); }
                SetStatus(new("Ros2RequestFailed", new DeviceDiagnostic(ex)));
            }
        }
        finally { _busy = false; if (!_closed) UpdateButtons(); }
    }

    private void SetStatus(DeviceMessage message)
    {
        _message = message;
        _status.Text = _message.ToString();
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e) => _status.Text = _message.ToString();

    internal void Disconnect()
    {
        ++_generation;
        _session.Disconnect(); _lastState = null; _result.Clear();
        SetStatus(new("DeviceDisconnected")); UpdateButtons();
    }

    internal async Task CloseAsync()
    {
        if (_closed) return;
        _closed = true;
        PropertyChangedEventManager.RemoveHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        Disconnect();
        await _session.DisposeAsync();
    }

    internal CalibrationManualPose? ReadPoseForCalibration()
    {
        if (_closed || !_session.IsConnected || _lastState is not { ToolPose: { Valid: true, Position: { } p, Rotation: { } q } tool } state)
            return null;
        var norm = Math.Sqrt(q.X*q.X + q.Y*q.Y + q.Z*q.Z + q.W*q.W);
        if (!double.IsFinite(norm) || Math.Abs(norm - 1) > .001) return null;
        var x = q.X/norm; var y = q.Y/norm; var z = q.Z/norm; var w = q.W/norm;
        double[][] rows = [
            [1-2*(y*y+z*z), 2*(x*y-z*w), 2*(x*z+y*w), p.X],
            [2*(x*y+z*w), 1-2*(x*x+z*z), 2*(y*z-x*w), p.Y],
            [2*(x*z-y*w), 2*(y*z+x*w), 1-2*(x*x+y*y), p.Z],
            [0,0,0,1]];
        var source = $"ROS 2 TF {tool.BaseFrame}_T_{tool.ToolFrame} / {state.Mode} / {state.Revision}";
        if (tool.SourceTime is { } t) source += $" / source clock {t.Clock} {t.Seconds}.{t.Nanoseconds:D9}";
        return new(RigidCalibrationPose.Read(rows).Rows(), source, tool.ReceivedUtc, "ros2_tf", false, tool.BaseFrame, tool.ToolFrame);
    }

    private void UpdateButtons()
    {
        var connected = _session.IsConnected;
        _simulation.IsEnabled = _connect.IsEnabled = !connected && !_busy;
        foreach (var field in _fields) field.Value.IsEnabled = field.Key == "Wait" ? !_busy : !connected && !_busy;
        _read.IsEnabled = _wait.IsEnabled = connected && !_busy;
        _disconnect.IsEnabled = connected || _busy;
    }
}

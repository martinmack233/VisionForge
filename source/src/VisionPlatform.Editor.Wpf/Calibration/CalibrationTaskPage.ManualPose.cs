using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private void EnterManualPose(Sample sample, RobotPoseConvention convention, string? liveIssue = null)
    {
        var previous = sample.ManualPose is { } pose && ManualFramesMatch(pose, convention) && ManualToolMatches(pose, convention) ? pose : null;
        var existing = previous?.CartesianInput;
        var format = existing ?? _lastManualPoseFormat ??
            _samples.Select(row => row.ManualPose?.CartesianInput).LastOrDefault(input => input is not null);
        var panel = new StackPanel { Margin = new(16) };
        panel.Children.Add(new TextBlock
        {
            Text = T("CalManualPoseContext", sample.Name, convention.BaseFrame, T("CalEnd" + convention.EndKind), convention.EndFrame),
            TextWrapping = TextWrapping.Wrap
        });
        if (liveIssue is not null) panel.Children.Add(new TextBlock { Text = liveIssue, TextWrapping = TextWrapping.Wrap });

        var editor = new CartesianPoseEditor("CalibrationManualPose", existing, format);
        panel.Children.Add(editor);
        panel.Children.Add(new TextBlock { Text = T("CalManualAllValues"), TextWrapping = TextWrapping.Wrap });
        var confirmed = new CheckBox
        {
            Content = new TextBlock { Text = T("CalManualPoseEvidence"), TextWrapping = TextWrapping.Wrap },
            IsChecked = previous?.SettledConfirmed == true,
            Margin = new(0, 4, 0, 6)
        };
        AutomationProperties.SetAutomationId(confirmed, "CalibrationManualPoseConfirmActual");
        panel.Children.Add(confirmed);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var accept = new Button { Content = T("CalBindPose"), IsDefault = true };
        accept.SetResourceReference(StyleProperty, "StudioPrimaryButton");
        AutomationProperties.SetAutomationId(accept, "CalibrationManualPoseAccept");
        buttons.Children.Add(new Button { Content = T("Cancel"), IsCancel = true });
        buttons.Children.Add(accept);
        panel.Children.Add(buttons);
        var window = new Window { Title = T("CalPhotoPoseTitle", sample.Name), Content = panel, Width = 610,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        window.SetResourceReference(BackgroundProperty, "StudioBackground");
        AutomationProperties.SetAutomationId(window, "CalibrationManualPoseDialog");
        window.Loaded += (_, _) => editor.FocusValues();

        void RefreshForm()
        {
            accept.IsEnabled = editor.HasAllValues;
            if (editor.HasAllValues) editor.Error.Text = "";
        }
        editor.Changed += () => { confirmed.IsChecked = false; RefreshForm(); };
        RefreshForm();

        CalibrationManualPose? result = null;
        accept.Click += (_, _) =>
        {
            if (!accept.IsEnabled || editor.Read() is not { } input) return;
            try
            {
                var matrix = input.ToBaseFromEnd().Rows();
                var verified = confirmed.IsChecked == true;
                result = new(matrix, T("CalManualPoseSource"), null, "manual_cartesian_reviewable", verified, convention.BaseFrame,
                    convention.EndFrame, convention.EndKind, verified ? RobotPoseProvenance.ActualFeedback : RobotPoseProvenance.Unknown)
                { CartesianInput = input, ToolId = FeedbackToolId(convention) };
                window.DialogResult = true;
            }
            catch (ArgumentException) { editor.Error.Text = T("CalManualConversionError"); }
        };
        Themes.ThemeResources.ShowToolWindow(this, window);
        if (window.DialogResult != true || result is null) return;
        _lastManualPoseFormat = result.CartesianInput;
        AssignManualPose(sample, result, convention);
    }

    private RobotCartesianPose? _lastManualPoseFormat;

    private sealed class CartesianPoseEditor : StackPanel
    {
        private static readonly string[] Names = ["X", "Y", "Z", "A", "B", "C"];
        private readonly ComboBox _length = new(), _angle = new(), _mode = new(), _axes = new();
        private readonly TextBox[] _inputs = new TextBox[Names.Length];
        private readonly Expander _settings;
        private readonly StackPanel _axisField;
        private readonly TextBlock _hint = new() { TextWrapping = TextWrapping.Wrap };
        public TextBlock Error { get; } = new() { TextWrapping = TextWrapping.Wrap };
        public event Action? Changed;

        public CartesianPoseEditor(string automationPrefix, RobotCartesianPose? existing = null, RobotCartesianPose? format = null)
        {
            var values = new UniformGrid { Columns = 3 };
            Children.Add(values);
            for (var i = 0; i < _inputs.Length; i++)
            {
                _inputs[i] = new() { MaxLength = 48 };
                AddField(values, Names[i], _inputs[i], automationPrefix + Names[i]);
            }

            var fields = new StackPanel { Margin = new(0, 5, 0, 5) };
            var settings = new UniformGrid { Columns = 2 };
            fields.Children.Add(settings);
            Choices(_length, Enum.GetValues<CalibrationLengthUnit>(), unit => unit == CalibrationLengthUnit.Metres ? "m" : "mm", default);
            AddField(settings, "CalManualPositionUnit", _length, automationPrefix + "LengthUnit");
            Choices(_angle, Enum.GetValues<RobotPoseAngleUnit>(), unit => unit == RobotPoseAngleUnit.Degrees ? "°" : "rad", default);
            AddField(settings, "CalManualAngleUnit", _angle, automationPrefix + "AngleUnit");
            Choices(_mode, Enum.GetValues<RobotPoseRotationMode>(), value => T("CalManual" + value), default);
            AddField(settings, "CalManualOrientation", _mode, automationPrefix + "RotationMode");
            _axes.ItemsSource = new[] { "XYZ", "XZY", "YXZ", "YZX", "ZXY", "ZYX", "XYX", "XZX", "YXY", "YZY", "ZXZ", "ZYZ" };
            _axisField = AddField(settings, "CalManualAxisOrder", _axes, automationPrefix + "AxisOrder");
            fields.Children.Add(_hint);
            _settings = new Expander { Content = fields, Margin = new(0, 1, 0, 4) };
            AutomationProperties.SetAutomationId(_settings, automationPrefix + "Advanced");
            Children.Add(_settings);
            Error.SetResourceReference(TextBlock.ForegroundProperty, "StudioFailure");
            Children.Add(Error);
            SetValues(existing, format);
            foreach (var input in _inputs) input.TextChanged += (_, _) => EntryChanged();
            foreach (var select in new[] { _length, _angle, _mode, _axes }) select.SelectionChanged += (_, _) => EntryChanged();
        }

        private bool UsesEuler => _mode.SelectedValue is RobotPoseRotationMode.FixedAxes or RobotPoseRotationMode.MovingAxes;
        private bool HasFormat => _length.SelectedIndex >= 0 && _angle.SelectedIndex >= 0 && _mode.SelectedIndex >= 0 &&
            (!UsesEuler || _axes.SelectedIndex >= 0);
        public bool HasAllValues => HasFormat && _inputs.All(input => !string.IsNullOrWhiteSpace(input.Text));

        public void FocusValues() => _inputs[0].Focus();

        public void SetValues(RobotCartesianPose? existing, RobotCartesianPose? format = null)
        {
            double[]? numbers = existing is null ? null : [existing.X, existing.Y, existing.Z, existing.A, existing.B, existing.C];
            for (var i = 0; i < _inputs.Length; i++) _inputs[i].Text = numbers is null ? "" : Invariant(numbers[i]);
            format ??= existing;
            _length.SelectedValue = format?.LengthUnit;
            _angle.SelectedValue = format?.AngleUnit;
            _mode.SelectedValue = format?.RotationMode;
            _axes.SelectedItem = format?.AxisOrder;
            RefreshLabels();
            _settings.IsExpanded = !HasFormat;
        }

        public RobotCartesianPose? Read(bool showError = true)
        {
            if (!HasAllValues) return null;
            var numbers = _inputs.Select(input => Number(input.Text, double.NaN)).ToArray();
            var invalid = Array.FindIndex(numbers, number => !double.IsFinite(number));
            if (invalid >= 0)
            {
                if (showError)
                {
                    Error.Text = T("CalManualNumberError", Names[invalid]);
                    _inputs[invalid].Focus();
                }
                return null;
            }
            return new(numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5],
                Value<CalibrationLengthUnit>(_length), Value<RobotPoseAngleUnit>(_angle), Value<RobotPoseRotationMode>(_mode),
                UsesEuler ? _axes.SelectedItem as string : null);
        }

        private bool _updatingLanguage;
        internal void RefreshLanguage()
        {
            var selected = _mode.SelectedValue;
            _updatingLanguage = true;
            try
            {
                Choices(_mode, Enum.GetValues<RobotPoseRotationMode>(), value => T("CalManual" + value), default);
                _mode.SelectedValue = selected;
                RefreshLabels();
            }
            finally { _updatingLanguage = false; }
        }

        private void EntryChanged()
        {
            if (_updatingLanguage) return;
            Error.Text = "";
            RefreshLabels();
            Changed?.Invoke();
        }

        private void RefreshLabels()
        {
            _axisField.Visibility = Show(UsesEuler);
            _hint.Text = T(UsesEuler ? "CalManualEulerHint" : "CalManualVectorHint");
            _settings.Header = HasFormat
                ? T("CalCartesianFormatSummary", Value<CalibrationLengthUnit>(_length) == CalibrationLengthUnit.Metres ? "m" : "mm",
                    Value<RobotPoseAngleUnit>(_angle) == RobotPoseAngleUnit.Degrees ? "°" : "rad",
                    T("CalManual" + Value<RobotPoseRotationMode>(_mode)), UsesEuler ? " " + _axes.SelectedItem : "")
                : T("CalCartesianFormat");
        }

        private static StackPanel AddField(Panel parent, string label, Control control, string automationId)
        {
            var field = new StackPanel { Margin = new(0, 0, 8, 6) };
            var text = new TextBlock { Margin = new(0, 0, 0, 3) };
            text.SetBinding(TextBlock.TextProperty, UiText.LabelBinding(label));
            control.SetBinding(AutomationProperties.NameProperty, UiText.LabelBinding(label));
            field.Children.Add(text);
            AutomationProperties.SetAutomationId(control, automationId);
            field.Children.Add(control);
            parent.Children.Add(field);
            return field;
        }
    }
}

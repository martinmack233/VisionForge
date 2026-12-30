using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Editor.Core.Common;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage : UserControl
{
    private readonly bool _external;
    private readonly ObservableCollection<Sample> _samples = [];
    private readonly ICollectionView _view;
    private CancellationTokenSource? _job, _previewWork;
    private Task _jobTask = Task.CompletedTask, _previewTask = Task.CompletedTask;
    private bool _ready, _changing, _closing, _compact, _edited;
    private bool _boardEdited;
    private ImageFrame? _preview;
    private Sample? _displayed;
    private IReadOnlyList<Point2D>? _corrected;
    private CameraCalibrationResult? _intrinsicFit;
    private HandEyeResult? _externalFit;
    private CameraCalibrationResource? _intrinsics;
    private string? _intrinsicPath, _posePath, _offeredPath;
    private IReadOnlyDictionary<string, RobotPoseEntry>? _poses;
    private Dictionary<string, SampleFixture>? _fixture;
    private string _status = "CalStart";
    private object[] _statusArgs = [];
    private Sample? Selected => SampleList.SelectedItem as Sample;
    private bool Busy => _job is not null || _closing;
    private bool CanChange => _ready && !_changing && !_closing;
    private Sample[] EffectiveSamples => _samples.Where(s => !s.Excluded &&
        (_external || _resolution is null || s.Size is null || s.Size == _resolution)).ToArray();
    private bool HasDetection => EffectiveSamples is { Length: > 0 } included && included.All(s => s.Detected);
    private bool GeometryIsConfirmed => GeometryConfirmed.IsChecked == true;
    private bool GroupsValid => EffectiveSamples.Count(s => s.Group == CalibrationGroup.Fit) >= 5 &&
        EffectiveSamples.Count(s => s.Group == CalibrationGroup.Validation) is >= 3 and <= 5;

    internal event Action<string>? IntrinsicsSaved;
    internal Func<string, string?> SelectOutputPath { get; set; }

    internal CalibrationTaskPage(bool external)
    {
        _external = external;
        InitializeComponent();
        Viewport.RecognitionOverlayLimit = 432;
        PlaneViewport.RecognitionOverlayLimit = 432;
        SelectOutputPath = ChooseOutput;
        _view = CollectionViewSource.GetDefaultView(_samples);
        _view.Filter = Filter;
        SampleList.ItemsSource = _view;
        InitializePlane();
        UseInProjectButton.Command = ImportCurrentProject;
        UseInProjectButton.CommandTarget = this;
        CommandBindings.Add(new(ImportCurrentProject, async (_, _) => await ImportCurrentProjectAsync(),
            (_, e) => { e.CanExecute = CanImportResult && IsVisible; e.Handled = true; }));
        Resolution.SelectionChanged += (_, _) =>
        {
            if (!CanChange || Resolution.SelectedItem is not ResolutionChoice choice || _resolution == choice.Size) return;
            _resolution = choice.Size;
            _explicitResolution = true;
            UpdateResolutionState();
            Invalidate();
        };
        _undoTimer.Tick += (_, _) => { _undoTimer.Stop(); UndoNotice.Visibility = Visibility.Collapsed; };
        SampleFilter.SelectionChanged += (_, _) => _view.Refresh();
        PoseColumn.Visibility = GroupColumn.Visibility = Show(external);
        PairTab.Visibility = OrientationPanel.Visibility = GroupingSummary.Visibility = LimitPanel.Visibility = ValidationTable.Visibility = Show(external);
        LoadIntrinsicsPanel.Visibility = Show(external);
        CaptureSettings.Visibility = CorrectedToggle.Visibility = Show(!external);
        AutomationProperties.SetAutomationId(this, external ? "CalibrationEyeToHandPage" : "CalibrationIntrinsicPage");
        UpdateLanguage();
        foreach (var field in new[] { BoardColumns, BoardRows, MeasuredPitch, NominalPitch })
            field.TextChanged += (_, _) => BoardChanged();
        BoardKind.SelectionChanged += (_, _) => BoardChanged();
        Watch(UseNominal, BoardChanged);
        foreach (var field in new[] { CameraName, LensName, CaptureNotes, MaxPixels, MaxMm, MaxDegrees, GeometryNotes })
            field.TextChanged += (_, _) => { if (CanChange) { _exampleFields.Remove(field); _edited = true; Invalidate(); } };
        foreach (var field in new[] { BaseFrame, EndFrame }) field.TextChanged += (_, _) => ConventionChanged();
        foreach (var combo in new[] { Direction, LengthUnit }) combo.SelectionChanged += (_, _) => ConventionChanged();
        EndKind.SelectionChanged += (_, _) => FeedbackEndChanged();
        _offsetEditor = new CartesianPoseEditor("CalibrationTcpOffset");
        TcpOffsetEditorHost.Content = _offsetEditor;
        _offsetEditor.Changed += OffsetChanged;
        OffsetTcpFrame.TextChanged += (_, _) => OffsetChanged();
        Watch(UseTcpOffset, OffsetChanged);
        ShowPoseMetadataFields([]);
        Watch(GeometryConfirmed, () => { if (CanChange) Invalidate(); });
        Watch(LegacyFeedbackConfirmed, () => { if (CanChange) Invalidate(); });
        Watch(ConfirmSampleOrientation, () =>
        {
            if (!CanChange || Selected is not { Observation.Found: true } sample) return;
            sample.Confirmed = ConfirmSampleOrientation.IsChecked == true;
            Invalidate();
        });
        MountSelection.SelectionChanged += (_, _) =>
        {
            if (!CanChange) return;
            Invalidate();
            ShowCalibrationMode();
        };
        foreach (var check in new[] { ShowIds, ShowOrigin, ShowAxes, ShowResiduals }) Watch(check, DrawOverlay);
        Watch(CorrectedToggle, QueuePreview);
        Orientation.SelectionChanged += (_, _) => ReviewOrientation();
        Group.SelectionChanged += (_, _) =>
        {
            if (!CanChange || Selected is not { } sample || Group.SelectedValue is not CalibrationGroup group || sample.Group == group) return;
            _manualGroups = true;
            sample.Group = group;
            Invalidate();
        };
        SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width <= 0) return;
            var compact = e.NewSize.Width < 1010;
            if (_compact == compact) return;
            _compact = compact;
            ApplyResponsiveLayout();
        };
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, nameof(UiText.Language));
        _ready = true;
        Steps.SelectedItem = external ? PairTab : SetupTab;
        ApplyResponsiveLayout();
        Status("CalStart");
        Refresh();
    }

    private static void Watch(CheckBox check, Action action)
    {
        check.Checked += (_, _) => action();
        check.Unchecked += (_, _) => action();
    }

    internal static string T(string key, params object[] args) => args.Length == 0 ? UiText.Current[key] :
        string.Format(CultureInfo.CurrentCulture, UiText.Current[key], args);
    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private sealed record Choice<TV>(TV Value, string Label);
    private static void Choices<TV>(Selector selector, TV[] values, Func<TV, string> label, TV selected)
    {
        selector.DisplayMemberPath = nameof(Choice<TV>.Label);
        selector.SelectedValuePath = nameof(Choice<TV>.Value);
        selector.ItemsSource = values.Select(v => new Choice<TV>(v, label(v))).ToArray();
        selector.SelectedValue = selected;
    }
    private static TEnum Value<TEnum>(ComboBox combo) where TEnum : struct, Enum =>
        combo.SelectedValue is TEnum value ? value : default;

    private void UpdateLanguage()
    {
        _changing = true;
        try
        {
            Choices(BoardKind, Enum.GetValues<CalibrationBoardKind>(), v => T("CalBoard" + v), Value<CalibrationBoardKind>(BoardKind));
            Choices(Direction, Enum.GetValues<RobotMatrixDirection>(), v => T("CalPose" + v), Value<RobotMatrixDirection>(Direction));
            Choices(LengthUnit, Enum.GetValues<CalibrationLengthUnit>(), v => T("CalUnit" + v), Value<CalibrationLengthUnit>(LengthUnit));
            Choices(EndKind, [RobotEndKind.FixedTcp, RobotEndKind.Flange],
                v => T(v == RobotEndKind.FixedTcp ? "CalFeedbackTcp" : "CalFeedbackFlange"), Value<RobotEndKind>(EndKind));
            Choices(MountSelection, [CameraMount.FourAxisPlane, CameraMount.EyeToHand, CameraMount.EyeInHand], v => T("CalMount" + v), Mount);
            Choices(PlaneBoardKind, Enum.GetValues<CalibrationBoardKind>(), v => T("CalBoard" + v), Value<CalibrationBoardKind>(PlaneBoardKind));
            Choices(PlaneGroup, Enum.GetValues<CalibrationGroup>(), v => T("CalGroup" + v), Value<CalibrationGroup>(PlaneGroup));
            Choices(Group, Enum.GetValues<CalibrationGroup>(), v => T("CalGroup" + v), Value<CalibrationGroup>(Group));
            Choices(SampleFilter, _external ? [0,1,2,3,4,5,6] : [0,1,3], v => T("CalFilter" + v), SampleFilter.SelectedValue is int n ? n : 0);
            TaskTitle.Text = T(_external ? "CalExtrinsics" : "CameraIntrinsicCalibration");
            _drawnMount = null;
            _drawnBoard = null;
            _offsetEditor?.RefreshLanguage();
            foreach (var pair in _exampleFields)
                pair.Key.Text = T(pair.Value.Key);
        }
        finally { _changing = false; }
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(() => LanguageChanged(sender, e));
            return;
        }
        UpdateLanguage();
        RefreshPlaneRows(SelectedPlaneInput);
        RefreshResolution();
        foreach (var sample in _samples) sample.LanguageChanged();
        Status(_status, _statusArgs);
        UpdateReview();
        Refresh();
    }

    private void ApplyResponsiveLayout()
    {
        Grid.SetRow(PlanePointArea, _compact ? 1 : 0);
        Grid.SetColumn(PlanePointArea, _compact ? 0 : 1);
        PlanePointColumn.Width = new GridLength(_compact ? 0 : 478);
        PlaneViewport.Height = _compact ? 250 : 340;
        PageScroll.VerticalScrollBarVisibility = _compact ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        PreviewRow.Height = _compact ? new GridLength(270) : new GridLength(1, GridUnitType.Star);
        SettingsColumn.Width = new GridLength(_compact ? 0 : 320);
        SampleColumn.Width = new GridLength(_compact ? 258 : (_external ? 386 : 300));
        Grid.SetRow(Steps, _compact ? 1 : 0);
        Grid.SetColumn(Steps, _compact ? 0 : 2);
        Grid.SetColumnSpan(Steps, _compact ? 2 : 1);
        Steps.Margin = _compact ? new(0, 8, 0, 0) : new(8, 0, 0, 0);
        PoseColumn.Visibility = GroupColumn.Visibility = Show(_external && !_compact);
    }

    private void Step(TabItem tab, bool reveal = false)
    {
        Steps.SelectedItem = tab;
        if (reveal && _compact) Steps.BringIntoView(new Rect(0, 0, Math.Max(1, Steps.ActualWidth), 100));
    }
    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_external && _intrinsics is null) RevealSetupField(ChangeIntrinsics);
        else if (_samples.Count == 0) { if (_external) Directory_Click(sender, e); else Import_Click(sender, e); }
        else if (!BoardIsValid())
        {
            if (!int.TryParse(BoardColumns.Text, out var cols) || cols is < 3 or > 30) RevealSetupField(BoardColumns);
            else if (!int.TryParse(BoardRows.Text, out var rows) || rows is < 3 or > 30 || rows * cols > 400) RevealSetupField(BoardRows);
            else RevealSetupField(UseNominal.IsChecked == true ? NominalPitch : MeasuredPitch);
        }
        else if (!_external && !CaptureFieldsReady)
            RevealSetupField(new[] { CameraName, LensName, CaptureNotes }.First(t => CaptureError(t) is not null));
        else if (MustChooseResolution) Resolution.Focus();
        else if (!HasDetection) Detect_Click(sender, e);
        else if (_intrinsicFit is not null || _externalFit is not null) Step(ResultTab, true);
        else if (_external && !GeometryIsConfirmed) Step(PairTab, true);
        else if (_external && !PairingReady) FocusSamples(2);
        else if (!_external && _repeatedViews.FirstOrDefault() is { } repeated)
        {
            Step(ReviewTab, true);
            SampleFilter.SelectedValue = 0;
            SampleList.SelectedItem = repeated;
            SampleList.ScrollIntoView(repeated);
        }
        else if (SolveButton.IsEnabled) Solve_Click(sender, e);
        else Step(ReviewTab, true);
    }

    private void RevealSetupField(Control field)
    {
        Step(SetupTab, true);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_closing || !SetupTab.IsSelected || !field.IsVisible) return;
            if (Window.GetWindow(field)?.IsActive == true) field.Focus();
            field.BringIntoView(new Rect(0, -26, Math.Max(1, field.ActualWidth), field.ActualHeight + 62));
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private bool Filter(object item) => item is Sample s && (SampleFilter.SelectedValue switch
    {
        1 => !s.Excluded && s.Detected && s.Observation?.Found != true,
        2 => !s.Excluded && s.Pair?.BaseFromEnd is null,
        3 => s.Excluded,
        4 => !s.Excluded && s.Pair?.BaseFromEnd is not null,
        5 => !s.Excluded && s.Observation?.Found == true && !s.Confirmed,
        6 => !s.Excluded && IsOutOfTolerance(s),
        _ => true
    });

    private void SetImages(string[] paths)
    {
        if (paths.Length is < 1 or > 120) { Status("CalImageCount"); return; }
        _changing = true;
        try
        {
            _samples.Clear();
            _manualGroups = _external && _fixture is not null;
            foreach (var path in paths)
            {
                var sample = new Sample(path, false) { RequiresPose = _external };
                if (_fixture?.GetValueOrDefault(sample.Name) is { } fixture) sample.Group = fixture.Group;
                _samples.Add(sample);
            }
            SampleFilter.SelectedValue = 0;
            SampleList.SelectedIndex = 0;
        }
        finally { _changing = false; }
        AssignPoses();
        ResetResolution();
        Invalidate(false);
        QueuePreview();
        Status("CalImagesSelected", _samples.Count);
    }

    // Only built-in defaults follow the language switch. A user's edits are always retained.
    private readonly Dictionary<TextBox, (string Key, string Original)> _exampleFields = [];
    private string RecordedValue(TextBox field) =>
        _exampleFields.TryGetValue(field, out var example) ? example.Original : field.Text.Trim();

    private CameraCaptureConditions CaptureConditions() =>
        new(RecordedValue(CameraName), RecordedValue(LensName), RecordedValue(CaptureNotes));

    private void ExampleValue(TextBox field, string key, string original)
    {
        if (original != UiText.GetEnglish(T(key)))
        {
            field.Text = original;
            _exampleFields.Remove(field);
            return;
        }
        _exampleFields[field] = (key, original);
        field.Text = T(key);
    }

    private void Example_Click(object sender, RoutedEventArgs e)
    {
        if (_samples.Count > 0 && Ask(T("CalReplaceWithExample"), T("CalExample"), MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var tag = Value<CalibrationBoardKind>(BoardKind) switch
        {
            CalibrationBoardKind.SymmetricCircles => "symmetric-7x5",
            CalibrationBoardKind.AsymmetricCircles => "asymmetric-5x8",
            _ => BoardColumns.Text == "11" ? "checker-11x8" : "checker-9x6"
        };
        try
        {
            var root = FindExampleDirectory(AppContext.BaseDirectory, tag);
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "review.json")));
            var data = json.RootElement;
            var board = data.GetProperty("board").Deserialize<BoardDetectionOptions>(JsonDefaults.Options)!;
            var samples = data.GetProperty("samples").EnumerateArray().Select(row =>
            {
                var xy = row.GetProperty("origin");
                return new SampleFixture(row.GetProperty("image").GetString()!, new(xy[0].GetDouble(), xy[1].GetDouble()),
                    Enum.Parse<CalibrationGroup>(row.GetProperty("group").GetString()!));
            }).ToArray();
            var intrinsicPath = Path.Combine(root, "intrinsics.json");
            var cal = CameraCalibrationStore.Load(intrinsicPath);
            _fixture = samples.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            _changing = true;
            try
            {
                SetBoard(board, board.SquareSize, board.SquareSize);
                ExampleValue(CameraName, "CalLocExampleCamera", cal.Conditions.Camera);
                ExampleValue(LensName, "CalLocExampleLens", cal.Conditions.Lens);
                ExampleValue(CaptureNotes, "CalLocExampleConditions", cal.Conditions.CaptureNotes);
                if (_external)
                {
                    Direction.SelectedValue = Enum.Parse<RobotMatrixDirection>(data.GetProperty("matrixDirection").GetString()!);
                    LengthUnit.SelectedValue = Enum.Parse<CalibrationLengthUnit>(data.GetProperty("lengthUnit").GetString()!);
                    EndKind.SelectedValue = Enum.Parse<RobotEndKind>(data.GetProperty("endKind").GetString()!);
                    BaseFrame.Text = "base";
                    EndFrame.Text = Value<RobotEndKind>(EndKind) == RobotEndKind.Flange ? "flange" : "fixed_tcp";
                    _intrinsics = cal;
                    _intrinsicSourceKey = "CalIntrinsicExample";
                    _usingMemoryIntrinsics = false;
                    _wrongIntrinsicFile = null;
                    _intrinsicFingerprint = cal.GeometryId;
                    _intrinsicPath = intrinsicPath;
                    _posePath = Path.Combine(root, Mount == CameraMount.EyeInHand ? "poses-eye-in-hand.json" : "poses.json");
                    _poses = RobotPoseFile.Load(_posePath, ReadConvention()).ToDictionary(row => row.Key,
                        row => row.Value with { Provenance = RobotPoseProvenance.Synthetic }, StringComparer.OrdinalIgnoreCase);
                    _appliedConvention = ReadConvention();
                    _poseFileConvention = _appliedConvention;
                    _poseReference = CalibrationReference.Read(_posePath);
                    _intrinsicReference = CalibrationReference.Read(intrinsicPath);
                    _poseConventionSource = "bundled_synthetic_fixture";
                    ExampleValue(GeometryNotes, "CalLocExampleGeometry", "Synthetic dataset / fixed image geometry / 960×720");
                    GeometryConfirmed.IsChecked = true;
                    LegacyFeedbackConfirmed.IsChecked = false;
                }
            }
            finally { _changing = false; }
            _inputIssues.Clear();
            SetImages(samples.Select(s => Path.Combine(root, s.Name)).ToArray());
            Status("CalExampleLoaded", new ReferenceLabel("CalBoard" + board.Kind));
        }
        catch (Exception ex) { Error("CalExampleError", ex); }
    }

    internal static string FindExampleDirectory(string applicationDirectory, string tag)
    {
        for (var parent = new DirectoryInfo(applicationDirectory); parent is not null; parent = parent.Parent)
        {
            var candidate = Path.Combine(parent.FullName, "Examples", "calibration-workbench", tag);
            if (File.Exists(Path.Combine(candidate, "review.json"))) return candidate;
            if (File.Exists(Path.Combine(parent.FullName, "VisionPlatform.sln"))) break;
        }
        throw new FileNotFoundException(T("CalExampleMissing", tag, applicationDirectory));
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        SetBoard(new() { Columns = 11, Rows = 8, SquareSize = 10, PitchSource = "nominal" }, 10, Number(MeasuredPitch.Text, 10));
        BoardChanged();
        Status("CalPresetNotice");
    }

    private void SetBoard(BoardDetectionOptions board, double nominal, double measured)
    {
        var wasChanging = _changing;
        _changing = true;
        try
        {
            BoardKind.SelectedValue = board.Kind;
            BoardColumns.Text = board.Columns.ToString(CultureInfo.InvariantCulture);
            BoardRows.Text = board.Rows.ToString(CultureInfo.InvariantCulture);
            MeasuredPitch.Text = measured.ToString("R", CultureInfo.InvariantCulture);
            NominalPitch.Text = nominal.ToString("R", CultureInfo.InvariantCulture);
            UseNominal.IsChecked = board.PitchSource == "nominal";
        }
        finally { _changing = wasChanging; }
    }

    private void LoadPreset_Click(object sender, RoutedEventArgs e)
    {
        var path = ChooseJson("CalLoadPreset");
        if (path is null) return;
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > CameraCalibrationStore.MaximumResourceBytes) throw new InvalidDataException(T("CalInputTooLarge"));
            var p = JsonSerializer.Deserialize<BoardPreset>(input, JsonDefaults.Options) ?? throw new InvalidDataException(T("CalPresetInvalid"));
            p.Board.Validate();
            if (p.Version != 1 || !double.IsFinite(p.Nominal) || p.Nominal <= 0 || !double.IsFinite(p.Measured) || p.Measured <= 0)
                throw new InvalidDataException(T("CalPresetInvalid"));
            SetBoard(p.Board, p.Nominal, p.Measured);
            BoardChanged();
            Status("CalLoaded", path);
        }
        catch (Exception ex) { Error("CalFileError", ex); }
    }

    private async void SavePreset_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var board = ReadBoard();
            var preset = new BoardPreset(1, board, Number(NominalPitch.Text, board.SquareSize), Number(MeasuredPitch.Text, board.SquareSize));
            var path = SelectOutputPath("board-preset.json");
            if (path is not null) await SaveDocumentAsync(path, preset);
        }
        catch (Exception ex) { Error("CalFileError", ex); }
    }

    private BoardDetectionOptions ReadBoard()
    {
        if (!int.TryParse(BoardColumns.Text, out var columns) || !int.TryParse(BoardRows.Text, out var rows))
            throw new ArgumentException(T("CalBoardInput"));
        var nominal = UseNominal.IsChecked == true;
        var board = new BoardDetectionOptions { Kind = Value<CalibrationBoardKind>(BoardKind), Columns = columns, Rows = rows,
            SquareSize = Number(nominal ? NominalPitch.Text : MeasuredPitch.Text, double.NaN), PitchSource = nominal ? "nominal" : "measured" };
        board.Validate();
        return board;
    }

    private static double Number(string text, double fallback) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out n) ? n : fallback;

    private void BoardChanged()
    {
        if (!CanChange) return;
        _edited = true;
        _boardEdited = true;
        _fixture = null;
        _suggestedBoard = null;
        foreach (var sample in _samples) sample.Reset();
        Invalidate(false);
        _view.Refresh();
        Status("CalDetectStale");
    }

    private sealed record BoardPreset(int Version, BoardDetectionOptions Board, double Nominal, double Measured);
    private sealed record SampleFixture(string Name, Point2D Origin, CalibrationGroup Group);
}

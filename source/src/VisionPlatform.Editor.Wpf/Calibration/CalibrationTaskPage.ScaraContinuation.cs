using System.IO;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;

namespace VisionPlatform.Editor.Wpf.Calibration;

public partial class CalibrationTaskPage
{
    private const string ScaraContactFileName = "four-axis-contact-inputs.json";
    private ScaraContinuation? _lastScaraContinuation;
    private ScaraContactDraft? _scaraContinuationDraft;
    private sealed record ScaraReview(bool DiagnosticPose, double Pixels, double Mm, double Degrees);
    private ScaraReview? _scaraReview;

    private string? ScaraResultHint()
    {
        if (_scaraReview is not { } review || _scaraFit is not { } fit || _lastScaraContinuation is not { } plan)
            return null;
        var notes = new List<string>();
        if (!plan.SameBaseConfirmed) notes.Add(T("CalScaraFramePending"));
        if (review.DiagnosticPose) notes.Add(T("CalDiagnosticPoseSource"));
        notes.AddRange(ScaraLimitGuidance(fit.BoardValidationRmsPixels, fit.Contacts, review.Pixels, review.Mm, review.Degrees));
        return notes.Count == 0 ? T("CalScaraContinuationDiagnostic") : string.Join("\n", notes);
    }

    private bool CanContinueScara
    {
        get
        {
            if (!_external || Mount != CameraMount.EyeToHand || _intrinsics is null || !GeometryIsConfirmed) return false;
            var boards = ScaraBoardSamples();
            if (boards.Length < 6) return false;
            var poses = boards.Select(s => s.Pair!.BaseFromEnd!).ToArray();
            return poses.All(pose =>
            {
                var origin = pose.Map(0, 0, 0);
                var z = pose.Map(0, 0, 1);
                return Math.Abs(z.X - origin.X) <= 1e-5 && Math.Abs(z.Y - origin.Y) <= 1e-5 && Math.Abs(z.Z - origin.Z - 1) <= 1e-5;
            }) && poses.Any(pose => pose.RotationDistanceDegrees(poses[0]) >= 5);
        }
    }

    private async void ContinueScara_Click(object sender, RoutedEventArgs e) => await ContinueScaraAsync();

    internal async Task ContinueScaraAsync()
    {
        if (Busy || !CanContinueScara) return;
        var boards = ScaraBoardSamples();
        var folder = _datasetRoot ?? Path.GetDirectoryName(_poseReference?.Path ?? boards[0].Path)!;
        var plan = ReadScaraContinuation(folder, boards.Length);
        if (plan is not null) await SolveScaraContinuationAsync(plan, folder);
    }

    private ScaraContinuation? ReadScaraContinuation(string folder, int boardCount)
    {
        var camera = _intrinsics!;
        var rows = new ObservableCollection<ScaraContactRow>();
        var photos = new ListBox { ItemsSource = rows, DisplayMemberPath = nameof(ScaraContactRow.Image), MinHeight = 75 };
        AutomationProperties.SetAutomationId(photos, "ScaraContinuationContacts");
        AutomationProperties.SetName(photos, T("CalScaraProductPhotos"));
        using var preview = new ScaraPhotoPreview(camera);

        var details = new StackPanel();
        TextBox Field(Panel panel, string label, string automationId)
        {
            var box = new TextBox { MinWidth = 92, Margin = new(0, 3, 0, 7) };
            AutomationProperties.SetAutomationId(box, automationId);
            AutomationProperties.SetName(box, label);
            panel.Children.Add(new TextBlock { Text = label });
            panel.Children.Add(box);
            return box;
        }
        var settings = new StackPanel();
        var z = Field(settings, T("PlaneHeightLabel"), "ScaraContinuationZ");
        var sampleRole = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 7) };
        details.Children.Add(sampleRole);
        var x = Field(details, "X (mm)", "ScaraContactX");
        var y = Field(details, "Y (mm)", "ScaraContactY");
        var r = Field(details, "R (°)", "ScaraContactR");
        var repick = new Button { Content = T("CalScaraRepick"), HorizontalAlignment = HorizontalAlignment.Left };
        details.Children.Add(repick);
        var commonFrame = new CheckBox { Content = T("CalScaraSameBase"), Margin = new(0, 7, 0, 7) };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 2, 0, 5) };
        note.SetResourceReference(ForegroundProperty, "StudioWarning");
        var choose = new Button { Content = T("CalScaraImportContacts") };
        var add = new Button { Content = T("CalScaraAddPhotos") };
        var remove = new Button { Content = T("CalScaraRemovePhoto") };
        AutomationProperties.SetAutomationId(add, "ScaraAddProductPhotos");
        var solve = new Button { Content = T("CalSolve") };
        AutomationProperties.SetAutomationId(solve, "ScaraContinuationSolve");
        solve.SetResourceReference(StyleProperty, "StudioPrimaryButton");
        var tools = new WrapPanel { Margin = new(0, 4, 0, 5) };
        tools.Children.Add(add);
        tools.Children.Add(remove);
        tools.Children.Add(choose);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(new Button { Content = T("Cancel"), IsCancel = true });
        buttons.Children.Add(solve);
        var top = new StackPanel();
        var reuse = new TextBlock { TextWrapping = TextWrapping.Wrap };
        top.Children.Add(reuse);
        top.Children.Add(new TextBlock { Text = T("CalScaraPhotoInstructions"), TextWrapping = TextWrapping.Wrap });
        top.Children.Add(tools);
        var bottom = new StackPanel();
        bottom.Children.Add(commonFrame);
        bottom.Children.Add(note);
        bottom.Children.Add(buttons);
        var panel = new DockPanel { Margin = new(14) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        panel.Children.Add(top);
        panel.Children.Add(bottom);
        var left = new DockPanel { MinWidth = 215, Width = 258, Margin = new(0, 0, 10, 0) };
        settings.Children.Add(new TextBlock { Text = T("CalScaraProductPhotos") });
        DockPanel.SetDock(settings, Dock.Top);
        left.Children.Add(settings);
        left.Children.Add(photos);
        DockPanel.SetDock(left, Dock.Left);
        DockPanel.SetDock(details, Dock.Right);
        details.Margin = new(10, 0, 0, 0);
        details.Width = 174;
        panel.Children.Add(left);
        panel.Children.Add(details);
        panel.Children.Add(preview);
        var dialog = ScaraWorkspaceWindow("CalScaraContinue", "ScaraContinuationDialog", panel);

        var seedPath = Path.Combine(folder, ScaraContactFileName);
        string[] excluded = [];
        ScaraContactRow? active = null;
        string TrackPath(ScaraContactRow row) => row.Reference?.Path ?? row.ChosenPath ?? Path.Combine(folder, row.Image);
        void UpdateCount() => reuse.Text = T("CalScaraReuseCount", boardCount) + (excluded.Length == 0 ? "" :
            " " + T("CalScaraExcludedCount", excluded.Length));
        void SaveMeasures()
        {
            if (active is null) return;
            active.X = x.Text;
            active.Y = y.Text;
            active.R = r.Text;
        }
        void Select()
        {
            SaveMeasures();
            active = photos.SelectedItem as ScaraContactRow;
            note.Text = "";
            remove.IsEnabled = details.IsEnabled = active is not null;
            x.Text = active?.X ?? "";
            y.Text = active?.Y ?? "";
            r.Text = active?.R ?? "";
            sampleRole.Text = active is null ? "" : T(active.Group == CalibrationGroup.Fit ? "CalScaraFitPhoto" : "CalScaraCheckPhoto",
                photos.SelectedIndex + 1);
            if (active is null) { preview.Clear(); return; }
            try
            {
                active.Reference = preview.Load(TrackPath(active), active.Reference, active.Center, active.Heading);
            }
            catch (Exception ex) when (ScaraPhotoLoadError(ex)) { note.Text = ex.Message; }
            repick.IsEnabled = preview.Frame is not null;
        }
        photos.SelectionChanged += (_, _) => Select();
        repick.Click += (_, _) => preview.SetPoints(null, null, notify: true);
        preview.PointsChanged += (center, heading) =>
        {
            if (active is null) return;
            active.Center = center;
            active.Heading = heading;
            note.Text = "";
        };
        void ReplaceRows(IEnumerable<ScaraContactRow> incoming)
        {
            photos.SelectedIndex = -1;
            rows.Clear();
            foreach (var row in incoming) rows.Add(row);
            photos.SelectedIndex = rows.Count == 0 ? -1 : 0;
            UpdateCount();
        }
        void Load(string path)
        {
            try
            {
                var inputs = LoadScaraContactInputs(path);
                excluded = inputs.ExcludedBoardPhotos;
                z.Text = Invariant(inputs.PlaneZmm);
                commonFrame.IsChecked = inputs.SameBaseConfirmed;
                ReplaceRows(inputs.ContactInputs.Select(contact =>
                    new ScaraContactRow(contact, inputs.ContactPhotoReferences?.GetValueOrDefault(contact.Id))));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
            { note.Text = ex.Message; }
        }
        add.Click += (_, _) =>
        {
            var paths = ChooseScaraProductPhotos(dialog, folder);
            if (paths.Length == 0) return;
            var added = new List<ScaraContactRow>();
            var names = rows.Select(row => row.Image).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                var name = Path.GetFileName(path);
                if (rows.Count + added.Count >= 120 || !names.Add(name)) continue;
                var fitCount = rows.Concat(added).Count(r => r.Group == CalibrationGroup.Fit);
                added.Add(new ScaraContactRow(name, path, fitCount < 2 ? CalibrationGroup.Fit : CalibrationGroup.Validation));
            }
            foreach (var row in added) rows.Add(row);
            if (added.Count > 0)
            {
                commonFrame.IsChecked = false;
                photos.SelectedItem = added[0];
                photos.ScrollIntoView(added[0]);
            }
            if (added.Count != paths.Length) note.Text += " " + T("CalScaraSomePhotosSkipped");
        };
        remove.Click += (_, _) =>
        {
            if (active is null) return;
            var index = photos.SelectedIndex;
            rows.Remove(active);
            photos.SelectedIndex = Math.Min(index, rows.Count - 1);
        };
        choose.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = T("CalScaraImportContacts"), Filter = T("CalJsonFilter"),
                InitialDirectory = folder, CheckFileExists = true };
            if (picker.ShowDialog(dialog) == true) Load(picker.FileName);
        };
        ScaraContinuation? result = null;
        solve.Click += (_, _) =>
        {
            SaveMeasures();
            var height = Number(z.Text, double.NaN);
            if (!double.IsFinite(height)) { note.Text = T("PlaneNeedsHeight"); z.Focus(); return; }
            if (rows.Count(row => row.Group == CalibrationGroup.Fit) < 2 || !rows.Any(row => row.Group == CalibrationGroup.Validation))
            { note.Text = T("CalScaraChooseThreePhotos"); return; }
            var contacts = new List<ScaraContact>(rows.Count);
            var references = new Dictionary<string, CalibrationReference>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Read(camera) is not { } contact)
                {
                    photos.SelectedIndex = i;
                    note.Text = T("CalScaraPhotoIncomplete", row.Image);
                    return;
                }
                try
                {
                    var reference = row.Reference ?? CalibrationReference.Read(TrackPath(row));
                    if (references.Values.Any(p => p.Sha256.Equals(reference.Sha256, StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException(T("ScaraRepeatedPhoto"));
                    if (!references.TryAdd(contact.Id, reference)) throw new ArgumentException(T("CalScaraSomePhotosSkipped"));
                    row.Reference = reference;
                }
                catch (Exception ex) when (ScaraPhotoLoadError(ex)) { photos.SelectedIndex = i; note.Text = ex.Message; return; }
                contacts.Add(contact);
            }
            result = new(height, commonFrame.IsChecked == true, contacts.ToArray(), excluded, references);
            dialog.DialogResult = true;
        };
        z.Text = double.IsFinite(PlaneZ) ? Invariant(PlaneZ) : "";
        Select();
        if (_scaraContinuationDraft is { } draft && string.Equals(folder, draft.Folder, StringComparison.OrdinalIgnoreCase))
        {
            z.Text = draft.Z;
            commonFrame.IsChecked = draft.SameBase;
            excluded = draft.Excluded;
            ReplaceRows(draft.Rows);
        }
        else if (File.Exists(seedPath)) Load(seedPath);
        UpdateCount();
        Themes.ThemeResources.ShowToolWindow(this, dialog);
        SaveMeasures();
        _scaraContinuationDraft = new(folder, z.Text, commonFrame.IsChecked == true, rows.ToArray(), excluded);
        return result;
    }

    internal static ScaraContinuationFile LoadScaraContactInputs(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > CameraCalibrationStore.MaximumResourceBytes) throw new InvalidDataException(T("CalScaraInvalidInputFile"));
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var file = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Type", out var type) &&
            type.ValueKind == JsonValueKind.String && type.GetString() == "visionforge.scara-contact-diagnostic"
            ? root.Deserialize<ScaraSavedContactReport>(JsonDefaults.Options)?.ToInputs()
            : root.Deserialize<ScaraContinuationFile>(JsonDefaults.Options);
        if (file?.Type != "visionforge.scara-contact-inputs" || file.ContactInputs is not { Length: >= 3 and <= 120 } ||
            file.ContactInputs.Any(row => row is null || !IsPhotoName(row.Id) || !Enum.IsDefined(row.Group)) ||
            file.ContactInputs.Count(row => row.Group == CalibrationGroup.Fit) < 2 ||
            !file.ContactInputs.Any(row => row.Group == CalibrationGroup.Validation) ||
            file.ContactInputs.Select(row => row.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != file.ContactInputs.Length ||
            file.ExcludedBoardPhotos is null || file.ExcludedBoardPhotos.Length > 120 ||
            !double.IsFinite(file.PlaneZmm)) throw new InvalidDataException(T("CalScaraInvalidInputFile"));
        if (file.ContactPhotoReferences is { } photos && (photos.Count > file.ContactInputs.Length ||
            photos.Any(pair => !file.ContactInputs.Any(row => StringComparer.OrdinalIgnoreCase.Equals(row.Id, pair.Key)) ||
                pair.Value?.Path is not { } photo || !Path.IsPathFullyQualified(photo) ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(photo), pair.Key) ||
                pair.Value.Sha256 is not { Length: 64 } sha || !sha.All(Uri.IsHexDigit))))
            throw new InvalidDataException(T("CalScaraInvalidInputFile"));
        return file;
    }

    internal async Task SolveScaraContinuationAsync(ScaraContinuation plan, string folder)
    {
        if (Busy || !CanContinueScara) return;
        var camera = _intrinsics!;
        var exclusions = new HashSet<string>(plan.ExcludedBoardPhotos, StringComparer.OrdinalIgnoreCase);
        var rows = ScaraBoardSamples().Where(s => !exclusions.Contains(s.Name)).ToArray();
        if (rows.Length < 6) { Status("ScaraTooFewAfterExclusion", rows.Length); return; }
        var boards = GroupScaraBoardSamples(rows);
        var refs = rows.Select(row => row.Reference).Append(_intrinsicReference).Append(_poseReference)
            .OfType<CalibrationReference>().Distinct().ToArray();
        var poseDiagnostic = IsDiagnosticOnly(rows);
        var pixelsLimit = Number(MaxPixels.Text, double.NaN);
        var xyLimit = Number(MaxMm.Text, double.NaN);
        var angleLimit = Number(MaxDegrees.Text, double.NaN);
        _scaraFit = null;
        _lastScaraContinuation = null;
        _scaraReview = null;
        await RunJob("CalSolving", ct =>
        {
            CheckReferences(refs, ct);
            foreach (var contact in plan.Contacts)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsPhotoName(contact.Id)) throw new InvalidDataException(T("CalScaraContactsNeededFull"));
                var reference = plan.ContactPhotoReferences?.GetValueOrDefault(contact.Id);
                var path = reference?.Path ?? Path.Combine(folder, contact.Id);
                if (!File.Exists(path)) throw new FileNotFoundException(T("CalScaraMissingPhoto", contact.Id));
                if (reference is not null) CheckReferences([reference], ct);
                using var image = ImageFile.Load(path);
                if (!MatchesOriginalGeometry(image, camera)) throw new InvalidDataException(T("CalScaraWrongPhoto", contact.Id));
                if (reference is not null) CheckReferences([reference], ct);
            }
            return ScaraPlaneCalibration.Solve(boards, plan.Contacts, camera, plan.PlaneZmm, ct);
        }, fit =>
        {
            _scaraFit = fit;
            _lastScaraContinuation = plan;
            _scaraReview = new(poseDiagnostic, pixelsLimit, xyLimit, angleLimit);
            Step(ResultTab, true);
            Status("CalScaraSolved");
        });
    }

    // Explain the same limits as before. Fitting rows never contribute to the independent check.
    internal static IEnumerable<string> ScaraLimitGuidance(double boardRms, IReadOnlyList<ScaraContactCheck> contacts,
        double pixelsLimit, double xyLimit, double angleLimit)
    {
        var checks = contacts.Where(c => c.Group == CalibrationGroup.Validation).ToArray();
        if (boardRms > pixelsLimit)
            yield return T("ScaraBoardOverLimit", boardRms, pixelsLimit);
        if (checks.Where(c => c.ErrorMm > xyLimit).MaxBy(c => c.ErrorMm) is { } xy)
            yield return T("ScaraPositionOverLimit", xy.Id, xy.ErrorMm, xyLimit);
        if (checks.Where(c => Math.Abs(c.ErrorDegrees) > angleLimit).MaxBy(c => Math.Abs(c.ErrorDegrees)) is { } angle)
            yield return T("ScaraAngleOverLimit", angle.Id, Math.Abs(angle.ErrorDegrees), angleLimit);
    }

    private static bool IsPhotoName(string? file) => !string.IsNullOrWhiteSpace(file) && Path.GetFileName(file) == file &&
        !file.Contains('/') && !file.Contains('\\') && !file.Contains(':') && file is not ("." or "..");

    internal sealed record ScaraContinuationFile(string Type, double PlaneZmm, bool SameBaseConfirmed,
        ScaraContact[] ContactInputs, string[] ExcludedBoardPhotos,
        Dictionary<string, CalibrationReference>? ContactPhotoReferences = null);
    internal sealed record ScaraContinuation(double PlaneZmm, bool SameBaseConfirmed, ScaraContact[] Contacts, string[] ExcludedBoardPhotos,
        Dictionary<string, CalibrationReference>? ContactPhotoReferences = null);
    private sealed record ScaraSavedContactReport(double PlaneZmm, ScaraContact[] InputContacts,
        string[]? ExcludedBoardPhotos, Dictionary<string, CalibrationReference>? ContactPhotoReferences)
    {
        public ScaraContinuationFile ToInputs() => new("visionforge.scara-contact-inputs", PlaneZmm, false,
            InputContacts, ExcludedBoardPhotos ?? [], ContactPhotoReferences);
    }
    private sealed record ScaraContactDraft(string Folder, string Z, bool SameBase, ScaraContactRow[] Rows, string[] Excluded);

    private sealed class ScaraContactRow(string image, string? chosenPath, CalibrationGroup group)
    {
        public ScaraContactRow(ScaraContact contact, CalibrationReference? reference) : this(contact.Id, null, contact.Group)
        {
            Reference = reference;
            Center = contact.Center;
            Heading = contact.Heading;
            X = Invariant(contact.BaseXY.X);
            Y = Invariant(contact.BaseXY.Y);
            R = Invariant(contact.RobotAngleDegrees);
        }

        public string Image { get; } = image;
        public CalibrationGroup Group { get; } = group;
        public string? ChosenPath { get; } = chosenPath;
        public CalibrationReference? Reference { get; set; }
        public Point2D? Center { get; set; }
        public Point2D? Heading { get; set; }
        public string X { get; set; } = "";
        public string Y { get; set; } = "";
        public string R { get; set; } = "";

        internal ScaraContact? Read(CameraCalibrationResource camera)
        {
            if (!IsPhotoName(Image) || Center is not { } center || Heading is not { } heading ||
                !ScaraPhotoPreview.InImage(center, camera) || !ScaraPhotoPreview.InImage(heading, camera) ||
                double.Hypot(center.X - heading.X, center.Y - heading.Y) < 2) return null;
            var values = new[] { X, Y, R }.Select(value => Number(value, double.NaN)).ToArray();
            return values.All(double.IsFinite) ? new(Image, center, heading, new(values[0], values[1]), values[2], Group) : null;
        }
    }
}

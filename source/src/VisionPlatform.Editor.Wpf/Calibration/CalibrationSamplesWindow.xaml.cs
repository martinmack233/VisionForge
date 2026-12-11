using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using VisionPlatform.Editor.Core.Common;

namespace VisionPlatform.Editor.Wpf.Calibration;

internal partial class CalibrationSamplesWindow : Window
{
    private readonly ObservableCollection<PhotoChoice> _photos = [];
    private readonly Func<Window, string[]> _pickPhotos;
    internal string[]? ConfirmedPaths { get; private set; }

    internal CalibrationSamplesWindow(IEnumerable<string> current, Func<Window, string[]> pickPhotos)
    {
        _pickPhotos = pickPhotos;
        InitializeComponent();
        Photos.ItemsSource = _photos;
        AddPhotos(current);
    }

    private void AddPhotos(IEnumerable<string> paths)
    {
        var known = _photos.ToDictionary(row => row.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Select(Path.GetFullPath))
        {
            if (known.TryGetValue(path, out var existing)) { existing.Included = true; continue; }
            var choice = new PhotoChoice(path);
            choice.PropertyChanged += (_, _) => UpdateCount();
            known.Add(path, choice);
            _photos.Add(choice);
        }
        UpdateCount();
    }

    private void UpdateCount()
    {
        var count = _photos.Count(row => row.Included);
        CountText.Text = CalibrationTaskPage.T(count > 120 ? "CalTooManySamples" : "CalSelections", count, _photos.Count);
        AcceptButton.IsEnabled = count <= 120;
    }

    private void Add_Click(object sender, RoutedEventArgs e) => AddPhotos(_pickPhotos(this));
    private void All_Click(object sender, RoutedEventArgs e) => SelectAll(true);
    private void None_Click(object sender, RoutedEventArgs e) => SelectAll(false);

    private void SelectAll(bool selected)
    {
        foreach (var row in _photos) row.Included = selected;
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        ConfirmedPaths = _photos.Where(row => row.Included).Select(row => row.Path).ToArray();
        DialogResult = true;
    }

    private sealed class PhotoChoice(string path) : ObservableObject
    {
        private bool _included = true;
        public string Path { get; } = path;
        public string Label => $"{System.IO.Path.GetFileName(Path)} · {System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Path))}";
        public bool Included { get => _included; set => Set(ref _included, value); }
    }
}

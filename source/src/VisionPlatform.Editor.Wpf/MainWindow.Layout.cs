using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Graph;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf;

public partial class MainWindow
{
    private const double ComfortableCanvasWidth = 600;
    private const double InspectorDrawerThreshold = 1060;
    private const double MinimumCanvasWithInspector = 360;
    private const double InspectorMinimum = 240;
    private const double InspectorSplitterWidth = 7;
    private bool _compactInspector;
    private bool _compactInspectorOpen;
    private bool _shortWorkspace;

    private void InitializeResponsiveLayout()
    {
        ShellGrid.SizeChanged += (_, _) => UpdateResponsiveLayout();
        Workspace.PropertyChanged += WorkspaceLayoutChanged;
        Loaded += async (_, _) =>
        {
            Width = Math.Min(Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height);
            await LoadEditorLayoutAsync();
        };
    }

    private void WorkspaceLayoutChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(WorkspaceViewModel.NavigationWidth) or nameof(WorkspaceViewModel.CurrentPage))
            UpdateResponsiveLayout();
    }

    private void UpdateResponsiveLayout()
    {
        var shellWidth = ShellGrid.ActualWidth;
        if (shellWidth <= 0) return;
        var chrome = EditorWorkspace.Margin.Left + EditorWorkspace.Margin.Right;
        var inspectorSpace = _editorLayout.InspectorWidth + InspectorSplitterWidth;
        var compactNavigation = shellWidth - Workspace.NavigationWidth - chrome - GraphEditorView.ToolboxWidth - inspectorSpace < ComfortableCanvasWidth;
        var navigationWidth = compactNavigation ? 64 : Workspace.NavigationWidth;
        NavigationRailView.IsCompact = compactNavigation;
        NavigationColumn.Width = new(navigationWidth);
        var usableWidth = shellWidth - navigationWidth - chrome;
        var compactToolbox = usableWidth - inspectorSpace - GraphEditorView.ToolboxWidth < ComfortableCanvasWidth;
        var compactInspector = shellWidth < InspectorDrawerThreshold || usableWidth - inspectorSpace - (compactToolbox ? 0 : GraphEditorView.ToolboxWidth) < 520;
        if (compactInspector != _compactInspector) _compactInspectorOpen = false;
        _compactInspector = compactInspector;
        GraphView.SetCompactToolbox(compactToolbox);
        WorkbenchSubtitle.Visibility = shellWidth < 1120 ? Visibility.Collapsed : Visibility.Visible;
        FlowHint.Visibility = usableWidth < 900 ? Visibility.Collapsed : Visibility.Visible;
        var shortWorkspace = ShellGrid.ActualHeight < 680;
        if (_shortWorkspace != shortWorkspace)
        {
            _shortWorkspace = shortWorkspace;
            CompactViewButtons.Visibility = shortWorkspace ? Visibility.Visible : Visibility.Collapsed;
            ApplyViewRows();
        }
        UpdateInspector(usableWidth);
    }

    private void UpdateInspector(double usableWidth)
    {
        var shown = !_compactInspector || _compactInspectorOpen;
        var width = _compactInspector
            ? Math.Clamp(usableWidth - MinimumCanvasWithInspector - InspectorSplitterWidth, InspectorMinimum, _editorLayout.InspectorWidth)
            : _editorLayout.InspectorWidth;
        InspectorColumn.MinWidth = shown ? InspectorMinimum : 0;
        InspectorColumn.Width = new(shown ? width : 0);
        InspectorTabs.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        InspectorSplitterColumn.Width = new(!_compactInspector ? InspectorSplitterWidth : 0);
        InspectorSplitter.Visibility = !_compactInspector ? Visibility.Visible : Visibility.Collapsed;
        ToggleInspectorButton.Visibility = _compactInspector ? Visibility.Visible : Visibility.Collapsed;
        ToggleInspectorButton.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding(shown ? "HideInspector" : "ShowInspector"));
    }

    private void ShowInspector(int tab)
    {
        InspectorTabs.SelectedIndex = tab;
        if (!_compactInspector) return;
        _compactInspectorOpen = true;
        GraphView.CloseCompactToolbox();
        UpdateResponsiveLayout();
    }

    private void ToggleInspector_Click(object sender, RoutedEventArgs e)
    {
        _compactInspectorOpen = !_compactInspectorOpen;
        if (_compactInspectorOpen) GraphView.CloseCompactToolbox();
        UpdateResponsiveLayout();
    }

    private async Task LoadEditorLayoutAsync()
    {
        if (_layoutLoaded) return;
        try
        {
            _editorLayout = await _editorLayoutStore.LoadAsync();
            ApplyViewMode(_editorLayout.ViewMode);
        }
        catch (Exception ex) { Session.SetStatus("编辑器布局未恢复：" + ex.Message); }
        finally { _layoutLoaded = true; UpdateResponsiveLayout(); }
    }

    private void ApplyViewMode(string mode)
    {
        _editorLayout = _editorLayout with { ViewMode = mode };
        FlowPane.Visibility = mode == "Image" ? Visibility.Collapsed : Visibility.Visible;
        ImagePane.Visibility = mode == "Flow" ? Visibility.Collapsed : Visibility.Visible;
        ViewSplitter.Visibility = mode == "Both" ? Visibility.Visible : Visibility.Collapsed;
        FlowRow.MinHeight = mode == "Image" ? 0 : 80;
        ImageRow.MinHeight = mode == "Flow" ? 0 : 80;
        MaximizeFlowButton.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding(mode == "Flow" ? "RestoreSplitView" : "MaximizeFlow"));
        MaximizeImageButton.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding(mode == "Image" ? "RestoreSplitView" : "MaximizeImage"));
        ApplyViewRows();
        ViewSplitterRow.Height = new GridLength(mode == "Both" ? 7 : 0);
    }

    private void ApplyViewRows()
    {
        var mode = _editorLayout.ViewMode;
        var compactSplit = _shortWorkspace && mode == "Both";
        FlowRow.Height = mode == "Image" ? new(0) : new(compactSplit ? 1 : _editorLayout.FlowShare, GridUnitType.Star);
        ImageRow.Height = mode == "Flow" ? new(0) : new(compactSplit ? 2 : _editorLayout.ImageShare, GridUnitType.Star);
    }

    private async void MaximizeFlow_Click(object sender, RoutedEventArgs e)
    { ApplyViewMode(_editorLayout.ViewMode == "Flow" ? "Both" : "Flow"); await SaveEditorLayoutAsync(); }

    private async void MaximizeImage_Click(object sender, RoutedEventArgs e)
    { ApplyViewMode(_editorLayout.ViewMode == "Image" ? "Both" : "Image"); await SaveEditorLayoutAsync(); }

    private async void RestoreViews_Click(object sender, RoutedEventArgs e)
    { ApplyViewMode("Both"); await SaveEditorLayoutAsync(); }

    private async void CompactFlow_Click(object sender, RoutedEventArgs e)
    { ApplyViewMode("Flow"); await SaveEditorLayoutAsync(); }

    private async void CompactImage_Click(object sender, RoutedEventArgs e)
    { ApplyViewMode("Image"); await SaveEditorLayoutAsync(); }

    private async void LayoutSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (ReferenceEquals(sender, InspectorSplitter) && !_compactInspector)
            _editorLayout = _editorLayout with { InspectorWidth = Math.Clamp(InspectorColumn.ActualWidth, InspectorMinimum, 1000) };
        else if (ReferenceEquals(sender, ViewSplitter) && !_shortWorkspace && _editorLayout.ViewMode == "Both" && FlowRow.ActualHeight > 0 && ImageRow.ActualHeight > 0)
            _editorLayout = _editorLayout with { FlowShare = FlowRow.ActualHeight / ImageRow.ActualHeight, ImageShare = 1 };
        await SaveEditorLayoutAsync();
    }

    private async Task SaveEditorLayoutAsync()
    {
        if (!_layoutLoaded) return;
        try { await _editorLayoutStore.SaveAsync(_editorLayout); }
        catch (Exception ex) { Session.SetStatus("编辑器布局未保存：" + ex.Message); }
    }
}

using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Runtime.Execution;

namespace VisionPlatform.Editor.Wpf;

public partial class MainWindow
{
    private bool _resultPreviewLoaded, _syncingResultPreview, _resultRefreshPending;
    private bool _showNarrowResultList;

    private void ResultPreview_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_resultPreviewLoaded)
        {
            _resultPreviewLoaded = true;
            PropertyChangedEventManager.AddHandler(Session, ResultSourceChanged, "");
            PropertyChangedEventManager.AddHandler(UiText.Current, ResultSourceChanged, nameof(UiText.Language));
            CollectionChangedEventManager.AddHandler(Session.Nodes, ResultGraphChanged);
            CollectionChangedEventManager.AddHandler(Session.Connections, ResultGraphChanged);
            PreviewCollection.FocusRequested += roi => Viewport.FocusRegion(roi);
        }
        RefreshResultBrowser();
    }

    private void ResultPreview_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateResultList(e.NewSize.Width);

    private void ToggleResultList_Click(object sender, RoutedEventArgs e)
    {
        _showNarrowResultList = !_showNarrowResultList;
        UpdateResultList(ImagePane.ActualWidth);
    }

    private void UpdateResultList(double width)
    {
        var narrow = width < 550;
        var shown = !narrow || _showNarrowResultList;
        ResultListColumn.Width = new(shown ? Math.Clamp(width * .24, 104, 164) : 0);
        ResultListPane.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        ToggleResultList.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        ToggleResultList.SetBinding(ContentControl.ContentProperty, UiText.LabelBinding(shown ? "HideResultList" : "ShowResultList"));
    }

    private void ResultGraphChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueResultRefresh();

    private void ResultSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IEditorSession.EditedRoi) && (Session as EditorSession)?.ResultPreview is null)
            Viewport.EditableRoi = Session.EditedRoi;
        if (sender is UiText || e.PropertyName is nameof(EditorSession.ResultPreview) or nameof(IEditorSession.SelectedNode)
            or nameof(IEditorSession.CurrentOutputs) or nameof(IEditorSession.SelectedOutputInspection) or nameof(IEditorSession.Revision))
            QueueResultRefresh();
    }

    private void QueueResultRefresh()
    {
        if (_resultRefreshPending) return;
        _resultRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            _resultRefreshPending = false;
            RefreshResultBrowser();
        }));
    }

    private void RefreshResultBrowser()
    {
        _syncingResultPreview = true;
        try
        {
            var nodes = OrderedResultNodes();
            if (ResultNodes.ItemsSource is not IEnumerable<EditorNode> old || !old.SequenceEqual(nodes))
                ResultNodes.ItemsSource = nodes;
            var preview = (Session as EditorSession)?.ResultPreview;
            var node = preview?.Node ?? Session.SelectedNode;
            if (!ReferenceEquals(ResultNodes.SelectedItem, node))
            {
                ResultNodes.SelectedItem = node;
                if (node is not null) ResultNodes.ScrollIntoView(node);
            }

            var ports = Session.SelectedOutputs.Where(EditorSession.IsPreviewOutput).OrderByDescending(o => o.Value is ImageFrame).ToArray();
            var port = preview?.Port ?? Session.SelectedOutputInspection?.PortName ?? ports.FirstOrDefault()?.PortName;
            var choices = ports.Select(p => p.PortName)
                .Concat(node is not null && Session is EditorSession editor ? editor.DiscardedResultPorts(node) : []).ToArray();
            if (ResultPorts.ItemsSource is not IEnumerable<string> oldPorts || !oldPorts.SequenceEqual(choices))
                ResultPorts.ItemsSource = choices;
            ResultPorts.SelectedItem = port;
            ResultPorts.Visibility = choices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;

            var text = UiText.Current;
            var name = node is null ? text["Image"] : ResultNodeName(node);
            ResultPreviewTitle.Text = port is null ? name : $"{name} / {UiText.Term(port)}";
            ReturnFromResults.Visibility = preview is null ? Visibility.Collapsed : Visibility.Visible;
            ImageRoiMenu.IsEnabled = preview is null;
            Viewport.IsRoiEditingEnabled = preview is null;
            Viewport.IsReferenceOnly = Session is EditorSession active && active.IsReferenceOnly;
            Viewport.EditableRoi = preview is null ? Session.EditedRoi : null;

            var error = preview is { Status: not ResultPreviewStatus.Ready };
            var details = preview is { Status: ResultPreviewStatus.Ready } && Session.DisplayImage is null;
            var collection = ports.FirstOrDefault(p => p.PortName == port)?.Value is VisionCollection or CollectionDisplayResult or IterationTraceStore;
            PreviewMessagePanel.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
            if (error)
            {
                var detail = preview!.Detail is { } message ? UiText.Message(message) : "";
                PreviewMessage.Text = text["ResultPreview" + preview.Status] + (detail.Length == 0 ? "" : "\n" + detail);
                PreviewMessage.Foreground = (System.Windows.Media.Brush)FindResource(preview.Status == ResultPreviewStatus.Failed ? "StudioFailure" : "StudioMutedForeground");
            }
            PreviewCollection.Visibility = details && collection ? Visibility.Visible : Visibility.Collapsed;
            PreviewFieldsPanel.Visibility = details && !collection ? Visibility.Visible : Visibility.Collapsed;
            PreviewFullText.Visibility = Session.SelectedOutputInspection?.FullText is null ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { _syncingResultPreview = false; }
    }

    private string ResultNodeName(EditorNode node)
    {
        var defaultName = NodeLabels.DefaultName(Session.Catalog, node.TypeId);
        return UiText.Current.Language == "en-US" ? NodeLabels.English(node.Name, node.TypeId, defaultName) : NodeLabels.Chinese(node.Name, node.TypeId, defaultName);
    }

    private IReadOnlyList<EditorNode> OrderedResultNodes()
    {
        var nodes = Session.Nodes.ToArray();
        var indegree = nodes.ToDictionary(n => n, _ => 0);
        var outgoing = Session.Connections.Where(c => indegree.ContainsKey(c.Source.Node) && indegree.ContainsKey(c.Target.Node))
            .ToLookup(c => c.Source.Node, c => c.Target.Node);
        foreach (var group in outgoing)
            foreach (var target in group) indegree[target]++;
        var queue = new Queue<EditorNode>(nodes.Where(n => indegree[n] == 0));
        var result = new List<EditorNode>(nodes.Length);
        while (queue.TryDequeue(out var node))
        {
            result.Add(node);
            foreach (var child in outgoing[node])
                if (--indegree[child] == 0) queue.Enqueue(child);
        }
        // An unfinished graph should still expose every instance.
        result.AddRange(nodes.Where(n => indegree[n] != 0));
        return result;
    }

    private void ResultNodes_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Session is EditorSession { ResultPreview: null } editor && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(ResultNodes, source) is ListBoxItem { IsSelected: true, DataContext: EditorNode node })
            BrowseNodeResult(editor, node);
    }

    private void ResultNode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingResultPreview && Session is EditorSession editor && ResultNodes.SelectedItem is EditorNode node)
            BrowseNodeResult(editor, node);
    }

    private void ResultPort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingResultPreview && Session is EditorSession editor && ResultNodes.SelectedItem is EditorNode node
            && ResultPorts.SelectedItem is string port)
            editor.BrowseResult(node, port);
    }

    private void BrowseNodeResult(EditorSession editor, EditorNode node)
    {
        // Browsing must preserve the current edit selection, drafts and viewport.
        editor.BrowseResult(node);
        if (InspectorTabs.SelectedIndex == 0) InspectorTabs.SelectedIndex = 1;
    }

    private void InspectorTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != InspectorTabs || InspectorTabs.SelectedIndex != 0) return;
        EditPreviewNode();
    }

    private void EditPreviewNode()
    {
        if (Session is EditorSession { ResultPreview: { } preview } editor && editor.Nodes.Contains(preview.Node))
            editor.SelectedNode = preview.Node;
    }

    private void ReturnFromResults_Click(object sender, RoutedEventArgs e)
    {
        EditPreviewNode();
        ShowInspector(0);
    }
}

using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VisionPlatform.Algorithms.Blob;
using VisionPlatform.Algorithms.ImageProcessing;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Themes;

namespace VisionPlatform.Editor.Wpf;

public partial class MainWindow
{
    private void Guide_Click(object sender, RoutedEventArgs e)
    {
        if (Session is not EditorSession editor || editor.IsBusy || Workspace.IsWorking) return;
        if (Workspace.CurrentPage == WorkspacePage.Editor && !PrepareOperatorParameters()) return;
        try
        {
            var panel = new WorkflowGuideWindow(editor);
            ThemeResources.ShowToolWindow(this, panel);
            switch (panel.Request)
            {
                case "image": Navigate(WorkspacePage.Editor); Import_Click(sender, e); break;
                case "ai": Navigate(WorkspacePage.AI); AiPage.OpenStarterGuide(); break;
                case "calibrate": ShowCalibration(); break;
                case "examples": Navigate(WorkspacePage.Examples); break;
                case "export": Navigate(WorkspacePage.Editor); Standalone_Click(sender, e); break;
                case "setup": ShowSetup(); break;
                case "focus":
                    Navigate(WorkspacePage.Editor);
                    ShowInspector(0);
                    if (editor.SelectedNode is { } node) GraphView.FocusNode(node);
                    break;
                case "canvas": FitEditorViews(); GraphView.FocusAfterMenuEdit(); break;
            }
        }
        catch (Exception ex) { Navigate(WorkspacePage.Editor); Session.SetStatus(ex.Message); }
    }
}

internal sealed class WorkflowGuideWindow : Window
{
    private readonly bool _english = UiText.Current.Language == "en-US";
    private readonly StackPanel _body = new() { Margin = new Thickness(2, 0, 14, 8) };
    private readonly EditorSession _session;
    private readonly long _revision;
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap };
    public string? Request { get; private set; }
    private string T(string zh, string en) => _english ? en : zh;

    public WorkflowGuideWindow(EditorSession session)
    {
        _session = session;
        _revision = session.Revision;
        Title = UiText.Current["WorkflowGuide"];
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(740, SystemParameters.WorkArea.Width * .94);
        Height = Math.Min(750, SystemParameters.WorkArea.Height * .9);
        SetResourceReference(BackgroundProperty, "StudioBackground");
        SetResourceReference(ForegroundProperty, "StudioForeground");
        var layout = new DockPanel { Margin = new Thickness(22, 18, 12, 12) };
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var close = new Button { Content = T("返回", "Back"), IsCancel = true };
        DockPanel.SetDock(close, Dock.Right);
        footer.Children.Add(close);
        _error.SetResourceReference(ForegroundProperty, "StudioFailure");
        footer.Children.Add(_error);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body });
        Content = layout;
        var node = session.SelectedNode ?? session.Nodes.FirstOrDefault();
        var issues = WorkflowCheck.Inspect(session, _english);
        var start = session.Nodes.Count == 0;
        var ready = node != null && session.CanStartExample(node);
        Heading(start ? T("第一次试跑", "Your first run") :
            ready ? T("用这张图做一次测量", "Measure this image") : T("检查当前流程", "Check the workflow"), 23);
        Note(start ? T("先导入一张本地图，再打开助手。可自动生成斑点计数或圆心测量流程，无需连接相机。",
            "Import a local image and reopen this guide. Try counting blobs or fitting a circle without a camera.") :
            $"{session.ProjectName}   /   {session.Nodes.Count} " + T("个节点", "nodes") + $"   ·   {node?.Name}   {node?.TypeId}");
        var top = Row();
        ActionButton(top, T("导入图像", "Import image"), "image", primary: start);
        ActionButton(top, T("打开示例", "Examples"), "examples");
        ActionButton(top, T("标定与四轴", "Calibration & SCARA"), "calibrate");
        ActionButton(top, T("YOLO 标注与训练", "YOLO training"), "ai");
        if (node != null && node.IsEnabled && session.SelectedNode == node)
        {
            Parameters(node, ready);
            Wiring(node);
        }
        if (!start)
        {
            Heading(T("问题定位", "Diagnostics"));
            if (issues.Count == 0) Note(T("当前未发现接线或参数阻塞。请核对实际检测区域，用好件、坏件、空图分别复测。",
                "No wiring or parameter blockers found. Check the detection area with good, faulty and empty samples."));
            foreach (var issue in issues.Take(12))
            {
                if (issue.Node is { } target)
                    ActionButton(Row(), T("定位到 ", "Locate ") + target.Name + "  ·  " + target.NodeId, "focus", () => session.SelectedNode = target);
                Note(issue.Detail + "\n" + issue.Action, true);
            }
            if (issues.Count > 12) Note(T("先处理以上问题，再打开助手复查。", "Fix these items and reopen the guide."));
            if (session.HasUnboundRegion)
                Note(T("手绘框尚未绑定。裁切请选中裁切节点并绑定 ROI，裁切图中的坐标需映射回原图。",
                    "The drawn box is pending. Bind it to a crop node and map crop coordinates back to the source."), true);
        }
        Heading(T("从试跑到交付", "From trial to delivery"));
        Note(T("① 选上游，再勾选自动连线并添加算法。需要局部检测时先裁切或绑定 ROI。\n② F5 跑完整流程。F6 仅调试单个节点。测量值需接入判定并按工艺设置公差。\n③ Ctrl+S 保存副本。检查部署环境后导出，再用同一组样本复核。",
            "1. Select a source and enable auto-connect before adding an operator. Bind an ROI or crop if needed.\n2. F5 runs the full workflow. F6 tests one node. Set explicit decision limits.\n3. Save with Ctrl+S, check deployment, export and replay the same samples."));
        var end = Row();
        ActionButton(end, T("回到画布", "Canvas"), "canvas");
        ActionButton(end, T("部署检查", "Check setup"), "setup");
        if (!start) ActionButton(end, T("导出软件…", "Export app…"), "export");
    }

    private void Parameters(EditorNode node, bool ready)
    {
        if (_session.GuideInput(node) is { } image)
            Note($"{image.Width} × {image.Height}   ·   {image.PixelFormat}   ·   {image.CoordinateSpace.Id}   ·   " +
                T("图像原点", "Origin") + $" ({image.CoordinateSpace.OriginX:0.##}, {image.CoordinateSpace.OriginY:0.##})");
        if ((ready || node.TypeId is "Threshold" or "BlobDetection") && _session.ProfileFor(node) is { } p)
        {
            Heading(T("按图估算阈值", "Estimate threshold"));
            Note(T($"整图采样 {p.Samples:N0} 点，灰度 P5–P95 为 {p.Low}–{p.High}，两组亮度均值相差 {p.ClassSeparation:F1}。",
                $"Full input, {p.Samples:N0} samples. Gray P5–P95 = {p.Low}–{p.High}. Mean contrast {p.ClassSeparation:F1}."));
            if (p.HasContrast)
            {
                var before = node.TypeId switch
                {
                    "Threshold" => node.Parameters.Deserialize<ThresholdOptions>(JsonDefaults.Options)!.ThresholdValue.ToString("0.##") + " → ",
                    "BlobDetection" => node.Parameters.Deserialize<BlobOptions>(JsonDefaults.Options)!.Threshold + " → ",
                    _ => ""
                };
                Note($"Otsu   {before}{p.Threshold}   ·   " + T($"暗部 {p.DarkPercent:F1}%   /   亮部 {100 - p.DarkPercent:F1}%\n阈值降低或提高 10，暗部占比约 {p.LowerPercent:F1}% 至 {p.UpperPercent:F1}%。",
                    $"Dark {p.DarkPercent:F1}%   /   Light {100 - p.DarkPercent:F1}%\nAt threshold ±10, dark area ranges from {p.LowerPercent:F1}% to {p.UpperPercent:F1}%."));
                if (ready) Note(T("全图 → 灰度 → 二值化 → 斑点统计。选目标的明暗，创建后按 F5。", "Full image → grayscale → threshold → blob count. Choose the target polarity, then press F5."));
                else Note(T("只改阈值和前景方向，保留其他参数。Ctrl+Z 可撤销。", "Only threshold and polarity change. Undo with Ctrl+Z."));
                var row = Row();
                foreach (bool dark in new[] { true, false })
                    ActionButton(row, (ready ? T("计数", "Count ") : T("应用", "Apply ")) + (dark ? T("暗目标", "dark") : T("亮目标", "light")),
                        "canvas", () => { if (ready) _session.StartMeasurement(node, dark, false); else _session.ApplyThreshold(node, p, dark); }, dark);
            }
            else Note(T("灰度层次不足，暂不推荐阈值。请核对曝光或先裁出目标区域。", "Insufficient contrast. Check exposure or crop to the target."), true);
        }
        else if (node.TypeId is "Threshold" or "BlobDetection")
            Note(T("暂无法取样。请运行上游并确认输入。二值化需 Mono8，动态 ROI 不使用全图建议。", "Run the source first. Threshold needs Mono8. Whole-image suggestions are disabled for dynamic ROIs."));
        if (!ready && node.TypeId != "CircleEdgePoints") return;
        Heading(T("测量圆心和半径", "Find center and radius"));
        if (_session.SuggestedCircle(node) is not { } ring)
        {
            Note(T("先在原图画一个紧贴圆外缘的正方形，再打开助手。目标移动时应先定位。", "Draw a tight square around the circle in the source image, then reopen the guide. Locate moving parts first."));
            ActionButton(Row(), T("去画框", "Draw a box"), "canvas");
            return;
        }
        Note(T("由参考框估算，需复核边缘点分布。", "Estimated from the box. Verify edge coverage.") +
            $"\nX {ring.CenterX:F1}   ·   Y {ring.CenterY:F1}   ·   R {ring.Radius:F1} px   ·   " + T("搜索长度 ", "Search length ") + ring.SearchLength);
        ActionButton(Row(), ready ? T("生成找圆流程", "Create circle flow") : T("应用圆参数", "Apply circle parameters"), "canvas",
            () => { if (ready) _session.StartMeasurement(node, false, true); else _session.CommitParameters(node, JsonDefaults.Element(ring)); });
    }

    private void Wiring(EditorNode node)
    {
        var choices = GuidedWiring.Choices(_session, node);
        if (choices.Count == 0) return;
        Heading(T("选择上游", "Select source"));
        Note(T("点击即连接，已有连线保持不变。Ctrl+Z 可撤销。", "Click to connect. Existing wires are preserved. Undo with Ctrl+Z."));
        foreach (var choice in choices)
            ActionButton(Row(), choice.Label + "  ·  " + choice.Source.Node.NodeId, "canvas", () => GuidedWiring.ConnectChoice(_session, choice));
    }

    private void Heading(string text, int size = 17) => _body.Children.Add(new TextBlock
        { Text = text, FontSize = size, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, size > 20 ? 0 : 16, 0, 6) });

    private void Note(string text, bool alert = false)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new Thickness(0, 0, 0, 6) };
        if (alert) label.SetResourceReference(ForegroundProperty, "StudioWarning");
        _body.Children.Add(label);
    }

    private WrapPanel Row()
    {
        var row = new WrapPanel();
        _body.Children.Add(row);
        return row;
    }

    private void ActionButton(Panel row, string title, string request, Action? apply = null, bool primary = false)
    {
        var button = new Button { Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
            Margin = new Thickness(0, 4, 8, 5), MaxWidth = Math.Max(200, Width - 100) };
        AutomationProperties.SetName(button, title);
        if (primary) button.SetResourceReference(StyleProperty, "StudioPrimaryButton");
        button.Click += (_, _) =>
        {
            try
            {
                if (_session.IsBusy || _session.Revision != _revision)
                    throw new InvalidOperationException(T("工程已变化，请重新打开助手。", "Project changed. Reopen the guide."));
                apply?.Invoke();
                Request = request;
                Close();
            }
            catch (Exception ex) { _error.Text = ex.Message; }
        };
        row.Children.Add(button);
    }
}

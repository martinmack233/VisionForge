using System.Text.Json;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Graph;

namespace VisionPlatform.Editor.Core.Session;

public sealed record WorkflowIssue(EditorNode? Node, string Detail, string Action);

public static class WorkflowCheck
{
    public static IReadOnlyList<WorkflowIssue> Inspect(EditorSession session, bool english = false)
    {
        string T(string zh, string en) => english ? en : zh;
        var issues = new List<WorkflowIssue>();
        var inputs = session.Connections.ToLookup(c => c.Target.Node);
        if (session.InvalidStationSettings)
            issues.Add(new(null, T("工位设置无法读取", "Invalid station settings"),
                T("打开上位机接入，重新指定输入、最终判定及必需字段。", "Check the station input, final decision and required fields.")));
        foreach (var node in session.Nodes.Where(n => n.IsEnabled))
        {
            void Add(string detail, string fix) => issues.Add(new(node, detail, fix));
            foreach (var port in node.Inputs.Where(p => p.Required && !inputs[node].Any(e => e.Target == p)))
                Add($"{port.Name} · {port.TypeName}", T("必需输入未连接。定位此节点，再打开助手选择上游。", "Required input missing. Select this node and reopen the guide to choose a source."));
            if (inputs[node].Any(e => !e.Source.Node.IsEnabled))
                Add(T("上游已禁用", "Disabled source"), T("确认上游后启用或改接其他来源。", "Enable the intended source or reconnect."));
            if (node.TypeId == "ImageInput" && !inputs[node].Any(e => e.Target.Name is "Image" or "FilePath") &&
                string.IsNullOrWhiteSpace(node.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)?.Path))
                Add(T("尚未指定图像", "No image specified"), T("选中此输入，点击导入图像。", "Select this input and import an image."));
            if (node.TypeId is "Threshold" or "CircleEdgePoints" or "Caliper" &&
                session.GuideInput(node) is { PixelFormat: not PixelFormat.Mono8 } image)
                Add(image.PixelFormat.ToString(), T("在上游加「像素格式转换」，目标选 Mono8，再连接 ConvertedImage。", "Add PixelFormatConvert set to Mono8 and connect ConvertedImage."));
            if (!string.IsNullOrWhiteSpace(node.ErrorMessage))
                Add(node.ErrorMessage, T("检查该节点的输入、参数和资源路径。修复后 F5 重跑。", "Check inputs, parameters and resource paths, then rerun with F5."));
            if (!session.CurrentOutputs.TryGetValue(node.NodeId, out var outputs)) continue;
            if (outputs.GetValueOrDefault("Result") is MeasurementResult { Valid: false } m)
            {
                var message = m.ErrorReason ?? T("测量无效", "Invalid measurement");
                var fix = node.TypeId switch
                {
                    "CircleEdgePoints" => CircleHint(node, english, session.GuideInput(node)),
                    "CircleFit" => FitHint(session, node, english),
                    "DistanceMeasure" => T("分别检查 A、B 的有效性、坐标空间、帧和单位。", "Check both endpoints, coordinate space, frame and unit."),
                    _ => T("检查上游是否在同一帧得到有效测量。", "Check for valid measurements from the same frame.")
                };
                Add(message, fix);
            }
            if (node.TypeId == "ResultDisplay" && !inputs[node].Any(e => e.Target.Name is "Decision" or "IsOk"))
                Add(T("仅展示测量", "Measurement only"), T("如要显示合格状态，连接综合判定的 Decision，保留 UNKNOWN。", "Connect Decision to preserve UNKNOWN."));
        }
        if (session.Nodes.Count == 0) return issues;
        var document = session.SnapshotProject();
        foreach (var error in new GraphValidator(session.Registry).Validate(document.ToGraph()).Distinct().Take(8))
        {
            var node = session.Nodes.FirstOrDefault(n => error.Contains(n.NodeId, StringComparison.Ordinal));
            if (node != null && issues.Any(i => i.Node == node && error.Contains(i.Detail.Split(" · ")[0], StringComparison.Ordinal))) continue;
            issues.Add(new(node, error, T("核对端口、参数和条件分支后重试。", "Check ports, parameters and branches.")));
        }
        if (session.IsPartialRun)
            issues.Add(new(null, T("仅运行了局部", "Partial run"), T("按 F5 执行全流程后再看最终判定。", "Press F5 to run the full project.")));
        else if (session.CurrentOutputs.Count != 0)
        {
            var v = StationValues.Resolve(document, session.CurrentOutputs, session.StationSettings?.Options);
            if (v.Conflict || v.NotExecuted || v.HasDecision && v.IsOk == null)
                issues.Add(new(null, v.Conflict ? T("多个判定冲突", "Conflicting decisions") : "UNKNOWN",
                    T("核对最终判定节点、本帧分支、必需字段和上游测量。不要把 UNKNOWN 当作 OK。", "Check decision source, branch, required fields and measurements. UNKNOWN cannot pass.")));
            else if (!v.HasDecision)
                issues.Add(new(null, T("没有产品判定", "No product decision"),
                    T("若只需数值可保留。分拣需另接判定条件并指定公差。", "Data-only projects are valid. For sorting add an explicit decision and tolerances.")));
        }
        return issues;
    }

    public static string FitHint(EditorSession session, EditorNode node, bool english)
    {
        var points = session.Connections.FirstOrDefault(c => c.Target.Node == node && c.Target.Name == "Points")?.Source;
        var minimum = node.Parameters.Deserialize<CircleFitOptions>(JsonDefaults.Options)!.MinimumInliers;
        if (points != null && session.CurrentOutputs.TryGetValue(points.Node.NodeId, out var values) &&
            values.GetValueOrDefault(points.Name) is EdgePointSet set && set.Points.Count < minimum)
            return english
                ? $"{points.Node.Name} supplied {set.Points.Count} points. The fit requires {minimum} inliers. Check the ring and contrast."
                : $"「{points.Node.Name}」仅提供 {set.Points.Count} 个点，拟合至少需要 {minimum} 个内点。请检查搜索环和对比度。";
        return english ? "Inspect the edge count, arc coverage and outliers upstream." : "返回提取圆边缘节点，检查有效点数、覆盖弧度和离群点。";
    }

    public static string CircleHint(EditorNode node, bool english, ImageFrame? image = null)
    {
        var p = node.Parameters.Deserialize<CircleEdgePointsOptions>(JsonDefaults.Options)!;
        var geometry = $"({p.CenterX:0.##}, {p.CenterY:0.##}) · R {p.Radius:0.##} ± {p.SearchLength / 2d:0.#} px";
        if (image is { PixelFormat: PixelFormat.Mono8 })
        {
            // Radial intensity range is a diagnostic only. Do not reinterpret it as a detected edge.
            using var lease = image.Lease();
            var ranges = new List<int>();
            var lines = Math.Min(p.SampleCount, 64);
            var steps = Math.Min(p.SearchLength, 96);
            for (var i = 0; i < lines; ++i)
            {
                var angle = (p.StartAngle + i * p.SweepAngle / (p.SweepAngle == 360 ? lines : lines - 1)) * Math.PI / 180;
                var (sin, cos) = Math.SinCos(angle);
                int low = 255, high = 0;
                for (int j = 0; j <= steps; j++)
                {
                    var r = p.Radius + (j / (double)steps - .5) * p.SearchLength;
                    var x = (int)Math.Round(p.CenterX - image.CoordinateSpace.OriginX + r * cos);
                    var y = (int)Math.Round(p.CenterY - image.CoordinateSpace.OriginY + r * sin);
                    if ((uint)x >= (uint)image.Width || (uint)y >= (uint)image.Height) { high = -1; break; }
                    var v = lease.GetRowSpan(y)[x];
                    low = Math.Min(low, v);
                    high = Math.Max(high, v);
                }
                if (high >= 0) ranges.Add(high - low);
            }
            if (ranges.Count < lines)
                geometry += english ? $" · {lines - ranges.Count}/{lines} rays out of bounds" : $" · {lines - ranges.Count}/{lines} 条采样线越界";
            if (ranges.Count > 0)
            {
                ranges.Sort();
                var span = ranges[ranges.Count / 2];
                geometry += english ? $" · median radial range {span}" : $" · 径向灰度跨度中位数 {span}";
                if (span < p.ContrastThreshold)
                    geometry += english ? " · weak contrast, check exposure and target position" : " · 对比度偏低，请核对曝光与目标位置";
            }
        }
        return geometry + (english
            ? " · Verify the ring on the current part, then polarity and contrast. Locate moving parts before measuring."
            : " · 先核对工件和孔是否落在搜索环，再检查明暗方向、对比度。工件有位移时先定位，勿直接放宽公差。");
    }
}

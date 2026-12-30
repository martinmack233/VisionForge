using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Markup;
using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Editor.Core.Models;

namespace VisionPlatform.Editor.Wpf.Localization;

internal static class EditorResultText
{
    private static readonly Regex BlobRange = new(
        @"\ABlobCount=(-?\d+); accepted range \[(-?\d+), (-?\d+)\]\.\z", RegexOptions.CultureInvariant);

    internal static string Reason(string text)
    {
        if (UiText.Current.Language == "zh-CN" && BlobRange.Match(text) is { Success: true } match)
            return string.Format(UiText.Current["EditorBlobRange"], match.Groups[1].Value,
                match.Groups[2].Value, match.Groups[3].Value);
        // Localize only the known measurement prefixes. Keep user-supplied fields and numeric evidence intact.
        return string.Join(" / ", text.Split(" / ").Select(part =>
        {
            int split = part.IndexOf(" · ", StringComparison.Ordinal);
            if (split > 0 && UiText.HasTerm(part[..split]))
                return UiText.Term(part[..split]) + " · " + UiText.Message(part[(split + 3)..]);
            int dot = part.IndexOf('.');
            int equals = part.IndexOf('=');
            if (dot > 0 && equals > dot && (part[..dot] is "MeasurementA" or "MeasurementB" or "MeasurementC"))
                return UiText.Term(part[..dot]) + " " + UiText.Term(part[(dot + 1)..equals]) + part[equals..];
            return UiText.Message(part);
        }));
    }

    internal static string Overlay(OverlayKind kind, string label) => kind switch
    {
        OverlayKind.Blob when label.StartsWith("Blob ", StringComparison.Ordinal) && int.TryParse(label[5..], out var index)
            => string.Format(UiText.Current["EditorOverlayBlob"], index),
        OverlayKind.Match when label.StartsWith("匹配 ", StringComparison.Ordinal)
            => string.Format(UiText.Current["EditorOverlayMatch"], label[3..]),
        OverlayKind.ReferenceRoi when label == "参考 ROI" => UiText.Current["EditorOverlayReference"],
        OverlayKind.FollowedRoi when label == "跟随 ROI" => UiText.Current["EditorOverlayFollowed"],
        _ => label
    };

    internal static string Detail(OutputDetailField field)
    {
        if (field.Name == "结果" && field.Value == "UNKNOWN") return UiText.Term(field.Value);
        if (field.IsSymbol) return UiText.Term(field.Value);
        if (field.Name == "合法字段")
            return string.Join(", ", field.Value.Split(", ").Select(UiText.Term));
        if (field.Name is "原因" or "错误原因" or "错误" or "说明") return Reason(field.Value);
        return UiText.Current.Language == "en-US" ? field.EnglishValue : field.Value;
    }

    internal static string Summary(OutputValueRow row)
    {
        if (row.Value is InspectionDecision decision) return UiText.Term(decision.Verdict) + " " + Reason(decision.Reason);
        if (row.Value is InspectionReport { IndeterminateReason: { } reason }) return UiText.Term("UNKNOWN") + " " + Reason(reason);
        if (UiText.Current.Language == "en-US") return row.EnglishSummary ?? row.Summary;
        // Localize the typed metadata only. Do not search and replace within OCR, IDs or arbitrary string outputs.
        var value = row.Value switch
        {
            LineFitOutput fit => fit.Result,
            CircleFitOutput fit => fit.Result,
            _ => row.Value
        };
        return value switch
        {
            bool or Enum => UiText.Term(row.Summary),
            InspectionReport r => $"{UiText.Term(r.Verdict)} · 目标数量={r.BlobCount?.ToString() ?? "—"} · 匹配得分={r.MatchScore?.ToString("F3", CultureInfo.InvariantCulture) ?? "—"}"
                + (r.Communication is null ? "" : " · " + UiText.Term(r.Communication.State.ToString())),
            VisionCollection c => WithKind(c.Kind, row.Summary),
            CollectionDisplayResult d => WithKind(d.Collection.Kind, row.Summary),
            VisionItem item => $"{UiText.Term(item.Kind.ToString())} · {UiText.Term(item.State.ToString())} · {item.Origin.Key}",
            MeasurementResult m => $"{UiText.Term(m.Kind)} · {(m.Valid ? "有效" : "无效")} · {m.Unit}"
                + (m.ErrorReason is null ? "" : " · " + Reason(m.ErrorReason)),
            CommunicationStatus c => $"{UiText.Term(c.State.ToString())} · {c.BytesTransferred} B · {UiText.Message(c.Description)}",
            IterationBatch b => $"已完成{b.CompletedCount}/{b.Results.Count} · 完整={UiText.Term(b.Complete.ToString())} · 取消={UiText.Term(b.Cancelled.ToString())}"
                + UiText.Message(b.Error ?? ""),
            _ => row.Summary
        };
    }

    private static string WithKind(VisionItemKind kind, string summary)
    {
        var id = kind.ToString();
        return summary.StartsWith(id + " · ", StringComparison.Ordinal) ? UiText.Term(id) + summary[id.Length..] : summary;
    }

    internal static string Status(string status, string? english, IEnumerable<OutputValueRow>? outputs)
    {
        if (UiText.Current.Language == "en-US") return string.IsNullOrEmpty(english) ? UiText.Message(status) : english;
        if (status.StartsWith("运行失败 · ", StringComparison.Ordinal) && status.IndexOf(" ms · ", StringComparison.Ordinal) is var offset && offset > 0)
        {
            var detail = status[(offset + 6)..].Split("; ");
            for (var i = 0; i < detail.Length; i++)
            {
                var colon = detail[i].IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0) detail[i] = detail[i][..(colon + 2)] + UiText.Message(detail[i][(colon + 2)..]);
            }
            return status[..(offset + 6)] + string.Join("; ", detail);
        }
        if (status == UiText.Current["StatusSameRuntime"]) return UiText.Current["EditorOpenedProject"];
        if (status.Contains(" — ", StringComparison.Ordinal) && outputs?.FirstOrDefault(row => row.Label == status) is { } selected)
            return $"{selected.NodeId}.{UiText.Term(selected.PortName)} — {Summary(selected)}";
        return UiText.Message(status);
    }
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class EditorStatusExtension : MarkupExtension
{
    public bool SingleLine { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = new StatusConverter(SingleLine) };
        binding.Bindings.Add(new Binding("StatusMessage"));
        binding.Bindings.Add(new Binding("EnglishStatusMessage"));
        binding.Bindings.Add(new Binding("SelectedOutputs"));
        binding.Bindings.Add(new Binding(nameof(UiText.Language)) { Source = UiText.Current });
        return binding.ProvideValue(serviceProvider);
    }

    private sealed class StatusConverter(bool singleLine) : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            var status = EditorResultText.Status(values[0] as string ?? "", values[1] as string,
                values[2] as IEnumerable<OutputValueRow>);
            return singleLine ? status.ReplaceLineEndings(" · ") : status;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

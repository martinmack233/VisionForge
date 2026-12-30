using VisionPlatform.Algorithms.Measurement;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Runtime.Execution;

namespace VisionPlatform.Editor.Core.Session;

public sealed partial class EditorSession
{
    private void RecordGeneratedText(SessionExecution execution)
    {
        _englishGeneratedText.Clear();
        var displays = new Dictionary<string, CollectionDisplayResult>(StringComparer.Ordinal);
        var textOutputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var run in execution.SupportingRuns.Append(execution.Result))
            foreach (var (id, node) in run.Nodes)
            {
                if (node.Outputs.GetValueOrDefault("Display") is CollectionDisplayResult display)
                    displays[id] = display;
                if (node.Outputs.GetValueOrDefault("Text") is string text)
                    textOutputs[id] = text;
            }

        var queue = new Queue<(string NodeId, string Port, string Raw, string English)>();
        foreach (var (id, display) in displays)
        {
            var english = EnglishCollectionSummary(display);
            _englishGeneratedText[(id, "Summary")] = english;
            queue.Enqueue((id, "Summary", display.Summary, english));
        }

        // Localize only text from the current CollectionDisplay result, not OCR, file data or a user prefix.
        var forwarders = Connections.Where(c => c.Target.Node.TypeId == "TextDisplay" && c.Target.Name == "String")
            .ToLookup(c => (c.Source.Node.NodeId, c.Source.Name), c => c.Target.Node.NodeId);
        while (queue.TryDequeue(out var source))
        {
            foreach (var target in forwarders[(source.NodeId, source.Port)])
            {
                if (!textOutputs.TryGetValue(target, out var raw) || !raw.EndsWith(source.Raw, StringComparison.Ordinal)) continue;
                var english = raw[..^source.Raw.Length] + source.English;
                if (_englishGeneratedText.TryAdd((target, "Text"), english))
                    queue.Enqueue((target, "Text", raw, english));
            }
        }
    }

    private static string CollectionSize(VisionCollection collection) =>
        $"{collection.Kind} · {collection.Count} {(collection.Count == 1 ? "item" : "items")}";

    private static string EnglishCollectionSummary(CollectionDisplayResult display)
    {
        if (display.Collection.Count == 0) return "Empty collection (0 items)";
        var original = display.Summary;
        return CollectionSize(display.Collection) + original[original.IndexOf(Environment.NewLine, StringComparison.Ordinal)..];
    }

    private static string EnglishNodeSummary(IReadOnlyDictionary<string, object> values, string? generatedText)
    {
        if (values.Values.OfType<IterationBatch>().FirstOrDefault() is { } batch)
            return $"Completed {batch.CompletedCount}/{batch.Results.Count} · Errors {batch.FailedCount}\n" +
                (batch.Cancelled ? "Cancelled · Partial results" : batch.Complete ? "Iteration complete" : "Incomplete · Review errors and pending items");
        if (values.Values.OfType<CollectionDisplayResult>().FirstOrDefault() is { } display) return EnglishCollectionSummary(display);
        if (values.Values.OfType<OcrResult>().FirstOrDefault() is { } ocr)
            return $"Recognition: {ocr.Status} · {ocr.Confidence:P1}\n" + EnglishText(ocr.Success ? ocr.Text : ocr.FailureReason ?? "Not recognized", 160);
        if (values.GetValueOrDefault("Saved") is true && values.GetValueOrDefault("Path") is string path)
            return "Saved · " + Path.GetFileName(path) + (values.GetValueOrDefault("RowCount") is int rows ? $" · {rows} rows" : "");
        if (values.GetValueOrDefault("Text") is string text) return text.Length == 0 ? "(empty text)" : EnglishText(generatedText ?? text, 240);
        return values.Values.OfType<VisionCollection>().FirstOrDefault() is { } collection ? CollectionSize(collection) : "";
    }

    private static string EnglishText(string text, int max) => text.Length <= max ? text : text[..max] + "… (see details for full text)";
    private static string Reason(string? reason) => string.IsNullOrEmpty(reason) ? "" : " · " + reason;

    private static string EnglishOutputSummary(object value) => value switch
    {
        LineFitOutput fit => EnglishOutputSummary(fit.Result),
        CircleFitOutput fit => EnglishOutputSummary(fit.Result),
        VisionCollection c => CollectionSize(c) + " (read-only collection)",
        CollectionDisplayResult display => EnglishCollectionSummary(display),
        IterationBatch batch => $"Completed {batch.CompletedCount}/{batch.Results.Count} · Complete={batch.Complete} · Cancelled={batch.Cancelled}" + Reason(batch.Error),
        IterationTraceStore traces => $"{traces.Traces.Count} debug iterations · Images {traces.RetainedBytes:N0} B",
        CameraFrameInfo frame => $"Capture #{frame.Sequence} · {frame.Width}×{frame.Height} {frame.PixelFormat} · {frame.SourceName}",
        TemplateMatchResult m => $"{(m.Success ? "Match" : "No match")} Score={m.Score:F5} Center=({m.CenterX:F3},{m.CenterY:F3}) Angle={m.AngleDegrees:F3}° Scale={m.Scale:F4}" + Reason(m.FailureReason),
        MeasurementResult m => $"{m.Kind} · {(m.Valid ? "Valid" : "Invalid")} · {m.Unit}" + Reason(m.ErrorReason),
        OcrResult r => $"OCR · {(r.Success ? "Recognized" : "Not recognized")} · {r.Confidence:P1} · {r.Words.Count} words" + Reason(r.FailureReason),
        CodeReadResult r => $"{r.Format} · {(r.Success ? "Recognized" : "Not recognized")} · {r.Codes.Count} codes" + Reason(r.FailureReason),
        YoloInferenceResult r => $"YOLO · {(r.Success ? "Success" : "Failed")} · {r.Detections.Count} detections · {r.ExecutionTime.TotalMilliseconds:F1} ms" + Reason(r.FailureReason),
        EdgePointSet p => $"{p.Points.Count} measured points · {p.CoordinateSpaceId}",
        BlobResults b => $"{b.Count} objects; " + string.Join("; ", b.Items.Take(5).Select(i => $"Area={i.Area}, Center=({i.CenterX:F2},{i.CenterY:F2})")) + (b.Count > 5 ? " … (see fields)" : ""),
        CoordinateTransform2D t => $"{t.SourceSpaceId} → {t.TargetSpaceId} (affine transform)",
        string text => EnglishText(text, 512),
        _ => Summarize(value)
    };
}

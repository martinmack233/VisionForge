using System.Text.Json;
using VisionPlatform.Algorithms.Utilities;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.AI.Inspection;

public sealed record ReviewAttempt(Observation Image, bool WholePart, string FinalNode, string FinalPort, ReplayResult Result);

// The source snapshot stays immutable. A comparison contains only results of the selected graph and endpoint.
public sealed class InspectionReview(HistoryBatch history, InspectionSummary summary)
{
    private readonly Dictionary<CycleKey, Workpiece> parts = summary.Parts.ToDictionary(p => p.Key);
    private readonly Dictionary<HistoryFrame, ReviewAttempt> byImage = [];
    private readonly Dictionary<CycleKey, ReviewAttempt> byPart = [];
    public HistoryBatch History => history;
    public InspectionSummary Summary => summary;
    public IEnumerable<ReviewAttempt> Attempts => byImage.Values.Concat(byPart.Values);
    public int Count => byImage.Count + byPart.Count;
    public Workpiece? Part(Observation image) => parts.GetValueOrDefault(image.Frame.Key);
    public ReviewAttempt? Find(Observation image) => byImage.GetValueOrDefault(image.Frame) ??
        (image.Used ? byPart.GetValueOrDefault(image.Frame.Key) : null);

    public void Reset() { byImage.Clear(); byPart.Clear(); }
    public void Forget(Observation row, bool wholePart)
    {
        if (wholePart) byPart.Remove(row.Frame.Key);
        else byImage.Remove(row.Frame);
    }
    public void Record(ReviewAttempt attempt)
    {
        if (attempt.WholePart) byPart[attempt.Image.Frame.Key] = attempt;
        else byImage[attempt.Image.Frame] = attempt;
    }

    public Verdict Replayed(Workpiece p)
    {
        if (byPart.TryGetValue(p.Key, out var attempt)) return p.Conflict ? Verdict.Unknown : attempt.Result.Decision;
        if (byImage.Count == 0 || !p.Observations.Any(o => o.Used && byImage.ContainsKey(o.Frame))) return Verdict.Unknown;
        var used = p.Observations.Where(x => x.Used).ToDictionary(x => x.Frame.ViewKey);
        return InspectionAggregation.Aggregate(InspectionAggregation.Views(p.Observations[0].Frame.Required), p.Conflict,
            v => used.TryGetValue(v, out var o) ? byImage.GetValueOrDefault(o.Frame)?.Result.Decision ?? Verdict.Unknown : Verdict.Unknown);
    }

    public Accuracy ReplayPartScores => Accuracy.Count(summary.Parts.Select(p => (p.Truth, Replayed(p))));
    public Accuracy ReplayImageScores => Accuracy.Count(summary.Images.Where(o => o.Frame.View.Length != 0 || o.Frame.State != EvidenceState.Missing)
        .Select(o => (o.Frame.Truth, byImage.GetValueOrDefault(o.Frame)?.Result.Decision ?? Verdict.Unknown)));

    public void Export(string folder, CancellationToken ct)
    {
        var demo = history.Frames.Any(f => f.Synthetic);
        var root = InspectionImport.LocalPath(folder, false);
        Directory.CreateDirectory(root);
        if (Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Use a new report folder.");
        var scopes = new (string Name, Accuracy Score)[]{
            ("图片 / Image",summary.ImageScores),("工件记录 / Recorded",summary.RecordedScores),
            ("工件重算 / Calculated",summary.PartScores),("完整工件 / Complete",summary.CompleteScores),
            ("回放图片 / Replay image",ReplayImageScores),("回放工件 / Replay part",ReplayPartScores)};
        object?[] PartRow(Workpiece p) => [p.Key.Batch,p.Key.Part,p.Key.Cycle,p.Key.Line,p.Key.Station,p.Key.Epoch,
            p.Truth.ToString(),p.Recorded.ToString(),p.Calculated.ToString(),p.Error.ToString(),p.Disagrees.ToString(),
            Replayed(p).ToString(),p.Complete.ToString(),string.Join("|",p.Missing),p.Conflict.ToString(),p.Observations[0].Frame.Rule];
        object?[] ImageRow(Observation o)
        {
            var f = o.Frame;
            return [f.EventId,f.Batch,f.Part,f.Cycle,f.ViewKey,f.File,f.Truth.ToString(),f.Decision.ToString(),o.Error.ToString(),
                byImage.GetValueOrDefault(f)?.Result.Decision.ToString(),o.State.ToString(),o.Used.ToString(),o.Repeated,f.RetryOf,
                f.Attempt,f.Source,f.Revision,f.Sha256,f.Truncated.ToString(),f.Note,f.Camera,f.Trigger,f.FrameId,f.Line,f.Station,f.Epoch];
        }
        ExcelTable[] tables = [
            new("汇总 Summary",["范围 / Scope","总数","有效 OK","有效 NG","漏检","过杀","未知","漏检率","过杀率","演示","清单 SHA256","含触发台账"],
                scopes.Select(s=>new object?[]{s.Name,s.Score.Total,s.Score.TrueOk,s.Score.TrueNg,s.Score.Misses,
                    s.Score.Overkills,s.Score.Unknown,s.Score.MissRate,s.Score.OverkillRate,demo.ToString(),history.Digest,history.HasRoster.ToString()}),[]),
            new("工件 Parts",["批次","工件","轮次","产线","工位","来源周期","真值","历史","重算","结论","不一致","回放","完整","缺项","冲突","规则"],
                summary.Parts.Select(PartRow),[]),
            new("视图 Images",["事件","批次","工件","轮次","视图","图片","真值","历史","结论","回放","状态","参与","重复","重试来源",
                "次数","判定来源","真值版本","图片 SHA256","截断","备注","相机","触发","帧","产线","工位","来源周期"],summary.Images.Select(ImageRow),[]),
            new("回放 Replay",["事件","工件级","运行 ID","工程 SHA256","终判端口","回放","未执行的输出","错误"],Attempts.Select(a=>
                new object?[]{a.Image.Frame.EventId,a.WholePart.ToString(),a.Result.RunId.ToString(),a.Result.GraphHash,
                    a.FinalNode+"."+a.FinalPort,a.Result.Decision.ToString(),string.Join(", ",a.Result.Excluded),a.Result.Error}),[])];
        var book = Path.Combine(root, "review.xlsx");
        var audit = Path.Combine(root, "evidence.json");
        bool createdBook = false, createdAudit = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            using (var file = new FileStream(book, FileMode.CreateNew))
            {
                createdBook = true;
                ExcelWorkbook.WriteReport(file, tables, ct);
            }
            using var stream = new FileStream(audit, FileMode.CreateNew);
            createdAudit = true;
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartObject();
            writer.WriteNumber("schema_version", 1);
            writer.WriteBoolean("demo", demo);
            writer.WriteString("source_sha256", history.Digest);
            writer.WriteString("expected_graph_sha256", history.ProjectHash);
            writer.WriteBoolean("roster", history.HasRoster);
            void Rows<T>(string name, IEnumerable<T> items)
            {
                writer.WriteStartArray(name);
                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    JsonSerializer.Serialize(writer, item, JsonDefaults.Options);
                }
                writer.WriteEndArray();
            }
            Rows("images", summary.Images);
            Rows("parts", summary.Parts.Select(p => new { p.Key, p.Truth, p.Recorded, p.Calculated, p.Disagrees, p.Missing, p.Complete, p.Conflict, Replay = Replayed(p) }));
            Rows("replays", Attempts.Select(a => new { a.Image.Frame.Key, a.Image.Frame.EventId, a.WholePart, a.FinalNode, a.FinalPort, a.Result }));
            writer.WriteEndObject();
        }
        catch
        {
            if (createdBook) File.Delete(book);
            if (createdAudit) File.Delete(audit);
            throw;
        }
    }
}

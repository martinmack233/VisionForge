using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionPlatform.AI.Inspection;

public enum Verdict { Unknown, OK, NG }
public enum ErrorKind { Unknown, Correct, Miss, Overkill }
public enum EvidenceState { Ready, Waiting, Missing, Failed, Cancelled, Conflict, Superseded, Unlinked }
public readonly record struct CycleKey(string Line, string Station, string Batch, string Part, string Cycle, string Epoch);

// A frame is immutable. Never replace a recorded verdict with a replay, nor infer truth from a filename.
public sealed record HistoryFrame
{
    public string EventId { get; init; } = "";
    public string File { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public string Batch { get; init; } = "";
    public string Line { get; init; } = "";
    public string Station { get; init; } = "";
    public string Epoch { get; init; } = "";
    public string Part { get; init; } = "";
    public string Cycle { get; init; } = "";
    public string View { get; init; } = "";
    public string Slot { get; init; } = "";
    public string Camera { get; init; } = "";
    public string Trigger { get; init; } = "";
    public string FrameId { get; init; } = "";
    public string SourceNode { get; init; } = "";
    public string Required { get; init; } = "";
    public string Optional { get; init; } = "";
    public string Rule { get; init; } = "";
    public string Source { get; init; } = "";
    public string Revision { get; init; } = "";
    public string TruthSource { get; init; } = "";
    public Verdict ModelDecision { get; init; }
    public Verdict NodeDecision { get; init; }
    public bool Synthetic { get; init; }
    public string Note { get; init; } = "";
    public string Details { get; init; } = "";
    public DateTimeOffset? CapturedAt { get; init; }
    public DateTimeOffset? ReceivedAt { get; init; }
    public int Attempt { get; init; } = 1;
    public string RetryOf { get; init; } = "";
    public bool Selected { get; init; }
    public bool Truncated { get; init; }
    public EvidenceState State { get; init; } = EvidenceState.Ready;
    public Verdict Truth { get; init; }
    public Verdict Decision { get; init; }
    public Verdict PartTruth { get; init; }
    public Verdict PartDecision { get; init; }
    [JsonIgnore] public string ViewKey => Slot.Length == 0 ? View : $"{View}/{Slot}";
    [JsonIgnore] public CycleKey Key => new(Line, Station, Batch, Part, Cycle, Epoch);
    [JsonIgnore] public bool Keyed => Batch.Length > 0 && Part.Length > 0 && Cycle.Length > 0;
}

public sealed record HistoryBatch(string Root, string Digest, IReadOnlyList<HistoryFrame> Frames,
    string ProjectHash = "", string FinalNode = "", string FinalPort = "IsOk", bool HasRoster = false);

public sealed record Observation(HistoryFrame Frame, EvidenceState State, bool Used, int Repeated = 0)
{
    public Verdict Decision => State == EvidenceState.Ready ? Frame.Decision : Verdict.Unknown;
    public ErrorKind Error => Accuracy.Classify(Frame.Truth, Decision);
}

public sealed record Workpiece(CycleKey Key, IReadOnlyList<Observation> Observations, string[] Missing,
    bool Complete, bool Conflict, Verdict Truth, Verdict Recorded, Verdict Calculated)
{
    public bool Disagrees => Calculated != Verdict.Unknown && Recorded != Verdict.Unknown && Recorded != Calculated;
    public ErrorKind Error => Accuracy.Classify(Truth, Calculated);
}

public sealed record Accuracy(int Total, int TrueOk, int TrueNg, int Misses, int Overkills)
{
    public int Unknown => Total - TrueOk - TrueNg;
    public double? MissRate => TrueNg == 0 ? null : (double)Misses / TrueNg;
    public double? OverkillRate => TrueOk == 0 ? null : (double)Overkills / TrueOk;
    public static ErrorKind Classify(Verdict truth, Verdict predicted) =>
        truth == Verdict.Unknown || predicted == Verdict.Unknown ? ErrorKind.Unknown :
        truth == predicted ? ErrorKind.Correct : truth == Verdict.NG ? ErrorKind.Miss : ErrorKind.Overkill;

    public static Accuracy Count(IEnumerable<(Verdict Truth, Verdict Predicted)> pairs)
    {
        int total = 0, ok = 0, ng = 0, miss = 0, overkill = 0;
        foreach (var (truth, predicted) in pairs)
        {
            total++;
            var result = Classify(truth, predicted);
            if (result == ErrorKind.Unknown) continue;
            if (truth == Verdict.OK) ok++; else ng++;
            if (result == ErrorKind.Miss) miss++;
            if (result == ErrorKind.Overkill) overkill++;
        }
        return new(total, ok, ng, miss, overkill);
    }
}

public sealed record InspectionSummary(Observation[] Images, Workpiece[] Parts, int Repeated, int Unlinked)
{
    public Accuracy ImageScores { get; } = Accuracy.Count(Images.Where(x => x.Frame.View.Length != 0 || x.Frame.State != EvidenceState.Missing)
        .Select(x => (x.Frame.Truth, x.Decision)));
    public Accuracy PartScores { get; } = Accuracy.Count(Parts.Select(x => (x.Truth, x.Calculated)));
    public Accuracy CompleteScores { get; } = Accuracy.Count(Parts.Where(p => p.Complete).Select(x => (x.Truth, x.Calculated)));
    public Accuracy RecordedScores { get; } = Accuracy.Count(Parts.Select(x => (x.Truth, x.Recorded)));
    public int Conflicts { get; } = Images.Count(x => x.State == EvidenceState.Conflict);
}

public static class InspectionAggregation
{
    internal static string[] Views(string s) => s.Split(['|', ';', ',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    internal static Verdict Aggregate(string[] required, bool conflict, Func<string, Verdict> decision)
    {
        if (conflict || required.Length == 0) return Verdict.Unknown;
        if (required.Any(v => decision(v) == Verdict.NG)) return Verdict.NG;
        return required.All(v => decision(v) == Verdict.OK) ? Verdict.OK : Verdict.Unknown;
    }

    public static InspectionSummary Analyze(IEnumerable<HistoryFrame> rows, CancellationToken ct = default)
    {
        var unique = new List<Observation>();
        int repeat = 0;
        foreach (var group in rows.GroupBy(f => (f.Line, f.Station, f.Epoch, f.EventId)))
        {
            ct.ThrowIfCancellationRequested();
            var versions = group.Distinct().ToArray();
            bool duplicateId = versions.Length != 1;
            repeat += group.Count() - versions.Length;
            foreach (var f in versions)
                unique.Add(new(f, duplicateId ? EvidenceState.Conflict : f.State, false, group.Count() - versions.Length));
        }
        var images = new List<Observation>();
        var parts = new List<Workpiece>();
        int unlinked = 0;
        foreach (var cycle in unique.GroupBy(o => o.Frame.Key))
        {
            ct.ThrowIfCancellationRequested();
            var observations = cycle.ToList();
            var first = observations[0].Frame;
            var required = Views(observations.FirstOrDefault(o => o.Frame.Required.Length > 0)?.Frame.Required ?? "");
            var optional = Views(first.Optional);
            if (!first.Keyed || required.Length == 0 || observations.Any(o => o.Frame.View.Length == 0 && o.Frame.State != EvidenceState.Missing))
            {
                unlinked += observations.Count;
                images.AddRange(observations);
                continue;
            }
            bool conflict = required.Intersect(optional).Any() || observations.Any(o =>
                o.State == EvidenceState.Conflict || o.Frame.Rule != first.Rule ||
                !Views(o.Frame.Required).SequenceEqual(required) || !Views(o.Frame.Optional).SequenceEqual(optional) ||
                o.Frame.View.Length != 0 && !required.Contains(o.Frame.ViewKey) && !optional.Contains(o.Frame.ViewKey));
            Verdict Resolve(Func<HistoryFrame, Verdict> field)
            {
                var known = observations.Select(o => field(o.Frame)).Where(v => v != Verdict.Unknown).Distinct().ToArray();
                if (known.Length > 1) conflict = true;
                return known.Length == 1 ? known[0] : Verdict.Unknown;
            }
            var truth = Resolve(f => f.PartTruth);
            var recorded = Resolve(f => f.PartDecision);
            var used = new Dictionary<string, Observation>(StringComparer.Ordinal);
            var audit = new List<Observation>();
            foreach (var view in observations.GroupBy(o => o.Frame.ViewKey))
            {
                var frames = view.ToArray();
                var marked = frames.Where(v => v.Frame.Selected).ToArray();
                var valid = frames.Where(v => v.State == EvidenceState.Ready).ToArray();
                var attempts = frames.ToLookup(o => o.Frame.EventId);
                // A retry may supersede a failed capture. Never choose between successful frames by their verdict.
                bool ambiguous = marked.Length > 1 || (marked.Length == 0 && valid.Length > 1) ||
                    frames.Any(o => o.State == EvidenceState.Conflict) ||
                    frames.Any(o => o.Frame.RetryOf.Length > 0 && !attempts[o.Frame.RetryOf].Any(p => p.Frame.Attempt < o.Frame.Attempt));
                if (ambiguous) conflict = true;
                var chosen = ambiguous ? null : (marked.SingleOrDefault() ?? valid.SingleOrDefault());
                foreach (var frame in frames)
                {
                    var active = frame == chosen && frame.State == EvidenceState.Ready;
                    var current = frame with
                    {
                        Used = active,
                        State = ambiguous ? EvidenceState.Conflict :
                        !active && frame.State == EvidenceState.Ready ? EvidenceState.Superseded : frame.State
                    };
                    audit.Add(current);
                    if (active) used[view.Key] = current;
                }
            }
            var missing = required.Where(v => !used.TryGetValue(v, out var obs) || obs.Decision == Verdict.Unknown).ToArray();
            var complete = !conflict && missing.Length == 0;
            var result = Aggregate(required, conflict, v => used.GetValueOrDefault(v)?.Decision ?? Verdict.Unknown);
            parts.Add(new(cycle.Key, audit, missing, complete, conflict, truth, recorded, result));
            images.AddRange(audit);
        }
        return new(images.ToArray(), parts.ToArray(), repeat, unlinked);
    }
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace VisionPlatform.AI.Inspection;

public static class InspectionImport
{
    public const int MaxFrames = 100000;
    private const int MaxBytes = 64 * 1024 * 1024;

    public static string LocalPath(string path, bool mustExist = true)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//"))
            throw new InvalidDataException("请选择本机磁盘上的文件 / Local files only.");
        var absolute = Path.GetFullPath(path);
        var drive = Path.GetPathRoot(absolute)!;
        if (absolute[drive.Length..].Contains(':') || new DriveInfo(drive).DriveType == DriveType.Network)
            throw new InvalidDataException("禁止网络位置或备用数据流 / Local files only.");
        var cursor = drive;
        foreach (var part in absolute[drive.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            cursor = Path.Combine(cursor, part);
            if ((File.Exists(cursor) || Directory.Exists(cursor)) && File.GetAttributes(cursor).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("请使用实际路径 / Links are not allowed.");
        }
        if (mustExist && !File.Exists(absolute)) throw new FileNotFoundException(Path.GetFileName(absolute));
        return absolute;
    }

    public static string Inside(string root, string path, bool mustExist = true)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('\\') || path.StartsWith('/') ||
            path.Split('/', '\\').Contains("..") || path.IndexOfAny(['*', '?']) >= 0)
            throw new InvalidDataException("无效的文件引用 / Invalid file reference.");
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path, folder);
        if (!full.StartsWith(folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("资源超出目录 / Resource outside its folder.");
        return LocalPath(full, mustExist);
    }

    public static string Hash(string file, CancellationToken ct = default)
    {
        using var stream = File.OpenRead(file);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        int n;
        while ((n = stream.Read(buffer)) > 0) { ct.ThrowIfCancellationRequested(); sha.AppendData(buffer, 0, n); }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public static string Image(HistoryBatch batch, HistoryFrame frame, CancellationToken ct)
    {
        var path = Inside(batch.Root, frame.File);
        if (frame.Sha256.Length > 0 && !Hash(path, ct).Equals(frame.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("图片指纹已变化 / Image hash mismatch.");
        return path;
    }

    public static HistoryBatch Read(string input, CancellationToken ct = default)
    {
        string path = LocalPath(input), root = Path.GetDirectoryName(path)!;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is 0 or > MaxBytes) throw new InvalidDataException("空文件或超过 64 MiB / Empty or oversized file.");
        var digest = Hash(path, ct);
        var frames = new List<HistoryFrame>();
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roster = new HashSet<CycleKey>();
        var encoding = new UTF8Encoding(false, true);
        string Value(string key) => settings.GetValueOrDefault(key, "");
        void Add(Dictionary<string, string> values, bool expected = false)
        {
            ct.ThrowIfCancellationRequested();
            if (frames.Count >= MaxFrames) throw new InvalidDataException("请按批次导入，最多 100000 行 / Split the file by batch.");
            try
            {
                foreach (var key in new[] { "project_sha256", "final_node_id", "final_port" })
                {
                    if (!values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) continue;
                    if (Value(key).Length > 0 && Value(key) != value.Trim()) throw new InvalidDataException("Inconsistent " + key);
                    settings[key] = value.Trim();
                }
                var frame = Parse(values, settings, frames.Count + 1, expected);
                if (frame.File.Length > 0)
                {
                    if (Path.IsPathRooted(frame.File)) throw new InvalidDataException("图片需用相对路径 / Use relative image paths.");
                    Inside(root, frame.File, false);
                }
                if (expected && (!frame.Keyed || frame.Required.Length == 0 || !roster.Add(frame.Key)))
                    throw new InvalidDataException("触发清单缺键或重复 / Missing or duplicate roster key.");
                frames.Add(frame);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            { throw new InvalidDataException($"#{frames.Count + 1} · {e.Message}", e); }
        }
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".csv":
                using (var reader = new TextFieldParser(file, encoding, true, true))
                {
                    reader.SetDelimiters(",");
                    reader.HasFieldsEnclosedInQuotes = true;
                    var columns = reader.ReadFields() ?? throw new InvalidDataException("CSV header");
                    if (columns.Length > 128 || columns.Any(string.IsNullOrWhiteSpace) ||
                        columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
                        throw new InvalidDataException("CSV 列名为空或重复 / Check CSV column names.");
                    while (!reader.EndOfData)
                    {
                        var cells = reader.ReadFields()!;
                        if (cells.Length != columns.Length) throw new InvalidDataException($"CSV #{reader.LineNumber}");
                        Add(columns.Zip(cells).ToDictionary(p => p.First, p => p.Second, StringComparer.OrdinalIgnoreCase));
                    }
                }
                break;
            case ".jsonl":
                using (var reader = new StreamReader(file, encoding, true))
                    while (reader.ReadLine() is { } line)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        using var item = JsonDocument.Parse(line);
                        Add(Fields(item.RootElement));
                    }
                break;
            case ".json":
                using (var doc = JsonDocument.Parse(file))
                {
                    var data = doc.RootElement;
                    if (data.GetProperty("schema_version").GetInt32() != 1) throw new InvalidDataException("schema_version");
                    settings = Fields(data, "frames", "expected");
                    if (data.TryGetProperty("expected", out var expected))
                        foreach (var item in expected.EnumerateArray()) Add(Fields(item), true);
                    foreach (var item in data.GetProperty("frames").EnumerateArray()) Add(Fields(item));
                }
                break;
            default: throw new InvalidDataException("CSV / JSONL / JSON");
        }
        if (frames.Count == 0) throw new InvalidDataException("没有记录 / No observations.");
        if (frames.Any(f => f.Synthetic) && frames.Any(f => !f.Synthetic))
            throw new InvalidDataException("演示与正式记录请分开导入 / Separate synthetic and production records.");
        if (Value("project_sha256").Length > 0 && !Regex.IsMatch(Value("project_sha256"), "^[A-Fa-f0-9]{64}$"))
            throw new InvalidDataException("project_sha256");
        if (roster.Count > 0)
        {
            if (frames.Any(f => !roster.Contains(f.Key))) throw new InvalidDataException("有触发清单外的记录 / Event outside roster.");
            var received = frames.Where(f => f.View.Length > 0).Select(f => f.Key).ToHashSet();
            var metadata = frames.Take(roster.Count).ToDictionary(f => f.Key);
            for (int n = roster.Count; n < frames.Count; n++)
            {
                var f = frames[n]; var expected = metadata[f.Key];
                if (f.PartTruth != Verdict.Unknown && expected.PartTruth != Verdict.Unknown && f.PartTruth != expected.PartTruth ||
                    f.PartDecision != Verdict.Unknown && expected.PartDecision != Verdict.Unknown && f.PartDecision != expected.PartDecision)
                    throw new InvalidDataException("台账结论冲突 / Conflicting roster verdict.");
                frames[n] = f with
                {
                    PartTruth = f.PartTruth == Verdict.Unknown ? expected.PartTruth : f.PartTruth,
                    PartDecision = f.PartDecision == Verdict.Unknown ? expected.PartDecision : f.PartDecision,
                    Required = f.Required.Length == 0 ? expected.Required : f.Required,
                    Optional = f.Optional.Length == 0 ? expected.Optional : f.Optional,
                    Rule = f.Rule.Length == 0 ? expected.Rule : f.Rule
                };
            }
            frames.RemoveAll(f => f.View.Length == 0 && f.State == EvidenceState.Missing && received.Contains(f.Key));
        }
        return new(root, digest, frames, Value("project_sha256"), Value("final_node_id"),
            Value("final_port") is { Length: > 0 } p ? p : "IsOk", roster.Count > 0);
    }

    private static Dictionary<string, string> Fields(JsonElement item, params string[] skip)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in item.EnumerateObject())
        {
            if (skip.Contains(prop.Name)) continue;
            var v = prop.Value;
            d.Add(prop.Name, v.ValueKind == JsonValueKind.Array && prop.Name is "required_views" or "optional_views"
                ? string.Join("|", v.EnumerateArray().Select(x => x.GetString())) : v.ToString().Trim());
        }
        return d;
    }

    private static HistoryFrame Parse(Dictionary<string, string> row, Dictionary<string, string> settings, int n, bool expected)
    {
        string Get(params string[] keys)
        {
            foreach (var key in keys)
                if (row.TryGetValue(key, out var cell) && !string.IsNullOrWhiteSpace(cell)) return cell.Trim();
            // Only identity context and shared rule metadata can be inherited from a manifest.
            foreach (var key in keys)
                if (key is "line_id" or "station_id" or "source_epoch" or "batch" or "batch_id" or "cycle" or
                    "inspection_cycle_id" or "required_views" or "optional_views" or "rule_version" or "truth_revision" or
                    "decision_source" or "truth_source" or "synthetic" &&
                    settings.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text)) return text.Trim();
            return "";
        }
        static Verdict Decision(string value) => value.ToUpperInvariant() switch
        {
            "OK" or "PASS" or "合格" or "正常" => Verdict.OK,
            "NG" or "FAIL" or "不合格" or "缺陷" => Verdict.NG,
            "" or "?" or "UNKNOWN" or "未知" or "待复判" => Verdict.Unknown,
            _ => throw new InvalidDataException("判定只支持 OK / NG / UNKNOWN")
        };
        static bool Flag(string value) => value.ToUpperInvariant() switch
        {
            "1" or "TRUE" or "是" => true,
            "0" or "FALSE" or "否" or "" => false,
            _ => throw new InvalidDataException("true / false")
        };
        static DateTimeOffset? Time(string value) => value.Length == 0 ? null :
            Regex.IsMatch(value, @"(Z|[+-]\d\d:\d\d)$") ? DateTimeOffset.Parse(value, CultureInfo.InvariantCulture) :
            throw new InvalidDataException("时间须含时区 / UTC offset required.");
        var id = Get("event_id", "事件ID");
        var decision = Decision(Get("decision", "predicted_quality", "result", "判定", "流程判定"));
        var file = Get("file", "image", "图片", "文件");
        var hash = Get("image_sha256", "source_sha256");
        if (hash.Length != 0 && !Regex.IsMatch(hash, "^[A-Fa-f0-9]{64}$")) throw new InvalidDataException("image_sha256");
        var state = expected ? EvidenceState.Missing : Get("status", "状态").ToLowerInvariant() switch
        {
            "" or "ready" or "completed" or "success" or "完成" => EvidenceState.Ready,
            "failed" or "失败" => EvidenceState.Failed,
            "cancelled" or "canceled" or "取消" => EvidenceState.Cancelled,
            "missing" or "timeout" or "缺帧" => EvidenceState.Missing,
            "waiting" or "pending" => EvidenceState.Waiting,
            _ => throw new InvalidDataException("status")
        };
        if (state == EvidenceState.Ready && decision == Verdict.Unknown && file.Length == 0)
            throw new InvalidDataException("缺少图片或明确的流程判定 / Provide file or decision.");
        int attempt = Get("attempt") is { Length: > 0 } value ? int.Parse(value, CultureInfo.InvariantCulture) : 1;
        if (attempt < 1) throw new InvalidDataException("attempt");
        return new()
        {
            EventId = id.Length > 0 ? id : $"@row-{n}",
            File = file,
            Sha256 = hash.ToUpperInvariant(),
            Attempt = attempt,
            Line = Get("line_id"),
            Station = Get("station_id"),
            Epoch = Get("source_epoch"),
            Batch = Get("batch", "batch_id", "批次"),
            Part = Get("part", "workpiece_id", "工件", "工件ID"),
            Cycle = Get("cycle", "inspection_cycle_id", "轮次"),
            View = expected ? "" : Get("view", "view_id", "视图"),
            Slot = Get("capture_slot"),
            Camera = Get("camera_id", "相机"),
            Required = Get("required_views", "必需视图"),
            Optional = Get("optional_views"),
            Rule = Get("rule_version"),
            Trigger = Get("trigger_id"),
            FrameId = Get("frame_id"),
            SourceNode = Get("source_node_id"),
            Selected = Flag(Get("selected")),
            RetryOf = Get("retry_of"),
            Truncated = Flag(Get("truncated")),
            Truth = Decision(Get("truth", "ground_truth_quality", "真值")),
            Decision = decision,
            TruthSource = Get("truth_source"),
            Synthetic = Flag(Get("synthetic")),
            ModelDecision = Decision(Get("model_decision")),
            NodeDecision = Decision(Get("node_decision")),
            PartTruth = Decision(Get("part_truth", "工件真值")),
            PartDecision = Decision(Get("part_decision", "工件判定")),
            Source = Get("decision_source"),
            Revision = Get("truth_revision"),
            Note = Get("reason", "原因"),
            CapturedAt = Time(Get("captured_at")),
            ReceivedAt = Time(Get("received_at")),
            State = state,
            Details = Get("details", "trace", "证据")
        };
    }
}

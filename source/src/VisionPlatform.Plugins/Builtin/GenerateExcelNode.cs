using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using VisionPlatform.Algorithms.Utilities;
using VisionPlatform.Contracts.Collections;
using VisionPlatform.Contracts.Measurement;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Contracts.Results;

namespace VisionPlatform.Plugins.Builtin;

public sealed record ExcelHeaders
{
    [DisplayName("序号列")] public string Index { get; init; } = "对象序号";
    [DisplayName("文字列")] public string Text { get; init; } = "识别文字";
    [DisplayName("编号列")] public string Identifier { get; init; } = "编号";
    [DisplayName("置信度列")] public string Confidence { get; init; } = "置信度";
    [DisplayName("测量列")] public string Measurement { get; init; } = "测量值";
    [DisplayName("判定列")] public string Decision { get; init; } = "OK/NG";
    [DisplayName("布尔值列")] public string IsOk { get; init; } = "是否合格";
    [DisplayName("图像路径列")] public string ImagePath { get; init; } = "图像路径";

    public string For(string key) => key switch
    {
        "Index" => Index, "Text" => Text, "Identifier" => Identifier, "Confidence" => Confidence,
        "Measurement" => Measurement, "Decision" => Decision, "IsOk" => IsOk, "ImagePath" => ImagePath,
        _ => throw new ArgumentException("未支持的 Excel 字段：" + key)
    };
}

public sealed record GenerateExcelOptions
{
    [DisplayName("输出目录")] public string OutputDirectory { get; init; } = "";
    [DisplayName("文件名（可省略 .xlsx）")] public string FileName { get; init; } = "results";
    [DisplayName("工作表名称")] public string SheetName { get; init; } = "检测结果";
    [DisplayName("同名处理")] public FileCollisionPolicy Collision { get; init; }
    [DisplayName("列勾选与顺序")] public string Fields { get; init; } = "Index,Text,Confidence";
    [DisplayName("中文表头")] public ExcelHeaders Headers { get; init; } = new();
    [DisplayName("测量字段键"), Description("例如 Distance。集合可选实际存在的数值字段，如面积 Area。")]
    public string MeasurementKey { get; init; } = "Distance";
    [DisplayName("最大数据行数"), Range(1, 50_000)] public int MaximumRows { get; init; } = 10_000;
}

public sealed class GenerateExcelNode : NodeBase<GenerateExcelOptions>
{
    public static IReadOnlyList<string> FieldKeys { get; } = Array.AsReadOnly(
        new[] { "Index", "Text", "Identifier", "Confidence", "Measurement", "Decision", "IsOk", "ImagePath" });

    public override NodeDescriptor Descriptor => Describe("GenerateExcel",
        [new("OCR", typeof(OcrResult), false), new("Measurement", typeof(MeasurementResult), false),
         new("Decision", typeof(InspectionDecision), false), new("Collection", typeof(VisionCollection), false),
         new("Item", typeof(VisionItem), false), new("Text", typeof(string), false),
         new("Identifier", typeof(string), false), new("ImagePath", typeof(string), false), new("IsOk", typeof(bool), false)],
        [new("Path", typeof(string)), new("RowCount", typeof(int)), new("Saved", typeof(bool)), new("MissingFields", typeof(string))]);

    protected override IReadOnlyList<string> Validate(GenerateExcelOptions p)
    {
        if (string.IsNullOrWhiteSpace(p.SheetName) || p.SheetName.Length > 31 || p.SheetName.StartsWith('\'') || p.SheetName.EndsWith('\'') ||
            p.SheetName.IndexOfAny(['[', ']', ':', '*', '?', '/', '\\']) >= 0 || p.SheetName.Any(char.IsControl))
            return ["工作表名称最多 31 个字符，且不能含 Excel 保留字符。"];
        var fields = Fields(p);
        if (fields.Length == 0 || fields.Distinct().Count() != fields.Length || fields.Any(f => !FieldKeys.Contains(f)))
            return ["请选择受支持的 Excel 列，每列仅能出现一次。"];
        if (p.Headers is null || fields.Select(p.Headers.For).Any(h => string.IsNullOrWhiteSpace(h) || h.Length > 128) ||
            p.MaximumRows is < 1 or > 50_000 || !Enum.IsDefined(p.Collision) ||
            fields.Contains("Measurement") && (string.IsNullOrWhiteSpace(p.MeasurementKey) || p.MeasurementKey.Length > 80))
            return ["请检查表头、行数预算、同名规则及测量字段键。"];
        try { _ = AtomicOutputFile.FileName(p.FileName, ".xlsx"); } catch (ArgumentException e) { return [e.Message]; }
        return [];
    }

    public override ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext c, CancellationToken ct)
    {
        var p = c.Parameters<GenerateExcelOptions>();
        var fields = Fields(p);
        var inputs = new[] { "OCR", "Measurement", "Decision", "Collection", "Item", "Text" }
            .Where(c.Inputs.ContainsKey).ToArray();
        if (inputs.Length > 1 || inputs.Length == 0 && !c.Inputs.Keys.Any(k => k is "IsOk" or "Identifier" or "ImagePath"))
            throw new ArgumentException("请连接一类主结果。Identifier、ImagePath 和 IsOk 可作为公共列。");
        c.TryInput<VisionCollection>("Collection", out var collection);
        c.TryInput<VisionItem>("Item", out var single);
        c.TryInput<OcrResult>("OCR", out var ocr);
        c.TryInput<MeasurementResult>("Measurement", out var measurement);
        c.TryInput<InspectionDecision>("Decision", out var decision);
        c.TryInput<string>("Text", out var text);
        c.TryInput<string>("ImagePath", out var imagePath);
        c.TryInput<string>("Identifier", out var identifier);
        bool? sharedOk = decision is { IsIndeterminate: true } ? null :
            c.TryInput<bool>("IsOk", out var flag) ? flag : decision?.IsOk;
        if (ocr?.Status is OcrStatus.MissingLanguageModel or OcrStatus.EngineError or OcrStatus.ResourceLimit)
            throw new InvalidOperationException(ocr.FailureReason ?? "OCR 未执行成功。");
        var count = collection?.Count ?? 1;
        if (count > p.MaximumRows) throw new ArgumentException("Excel 行数超过预算，请筛选或分批。");
        var missing = new HashSet<string>();
        var rows = 0;
        var path = AtomicOutputFile.Write(c.ResourceRoot, p.OutputDirectory, AtomicOutputFile.FileName(p.FileName, ".xlsx"),
            p.Collision, stream => rows = ExcelWorkbook.Write(stream, p.SheetName, fields.Select(p.Headers.For).ToArray(), Rows(), p.MaximumRows, ct), ct);
        return ValueTask.FromResult(new NodeOutput(new Dictionary<string, object>
        {
            ["Path"] = path, ["RowCount"] = rows, ["Saved"] = true,
            ["MissingFields"] = string.Join(", ", fields.Where(missing.Contains))
        }));

        IEnumerable<object?[]> Rows()
        {
            for (var i = 0; i < count; i++)
            {
                var item = collection?.Items[i] ?? single;
                var values = item?.Fields;
                CollectionValue Field(string key) => values?.GetValueOrDefault(key) ?? default;
                var ok = sharedOk ?? item?.State switch
                {
                    BusinessState.Ok when item is IterationItem or MeasurementItem => true,
                    BusinessState.Ng => false,
                    _ => null
                };
                var row = new object?[fields.Length];
                for (var col = 0; col < fields.Length; col++)
                {
                    row[col] = fields[col] switch
                    {
                        "Index" => item?.Origin.SourceIndex ?? i,
                        "Text" => ocr?.Text ?? text ?? Field("Text").Text,
                        "Identifier" => identifier ?? Field("Identifier").Text,
                        "Confidence" => ocr?.Confidence ?? Field("Confidence").Number,
                        "Measurement" => measurement?.Values.TryGetValue(p.MeasurementKey, out var n) == true ? n : Field(p.MeasurementKey).Number,
                        "Decision" => ok is { } passed ? passed ? "OK" : "NG" : null,
                        "IsOk" => ok,
                        "ImagePath" => imagePath ?? Field("ImagePath").Text,
                        _ => null
                    };
                    if (row[col] is null) missing.Add(fields[col]);
                }
                yield return row;
            }
        }
    }

    private static string[] Fields(GenerateExcelOptions p) =>
        (p.Fields ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}

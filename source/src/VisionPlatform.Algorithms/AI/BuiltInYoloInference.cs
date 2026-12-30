using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;
using VisionPlatform.Algorithms.Recognition;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Recognition;
using VisionPlatform.Imaging;

namespace VisionPlatform.Algorithms.AI;

/// <summary>Runs single-file ONNX object detection exports in the application process.</summary>
public sealed class BuiltInYoloInference : IYoloInference, IAsyncDisposable
{
    public const string ServiceKey = "yolo.onnx.cpu";
    private const int MaximumModelBytes = 256 * 1024 * 1024;
    private const long MaximumOutputValues = 25_000_000;
    private const int ModelCacheCapacity = 2;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly LinkedList<Model> _models = new();
    private bool _disposed;

    /// <summary>Use the same loader and verified bytes as inference, without running the model.</summary>
    public static async Task<string> CheckInputAsync(VerifiedYoloDeployment deployment, CancellationToken ct = default)
    {
        await using var probe = new BuiltInYoloInference();
        var options = new YoloInferenceOptions { ModelPath = deployment.ModelPath, ExpectedModelSha256 = deployment.ModelSha256 };
        var model = await Task.Run(() => probe.GetModel(options, ct), ct).ConfigureAwait(false);
        if ((model.Height > 0 && model.Height != deployment.InputSize) || (model.Width > 0 && model.Width != deployment.InputSize))
            throw new InvalidDataException($"ONNX 实际输入 {model.Width}×{model.Height} 和部署尺寸 {deployment.InputSize} 不符。");
        if (model.Names.Count > 0 && !model.Names.OrderBy(p => p.Key).SequenceEqual(deployment.Names.OrderBy(p => p.Key)))
            throw new InvalidDataException("ONNX 内嵌类别表与 deployment.json 不一致。");
        return $"FP32 [1, 3, {model.Height}, {model.Width}]";
    }

    public async ValueTask<YoloInferenceResult> InferAsync(ImageFrame image, YoloInferenceOptions options,
        RotatedRectRoi? roi = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var errors = YoloInferenceValidation.Validate(options);
        if (errors.Count != 0) throw new ArgumentException(string.Join(" ", errors));
        if (options.Tiled || options.BatchSize != 1)
            throw new ArgumentException("内置 ONNX 推理使用单图检测。切片或批量推理请使用外部 YOLOStudio 后端。");
        if (image.PixelFormat.IsBayer())
            throw new ArgumentException("Bayer 图像请先通过像素格式转换节点转为 RGB8 或 BGR8。");
        if (string.IsNullOrWhiteSpace(options.ModelPath) ||
            !string.Equals(Path.GetExtension(options.ModelPath), ".onnx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择本地的 .onnx 目标检测模型。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.TimeoutMilliseconds);
        var token = timeout.Token;
        try
        {
            if (options.QueuePolicy == YoloQueuePolicy.Reject)
            {
                if (!_gate.Wait(0, token)) throw new InvalidOperationException("内置 ONNX 推理忙，请稍后重试或使用等待策略。");
            }
            else
                await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return await Task.Run(() => Run(image, options, roi, token), token).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("内置 YOLO 推理超时。");
        }
    }

    private YoloInferenceResult Run(ImageFrame image, YoloInferenceOptions options, RotatedRectRoi? roi, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        var model = GetModel(options, token);
        var height = model.Height > 0 ? model.Height : options.ImageSize;
        var width = model.Width > 0 ? model.Width : options.ImageSize;
        roi ??= options.UseRoi ? new RectRoi(options.RoiX, options.RoiY, options.RoiWidth, options.RoiHeight)
            .ToRotated(image.CoordinateSpace.Id) : null;
        using var region = RecognitionRegion.Open(image, roi);
        var placement = Letterbox.Create(region, width, height);
        var pixels = ArrayPool<float>.Shared.Rent(width * height * 3);
        try
        {
            FillInput(region, placement, width, height, pixels, token);
            using var input = OrtValue.CreateTensorValueFromMemory(pixels, [1, 3, height, width]);
            using var runOptions = new RunOptions();
            using var registration = token.Register(() => runOptions.Terminate = true);
            token.ThrowIfCancellationRequested();
            var forward = Stopwatch.StartNew();
            try
            {
                using var output = model.Session.Run(runOptions,
                    new Dictionary<string, OrtValue> { [model.Input] = input }, model.Session.OutputNames);
                forward.Stop();
                token.ThrowIfCancellationRequested();
                var result = output.Single();
                var retained = YoloInferenceValidation.ParseClasses(options.ClassIds);
                var detections = Decode(result, model.Names, region, placement, options, retained, token, out var names, out var truncated);
                var overlays = detections.Select(d =>
                {
                    var box = d.Bounds;
                    return new RecognitionOverlay(RecognitionOverlayKind.Polygon, $"{d.Label} {d.Confidence:F3}",
                        [new(box.X, box.Y), new(box.X + box.Width, box.Y),
                         new(box.X + box.Width, box.Y + box.Height), new(box.X, box.Y + box.Height)],
                        region.CoordinateSpace.Id);
                }).ToArray();
                return new(true, detections, region.CoordinateSpace.Id, elapsed.Elapsed, overlays,
                    model.Sha256, "ONNX Runtime CPUExecutionProvider", 1, forward.Elapsed.TotalMilliseconds)
                    { FrameId = image.FrameId, ClassNames = names, RetainedClassIds = Array.AsReadOnly(retained), TruncatedClassIds = truncated };
            }
            catch (OnnxRuntimeException ex)
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("ONNX 模型推理失败：" + ex.Message, ex);
            }
        }
        finally { ArrayPool<float>.Shared.Return(pixels); }
    }

    private Model GetModel(YoloInferenceOptions options, CancellationToken token)
    {
        var file = new FileInfo(options.ModelPath);
        if (!file.Exists) throw new FileNotFoundException("找不到 ONNX 模型，请重新选择文件。", file.FullName);
        if (file.Length is <= 0 or > MaximumModelBytes)
            throw new InvalidDataException("内置 ONNX 模型文件须大于 0 字节且不超过 256 MiB。");
        var stamp = new ModelFile(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        for (var entry = _models.First; entry is not null; entry = entry.Next)
        {
            if (entry.Value.File != stamp) continue;
            CheckHash(options, entry.Value.Sha256);
            _models.Remove(entry);
            _models.AddFirst(entry);
            return entry.Value;
        }

        byte[] bytes = new byte[checked((int)stamp.Length)];
        using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length != stamp.Length) throw new IOException("模型文件正在变化，请重新运行。");
            for (var offset = 0; offset < bytes.Length; offset += 1024 * 1024)
            {
                token.ThrowIfCancellationRequested();
                stream.ReadExactly(bytes.AsSpan(offset, Math.Min(1024 * 1024, bytes.Length - offset)));
            }
        }
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        CheckHash(options, sha);
        token.ThrowIfCancellationRequested();

        // Load the same bytes that were hashed. Single-file models can be moved with the project.
        using var settings = new SessionOptions();
        InferenceSession session;
        try { session = new InferenceSession(bytes, settings); }
        catch (OnnxRuntimeException ex)
        {
            throw new InvalidDataException("无法载入 ONNX 模型。请选择单文件的目标检测模型：" + ex.Message, ex);
        }
        try
        {
            token.ThrowIfCancellationRequested();
            if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                throw new InvalidDataException("内置推理需要单图像输入、单检测张量输出的 ONNX 目标检测模型。");
            var (name, input) = session.InputMetadata.Single();
            var output = session.OutputMetadata.Single().Value;
            if (!input.IsTensor || input.ElementType != typeof(float) ||
                !output.IsTensor || output.ElementType != typeof(float))
                throw new InvalidDataException("模型的输入和检测输出须为 FP32 张量。");
            var shape = input.Dimensions;
            if (shape.Length != 4 ||
                shape[0] > 1 || shape[1] != 3 || shape[2] > 4096 || shape[3] > 4096 ||
                output.Dimensions.Length != 3)
                throw new InvalidDataException("模型须使用 FP32、NCHW、三通道输入及三维 FP32 检测输出，输入边长最多 4096。");
            var metadata = session.ModelMetadata.CustomMetadataMap;
            if (metadata.TryGetValue("task", out var task) && task != "detect")
                throw new InvalidDataException("请选择目标检测模型（detect）。分割、分类、姿态和旋转框模型使用不同输出。");
            var model = new Model(stamp, sha, session, name, shape[2], shape[3], ReadNames(metadata.GetValueOrDefault("names")));
            if (_models.Count == ModelCacheCapacity)
            {
                _models.Last!.Value.Session.Dispose();
                _models.RemoveLast();
            }
            _models.AddFirst(model);
            return model;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static void CheckHash(YoloInferenceOptions options, string sha)
    {
        if (options.ExpectedModelSha256.Length != 0 &&
            !sha.Equals(options.ExpectedModelSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模型 SHA-256 与工程绑定不符，请重新选择匹配的模型。");
    }

    private static IReadOnlyDictionary<int, string> ReadNames(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new Dictionary<int, string>();
        if (text.Length > 262144) throw new InvalidDataException("模型类别表超过 256 KiB。");
        Dictionary<int, string>? names;
        try { names = JsonSerializer.Deserialize<Dictionary<int, string>>(text); }
        catch (JsonException)
        {
            // Ultralytics writes its class map as a Python dictionary literal in ONNX metadata.
            names = new();
            var remaining = text.Trim();
            if (!remaining.StartsWith('{') || !remaining.EndsWith('}')) throw new InvalidDataException("无法读取 ONNX 模型类别表。");
            remaining = remaining[1..^1].Trim();
            var entry = new Regex("""\G\s*['"]?(?<id>\d{1,5})['"]?\s*:\s*(?:'(?<label>(?:[^'\\]|\\.)*)'|"(?<label>(?:[^"\\]|\\.)*)")\s*(?:,|$)""");
            var offset = 0;
            foreach (Match match in entry.Matches(remaining))
            {
                offset += match.Length;
                if (!names.TryAdd(int.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture), Regex.Unescape(match.Groups["label"].Value)))
                    throw new InvalidDataException("ONNX 模型类别 ID 重复。");
            }
            if (offset != remaining.Length) throw new InvalidDataException("无法读取 ONNX 模型类别表。");
        }
        if (names is null || names.Count is < 1 or > 10000 ||
            names.Any(kv => kv.Key < 0 || kv.Key >= names.Count || string.IsNullOrWhiteSpace(kv.Value) || kv.Value.Length > 1024))
            throw new InvalidDataException("ONNX 模型类别表须从 0 开始连续编号。");
        return names.AsReadOnly();
    }

    private static unsafe void FillInput(ImageFrame image, Letterbox placement, int width, int height,
        float[] pixels, CancellationToken token)
    {
        using var source = new OpenCvImageLease(image);
        using var scaled = new Mat();
        Cv2.Resize(source.Mat, scaled, new Size(placement.Width, placement.Height), interpolation: InterpolationFlags.Linear);
        var area = width * height;
        pixels.AsSpan(0, 3 * area).Fill(114f / 255);
        var channels = image.PixelFormat.BytesPerPixel();
        var red = image.PixelFormat == PixelFormat.BGR8 ? 2 : 0;
        var blue = image.PixelFormat == PixelFormat.RGB8 ? 2 : 0;
        for (var y = 0; y < placement.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = new ReadOnlySpan<byte>((void*)scaled.Ptr(y), placement.Width * channels);
            var offset = (y + placement.Top) * width + placement.Left;
            for (var x = 0; x < placement.Width; x++)
            {
                var index = offset + x;
                var pixel = x * channels;
                pixels[index] = row[pixel + red] / 255f;
                pixels[index + area] = row[pixel + (channels == 1 ? 0 : 1)] / 255f;
                pixels[index + 2 * area] = row[pixel + blue] / 255f;
            }
        }
    }

    private static IReadOnlyList<YoloDetection> Decode(OrtValue tensor, IReadOnlyDictionary<int, string> names,
        ImageFrame image, Letterbox placement, YoloInferenceOptions options, int[] retained, CancellationToken token,
        out IReadOnlyDictionary<int, string> vocabulary, out IReadOnlyList<int> truncated)
    {
        var shape = tensor.GetTensorTypeAndShape().Shape;
        if (shape.Length != 3 || shape[0] != 1 || shape[1] < 0 || shape[2] < 0 ||
            shape[1] > 250_000 || shape[2] > 250_000 || shape[1] * shape[2] > MaximumOutputValues)
            throw new InvalidDataException("检测输出维度无效或超出处理上限。");
        var rows = (int)shape[1];
        var columns = (int)shape[2];
        var layout = options.OnnxOutput == YoloOnnxOutput.Auto
            ? columns == 6 ? YoloOnnxOutput.EndToEnd : YoloOnnxOutput.ClassScores
            : options.OnnxOutput;
        var endToEnd = layout == YoloOnnxOutput.EndToEnd;
        if (endToEnd ? columns != 6 :
            rows is < 5 or > 10004 || (names.Count > 0 ? rows != names.Count + 4 : rows > columns))
            throw new InvalidDataException("不支持该输出形状。请选择 [1, 4+类别数, 候选数] 或 [1, 目标数, 6] 的 YOLO 检测模型。");

        // A dense head exposes a class axis. Six-column exports without a names table do not.
        vocabulary = names.Count == 0 && !endToEnd
            ? Enumerable.Range(0, rows - 4).ToDictionary(i => i, i => $"#{i}").AsReadOnly()
            : names;
        var selected = retained.ToHashSet();
        if (selected.Count > 0 && vocabulary.Count == 0)
            throw new ArgumentException("该 ONNX 模型缺少类别表，无法验证保留类别。请使用带 names 的模型，或清空类别筛选。");
        var classCount = endToEnd ? (names.Count == 0 ? 10000 : names.Count) : rows - 4;
        if (selected.Any(id => id >= classCount))
            throw new ArgumentException($"类别筛选 ID 超出模型类别表。有效 ID 为 0 至 {classCount - 1}。");
        var data = tensor.GetTensorDataAsSpan<float>();
        var candidates = new List<(YoloDetection Detection, RectRoi ModelBounds)>();
        var aboveThreshold = 0;
        var limited = new HashSet<int>();
        for (var index = 0; index < (endToEnd ? rows : columns); index++)
        {
            token.ThrowIfCancellationRequested();
            int classId;
            float score, x1, y1, x2, y2;
            if (endToEnd)
            {
                var offset = index * 6;
                score = data[offset + 4];
                if (!float.IsFinite(score) || score < 0 || score > 1)
                    throw new InvalidDataException("模型输出的置信度无效，无法判定。");
                if (score <= (float)options.Confidence) continue;
                var id = data[offset + 5];
                if (!float.IsFinite(id) || id < 0 || id >= classCount || id != MathF.Truncate(id))
                    throw new InvalidDataException("模型输出的检测类别 ID 无效，无法判定。");
                classId = (int)id;
                // Unrequested classes must never consume the user's detection budget.
                if (selected.Count != 0 && !selected.Contains(classId)) continue;
                if (++aboveThreshold > options.MaxDetections) { limited.Add(classId); continue; }
                x1 = data[offset]; y1 = data[offset + 1]; x2 = data[offset + 2]; y2 = data[offset + 3];
            }
            else
            {
                score = 0; classId = 0;
                for (var id = 0; id < classCount; id++)
                {
                    var value = data[(4 + id) * columns + index];
                    if (float.IsFinite(value) && value <= 1 && value > score) { score = value; classId = id; }
                }
                if (score <= (float)options.Confidence) continue;
                if (selected.Count != 0 && !selected.Contains(classId)) continue;
                var halfWidth = data[2 * columns + index] / 2;
                var halfHeight = data[3 * columns + index] / 2;
                x1 = data[index] - halfWidth; x2 = data[index] + halfWidth;
                y1 = data[columns + index] - halfHeight; y2 = data[columns + index] + halfHeight;
            }
            if (!float.IsFinite(x1) || !float.IsFinite(y1) || !float.IsFinite(x2) || !float.IsFinite(y2)) continue;
            var left = Math.Clamp((x1 - placement.Left) / placement.ScaleX, 0, image.Width);
            var top = Math.Clamp((y1 - placement.Top) / placement.ScaleY, 0, image.Height);
            var right = Math.Clamp((x2 - placement.Left) / placement.ScaleX, 0, image.Width);
            var bottom = Math.Clamp((y2 - placement.Top) / placement.ScaleY, 0, image.Height);
            if (right <= left || bottom <= top) continue;
            var label = names.GetValueOrDefault(classId) ?? $"#{classId}";
            var bounds = new RectRoi(left + image.CoordinateSpace.OriginX, top + image.CoordinateSpace.OriginY,
                right - left, bottom - top);
            candidates.Add((new(classId, label, score, bounds), new(x1, y1, (double)x2 - x1, (double)y2 - y1)));
        }

        // Same order as YOLOStudio: dense heads first suppress in model space. Both
        // layouts then run per-image and final class-aware NMS on the clipped boxes.
        var rawBoxes = new Dictionary<int, List<RectRoi>>();
        var imageBoxes = new Dictionary<int, List<RectRoi>>();
        var mergedBoxes = new Dictionary<int, List<RectRoi>>();
        var results = new List<YoloDetection>();
        var rawCount = 0;
        foreach (var (detection, modelBounds) in candidates.OrderByDescending(c => c.Detection.Confidence))
        {
            token.ThrowIfCancellationRequested();
            if (!endToEnd)
            {
                if (rawCount >= options.MaxDetections) { limited.Add(detection.ClassId); continue; }
                if (!Keep(rawBoxes, detection.ClassId, modelBounds, options.Iou)) continue;
                rawCount++;
            }
            if (!Keep(imageBoxes, detection.ClassId, detection.Bounds, options.Iou) ||
                !Keep(mergedBoxes, detection.ClassId, detection.Bounds, options.MergeIou)) continue;
            results.Add(detection);
        }
        truncated = Array.AsReadOnly(limited.Order().ToArray());
        return results.AsReadOnly();
    }

    private static bool Keep(Dictionary<int, List<RectRoi>> byClass, int id, RectRoi candidate, double threshold)
    {
        if (!byClass.TryGetValue(id, out var kept)) byClass.Add(id, kept = new());
        if (kept.Any(box => Overlap(candidate, box) > threshold)) return false;
        kept.Add(candidate);
        return true;
    }

    private static double Overlap(RectRoi a, RectRoi b)
    {
        var width = Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X));
        var height = Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        var intersection = width * height;
        return intersection / (a.Width * a.Height + b.Width * b.Height - intersection);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            foreach (var model in _models) model.Session.Dispose();
            _models.Clear();
        }
        finally { _gate.Release(); }
    }

    private sealed record ModelFile(string Path, long Length, DateTime LastWriteUtc, DateTime CreationUtc);
    private sealed record Model(ModelFile File, string Sha256, InferenceSession Session, string Input, int Height, int Width,
        IReadOnlyDictionary<int, string> Names);
    private readonly record struct Letterbox(int Left, int Top, int Width, int Height, double ScaleX, double ScaleY)
    {
        public static Letterbox Create(ImageFrame image, int width, int height)
        {
            var ratio = Math.Min((double)width / image.Width, (double)height / image.Height);
            var scaledWidth = Math.Max(1, (int)Math.Round(image.Width * ratio));
            var scaledHeight = Math.Max(1, (int)Math.Round(image.Height * ratio));
            return new((width - scaledWidth) / 2, (height - scaledHeight) / 2, scaledWidth, scaledHeight,
                (double)scaledWidth / image.Width, (double)scaledHeight / image.Height);
        }
    }
}

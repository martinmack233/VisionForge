using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionPlatform.Contracts.Build;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Graph;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Plugins.Deployment;

public sealed record RecipeTarget(string Profile, Guid ProjectId, string Build, string Baseline, string? Recipe, Dictionary<string,string> Fixtures);
public sealed record RecipeSnapshot(ProjectDocument Project, JsonElement? Recipe);
public sealed record ReleaseRequest(Guid Id, string Revision, bool Rollback);
public sealed record ChannelState(string Active = "factory", string? Previous = null, ReleaseRequest? Pending = null,
    long Generation = 0, string? Error = null, DateTimeOffset? Changed = null);

/// <summary>One protected factory package plus immutable, content-addressed recipe revisions.
/// The owner of worker.lock acknowledges a revision after validation and warm-up.</summary>
public sealed class RecipeChannel
{
    public const string Film = "VF-01", Panel = "VF-02", Factory = "factory";
    public const string Marker = "vf-publish.json";
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonDefaults.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    private readonly string _folder;
    private readonly ProjectDocument _baseline;
    public string Root { get; }
    public RecipeTarget Target { get; }
    public string StatePath => Path.Combine(_folder, "active.json");
    public string ProjectPath => Path.Combine(Root, Target.Profile == Film ? "phone-film-operators.project.json" : "Recipes/panel.json");
    public string RecipePath => Path.Combine(Root, "Recipes/panel-v1.json");

    public RecipeChannel(string root, string? expectedProfile = null)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Root.StartsWith(@"\\", StringComparison.Ordinal)) throw new InvalidDataException("请选择本地工位目录 / Local folders only.");
        CheckPath(Root);
        Target = Decode<RecipeTarget>(Read(Path.Combine(Root, Marker)));
        if (Target.Profile is not (Film or Panel) || expectedProfile != null && Target.Profile != expectedProfile ||
            Target.Build != ProductBuild.SourceHash || Target.ProjectId == Guid.Empty)
            throw new InvalidDataException("工位或运行库不匹配 / Incompatible station or VF build.");
        _folder = Path.Combine(Root, "VF-Publish");
        var bytes = Read(ProjectPath);
        _baseline = Decode<ProjectDocument>(bytes);
        if (Hash(bytes) != Target.Baseline || _baseline.ProjectId != Target.ProjectId ||
            Target.Profile == Panel && Hash(Read(RecipePath)) != Target.Recipe)
            throw new InvalidDataException("初始方案或配方已被修改，请恢复原文件 / Factory files changed.");
        CheckPath(_folder);
    }

    private static void CheckPath(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("发布目录不支持链接 / Linked paths are not supported.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static byte[] Read(string path)
    {
        CheckPath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is < 2 or > MaxBytes) throw new InvalidDataException("Invalid JSON size.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static T Decode<T>(byte[] bytes) => JsonSerializer.Deserialize<T>(
        bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? bytes.AsSpan(3) : bytes.AsSpan(), Json)
        ?? throw new InvalidDataException("Empty release document.");

    public bool Contains(string path) => Path.GetFullPath(path).StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    public static bool IsManagedPath(string path)
    {
        for (var parent = Directory.GetParent(Path.GetFullPath(path)); parent != null; parent = parent.Parent)
            if (File.Exists(Path.Combine(parent.FullName, Marker))) return true;
        return false;
    }

    public bool WorkerRunning()
    {
        var file = Path.Combine(_folder, "worker.lock");
        if (!File.Exists(file)) return false;
        CheckPath(file);
        try
        {
            using var probe = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (IOException ex) when ((ex.HResult & 65535) == 32) { return true; }
    }

    private string VersionPath(string revision)
    {
        if (revision.Length != 64 || !revision.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Invalid revision.");
        return Path.Combine(_folder, revision + ".json");
    }
    private FileStream Exclusive(string file)
    {
        CheckPath(_folder);
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, file);
        CheckPath(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    internal FileStream OwnWorker() => Exclusive("worker.lock");
    private void Atomic(string path, byte[] bytes, bool replace)
    {
        CheckPath(path);
        var temporary = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, replace);
        }
        finally { File.Delete(temporary); }
    }
    public ChannelState State()
    {
        ChannelState state;
        try { state = Decode<ChannelState>(Read(StatePath)); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (File.Exists(Path.Combine(_folder,"initialized")))
                throw new InvalidDataException("发布记录缺失，请恢复备份 / Missing release state.", ex);
            return new();
        }
        if (state.Generation < 1 || state.Changed == null || !ValidRevision(state.Active) ||
            state.Previous != null && (!ValidRevision(state.Previous) || state.Previous == state.Active) ||
            state.Pending is { } p && (!ValidRevision(p.Revision) || p.Id == Guid.Empty ||
                state.Active == p.Revision || p.Rollback && p.Revision != state.Previous))
            throw new InvalidDataException("发布记录不完整 / Invalid release state.");
        return state;
    }
    private static bool ValidRevision(string? s) => s == Factory || s is { Length: 64 } && s.All(char.IsAsciiHexDigit);

    private void VerifyFixtures()
    {
        bool film = Target.Profile == Film;
        var list = film ? "samples/reference.json" : "Tests/expected.json";
        var files = Target.Fixtures;
        if (files == null || !files.ContainsKey(list)) throw new InvalidDataException("Missing reference manifest.");
        foreach (var (name, hash) in files)
        {
            if (!name.StartsWith(film ? "samples/" : "Tests/", StringComparison.Ordinal) ||
                !Ccd2.Files.Digest(Ccd2.Files.Inside(Root, name)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("标样已改变，请恢复原包 / Reference changed: " + name);
        }
        var manifest = Decode<JsonElement>(Read(Path.Combine(Root,list)));
        var cases = film ? manifest.GetProperty("cases") : manifest;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in cases.EnumerateArray())
        {
            string name = (film ? "samples/" : "Tests/") + item.GetProperty("file").GetString();
            if (!seen.Add(name) || !files.ContainsKey(name)) throw new InvalidDataException("Invalid reference list.");
        }
        if (seen.Count < 8) throw new InvalidDataException("Insufficient reference images.");
    }

    private ChannelState Write(ChannelState state)
    {
        var marker = Path.Combine(_folder,"initialized");
        if (state.Generation > 0 && !File.Exists(marker)) Atomic(marker, [1], false);
        var next = state with { Generation = checked(state.Generation + 1), Changed = DateTimeOffset.UtcNow };
        Atomic(StatePath, JsonSerializer.SerializeToUtf8Bytes(next, Json), true);
        return next;
    }
    private ChannelState Compare(long expected)
    {
        var state = State();
        if (state.Generation != expected) throw new InvalidOperationException("工位版本已变化，请刷新 / Station state changed.");
        return state;
    }

    public async Task<ChannelState> PublishAsync(ProjectDocument project, long expected, string? recipeFile = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        JsonElement? recipe = Target.Profile == Panel
            ? recipeFile != null ? Decode<JsonElement>(Read(recipeFile)) : Load(Compare(expected).Active).Recipe : null;
        var snapshot = Sanitize(project, recipe);
        if (Target.Profile == Panel) VerifyPanelRuntime();
        VerifyFixtures();
        var current = Compare(expected);
        if (current.Pending != null) throw new InvalidOperationException("已有待发布方案 / Release already pending.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        if (Target.Profile == Film)
            await Ccd2.FilmQualification.VerifyDraftAsync(snapshot, Root, limit.Token);
        else
        {
            await using var test = await Deployment.Panel.Detector.PrepareAsync(snapshot, Root, limit.Token);
        }
        return Stage(snapshot, expected, limit.Token);
    }

    internal ChannelState Stage(RecipeSnapshot snapshot, long expected, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Recipe too large.");
        string revision = Hash(bytes), file = VersionPath(revision);
        using var gate = Exclusive("edit.lock");
        var state = Compare(expected);
        if (state.Pending != null) throw new InvalidOperationException("已有待发布方案 / Release already pending.");
        if (state.Active == revision) return state;
        if (File.Exists(file))
        {
            if (Hash(Read(file)) != revision) throw new InvalidDataException("历史方案校验失败 / Invalid revision digest.");
        }
        else Atomic(file, bytes, false);
        ct.ThrowIfCancellationRequested();
        return Write(state with { Pending = new(Guid.NewGuid(), revision, false), Error = null });
    }

    // Refuse stale executables or mixed runtime folders before writing a pending revision.
    public void VerifyPanelRuntime()
    {
        if (Target.Profile != Panel) throw new InvalidOperationException("Expected VF-02.");
        var manifest = Decode<JsonElement>(Read(Path.Combine(Root, "algorithm-package.json")));
        if (manifest.GetProperty("algorithmVersion").GetString() != "1.1.1" ||
            manifest.GetProperty("executable").GetString() != "Runtime/AlgorithmWorker.exe" ||
            manifest.GetProperty("protocolVersion").GetString() != "1.0" ||
            manifest.GetProperty("recipeVersion").GetString() != Decode<JsonElement>(Read(RecipePath)).GetProperty("recipeVersion").GetString() ||
            !manifest.GetProperty("supportsDynamicImageSize").GetBoolean())
            throw new InvalidDataException("工位清单与当前 Worker 不匹配，请使用完整新版后端。");
        var checks = Decode<Dictionary<string,string>>(Read(Path.Combine(Root, "文件校验清单.json")));
        foreach (string name in new[] { "algorithm-package.json", "vf-publish.json", "Runtime/AlgorithmWorker.exe",
            "Runtime/AlgorithmWorker.dll", "Runtime/VisionPlatform.Plugins.dll", "Runtime/VisionPlatform.Runtime.dll",
            "Runtime/VisionPlatform.Contracts.dll", "Runtime/VisionPlatform.Algorithms.dll", "Runtime/source-manifest.json" })
        {
            if (!checks.TryGetValue(name, out var sha) ||
                !Ccd2.Files.Digest(Ccd2.Files.Inside(Root,name)).Equals(sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("后端文件不匹配，请恢复完整新版目录 / Worker mismatch: " + name);
        }
        if (Decode<JsonElement>(Read(Path.Combine(Root,"Runtime/source-manifest.json"))).GetProperty("sha256").GetString()!=Target.Build)
            throw new InvalidDataException("Worker 与 VF 构建不一致。");
    }

    public async Task<ChannelState> ConfirmPanelAsync(ChannelState queued, CancellationToken ct = default)
    {
        if (Target.Profile != Panel || queued.Pending is not { } request) return queued;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(105));
        var token = deadline.Token;
        while (true)
        {
            var state = State();
            if (state.Pending != request)
            {
                if (state.Pending == null && state.Active == request.Revision && state.Error == null) return state;
                throw new InvalidOperationException(state.Error ?? "发布已取消或被其他操作替换，请检查当前版本。");
            }
            token.ThrowIfCancellationRequested();
            // A running station owns the lock through the entire frame switch. When stopped,
            // validate with the matching engine under the same lock before committing for restart.
            FileStream? owner = null;
            try { owner = OwnWorker(); }
            catch (IOException ex) when ((ex.HResult & 65535) == 32) { }
            if (owner == null) { await Task.Delay(150, token); continue; }
            using (owner)
            {
                if (State().Pending != request) continue;
                try
                {
                    VerifyPanelRuntime();
                    await using var test = await Deployment.Panel.Detector.PrepareAsync(Load(request.Revision), Root, token);
                    token.ThrowIfCancellationRequested();
                    Complete(request, null);
                }
                catch (Exception ex)
                {
                    Complete(request, ex.Message);
                    throw;
                }
            }
        }
    }

    public ChannelState Rollback(long expected)
    {
        using var gate = Exclusive("edit.lock");
        var state = Compare(expected);
        if (state.Pending != null || state.Previous == null)
            throw new InvalidOperationException("当前不能回退 / No available rollback.");
        return Write(state with { Pending = new(Guid.NewGuid(), state.Previous, true), Error = null });
    }
    public ChannelState Cancel(long expected)
    {
        using var gate = Exclusive("edit.lock");
        var state = Compare(expected);
        if (state.Pending == null) throw new InvalidOperationException("No pending release.");
        return Write(state with { Pending = null, Error = null });
    }

    internal bool Complete(ReleaseRequest request, string? error)
    {
        using var gate = Exclusive("edit.lock");
        var state = State();
        if (state.Pending != request) return false;
        if (error != null)
        {
            Write(state with { Pending = null, Error = error.Length > 1024 ? error[..1024] : error });
            return false;
        }
        if (request.Revision == Factory) VerifyFactory();
        else if (Hash(Read(VersionPath(request.Revision))) != request.Revision)
            throw new InvalidDataException("校验期间文件已改变 / Revision changed during qualification.");
        Write(state with { Active = request.Revision, Previous = state.Active, Pending = null, Error = null });
        return true;
    }

    private JsonElement? VerifyFactory()
    {
        byte[]? recipe = Target.Profile == Panel ? Read(RecipePath) : null;
        if (Hash(Read(ProjectPath)) != Target.Baseline || recipe != null && Hash(recipe) != Target.Recipe)
            throw new InvalidDataException("初始文件校验失败 / Factory check failed.");
        return recipe == null ? null : Decode<JsonElement>(recipe);
    }

    public RecipeSnapshot Load(string revision)
    {
        VerifyFixtures();
        if (revision == Factory)
            return Sanitize(_baseline, VerifyFactory());
        var bytes = Read(VersionPath(revision));
        if (Hash(bytes) != revision) throw new InvalidDataException("方案校验失败 / Invalid recipe digest.");
        var snapshot = Decode<RecipeSnapshot>(bytes);
        return Sanitize(snapshot.Project, snapshot.Recipe);
    }

    private RecipeSnapshot Sanitize(ProjectDocument project, JsonElement? recipe)
    {
        if (project.ProjectId != Target.ProjectId || project.Nodes.Count is < 1 or > 256 ||
            project.TemplateResources.Count != 0 || project.AiProject != null ||
            project.SchemaVersion != _baseline.SchemaVersion || project.Connections.Count > 2048)
            throw new InvalidDataException("方案 ID、结构或资源不兼容 / Incompatible project ID, schema or resources.");
        bool film = Target.Profile == Film;
        if (!film && (recipe is not { ValueKind: JsonValueKind.Object } panel ||
            panel.GetProperty("recipeId").GetString() != "panel-v1" || panel.GetProperty("recipeVersion").GetString() !=
                Decode<JsonElement>(Read(RecipePath)).GetProperty("recipeVersion").GetString()))
            throw new InvalidDataException("气泡配方不匹配 / Incompatible panel recipe.");
        string[] required = film ? ["input", "intrinsics", "extrinsics", "plane", "base", "display"] :
            ["image", "value", "bgr", "light", "bright", "solids", "rings", "judge"];
        if (!film && recipe!.Value.GetProperty("recipeVersion").GetString()=="1.1.0") required = [..required, "otsu"];
        var original = _baseline.Nodes.ToDictionary(n => n.NodeId);
        foreach (var id in required)
            if (!original.TryGetValue(id, out var expected) ||
                project.Nodes.Count(n => n.IsEnabled && n.NodeId == id && n.NodeTypeId == expected.NodeTypeId) != 1)
                throw new InvalidDataException($"缺少必要接口节点 / Required node: {id}");
        if (!film)
        {
            var judge = project.Nodes.Single(n => n.NodeId == "judge");
            var decision = original["judge"];
            if (!JsonElement.DeepEquals(judge.Parameters,decision.Parameters) ||
                !project.Connections.Where(c=>c.TargetNodeId=="judge").ToHashSet()
                    .SetEquals(_baseline.Connections.Where(c=>c.TargetNodeId=="judge")))
                throw new InvalidDataException("气泡终判按复核后的缺陷数执行，请调整缺陷筛选或波形阈值 / Adjust filters or waveform thresholds, not judge.");
        }
        var nodes = project.Nodes.Select(n =>
        {
            if (n.NodeTypeId is "ImageInput" or "LoadCameraCalibration" or "LoadEyeToHandCalibration")
            {
                if (!required.Contains(n.NodeId) || original[n.NodeId].NodeTypeId != n.NodeTypeId)
                    throw new InvalidDataException("禁止新增图像与标定源 / Unbound source.");
                return original[n.NodeId];
            }
            if (!film && n.NodeTypeId is "ResizeImage" or "CropImage" or "RotatedCrop" or "RotateImage" or "FlipImage" or "WarpImage" or "UndistortImage")
                throw new InvalidDataException("气泡检测须保持原图坐标 / Panel inspection requires unchanged image coordinates.");
            if (n.NodeTypeId is "ForEach" or "YoloInference" or "LoadPlanarCalibration" or "LoadColorCalibration"
                or "TemplateMatching" or "VirtualCamera" or "BarcodeReader" or "QRCodeReader")
                throw new InvalidDataException($"此协议不支持外部资源或嵌套执行 / Unsupported dependency: {n.NodeTypeId}");
            if (film && n.NodeId == "plane")
                return n with { Parameters = JsonDefaults.Element(n.Parameters.Deserialize<PlaneReferenceOptions>(Json)! with { PlaneZMm = null }) };
            if (film && n.NodeId == "base")
                return n with { Parameters = JsonDefaults.Element(n.Parameters.Deserialize<FilmCablePoseOptions>(Json)! with { RobotROffsetDegrees = null }) };
            return n;
        }).ToList();
        var safe = project with { Nodes = nodes };
        StationPolicy.Validate(safe, film ? "input" : "image", film ? null : "judge", null);
        var errors = new GraphValidator(BuiltinRegistration.CreateRegistry()).Validate(safe.ToGraph(), validateParameters: false);
        if (errors.Count > 0) throw new InvalidDataException(string.Join(" / ", errors.Take(3)));
        return new(safe, film ? null : recipe);
    }
}

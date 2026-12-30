using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionPlatform.Algorithms.CameraCalibration;
using VisionPlatform.Contracts.Geometry;

namespace Ccd2;

internal static class Files
{
    internal static readonly string Root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    internal const int Width = 3072, Height = 2048, Pixels = Width * Height;
    internal const string Protocol = "1.0", Project = "phone-film-operators.project.json";
    internal const string CalEnv = "BOJI_FILM_CALIBRATION_ROOT";
    internal static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    internal static string Stamp(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",parts))));

    internal static bool Under(string root, string full) =>
        full.Equals(root,StringComparison.OrdinalIgnoreCase) ||
        full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static string Inside(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidDataException("文件引用必须是标定或算法目录内的相对路径。");
        var full = Path.GetFullPath(relative, root);
        if (!Under(root, full) || !File.Exists(full)) throw new FileNotFoundException($"文件缺失或路径越界 {relative}");
        NoLinks(full);
        return full;
    }

    internal static void NoLinks(string full)
    {
        for (string? p = full; p != null; p = Path.GetDirectoryName(p))
            if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"不接受重解析路径 {p}");
    }

    internal static JsonElement Object(string path)
    {
        if (new FileInfo(path).Length is < 2 or > 1_048_576) throw new InvalidDataException($"JSON 大小无效 {path}");
        using var doc = JsonDocument.Parse(File.ReadAllText(path, new UTF8Encoding(false,true)),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"不是 JSON 对象 {path}");
        return doc.RootElement.Clone();
    }

    internal static void Expect(string actual, string? expected, string name)
    {
        if (expected != null && !actual.Equals(expected,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{name} 校验不符");
    }
}

internal sealed record Package(string Version, string Stamp, string ProjectFile)
{
    public static Package Load()
    {
        var path = Files.Inside(Files.Root,"algorithm-package.json");
        var m = Files.Object(path);
        var version = m.GetProperty("algorithmVersion").GetString();
        if (m.GetProperty("schemaVersion").GetInt32()!=1 ||
            m.GetProperty("interfaceVersion").GetString() != Files.Protocol ||
            m.GetProperty("entry").GetString() != "FilmWorker.exe" ||
            m.GetProperty("project").GetString() != Files.Project ||
            string.IsNullOrWhiteSpace(version) || m.GetProperty("architecture").GetString() != "win-x64")
            throw new InvalidDataException("版本、平台、接口或入口不匹配");
        var input = m.GetProperty("input");
        var output=m.GetProperty("output");
        var annotation=output.GetProperty("annotation");
        if (input.GetProperty("width").GetInt32()!=Files.Width || input.GetProperty("height").GetInt32()!=Files.Height ||
            input.GetProperty("offset").GetInt32()!=0 || input.GetProperty("stride").GetInt32()!=Files.Width ||
            input.GetProperty("format").GetString()!="Mono8" || output.GetProperty("frame").GetString()!="robot_base" ||
            output.GetProperty("rMin").GetInt32()!=-280 || output.GetProperty("rMax").GetInt32()!=80 ||
            annotation.GetProperty("width").GetInt32()!=Files.Width || annotation.GetProperty("height").GetInt32()!=Files.Height ||
            annotation.GetProperty("offset").GetInt32()!=Files.Pixels || annotation.GetProperty("stride").GetInt32()!=3*Files.Width ||
            annotation.GetProperty("format").GetString()!="BGR8" || annotation.GetProperty("space").GetString()!="top_view")
            throw new InvalidDataException("算法包图像或坐标规格不匹配");
        var hashes = m.GetProperty("sha256");
        foreach (var required in new[]{Files.Project,"FilmWorker.exe","FilmWorker.dll","FilmWorker.runtimeconfig.json",
            "FilmWorker.deps.json","VisionPlatform.Plugins.dll","VisionPlatform.Algorithms.dll",
            "VisionPlatform.Contracts.dll","VisionPlatform.Imaging.dll","VisionPlatform.Runtime.dll","OpenCvSharpExtern.dll"})
            if (!hashes.TryGetProperty(required,out _)) throw new InvalidDataException($"缺少依赖校验 {required}");
        foreach(var file in hashes.EnumerateObject())
        {
            var expected = file.Value.GetString();
            if (expected is not { Length:64 }) throw new InvalidDataException($"校验值无效 {file.Name}");
            Files.Expect(Files.Digest(Files.Inside(Files.Root,file.Name)), expected, file.Name);
        }
        return new(version,Files.Digest(path),Files.Inside(Files.Root, Files.Project));
    }
}

internal sealed record Calibration(CameraCalibrationResource Camera, EyeToHandCalibration Pose,
    double Z, double Offset, string Stamp, string Mode, string? Machine, string? Revision, string? Serial)
{
    public static Calibration Load(string? directory, bool manual)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidDataException($"请通过 {Files.CalEnv} 指定机台标定目录的绝对路径，离线自检可显式使用 --calibration-root。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"标定目录不存在 {root}");
        if (!manual && Files.Under(Files.Root,root)) throw new InvalidDataException("生产标定目录不能位于算法包内。");
        var site = Files.Inside(root,"site-calibration.json");
        var before = Files.Digest(site);
        var doc = Files.Object(site);
        var fields = doc.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value,StringComparer.OrdinalIgnoreCase);
        string? Text(string key) => !fields.TryGetValue(key, out var f) ? null : f.ValueKind switch
        {
            JsonValueKind.String => f.GetString(),
            JsonValueKind.Number => f.GetRawText(),
            _ => throw new InvalidDataException($"标定字段无效 {key}")
        };
        double Number(string key) => fields.TryGetValue(key,out var f) && f.ValueKind==JsonValueKind.Number &&
            f.TryGetDouble(out var v) && double.IsFinite(v) ? v : throw new InvalidDataException($"缺少或无效标定字段 {key}");
        string Resource(string key)
        {
            var file = Text(key) ?? throw new InvalidDataException($"缺少标定字段 {key}");
            if (Path.IsPathFullyQualified(file)) file=Path.GetRelativePath(root,file);
            return Files.Inside(root,file);
        }
        bool demo = fields.TryGetValue("IsDemo",out var tag) && tag.GetBoolean();
        if (!manual && !fields.ContainsKey("IsDemo")) throw new InvalidDataException("机台标定必须明确 IsDemo=false。");
        if (demo && !manual) throw new InvalidDataException("禁止生产使用测试标定。");
        if (Text("SchemaVersion") is { } schema && schema != "1") throw new InvalidDataException("不支持的现场标定版本");
        if (Text("RobotBaseFrame") is { } frame && frame != "robot_base") throw new InvalidDataException("现场基座必须是 robot_base");
        var z=Number("PlaneZMm");
        var offset=Number("RobotROffsetDegrees");
        var ip=Resource("Intrinsics");
        var ep=Resource("Extrinsics");
        if (!manual && (Files.Under(Files.Root,ip) || Files.Under(Files.Root,ep))) throw new InvalidDataException("生产内外参不得引用算法包。");
        var ih=Files.Digest(ip);
        var eh=Files.Digest(ep);
        Files.Expect(ih,Text("IntrinsicsSha256"),"内参");
        Files.Expect(eh,Text("ExtrinsicsSha256"),"外参");
        var camera=CameraCalibrationStore.Load(ip,default,ih);
        var ext=EyeToHandCalibration.Load(ep,default,eh);
        ext.RequireMatchingIntrinsics(camera);
        if (camera.Width!=Files.Width || camera.Height!=Files.Height || ext.BaseFrame!="robot_base" ||
            ext.Mount!=CameraMount.EyeToHand || ext.CameraFrame!="camera_optical")
            throw new InvalidDataException("必须为 3072×2048 固定相机的 robot_base 标定。");
        foreach(var x in new[]{0,Files.Width-1})
        foreach(var y in new[]{0,Files.Height-1})
            _=ext.IntersectBasePlaneMetres(new Point2D(x,y),z/1000);
        Files.Expect(Files.Digest(site),before,"标定文件读取期间发生变化");
        var stamp=Files.Stamp(before,ih,eh);
        if(!manual) Files.Expect(stamp,Environment.GetEnvironmentVariable("BOJI_FILM_EXPECTED_CALIBRATION_STAMP"),"上位机绑定标定");
        return new(camera,ext,z,offset,stamp,demo?"test":"site",Text("MachineId"),Text("CalibrationVersion"),Text("CameraSN"));
    }
}

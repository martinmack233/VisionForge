using VisionPlatform.Algorithms.Matching;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Imaging;

namespace VisionPlatform.Plugins.Builtin;

/// <summary>Opt-in snapshot for one loaded station. The editor and normal camera playback never use this cache.</summary>
public sealed class StationResources : IDisposable
{
    public const string Key = "VisionForge.StationResources";
    private readonly Dictionary<string, TemplateModel> _templates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageFrame> _images = new(StringComparer.OrdinalIgnoreCase);
    private long _bytes;
    public int TemplateCount => _templates.Count;
    public int ReferenceCount => _images.Count;

    public TemplateModel Template(string path)
    {
        if (_templates.TryGetValue(path, out var model)) return model;
        model = TemplateResourceStore.Load(path);
        try { Charge(model.Image); _templates.Add(path, model); return model; }
        catch { model.Dispose(); throw; }
    }

    public ImageFrame Reference(CameraOpenOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!options.Loop)
            throw new InvalidDataException("工位参考图需设置循环播放 / Enable looping for the station reference.");
        var key = string.Concat(options.FolderPath, "|", options.PixelFormat, "|", options.FrameSequenceSha256);
        if (_images.TryGetValue(key, out var image)) return image;
        var files = VirtualCameraFiles.Read(options.FolderPath, ct);
        VirtualCameraFiles.CheckSequence(files, options.FrameSequenceSha256);
        if (files.Length != 1)
            throw new InvalidDataException("工位参考图文件夹应只有一张图片 / Provide exactly one station reference image.");
        image = ImageFile.LoadBounded(files[0], options.PixelFormat, ct: ct);
        try { Charge(image); _images.Add(key, image); return image; }
        catch { image.Dispose(); throw; }
    }

    private void Charge(ImageFrame image)
    {
        if ((_bytes += image.BufferHandle.Length) > 2L << 30)
            throw new InvalidDataException("Station template and reference cache exceeds 2 GiB.");
    }

    public void Dispose()
    {
        foreach (var model in _templates.Values) model.Dispose();
        foreach (var image in _images.Values) image.Dispose();
        _templates.Clear(); _images.Clear(); _bytes = 0;
    }
}

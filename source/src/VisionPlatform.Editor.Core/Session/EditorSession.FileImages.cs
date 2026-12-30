using System.Text.Json;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Imaging;
using VisionPlatform.Plugins.Builtin;
using VisionPlatform.Runtime.Projects;

namespace VisionPlatform.Editor.Core.Session;

public sealed partial class EditorSession
{
    private CancellationTokenSource? _imageLoadCancellation;
    private LargeFilePreview? _largeFilePreview;
    private string? _previewInputId;
    private readonly List<ImageFrame> _retainedSourceViews = [];
    private sealed record LargeFilePreview(string NodeId, ImageInputParameters Parameters, ImageFileVersion Version);

    public Task SelectImageFileAsync(EditorNode node, JsonElement parameters)
    {
        if (node.TypeId != "ImageInput" || !Nodes.Contains(node)) throw new ArgumentException("请选择当前工程的图像输入节点。");
        var errors = Registry.Create(node.TypeId).ValidateParameters(parameters);
        if (errors.Count > 0) throw new ArgumentException(string.Join("；", errors));
        return ChangeImageFileAsync(node, parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)!);
    }

    private async Task WithPreparedInputAsync(Func<Task> execute)
    {
        if (_largeFilePreview is not { } preview || _sourceImage is not { } source)
        {
            await execute();
            return;
        }
        var services = _executionSession;
        services.GetOrCreate(PreparedImageInput.ServiceKey,
            () => new PreparedImageInput(preview.NodeId, preview.Parameters, preview.Version, source));
        try { await execute(); }
        finally { await services.RemoveAsync(PreparedImageInput.ServiceKey); }
    }

    private async Task ChangeImageFileAsync(EditorNode? node, ImageInputParameters parameters)
    {
        var request = BeginRequest();
        await _operationGate.WaitAsync();
        try
        {
            CheckAlive();
            if (request != _requests || (node is not null && !Nodes.Contains(node))) return;
            using var edit = BeginEdit("选择图像文件");
            SetBusy(true, true);
            node ??= Nodes.FirstOrDefault(n => n.TypeId == "ImageInput");
            var nodeId = node?.NodeId ?? (Nodes.Any(n => n.NodeId == "image") ? "image-" + Guid.NewGuid().ToString("N")[..8] : "image");
            var absolute = ProjectStore.ResolveResourcePath(ResourceRoot, parameters.Path);

            if (node is not null && Connections.Any(c => c.Target.Node == node && c.Target.Name is "Image" or "FilePath"))
            {
                node.ApplySpecification(node.Specification with { Parameters = JsonDefaults.Element(parameters) });
                Invalidate("图像文件已设置。当前节点运行时优先使用连线输入。");
                ReleaseSource();
                return;
            }

            var selected = await ReadFilePreviewAsync(nodeId, absolute, parameters, request);
            if (selected is null) return;
            using var image = selected.Value.Image;
            if (_disposed || request != _requests) return;

            Invalidate("图像已打开。");
            ReleaseSource();
            _sourceImage = image.Share();
            _previewInputId = nodeId;
            _largeFilePreview = selected.Value.Preview;
            if (node is null)
            {
                var descriptor = Registry.Create("ImageInput").Descriptor;
                node = new(new(nodeId, "ImageInput", "图像输入", JsonDefaults.Element(parameters), descriptor.Version), descriptor);
                Nodes.Add(node);
            }
            else node.ApplySpecification(node.Specification with { Parameters = JsonDefaults.Element(parameters) });
            SelectedNode = node;
            ReturnToEditing();
            SetDisplay(_sourceImage);
            Notify(nameof(RetainedImageBytes));
            SetStatus($"图像已打开：{Path.GetFileName(absolute)} · {image.Width}×{image.Height} {image.PixelFormat}");
        }
        finally { SetBusy(false, false); _operationGate.Release(); }
    }

    private async Task<(ImageFrame Image, LargeFilePreview? Preview)?> ReadFilePreviewAsync(
        string nodeId, string absolute, ImageInputParameters parameters, long request)
    {
        if (_disposed || request != _requests) return null;
        // Drop the previous large raster and its run outputs before allocating the next one.
        if (ImageFile.IsLargeGrayFrame(_sourceImage))
        {
            ReleaseSource();
            ClearResults();
        }
        using var cancellation = new CancellationTokenSource();
        _imageLoadCancellation = cancellation;
        SetStatus($"正在加载图像：{Path.GetFileName(absolute)}… 可取消。");
        try
        {
            var token = cancellation.Token;
            return await Task.Run(() =>
            {
                if (OperatingSystem.IsWindows() && absolute.StartsWith(@"\\", StringComparison.Ordinal))
                    throw new ArgumentException("读取图像需要本地路径。");
                var version = ImageFileVersion.Read(absolute);
                var image = ImageFile.LoadBounded(absolute, parameters.PixelFormat, parameters.MaximumPixels, token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    var preview = ImageFile.IsLargeGrayFrame(image) && version == ImageFileVersion.Read(absolute)
                        ? new LargeFilePreview(nodeId, parameters, version) : null;
                    return (image, preview);
                }
                catch { image.Dispose(); throw; }
            }, token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_disposed && request == _requests) SetStatus("已取消图像加载。");
            return null;
        }
        catch (Exception ex)
        {
            if (!_disposed && request == _requests) SetStatus("图像加载失败：" + ex.Message);
            throw;
        }
        finally { _imageLoadCancellation = null; }
    }
}

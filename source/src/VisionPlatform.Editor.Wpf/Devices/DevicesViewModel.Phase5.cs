using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Input;
using VisionPlatform.Contracts.Acquisition;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Devices;

public sealed record CameraSourceChoice(string Id, string Name);

public sealed partial class DevicesViewModel
{
    private string _selectedProviderId = "virtual-folder";
    private CameraDeviceInfo? _selectedDevice;
    private bool _draftDirty, _nodeWritten, _deviceApplied, _writingNode, _readingNode, _configurationConflict, _stopping;
    private string? _lastNodeConfiguration;
    private string? _boundNodeId;
    private readonly Dictionary<string, JsonElement> _hardwareDraft = new(StringComparer.Ordinal);
    private readonly Stopwatch _receiveClock = new(), _detectClock = new();
    private long _rateFrames, _detected, _dropped;
    private bool _detecting;
    private Channel<DetectionFrame>? _detectionQueue;
    private CancellationTokenSource? _detectionCancellation;
    private Task? _detectionTask;
    private int _queued;
    private Guid? _lastDetectionFrameId;
    private sealed record DetectionFrame(ImageFrame Frame, CameraFrameInfo Info) : IDisposable
    { public void Dispose() => Frame.Dispose(); }

    public Action<string, string, string, CameraOpenOptions>? ConfigureDeviceNode { get; set; }
    public IReadOnlyList<CameraSourceChoice> DeviceSources { get; } =
        [new("virtual-folder", "文件夹虚拟相机"), new("boq", "博峤相机（可选 SDK）")];
    public string SelectedProviderId
    {
        get => _selectedProviderId;
        set
        {
            if (!CanEditConnection && !_readingNode) return;
            if (!Set(ref _selectedProviderId, value)) return;
            _selectedDevice = Devices.FirstOrDefault(d => d.ProviderId == value);
            Notify(nameof(SelectedDevice)); Notify(nameof(AvailableDevices)); Notify(nameof(VirtualOptionsVisibility)); DraftChanged();
        }
    }
    public CameraDeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set { if (Set(ref _selectedDevice, value)) DraftChanged(); }
    }
    public IReadOnlyList<CameraDeviceInfo> AvailableDevices => Devices.Where(d => d.ProviderId == SelectedProviderId).ToArray();
    public Visibility VirtualOptionsVisibility => SelectedProviderId == "virtual-folder" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ConnectionDraftVisibility => _camera is null ? Visibility.Visible : Visibility.Collapsed;
    public string ConnectionSummary => _camera is { } camera
        ? new DeviceMessage("CameraConnectionSummary", UiText.Get(camera.Info.DisplayName), camera.Info.ProviderId, camera.Info.DeviceId).ToString()
        : UiText.Current["CameraConfigureConnection"];
    public bool IsFrozen => PreviewImage is not null && !IsAcquiring;
    public string FrameState => UiText.Current[PreviewImage is null ? "CameraNoImage" : IsAcquiring ? "CameraLive" : "CameraFrozen"];
    public string ProviderDiagnostic => new DeviceDiagnostic(_session.CameraSession?.Providers.Diagnostics.GetValueOrDefault(SelectedProviderId)
        ?? _session.CameraSession?.Providers.AdapterDiagnostic ?? "").ToString();
    public string DisplayDeviceState => UiText.Current[_stopping ? "CameraStateStopping" : _camera?.State switch
    {
        CameraState.Open => IsBusy ? "CameraStateBusy" : "CameraStateConnected",
        CameraState.Acquiring => "CameraStateAcquiring",
        CameraState.Faulted => "CameraStateFaulted",
        CameraState.Disposed => "CameraStateClosed",
        _ => IsBusy ? "CameraStateBusy" : "DeviceDisconnected"
    }];
    public bool IsDetecting => _detecting;
    public Guid? LastDetectionFrameId => _lastDetectionFrameId;
    public long DetectedFrames => Interlocked.Read(ref _detected);
    public long DroppedDetectionFrames => Interlocked.Read(ref _dropped);
    public int QueuedFrames => Volatile.Read(ref _queued);
    public string Statistics => new DeviceMessage("CameraStatisticsLabel",
        Rate(_rateFrames, _receiveClock), Rate(DetectedFrames, _detectClock), QueuedFrames, DroppedDetectionFrames).ToString();
    public string ConfigurationState => _configurationConflict ? UiText.Current["CameraDraftConflict"] :
        string.Join(" · ", UiText.Current[_draftDirty ? "CameraDraftModified" : _nodeWritten ? "CameraDraftWritten" : "CameraDraftUnwritten"],
            UiText.Current[_deviceApplied ? "CameraDraftApplied" : "CameraDraftUnapplied"],
            UiText.Current[_session.HasChanges ? "CameraProjectUnsaved" : "CameraProjectSaved"]);
    public string ConfigurationError
    {
        get
        {
            try
            {
                ValidateId();
                if (SelectedProviderId == "virtual-folder")
                {
                    var options = Options(true);
                    if (!Directory.Exists(options.FolderPath)) return UiText.Current["CameraFolderMissing"];
                    var errors = VisionPlatform.Acquisition.VirtualCameraDevice.ValidateOptions(options);
                    return string.Join(" ", errors.Select(error => error switch
                    {
                        "FolderPath must name an image directory (at most 4096 characters)." => UiText.Current["CameraFolderLength"],
                        "FrameRate must be finite in [0.1,1000]." => UiText.Current["CameraFrameRateRange"],
                        "Unsupported camera PixelFormat." => UiText.Current["CameraInvalidPixelFormat"],
                        _ => UiText.Message(error)
                    }));
                }
                return SelectedDevice is null || SelectedDevice.ProviderId != SelectedProviderId ? UiText.Current["CameraSelectDiscoveredDevice"] : "";
            }
            catch (Exception ex) { return new DeviceDiagnostic(ex.GetBaseException()).ToString(); }
        }
    }
    public IReadOnlyList<CameraParameterEditor> VisibleParameters => Parameters.ToArray();
    public ICommand ClearPreviewCommand { get; private set; } = null!;
    public ICommand DetectFrozenCommand { get; private set; } = null!;
    public ICommand StartDetectionCommand { get; private set; } = null!;
    public ICommand ReloadNodeCommand { get; private set; } = null!;

    private void InitializePhase5()
    {
        ClearPreviewCommand = new DeviceCommand(_ => { ClearPreview(); return Task.CompletedTask; }, _ => !_disposed && !IsAcquiring && !IsBusy && PreviewImage is not null);
        DetectFrozenCommand = new DeviceCommand(_ => DetectFrozenAsync(), _ => Ready && IsFrozen && BoundCameraNode is not null);
        StartDetectionCommand = new DeviceCommand(_ => StartContinuousDetectionAsync(), _ => Ready && !IsAcquiring && _camera?.State == CameraState.Open && BoundCameraNode is not null && ConfigurationError.Length == 0);
        ReloadNodeCommand = new DeviceCommand(async _ => { await CloseAsync(); ReadNodeConfiguration(); RefreshState(); }, _ => Ready && !IsAcquiring);
    }
    private EditorNode? BoundCameraNode => _session.Nodes.FirstOrDefault(n => n.IsEnabled && n.TypeId is "VirtualCamera" or "CameraInput" &&
        n.Parameters.TryGetProperty("CameraId", out var id) && id.GetString() == CameraId &&
        (n.TypeId == "VirtualCamera" ? SelectedProviderId == "virtual-folder" :
            n.Parameters.TryGetProperty("ProviderId", out var provider) && provider.GetString() == SelectedProviderId &&
            n.Parameters.TryGetProperty("DeviceId", out var device) && device.GetString() == SelectedDevice?.DeviceId));

    public Task DetectFrozenAsync() => Work(async (generation, ct) =>
    {
        if (!IsFrozen || _preview is null || _frameInfo is null) throw DeviceMessage.InvalidInput("CameraFreezeBeforeDetection");
        var source = BoundCameraNode ?? throw DeviceMessage.InvalidInput("CameraBindBeforeDetection");
        using var frame = _preview.Share(); var info = _frameInfo;
        using var cancellation = ct.Register(_session.Cancel);
        await _session.RunWithFrameAsync(source.NodeId, frame, info);
        if (Current(generation))
        {
            _lastDetectionFrameId = info.FrameId;
            Notify(nameof(LastDetectionFrameId));
            // The editor adds a frame footer. The device panel already displays this identity in its own message.
            var summary = _session.StatusMessage;
            var frameFooter = $" · 冻结帧 #{info.Sequence} · frameId={info.FrameId}";
            if (summary.EndsWith(frameFooter, StringComparison.Ordinal)) summary = summary[..^frameFooter.Length];
            SetStatus("CalLocFrozenDetected", info.Sequence, info.FrameId, new DeviceDiagnostic(summary));
        }
    });

    public async Task StartContinuousDetectionAsync()
    {
        if (IsAcquiring || IsBusy || _session.IsBusy) return;
        var source = BoundCameraNode ?? throw DeviceMessage.InvalidInput("CameraBindBeforeDetection");
        _detectionCancellation?.Dispose();
        _detectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _project.Token);
        _detectionQueue = Channel.CreateBounded<DetectionFrame>(new BoundedChannelOptions(1)
        { SingleReader = false, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        Interlocked.Exchange(ref _detected, 0); Interlocked.Exchange(ref _dropped, 0); _detectClock.Restart();
        _detecting = true;
        var queue = _detectionQueue; var token = _detectionCancellation.Token; var generation = _generation;
        _detectionTask = Task.Run(() => DetectQueueAsync(queue, source.NodeId, generation, token));
        await StartAsync();
        if (!IsAcquiring) { StopDetectionQueue(); if (_detectionTask is { } task) await task; DrainDetectionQueue(); }
        else SetStatus("CameraContinuousDetectionRunning");
        RefreshState();
    }
    private void QueueDetectionFrame(CameraFrameInfo? info)
    {
        if (!_detecting || _detectionQueue is null || _preview is null || info is null || info.FrameId != _preview.FrameId) return;
        var item = new DetectionFrame(_preview.Share(), info);
        if (_detectionQueue.Writer.TryWrite(item)) { Interlocked.Exchange(ref _queued, 1); return; }
        if (_detectionQueue.Reader.TryRead(out var old)) { old.Dispose(); Interlocked.Increment(ref _dropped); }
        if (!_detectionQueue.Writer.TryWrite(item)) { item.Dispose(); Interlocked.Increment(ref _dropped); }
        else Interlocked.Exchange(ref _queued, 1);
    }
    private async Task DetectQueueAsync(Channel<DetectionFrame> queue, string sourceId, long generation, CancellationToken ct)
    {
        try
        {
            await foreach (var item in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _queued, 0);
                using (item)
                {
                    ct.ThrowIfCancellationRequested();
                    var run = await _dispatcher.InvokeAsync(() =>
                    {
                        if (!Current(generation) || ct.IsCancellationRequested) return Task.CompletedTask;
                        return _session.RunWithFrameAsync(sourceId, item.Frame, item.Info);
                    });
                    using var cancellation = ct.Register(_session.Cancel);
                    await run.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref _detected);
                    if (!_dispatcher.HasShutdownStarted) await _dispatcher.InvokeAsync(() =>
                    {
                        if (!Current(generation)) return;
                        _lastDetectionFrameId = item.Info.FrameId; Notify(nameof(LastDetectionFrameId)); Notify(nameof(Statistics));
                    });
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _streamCancellation?.Cancel();
            if (!_dispatcher.HasShutdownStarted) await _dispatcher.InvokeAsync(() => { if (Current(generation)) SetError(ex); });
        }
        finally
        {
            while (queue.Reader.TryRead(out var abandoned)) abandoned.Dispose();
            Interlocked.Exchange(ref _queued, 0);
        }
    }
    private void StopDetectionQueue()
    {
        _detectionCancellation?.Cancel(); _detectionQueue?.Writer.TryComplete();
        if (_detecting) _session.Cancel();
        _detecting = false;
    }
    private void DrainDetectionQueue()
    {
        if (_detectionQueue is { } queue) while (queue.Reader.TryRead(out var frame)) frame.Dispose();
        Interlocked.Exchange(ref _queued, 0); _detectionQueue = null;
        _detectionCancellation?.Dispose(); _detectionCancellation = null;
    }
    private void RecordReceivedFrame()
    {
        if (!IsAcquiring) { _rateFrames = 1; _receiveClock.Reset(); return; }
        if (!_receiveClock.IsRunning) _receiveClock.Start();
        _rateFrames++;
    }
    private static string Rate(long frames, Stopwatch watch) => frames < 2 || watch.Elapsed.TotalSeconds < .1
        ? UiText.Current["CameraRateUnknown"] : (frames / watch.Elapsed.TotalSeconds).ToString("F1", CultureInfo.InvariantCulture) + " fps";
    private void DraftChanged()
    {
        if (!_readingNode) { _draftDirty = true; _nodeWritten = false; _deviceApplied = false; }
        RefreshState();
    }
    private void SelectEnumeratedDevice()
    {
        var prior = _selectedDevice;
        _selectedDevice = AvailableDevices.FirstOrDefault(d => d.DeviceId == prior?.DeviceId) ?? AvailableDevices.FirstOrDefault();
        Notify(nameof(SelectedDevice)); Notify(nameof(AvailableDevices)); RefreshState();
    }
    private void ReadDeviceIdentity(EditorNode node)
    {
        _readingNode = true;
        var provider = node.TypeId == "VirtualCamera" ? "virtual-folder" : node.Parameters.GetProperty("ProviderId").GetString() ?? "boq";
        SelectedProviderId = provider;
        var device = node.TypeId == "VirtualCamera" ? "folder" : node.Parameters.GetProperty("DeviceId").GetString() ?? "";
        _selectedDevice = Devices.FirstOrDefault(d => d.ProviderId == provider && d.DeviceId == device) ?? new(device, provider, device, provider == "virtual-folder");
        Notify(nameof(SelectedDevice));
    }
    private void SynchronizeNodeConfiguration()
    {
        var node = _session.SelectedNode is { TypeId: "CameraInput" or "VirtualCamera" } selected ? selected :
            _session.Nodes.FirstOrDefault(n => n.NodeId == _boundNodeId) ?? BoundCameraNode;
        if (node is null || node.Parameters.GetRawText() == _lastNodeConfiguration) return;
        if (_draftDirty || _camera is not null)
        {
            _configurationConflict = true; _deviceApplied = false; Notify(nameof(ConfigurationState));
            if (_detecting) StopDetectionQueue();
            return;
        }
        ReadNodeConfiguration(); RefreshState();
    }
    private void RefreshPhase5State()
    {
        foreach (var name in new[] { nameof(ConfigurationError), nameof(ConfigurationState), nameof(DisplayDeviceState), nameof(FrameState), nameof(IsFrozen), nameof(IsDetecting), nameof(Statistics), nameof(QueuedFrames), nameof(VisibleParameters), nameof(ConnectionDraftVisibility), nameof(ConnectionSummary), nameof(ProviderDiagnostic) }) Notify(name);
        foreach (var command in new[] { ClearPreviewCommand, DetectFrozenCommand, StartDetectionCommand, ReloadNodeCommand }.OfType<DeviceCommand>()) command.Refresh();
    }
}

using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;
using System.Runtime.Versioning;

namespace VisionForge.SDK;

/// <summary>One local inspection child per station. Submit at most two frames, in acquisition order.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class StationClient : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Slot[] _slots = [new(), new()];
    private Task _tail = Task.CompletedTask;
    private Process? _process;
    private StationOptions _options = new();
    private int _queued;
    private bool _closed;
    private volatile StationState _state;
    private volatile string? _error;
    private string? _workerDetail;
    private InspectionResult? _last;
    private (int Width, int Height, FrameFormat Format) _expected;
    private long? _lastSequence;
    public StationState State => _state;
    public StationState GetStatus() => State;
    public string? Error => _error;
    public InspectionResult? GetResult() { lock (_gate) return _last; }
    public event Action<StationState>? StateChanged;
    public event Action<int>? WarmUpProgress;

    public async Task<WarmUpReport> InitializeAsync(string consoleExe, string projectJson, StationOptions options,
        CameraFrame sample, CancellationToken ct = default)
    {
        await LoadProjectAsync(consoleExe, projectJson, options, ct).ConfigureAwait(false);
        return await WarmUpAsync(sample, ct).ConfigureAwait(false);
    }

    public Task LoadProjectAsync(string consoleExe, string projectJson, StationOptions options, CancellationToken ct = default)
    {
        options = options with { Outputs = options.Outputs?.ToArray() };
        StationProtocol.Validate(options);
        var exe = Path.GetFullPath(consoleExe);
        var project = Path.GetFullPath(projectJson);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_tail.IsCompleted || _queued != 0) throw new InvalidOperationException("Station is busy.");
            _last = null;
            _options = options;
            _error = _workerDetail = null;
            _state = StationState.Loading;
            return _tail = Task.Run(async () =>
            {
                Notify(StationState.Loading);
                try
                {
                    CloseChild();
                    ct.ThrowIfCancellationRequested();
                    var start = new ProcessStartInfo(exe)
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                        StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                        ArgumentList = { "run-station", project }
                    };
                    var child = Process.Start(start) ?? throw new IOException("Cannot start VisionForge.");
                    lock (_gate)
                    {
                        _process = child;
                        _workerDetail = null;
                        if (_closed) throw new ObjectDisposedException(nameof(StationClient));
                    }
                    // Keep the cause instead of overwriting it with the last stack frame.
                    child.ErrorDataReceived += (_, e) =>
                    {
                        if (string.IsNullOrWhiteSpace(e.Data)) return;
                        lock (_gate)
                            if (_process == child && !_closed)
                                _workerDetail ??= e.Data[..Math.Min(512, e.Data.Length)];
                    };
                    child.BeginErrorReadLine();
                    child.Exited += (_, _) =>
                    {
                        lock (_gate)
                        {
                            if (_process != child || _closed || State is StationState.Faulted or StationState.Timeout) return;
                            _last = null;
                            _error = WorkerStopped(child);
                            _state = StationState.Faulted;
                        }
                        Notify(StationState.Faulted);
                    };
                    child.EnableRaisingEvents = true;
                    var reply = await Exchange(new("load", options), ct).ConfigureAwait(false);
                    if (reply.State != StationState.WarmingUp) throw new InvalidDataException("Expected warm-up handshake.");
                    Transition(StationState.WarmingUp);
                }
                catch (Exception ex) { Fail(ex); throw; }
            });
        }
    }

    public Task<WarmUpReport> WarmUpAsync(CameraFrame sample, CancellationToken ct = default)
    {
        CheckFrame(sample);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_tail.IsCompleted || _queued != 0 || State != StationState.WarmingUp)
                throw new InvalidOperationException("Load the project before warming up.");
            var task = Task.Run(async () =>
            {
                try
                {
                    var request = _slots[0].Write("warm", 0, sample, ct);
                    var reply = await Exchange(request, ct).ConfigureAwait(false);
                    if (reply.State != StationState.Ready || reply.WarmUp is not { Stable: true } report)
                        throw new InvalidDataException(reply.WarmUp?.Detail ?? "Warm-up did not complete.");
                    lock (_gate)
                    {
                        _expected = (sample.Width, sample.Height, sample.Format);
                        _lastSequence = null;
                    }
                    Transition(StationState.Ready);
                    return report;
                }
                catch (Exception ex) { Fail(ex); throw; }
            });
            _tail = task;
            return task;
        }
    }

    public Task<InspectionResult> InspectAsync(long sequence, CameraFrame frame, CancellationToken ct = default)
        => Submit("inspect", sequence, frame, ct);

    public Task<InspectionResult> TestAsync(long sequence, CameraFrame frame, CancellationToken ct = default)
        => Submit("test", sequence, frame, ct);

    private static void CheckFrame(CameraFrame f)
    {
        if (StationProtocol.FrameBytes(f.Width, f.Height, f.Stride, f.Format) != f.Pixels.Length)
            throw new ArgumentException("Pixel length must equal stride times height.");
    }

    private Task<InspectionResult> Submit(string action, long sequence, CameraFrame frame, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (State is not (StationState.Ready or StationState.Running))
                throw new InvalidOperationException("Station is not ready.");
            _last = null;
            CheckFrame(frame);
            ct.ThrowIfCancellationRequested();
            var slot = _slots.FirstOrDefault(s => !s.Busy) ?? throw new InvalidOperationException("Both frame buffers are in use.");
            if (_options.GuardFrames)
            {
                StationProtocol.CheckFrameOrder(_expected, (frame.Width, frame.Height, frame.Format), _lastSequence,
                    action == "inspect" ? sequence : null);
                if (action == "inspect") _lastSequence = sequence;
            }
            slot.Busy = true; ++_queued;
            var previous = _tail;
            _state = StationState.Running;
            var timer = Stopwatch.StartNew();
            var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_options.TimeoutMs);
            var task = Task.Run(async () =>
            {
                Notify(StationState.Running);
                try
                {
                    // Filling the second slot may overlap inference. Only one request owns the pipe.
                    var write = Stopwatch.StartNew();
                    var request = slot.Write(action, sequence, frame, deadline.Token);
                    double transfer = write.Elapsed.TotalMilliseconds;
                    await previous.ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    var reply = await Exchange(request, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    var result = reply.Result;
                    if (reply.State != StationState.Ready || result is null || result.Sequence != sequence ||
                        result.FrameId == Guid.Empty || result.RunId == Guid.Empty ||
                        result.Width != frame.Width || result.Height != frame.Height || !result.Success && result.IsOk != null)
                        throw new InvalidDataException("Invalid inspection response or mismatched frame.");
                    if (_options.Outputs is { } expected && (result.Outputs is not { } values ||
                        values.Count != expected.Length || result.ReleaseId != _options.ReleaseId ||
                        expected.Any(o => !values.TryGetValue(o.Name, out var v) || v == null ||
                            v.Type != o.Type || v.Unit != o.Unit || v.Valid != v.Value.HasValue)))
                        throw new InvalidDataException("上位机输出与配置不匹配 / Unexpected station outputs.");
                    result = result with { TransferMs = transfer, TotalMs = timer.Elapsed.TotalMilliseconds };
                    lock (_gate)
                    {
                        if (_closed || State != StationState.Running) throw new IOException(_error ?? "Station closed.");
                        if (action == "inspect" && _queued == 1) _last = result;
                    }
                    return result;
                }
                catch (Exception ex)
                {
                    // An abandoned slot must never be reused while the preceding command is still reading.
                    try { await previous.ConfigureAwait(false); } catch { }
                    if (ex is OperationCanceledException && deadline.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        var timeout = new TimeoutException("Inspection deadline exceeded. Reload and warm up before resuming.", ex);
                        Fail(timeout); throw timeout;
                    }
                    Fail(ex); throw;
                }
                finally
                {
                    deadline.Dispose();
                    bool ready;
                    lock (_gate)
                    {
                        slot.Busy = false;
                        ready = --_queued == 0 && State == StationState.Running && !_closed;
                        if (ready) _state = StationState.Ready;
                    }
                    if (ready) Notify(StationState.Ready);
                }
            });
            _tail = task;
            return task;
        }
    }

    private async Task<StationReply> Exchange(StationRequest request, CancellationToken ct)
    {
        Process child;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            child = _process ?? throw new IOException("Station process unavailable.");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_options.TimeoutMs);
        try
        {
            var line = JsonSerializer.Serialize(request, StationProtocol.Json);
            await child.StandardInput.WriteLineAsync(line.AsMemory(), deadline.Token).ConfigureAwait(false);
            while (true)
            {
                var text = await child.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                if (text is null)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    lock (_gate) throw new IOException(WorkerStopped(child));
                }
                var reply = JsonSerializer.Deserialize<StationReply>(text, StationProtocol.Json);
                if (reply is null || reply.Protocol != "VFStation1") throw new InvalidDataException("Station protocol mismatch.");
                if (reply.State == StationState.Timeout) throw new TimeoutException(reply.Error ?? "Station timed out.");
                if (reply.Error != null) throw new InvalidOperationException(reply.Error);
                if (request.Action != "warm" || reply.State != StationState.WarmingUp) return reply;
                try { WarmUpProgress?.Invoke(reply.Completed); } catch { }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("VisionForge timed out. Reload the project before resuming."); }
    }

    private string WorkerStopped(Process child)
    {
        string code = child.HasExited ? $" (0x{child.ExitCode:X8})" : "";
        string detail = _workerDetail == null ? "" : " " + _workerDetail;
        return $"No worker response. Reload and warm up before resuming.{code}{detail}";
    }

    private void Transition(StationState value)
    {
        lock (_gate)
        {
            if (_closed || _process is null || _process.HasExited) throw new IOException("Station closed.");
            _state = value;
        }
        Notify(value);
    }

    private void Notify(StationState value)
    {
        try { StateChanged?.Invoke(value); } catch { /* UI callbacks must not change frame ownership. */ }
    }

    private void Fail(Exception ex)
    {
        lock (_gate)
        {
            _last = null;
            _error = ex.Message;
            if (!_closed) _state = ex is TimeoutException ? StationState.Timeout : StationState.Faulted;
        }
        CloseChild();
        Notify(State);
    }

    private void CloseChild()
    {
        Process? child;
        lock (_gate) { child = _process; _process = null; }
        if (child is null) return;
        using (child)
        {
            try { child.StandardInput.Close(); } catch (IOException) { }
            if (!child.WaitForExit(1000)) { child.Kill(); child.WaitForExit(3000); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task last;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true; _last = null; _state = StationState.Offline; last = _tail;
            if (!last.IsCompleted && _process != null)
                try { _process.Kill(); } catch (InvalidOperationException) { }
        }
        try { await last.ConfigureAwait(false); } catch { }
        await Task.Run(CloseChild).ConfigureAwait(false);
        foreach (var slot in _slots) slot.Dispose();
        Notify(StationState.Offline);
    }

    private sealed class Slot : IDisposable
    {
        public bool Busy;
        private MemoryMappedFile? _map;
        private MemoryMappedViewAccessor? _view;
        private string? _name;
        internal unsafe StationRequest Write(string action, long sequence, CameraFrame frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_view is null || _view.Capacity < frame.Pixels.Length)
            {
                Dispose();
                _name = "Local\\VFStation-" + Guid.NewGuid().ToString("N");
                _map = MemoryMappedFile.CreateNew(_name, frame.Pixels.Length, MemoryMappedFileAccess.ReadWrite);
                _view = _map.CreateViewAccessor(0, frame.Pixels.Length, MemoryMappedFileAccess.ReadWrite);
            }
            byte* pointer = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            try
            {
                for (int at = 0; at < frame.Pixels.Length; at += 1024 * 1024)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = Math.Min(1024 * 1024, frame.Pixels.Length - at);
                    frame.Pixels.Span.Slice(at, count).CopyTo(new Span<byte>(pointer + _view.PointerOffset + at, count));
                }
            }
            finally { _view.SafeMemoryMappedViewHandle.ReleasePointer(); }
            return new(action, Sequence: sequence, Mapping: _name, Width: frame.Width, Height: frame.Height,
                Stride: frame.Stride, Format: frame.Format);
        }
        public void Dispose() { _view?.Dispose(); _view = null; _map?.Dispose(); _map = null; }
    }
}

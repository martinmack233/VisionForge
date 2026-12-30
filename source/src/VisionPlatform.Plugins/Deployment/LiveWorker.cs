namespace VisionPlatform.Plugins.Deployment;

/// <summary>A request owns one warmed instance until its result is complete. Preparation never holds the frame gate.</summary>
public sealed class LiveWorker<T> : IAsyncDisposable where T : class, IAsyncDisposable
{
    private readonly RecipeChannel _channel;
    private readonly FileStream? _owner;
    private readonly Func<RecipeSnapshot, CancellationToken, Task<T>> _prepare;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _frames = new(1, 1);
    private Task _poll = Task.CompletedTask;
    private T? _current;
    public string Revision { get; private set; } = RecipeChannel.Factory;

    private LiveWorker(RecipeChannel channel, Func<RecipeSnapshot, CancellationToken, Task<T>> prepare, bool monitor)
    {
        _channel = channel;
        _prepare = prepare;
        if (monitor) _owner = channel.OwnWorker();
    }

    public static async Task<LiveWorker<T>> StartAsync(RecipeChannel channel,
        Func<RecipeSnapshot, CancellationToken, Task<T>> prepare, bool monitor = true)
    {
        var worker = new LiveWorker<T>(channel, prepare, monitor);
        try
        {
            var state = channel.State();
            worker.Revision = state.Active;
            worker._current = await prepare(channel.Load(state.Active), worker._stop.Token);
            if (!monitor) return worker;
            // Resolve releases queued while the station was stopped before accepting the first frame.
            if (channel.State().Pending is { } pending) await worker.PrepareAsync(pending);
            worker._poll = Task.Run(worker.MonitorAsync);
            return worker;
        }
        catch { await worker.DisposeAsync(); throw; }
    }

    public async Task<TResult> UseAsync<TResult>(Func<T, Task<TResult>> run, CancellationToken ct = default)
    {
        await _frames.WaitAsync(ct);
        try { return await run(_current ?? throw new ObjectDisposedException(nameof(LiveWorker<T>))); }
        finally { _frames.Release(); }
    }

    private async Task MonitorAsync()
    {
        using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        try
        {
            while (await ticks.WaitForNextTickAsync(_stop.Token))
            {
                try
                {
                    var state = _channel.State();
                    if (state.Active != Revision) throw new InvalidDataException("Unexpected external change to active revision.");
                    if (state.Pending != null) await PrepareAsync(state.Pending);
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    Console.Error.WriteLine("VF publish: " + ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task PrepareAsync(ReleaseRequest request)
    {
        T? unused = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            var token = deadline.Token;
            unused = await _prepare(_channel.Load(request.Revision), token);
            token.ThrowIfCancellationRequested();
            await _frames.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (_channel.Complete(request, null))
                {
                    (_current, unused) = (unused, _current);
                    Revision = request.Revision;
                }
            }
            finally { _frames.Release(); }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // An orderly worker restart must not discard an unacknowledged release.
        }
        catch (Exception ex)
        {
            _channel.Complete(request, ex.Message);
            Console.Error.WriteLine("VF candidate rejected: " + ex.Message);
        }
        finally { if (unused != null) await unused.DisposeAsync(); }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await _poll;
            await _frames.WaitAsync();
            try
            {
                if (_current != null) await _current.DisposeAsync();
                _current = null;
            }
            finally { _frames.Release(); }
        }
        finally { _owner?.Dispose(); _stop.Dispose(); }
    }
}

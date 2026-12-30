using System.Diagnostics;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Editor.Core.Session;

public sealed partial class EditorSession
{
    public event EventHandler<EditorRunCompletion>? RunCompleted;
    public bool IsPartialRun { get; private set; }

    private async Task ExecuteTrackedRunAsync(string projectName, string runningMessage,
        Func<CancellationToken, Task<SessionExecution>> execute, string? completedSuffix = null,
        EditorRunMode mode = EditorRunMode.All)
    {
        var revision = Revision;
        var elapsed = Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource();
        _runCancellation = cancellation;
        SessionExecution? execution = null;
        var status = NodeExecutionStatus.Failed;
        var nodeCount = 0;
        string? error = null;
        bool IsObsolete() => _disposed || revision != Revision || cancellation.IsCancellationRequested;
        void ReportCancellation()
        {
            status = NodeExecutionStatus.Cancelled;
            SetStatus(_disposed ? "会话已关闭。" : "运行已取消或工程已变化，结果未发布。");
        }

        try
        {
            ClearResults();
            SetStatus(runningMessage);
            execution = await Task.Run(() => execute(cancellation.Token));
            nodeCount = execution.Result.Nodes.Count;
            if (IsObsolete())
            {
                ReportCancellation();
                return;
            }

            var result = execution.Result;
            IsPartialRun = mode != EditorRunMode.All;
            Publish(execution);
            execution = null; // The result was adopted or disposed by Publish.
            status = result.Status;
            error = result.ErrorMessage;
            if (completedSuffix is not null) SetStatus(StatusMessage + completedSuffix);
        }
        catch (OperationCanceledException) when (IsObsolete())
        {
            ReportCancellation();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            throw;
        }
        finally
        {
            _runCancellation = null;
            try { execution?.Dispose(); }
            finally { RunCompleted?.Invoke(this, new(DateTimeOffset.Now, projectName, status, elapsed.Elapsed, nodeCount, error)); }
        }
    }
}


using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using VisionPlatform.AI.Inspection;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Editor.Wpf.AI;

// One process per image or synchronized cycle. No EditorSession, machine setup or service startup.
internal static class ReplayWorker
{
    internal const string Switch = "--inspection-replay-stdio-v1";

    internal static async Task<int> RunAsync()
    {
        try
        {
            ReplayResult result;
            try
            {
                using var input = Console.OpenStandardInput();
                var request = await JsonSerializer.DeserializeAsync<ReplayRequest>(input, JsonDefaults.Options)
                    ?? throw new InvalidDataException("Missing replay request.");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(118));
                result = await OfflineReplay.ExecuteAsync(request, deadline.Token);
            }
            catch (Exception e) { result = ReplayResult.Failed(e.GetBaseException().Message); }
            using var output = Console.OpenStandardOutput();
            await JsonSerializer.SerializeAsync(output, result, JsonDefaults.Options);
            return 0;
        }
        catch (Exception) { return 1; }
    }

    internal static async Task<ReplayResult> StartAsync(ReplayRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var temp = Directory.CreateTempSubdirectory("VisionForge-Replay-");
        try
        {
            var encoding = new UTF8Encoding(false);
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "VisionStudio.exe"))
            {
                Arguments = Switch,
                WorkingDirectory = temp.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = encoding,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding
            };
            foreach (var key in new[] { "TEMP", "TMP", "TMPDIR", "YOLO_CONFIG_DIR", "MPLCONFIGDIR", "XDG_CACHE_HOME", "YOLO_STUDIO_HOME" })
                info.Environment[key] = temp.FullName;
            info.Environment.Remove("PYTHONPATH");
            info.Environment.Remove("PYTHONHOME");
            info.Environment["PYTHONNOUSERSITE"] = "1";
            info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            info.Environment["YOLO_AUTOINSTALL"] = "false";
            info.Environment["YOLO_OFFLINE"] = "true";
            info.Environment["VISIONSTUDIO_MACHINE_CONFIG"] = Path.Combine(temp.FullName, "unused.json");
            using var worker = Process.Start(info) ?? throw new IOException("Cannot launch VisionStudio.exe");
            void Stop()
            {
                try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            using var registration = timeout.Token.Register(Stop);
            try
            {
                var output = worker.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = worker.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                await JsonSerializer.SerializeAsync(worker.StandardInput.BaseStream, request, JsonDefaults.Options, timeout.Token);
                worker.StandardInput.Close();
                await worker.WaitForExitAsync(timeout.Token);
                await errors;
                var json = await output;
                if (worker.ExitCode != 0 || json.Length == 0) throw new IOException($"离线进程失败 / Replay exited · {worker.ExitCode}");
                return JsonSerializer.Deserialize<ReplayResult>(json, JsonDefaults.Options) ?? throw new InvalidDataException();
            }
            catch (Exception) when (timeout.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                return ReplayResult.Failed("回放超时 / Replay timed out.");
            }
            finally
            {
                Stop();
                worker.WaitForExit(2000);
            }
        }
        finally
        {
            try { temp.Delete(true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

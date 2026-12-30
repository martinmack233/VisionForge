#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// Copy this file into a .NET 8+ application. One VF child process per inspection station.
public sealed class VisionForgeBufferClient : IDisposable
{
    public enum Format { Mono8 = 0, BayerRG8 = 1, BayerGB8 = 2, RGB8 = 3, BGR8 = 4 }
    public sealed record Decision(bool IsOk, string Reason);
    public sealed record Result(long Sequence, Guid FrameId, int Width, int Height, string PixelFormat,
        Guid RunId, string Status, bool Success, bool? IsOk, Dictionary<string, Decision> Decisions,
        double Milliseconds, string? ErrorMessage);

    private readonly Process _vf;
    private int _busy, _closed;
    private volatile string? _diagnostic;

    public VisionForgeBufferClient(string consoleExe, string projectJson, string input = "input")
    {
        var start = new ProcessStartInfo(Path.GetFullPath(consoleExe))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            ArgumentList = { "run-buffer", Path.GetFullPath(projectJson), "--input", input }
        };
        _vf = Process.Start(start) ?? throw new IOException("无法启动 VF 检测进程。");
        _vf.ErrorDataReceived += (_, e) => { if (e.Data is not null) _diagnostic = e.Data; };
        _vf.BeginErrorReadLine();
    }

    // Keep the memory valid and unchanged until this task finishes. No automatic retries.
    public async Task<Result> InspectAsync(long sequence, ReadOnlyMemory<byte> pixels,
        int width, int height, int stride, Format format, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        if (width < 1 || height < 1 || !Enum.IsDefined(format) ||
            stride < (long)width * (format is Format.RGB8 or Format.BGR8 ? 3 : 1) ||
            (long)stride * height != pixels.Length)
            throw new ArgumentException("请核对宽、高、格式、每行字节数和实际帧长度。");
        if (Interlocked.Exchange(ref _busy, 1) != 0)
            throw new InvalidOperationException("上一帧仍在检测，请等结果返回后再送帧。");
        try
        {
            using var registration = ct.Register(Abort);
            var header = new byte[32];
            "VFB1"u8.CopyTo(header);
            void Write(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), value);
            Write(4, width); Write(8, height); Write(12, stride); Write(16, (int)format); Write(20, pixels.Length);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), sequence);
            var pipe = _vf.StandardInput.BaseStream;
            await pipe.WriteAsync(header, ct).ConfigureAwait(false);
            await pipe.WriteAsync(pixels, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
            var line = await _vf.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) throw new IOException(_diagnostic ?? "VF 未返回本帧结果。");
            var result = JsonSerializer.Deserialize<Result>(line);
            if (result is null || result.Sequence != sequence || result.Width != width ||
                result.Height != height || result.PixelFormat != format.ToString() || result.FrameId == Guid.Empty)
                throw new InvalidDataException("VF 返回的帧标识或尺寸与送入帧不符。");
            return result;
        }
        catch
        {
            Abort();
            ct.ThrowIfCancellationRequested();
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private void Abort()
    {
        try { if (!_vf.HasExited) _vf.Kill(); }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            _vf.StandardInput.Close();
            if (!_vf.WaitForExit(3000)) Abort();
        }
        finally { _vf.Dispose(); }
    }
}

using System.IO.MemoryMappedFiles;
using VisionPlatform.Contracts.Images;

namespace Ccd2;

// The host owns the mapping and writes the full frame before signaling the ID.
// No implicit search for similarly named objects or resizing of a host buffer.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class SharedFrames : IDisposable
{
    readonly MemoryMappedViewAccessor input;
    readonly MemoryMappedViewAccessor output;
    public long OutputOffset { get; }
    public bool Separate { get; }
    public SharedFrames(string name) : this(name, Environment.GetEnvironmentVariable("BOJI_FILM_OUTPUT_MAP"),
        Environment.GetEnvironmentVariable("BOJI_FILM_OUTPUT_OFFSET")) { }

    internal SharedFrames(string name, string? target, string? configured)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("缺少共享内存名称。");
        Separate=!string.IsNullOrEmpty(target) && target!=name;
        OutputOffset=configured!=null ? long.Parse(configured) : Separate ? 0 : Files.Pixels;
        if (OutputOffset < (Separate?0:Files.Pixels) || OutputOffset>int.MaxValue-3*Files.Pixels)
            throw new InvalidDataException("标注图偏移越界或覆盖输入帧。");
        input=OpenView(name,0,Files.Pixels,false);
        try { output=OpenView(Separate?target!:name,OutputOffset,3L*Files.Pixels,true); }
        catch { input.Dispose(); throw; }
    }
    static MemoryMappedViewAccessor OpenView(string name, long offset, long count, bool writable)
    {
        try
        {
            using var mapping=MemoryMappedFile.OpenExisting(name,
                writable ? MemoryMappedFileRights.ReadWrite : MemoryMappedFileRights.Read);
            return mapping.CreateViewAccessor(offset,count,
                writable ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var role=writable?"标注图":"原图";
            var access=writable?"可读写":"可读";
            throw new InvalidDataException(
                $"{role}共享内存打开失败。请检查映射名称、{access}权限及容量（至少 {offset+count} 字节，偏移 {offset}）。{ex.Message}",ex);
        }
    }
    public unsafe ImageFrame Capture()
    {
        using var b=new ImageFrameBuilder(Files.Width,Files.Height,PixelFormat.Mono8);
        byte* p=null;
        input.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        try { new ReadOnlySpan<byte>(p+input.PointerOffset,Files.Pixels).CopyTo(new Span<byte>((void*)b.DataPointer,Files.Pixels)); }
        finally { input.SafeMemoryMappedViewHandle.ReleasePointer(); }
        return b.Build();
    }
    public unsafe void SetOverlay(ImageFrame? image)
    {
        byte* p=null;
        output.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        try
        {
            var dst=new Span<byte>(p+output.PointerOffset,Files.Pixels*3);
            if(image==null) { dst.Clear(); return; }
            using var lease=image.Lease();
            for(int row=0;row<Files.Height;row++) lease.GetRowSpan(row).CopyTo(dst.Slice(row*Files.Width*3,Files.Width*3));
        }
        finally { output.SafeMemoryMappedViewHandle.ReleasePointer(); }
        Thread.MemoryBarrier();
    }
    public void Dispose() { output.Dispose(); input.Dispose(); }
}

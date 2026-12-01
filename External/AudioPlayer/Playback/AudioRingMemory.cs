using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace AudioPlayer.Playback;

/// <summary>大型网络环形缓冲区直接持有已提交的内存页，避免为每首曲目分配大对象堆数组。
/// 环形缓冲区锁使复制与 Dispose 串行执行；SafeHandle 负责构造未完成时的资源回收。
/// Span 不会逃逸复制操作的作用域；KeepAlive 防止访问原生内存期间对象被终结。</summary>
internal sealed unsafe class AudioRingMemory<T> : SafeHandleZeroOrMinusOneIsInvalid where T : unmanaged
{
    private readonly int _length;
    private readonly nuint _bytes;

    public AudioRingMemory(int length, int initiallyCommitted = 0) : base(true)
    {
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
        _length = length;
        _bytes = checked((nuint)length * (nuint)sizeof(T));
        bool standby = initiallyCommitted > 0 && initiallyCommitted < length;
        SetHandle(AudioRingAllocation.VirtualAlloc(0, _bytes, standby ? 0x2000u /* RESERVE */ : 0x3000u /* COMMIT | RESERVE */, 0x04 /* READWRITE */));
        if (IsInvalid) throw new OutOfMemoryException("Cannot allocate audio ring.");
        if (standby && AudioRingAllocation.VirtualAlloc(handle, (nuint)initiallyCommitted * (nuint)sizeof(T), 0x1000 /* COMMIT */, 0x04) == 0)
        {
            Dispose();
            throw new OutOfMemoryException("Cannot allocate standby audio frames.");
        }
    }

    // The renderer keeps using the committed prefix while the control thread enables normal buffering.
    public bool TryCommitAll()
    {
        bool pinned = false;
        try
        {
            DangerousAddRef(ref pinned);
            return AudioRingAllocation.VirtualAlloc(handle, _bytes, 0x1000 /* COMMIT */, 0x04) != 0;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            if (pinned) DangerousRelease();
        }
    }

    public void CopyFrom(ReadOnlySpan<T> source, int offset)
    {
        source.CopyTo(new Span<T>((void*)handle, _length).Slice(offset, source.Length));
        GC.KeepAlive(this);
    }

    public void CopyTo(int offset, Span<T> destination)
    {
        new ReadOnlySpan<T>((void*)handle, _length).Slice(offset, destination.Length).CopyTo(destination);
        GC.KeepAlive(this);
    }

    protected override bool ReleaseHandle() => AudioRingAllocation.VirtualFree(handle, 0, 0x8000 /* RELEASE */);
}

internal static partial class AudioRingAllocation
{
    [LibraryImport("kernel32", SetLastError = true)]
    internal static partial nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool VirtualFree(nint address, nuint size, uint freeType);
}

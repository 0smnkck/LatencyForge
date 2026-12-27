using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LatencyForge.Core.Models;

/// <summary>
/// Kernel ETW event classification stored in lock-free ring buffers.
/// </summary>
public enum KernelEventKind : uint
{
    None = 0,
    Dpc = 1,
    Isr = 2,
    HardPageFault = 3,
    CSwitch = 4,
    ReadyThread = 5,
    DiskIo = 6,
    ImageLoad = 7,
    ImageUnload = 8,
    ProcessStart = 9,
    ProcessStop = 10
}

/// <summary>
/// 64-byte cache-line-aligned blittable kernel sample for zero-allocation SPSC/MPSC ring buffers.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct RawKernelSample
{
    public const int ExpectedByteSize = 64;

    public KernelEventKind Kind;       // 0..3
    public ushort CpuIndex;            // 4..5
    public ushort Reserved;            // 6..7
    public uint ProcessId;             // 8..11
    public uint ThreadId;              // 12..15
    public long StartQpc;              // 16..23
    public long EndQpc;                // 24..31
    public ulong RoutineOrBase;        // 32..39
    public ulong AuxValue;             // 40..47
    public long ReservedPad0;          // 48..55
    public long ReservedPad1;          // 56..63

    static RawKernelSample()
    {
        if (Unsafe.SizeOf<RawKernelSample>() != ExpectedByteSize)
        {
            throw new InvalidOperationException(
                $"RawKernelSample must be exactly {ExpectedByteSize} bytes, actual: {Unsafe.SizeOf<RawKernelSample>()}.");
        }
    }

    public readonly long DurationQpc => EndQpc >= StartQpc ? EndQpc - StartQpc : 0;
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LatencyForge.Core.Models;

public sealed record PipeRequest(
    string RequestId,
    string Command,
    string? PayloadJson,
    long TimestampQpc);

public sealed record PipeResponse(
    string RequestId,
    bool Success,
    string? ErrorCode,
    string? ErrorMessage,
    string? PayloadJson,
    long TimestampQpc);

/// <summary>
/// 64-byte blittable header placed at offset 0 of the shared-memory live telemetry snapshot ring.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct SharedTelemetryHeader
{
    public const uint MagicValue = 0x4C46544D; // "LFTM"
    public const uint CurrentVersion = 1;
    public const int ExpectedByteSize = 64;

    public uint Magic;                  // 0..3
    public uint Version;                // 4..7
    public long WriteSequence;          // 8..15 (odd = write in progress, even = stable)
    public long LastUpdateQpc;          // 16..23
    public uint PayloadOffset;          // 24..27
    public uint PayloadLength;          // 28..31
    public uint RingCapacity;           // 32..35
    public uint DroppedEvents;          // 36..39
    public uint Flags;                  // 40..43
    public uint PayloadCrc32;           // 44..47
    public long Reserved0;              // 48..55
    public long Reserved1;              // 56..63

    static SharedTelemetryHeader()
    {
        if (Unsafe.SizeOf<SharedTelemetryHeader>() != ExpectedByteSize)
        {
            throw new InvalidOperationException(
                $"SharedTelemetryHeader must be exactly {ExpectedByteSize} bytes, actual: {Unsafe.SizeOf<SharedTelemetryHeader>()}.");
        }
    }
}

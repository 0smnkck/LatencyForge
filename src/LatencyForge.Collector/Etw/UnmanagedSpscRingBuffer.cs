using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LatencyForge.Core.Models;

namespace LatencyForge.Collector.Etw;

/// <summary>
/// Lock-free, zero-allocation, 64-byte cache-line-aligned unmanaged SPSC ring buffer
/// for RawKernelSample (64 bytes per slot). Uses acquire/release Volatile.Read/Write ordering
/// and cached peer indices to eliminate false sharing and minimize cross-core cache traffic.
/// </summary>
public sealed unsafe class UnmanagedSpscRingBuffer : IDisposable
{
    private const int CacheLineBytes = 64;

    private RawKernelSample* _buffer;
    private readonly int _capacity;
    private readonly long _mask;

    // Cache-line-isolated producer/consumer indices in unmanaged memory to guarantee exact 64B alignment.
    private RingState* _state;
    private int _disposed;

    public int Capacity => _capacity;
    public long DropCount => Volatile.Read(ref _disposed) == 0 && _state != null ? Volatile.Read(ref _state->DropCount) : 0;

    public long ApproximateCount
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0 || _state == null) return 0;
            long head = Volatile.Read(ref _state->Head);
            long tail = Volatile.Read(ref _state->Tail);
            long diff = head - tail;
            return diff < 0 ? 0 : (diff > _capacity ? _capacity : diff);
        }
    }

    public double UtilizationPercent => _capacity > 0 ? (ApproximateCount * 100.0) / _capacity : 0.0;

    public UnmanagedSpscRingBuffer(int capacity = 65_536)
    {
        if (capacity < 2 || (capacity & (capacity - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be a power of two >= 2.");
        }

        _capacity = capacity;
        _mask = capacity - 1;

        nuint bufferBytes = (nuint)capacity * (nuint)sizeof(RawKernelSample);
        _buffer = (RawKernelSample*)NativeMemory.AlignedAlloc(bufferBytes, CacheLineBytes);
        try
        {
            NativeMemory.Clear(_buffer, bufferBytes);
            _state = (RingState*)NativeMemory.AlignedAlloc((nuint)sizeof(RingState), CacheLineBytes);
            NativeMemory.Clear(_state, (nuint)sizeof(RingState));
        }
        catch
        {
            if (_state != null)
            {
                NativeMemory.AlignedFree(_state);
                _state = null;
            }
            if (_buffer != null)
            {
                NativeMemory.AlignedFree(_buffer);
                _buffer = null;
            }
            throw;
        }
    }

    /// <summary>
    /// Producer-only write. Zero managed allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWrite(in RawKernelSample sample)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        RingState* s = _state;
        RawKernelSample* buf = _buffer;
        if (s == null || buf == null) return false;

        long head = s->Head; // Single producer owns Head.

        if (head - s->CachedTail >= _capacity)
        {
            // Acquire load of consumer Tail to ensure consumer finished reading slot before reuse.
            long tail = Volatile.Read(ref s->Tail);
            s->CachedTail = tail;
            if (head - tail >= _capacity)
            {
                Volatile.Write(ref s->DropCount, s->DropCount + 1);
                return false;
            }
        }

        buf[head & _mask] = sample;

        // Release store of Head: payload write above is visible to consumer before Head advances.
        Volatile.Write(ref s->Head, head + 1);
        return true;
    }

    /// <summary>
    /// Consumer-only read. Zero managed allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRead(out RawKernelSample sample)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            sample = default;
            return false;
        }

        RingState* s = _state;
        RawKernelSample* buf = _buffer;
        if (s == null || buf == null)
        {
            sample = default;
            return false;
        }

        long tail = s->Tail; // Single consumer owns Tail.

        if (tail == s->CachedHead)
        {
            // Acquire load of producer Head: ensures payload written by producer is visible.
            long head = Volatile.Read(ref s->Head);
            s->CachedHead = head;
            if (tail == head)
            {
                sample = default;
                return false;
            }
        }

        sample = buf[tail & _mask];

        // Release store of Tail: ensures slot read completes before producer overwrites it.
        Volatile.Write(ref s->Tail, tail + 1);
        return true;
    }

    public void ResetDropCount()
    {
        if (Volatile.Read(ref _disposed) == 0 && _state != null)
        {
            Volatile.Write(ref _state->DropCount, 0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_buffer != null)
        {
            NativeMemory.AlignedFree(_buffer);
            _buffer = null;
        }

        if (_state != null)
        {
            NativeMemory.AlignedFree(_state);
            _state = null;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct RingState
    {
        // Cache line 0 (0..63): Producer-only hot state
        [FieldOffset(0)]
        public long Head;
        [FieldOffset(8)]
        public long CachedTail;
        [FieldOffset(16)]
        public long DropCount;

        // Cache line 1 (64..127): Consumer-only hot state
        [FieldOffset(64)]
        public long Tail;
        [FieldOffset(72)]
        public long CachedHead;
    }
}

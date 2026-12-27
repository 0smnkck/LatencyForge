using System.Runtime.CompilerServices;
using LatencyForge.Collector.Etw;
using LatencyForge.Core.Models;
using Xunit;

namespace LatencyForge.Tests;

public sealed class UnmanagedSpscRingBufferTests
{
    [Fact]
    public void RawKernelSample_IsExactly64Bytes()
    {
        Assert.Equal(64, Unsafe.SizeOf<RawKernelSample>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(100)]
    [InlineData(-8)]
    public void Constructor_RejectsNonPowerOfTwoCapacity(int invalidCapacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UnmanagedSpscRingBuffer(invalidCapacity));
    }

    [Fact]
    public void SingleThreaded_WrapAroundAndFullRingDropCount()
    {
        using var ring = new UnmanagedSpscRingBuffer(capacity: 8);
        Assert.Equal(8, ring.Capacity);
        Assert.False(ring.TryRead(out _));

        // Fill to capacity
        for (int i = 0; i < 8; i++)
        {
            var s = new RawKernelSample { Kind = KernelEventKind.Dpc, StartQpc = i, EndQpc = i + 10, ThreadId = (uint)i };
            Assert.True(ring.TryWrite(in s));
        }

        Assert.Equal(8, ring.ApproximateCount);
        Assert.Equal(100.0, ring.UtilizationPercent, precision: 3);

        // Overflow -> increments DropCount
        var overflow = new RawKernelSample { Kind = KernelEventKind.Isr, StartQpc = 999, EndQpc = 1000 };
        Assert.False(ring.TryWrite(in overflow));
        Assert.False(ring.TryWrite(in overflow));
        Assert.Equal(2, ring.DropCount);

        // Drain 4, write 4 to exercise wrap-around
        for (int i = 0; i < 4; i++)
        {
            Assert.True(ring.TryRead(out RawKernelSample read));
            Assert.Equal((uint)i, read.ThreadId);
        }

        for (int i = 8; i < 12; i++)
        {
            var s = new RawKernelSample { Kind = KernelEventKind.Dpc, StartQpc = i, EndQpc = i + 10, ThreadId = (uint)i };
            Assert.True(ring.TryWrite(in s));
        }

        // Drain remaining 8 in strict FIFO order (4..11)
        for (int i = 4; i < 12; i++)
        {
            Assert.True(ring.TryRead(out RawKernelSample read));
            Assert.Equal((uint)i, read.ThreadId);
        }

        Assert.False(ring.TryRead(out _));
        ring.ResetDropCount();
        Assert.Equal(0, ring.DropCount);
    }

    [Fact]
    public async Task MultiThreaded_Spsc_PreservesExactOrderAndData()
    {
        const int totalItems = 100_000;
        using var ring = new UnmanagedSpscRingBuffer(capacity: 1024);

        Task producer = Task.Run(() =>
        {
            for (int i = 0; i < totalItems; i++)
            {
                var sample = new RawKernelSample
                {
                    Kind = KernelEventKind.Dpc,
                    CpuIndex = (ushort)(i & 15),
                    ProcessId = (uint)i,
                    ThreadId = (uint)(i * 3),
                    StartQpc = i * 100L,
                    EndQpc = i * 100L + 42L,
                    RoutineOrBase = 0xFFFFF800_00000000UL + (ulong)i
                };
                while (!ring.TryWrite(in sample))
                {
                    Thread.SpinWait(4);
                }
            }
        });

        Task consumer = Task.Run(() =>
        {
            for (int expected = 0; expected < totalItems; expected++)
            {
                RawKernelSample item;
                while (!ring.TryRead(out item))
                {
                    Thread.SpinWait(4);
                }

                Assert.Equal((uint)expected, item.ProcessId);
                Assert.Equal((uint)(expected * 3), item.ThreadId);
                Assert.Equal(expected * 100L, item.StartQpc);
                Assert.Equal(expected * 100L + 42L, item.EndQpc);
                Assert.Equal(0xFFFFF800_00000000UL + (ulong)expected, item.RoutineOrBase);
            }
        });

        await Task.WhenAll(producer, consumer);
        Assert.Equal(0, ring.ApproximateCount);
    }

    [Fact]
    public void Dispose_IsIdempotentAndSafe()
    {
        var ring = new UnmanagedSpscRingBuffer(16);
        ring.Dispose();
        ring.Dispose();
        Assert.Equal(0, ring.ApproximateCount);
        ring.ResetDropCount(); // Must not throw or dereference freed _state
    }
}

using LatencyForge.Collector.Etw;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Models;
using Xunit;

namespace LatencyForge.Tests;

public sealed class DpcIsrAggregatorTests
{
    [Fact]
    public void NestedIsrInDpc_AndOverlappingIsrInIsr_ComputesExactUnionExclusiveDuration()
    {
        var map = new KernelModuleMap();
        const ulong dpcBase = 0xFFFFF800_30000000UL;
        const ulong isr1Base = 0xFFFFF800_31000000UL;
        const ulong isr2Base = 0xFFFFF800_32000000UL;

        map.RegisterLoad(dpcBase, 0x10000, @"\SystemRoot\System32\drivers\nvlddmkm.sys", 1);
        map.RegisterLoad(isr1Base, 0x10000, @"\SystemRoot\System32\drivers\ndis.sys", 1);
        map.RegisterLoad(isr2Base, 0x10000, @"\SystemRoot\System32\drivers\usbxhci.sys", 1);

        var agg = new DpcIsrAggregator(map);

        // Timeline on CPU 0:
        // Outer DPC: [0 us, 100 us] -> inclusive = 100 us
        // Inner ISR #1: [20 us, 70 us] (50 us)
        // Nested ISR #2 inside ISR #1: [30 us, 50 us] (20 us) -> completely contained in ISR #1!
        // Disjoint ISR #3: [80 us, 90 us] (10 us)
        // Union of ISRs inside DPC = [20, 70] U [80, 90] = 50 + 10 = 60 us (NOT 50+20+10=80 us!)
        // Expected exclusive DPC = 100 - 60 = 40 us.
        long t0 = QpcClock.GetTimestamp();
        long Us(double u) => t0 + QpcClock.MicrosecondsToQpc(u);

        // ETW emits completion events: inner ISRs complete BEFORE outer DPC completes.
        agg.ProcessSample(new RawKernelSample
        {
            Kind = KernelEventKind.Isr,
            CpuIndex = 0,
            StartQpc = Us(30),
            EndQpc = Us(50),
            RoutineOrBase = isr2Base + 0x100
        });
        agg.ProcessSample(new RawKernelSample
        {
            Kind = KernelEventKind.Isr,
            CpuIndex = 0,
            StartQpc = Us(20),
            EndQpc = Us(70),
            RoutineOrBase = isr1Base + 0x100
        });
        agg.ProcessSample(new RawKernelSample
        {
            Kind = KernelEventKind.Isr,
            CpuIndex = 0,
            StartQpc = Us(80),
            EndQpc = Us(90),
            RoutineOrBase = isr1Base + 0x200
        });

        string? resolved = agg.ProcessSample(new RawKernelSample
        {
            Kind = KernelEventKind.Dpc,
            CpuIndex = 0,
            StartQpc = Us(0),
            EndQpc = Us(100),
            RoutineOrBase = dpcBase + 0x400
        });

        Assert.Equal("nvlddmkm.sys", resolved);

        var (drivers, cpus, _, _) = agg.BuildStatsSnapshot();
        var nv = Assert.Single(drivers, d => d.DriverName == "nvlddmkm.sys");
        Assert.Equal(1, nv.DpcCount);
        Assert.InRange(nv.MaxDpcUs, 39.0, 41.0);
        Assert.InRange(nv.TotalDpcUs, 39.0, 41.0);

        Assert.Equal(1, cpus[0].DpcCount);
        Assert.Equal(3, cpus[0].IsrCount);
        Assert.InRange(cpus[0].TotalDpcUs, 39.0, 41.0);
    }

    [Fact]
    public void ReadyThreadToCSwitch_ComputesWakeupLatency_AndHandlesMissingAndStaleTidReuse()
    {
        var map = new KernelModuleMap();
        var agg = new DpcIsrAggregator(map);
        long t0 = QpcClock.GetTimestamp();
        long Us(double u) => t0 + QpcClock.MicrosecondsToQpc(u);

        // 1. Valid ReadyThread -> CSwitch (250 us)
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.ReadyThread, ThreadId = 1001, ProcessId = 42, EndQpc = Us(1000) });
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.CSwitch, CpuIndex = 0, ThreadId = 1001, ProcessId = 42, EndQpc = Us(1250) });

        // 2. Orphan CSwitch without ReadyThread -> ignored for wakeup, still counted in CSwitch
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.CSwitch, CpuIndex = 0, ThreadId = 9999, ProcessId = 42, EndQpc = Us(2000) });

        // 3. Stale TID reuse (> 250,000 us = 250 ms) -> discarded
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.ReadyThread, ThreadId = 2002, ProcessId = 42, EndQpc = Us(1000) });
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.CSwitch, CpuIndex = 0, ThreadId = 2002, ProcessId = 42, EndQpc = Us(400_000) });

        // 4. Hard pagefault + ProcessStart callback
        uint? startedPid = null;
        agg.ProcessLifecycleEvent += (pid, _, isStart, _) => { if (isStart) startedPid = pid; };
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.HardPageFault, CpuIndex = 0, EndQpc = Us(3000) });
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.ProcessStart, ProcessId = 777, AuxValue = 100, EndQpc = Us(3100) });

        var (_, cpus, wakeup, _) = agg.BuildStatsSnapshot();
        Assert.NotNull(wakeup);
        Assert.Equal(1, wakeup!.SampleCount);
        Assert.InRange(wakeup.MeanUs, 249.0, 251.0);
        Assert.InRange(wakeup.MaxUs, 249.0, 251.0);
        Assert.Equal(3, cpus[0].ContextSwitchCount);
        Assert.Equal(1, cpus[0].HardPageFaultCount);
        Assert.Equal(777u, startedPid);
    }

    [Fact]
    public void PerDriverCpuDistribution_AndTrueInclusiveExclusiveDpc_AreTrackedAccurately()
    {
        var map = new KernelModuleMap();
        const ulong nvBase = 0xFFFFF800_40000000UL;
        const ulong netBase = 0xFFFFF800_41000000UL;
        const ulong isrBase = 0xFFFFF800_42000000UL;

        map.RegisterLoad(nvBase, 0x10000, @"\SystemRoot\System32\drivers\nvlddmkm.sys", 1);
        map.RegisterLoad(netBase, 0x10000, @"\SystemRoot\System32\drivers\ndis.sys", 1);
        map.RegisterLoad(isrBase, 0x10000, @"\SystemRoot\System32\drivers\hdaudbus.sys", 1);

        var agg = new DpcIsrAggregator(map);
        long t0 = QpcClock.GetTimestamp();
        long Us(double u) => t0 + QpcClock.MicrosecondsToQpc(u);

        // nvlddmkm on CPU 0: inclusive 100 us minus nested 50 us ISR = exclusive 50 us
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.Isr, CpuIndex = 0, StartQpc = Us(20), EndQpc = Us(70), RoutineOrBase = isrBase + 0x10 });
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.Dpc, CpuIndex = 0, StartQpc = Us(0), EndQpc = Us(100), RoutineOrBase = nvBase + 0x10 });

        // ndis on CPU 2 (total 300 us) and CPU 4 (total 100 us) -> PrimaryCpu = 2 (75%), Peak = 2, ActiveCpuCount = 2
        ushort cpuA = (ushort)(Environment.ProcessorCount > 2 ? 2 : 0);
        ushort cpuB = (ushort)(Environment.ProcessorCount > 4 ? 4 : cpuA);
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.Dpc, CpuIndex = cpuA, StartQpc = Us(0), EndQpc = Us(300), RoutineOrBase = netBase + 0x10 });
        agg.ProcessSample(new RawKernelSample { Kind = KernelEventKind.Dpc, CpuIndex = cpuB, StartQpc = Us(0), EndQpc = Us(100), RoutineOrBase = netBase + 0x20 });

        var (drivers, _, _, _) = agg.BuildStatsSnapshot();
        var nv = Assert.Single(drivers, d => d.DriverName == "nvlddmkm.sys");
        Assert.Equal((ushort)0, nv.PrimaryCpuIndex);
        Assert.Equal((ushort)0, nv.PeakDpcCpuIndex);
        Assert.Equal(1, nv.ActiveCpuCount);
        Assert.InRange(nv.TotalInclusiveDpcUs!.Value, 99.0, 101.0);
        Assert.InRange(nv.TotalExclusiveDpcUs!.Value, 49.0, 51.0);

        var ndis = Assert.Single(drivers, d => d.DriverName == "ndis.sys");
        Assert.Equal(cpuA, ndis.PrimaryCpuIndex);
        Assert.Equal(cpuA, ndis.PeakDpcCpuIndex);
        if (cpuA != cpuB)
        {
            Assert.Equal(2, ndis.ActiveCpuCount);
            Assert.InRange(ndis.PrimaryCpuSharePercent!.Value, 74.0, 76.0);
        }
        else
        {
            Assert.Equal(1, ndis.ActiveCpuCount);
            Assert.InRange(ndis.PrimaryCpuSharePercent!.Value, 99.0, 100.1);
        }
    }
}

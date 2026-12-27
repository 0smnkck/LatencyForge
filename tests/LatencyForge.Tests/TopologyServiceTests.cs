using LatencyForge.Broker.Topology;
using LatencyForge.Core.Models;
using Xunit;

namespace LatencyForge.Tests;

public sealed class TopologyServiceTests
{
    [Fact]
    public void ClassifyAndRecommend_SingleCcd_6C12T()
    {
        var cpus = new List<LogicalCpuInfo>();
        for (ushort core = 0; core < 6; core++)
        {
            ushort p = (ushort)(core * 2);
            ushort s = (ushort)(core * 2 + 1);
            cpus.Add(new LogicalCpuInfo(p, 0, core, 0, 0, 0, 0, false, false, p, 3000, 4000));
            cpus.Add(new LogicalCpuInfo(s, 0, core, 0, 0, 0, 0, false, true, p, 3000, 4000));
        }

        CpuTopologySnapshot topo = Win32TopologyService.ClassifyAndRecommend(cpus, "AMD Ryzen 5 5600X", "AuthenticAMD");

        Assert.Equal(CpuArchitectureClass.SingleCcd, topo.ArchitectureClass);
        Assert.Equal(6, topo.PhysicalCoreCount);
        Assert.Equal(12, topo.LogicalProcessorCount);
        Assert.Equal(1, topo.CcdCount);
        Assert.False(topo.HasHybridCores);
        Assert.False(topo.HasAsymmetric3DVCache);
        Assert.Equal([8, 10], topo.RecommendedIrqCpuIndices);
        Assert.Equal([8, 9, 10, 11], topo.RecommendedBackgroundCpuIndices);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], topo.RecommendedGameCpuIndices);
    }

    [Fact]
    public void ClassifyAndRecommend_DualCcdX3D_Asymmetric3DVCache()
    {
        var cpus = new List<LogicalCpuInfo>();
        // CCD 0: 8 cores (16 threads) with 3D V-Cache
        // CCD 1: 8 cores (16 threads) frequency CCD (no 3D V-Cache)
        for (ushort core = 0; core < 16; core++)
        {
            ushort ccd = (ushort)(core < 8 ? 0 : 1);
            bool has3dv = ccd == 0;
            ushort p = (ushort)(core * 2);
            ushort s = (ushort)(core * 2 + 1);
            cpus.Add(new LogicalCpuInfo(p, 0, core, 0, ccd, ccd, 0, has3dv, false, p, 4200, 5700));
            cpus.Add(new LogicalCpuInfo(s, 0, core, 0, ccd, ccd, 0, has3dv, true, p, 4200, 5700));
        }

        CpuTopologySnapshot topo = Win32TopologyService.ClassifyAndRecommend(cpus, "AMD Ryzen 9 7950X3D", "AuthenticAMD");

        Assert.Equal(CpuArchitectureClass.DualCcdAsymmetric, topo.ArchitectureClass);
        Assert.Equal(16, topo.PhysicalCoreCount);
        Assert.Equal(32, topo.LogicalProcessorCount);
        Assert.Equal(2, topo.CcdCount);
        Assert.True(topo.HasAsymmetric3DVCache);
        // Game on 3D V-Cache CCD (0..15), Background on frequency CCD (16..31), IRQ on first two non-SMT of CCD 1 (16, 18)
        Assert.Equal(16, topo.RecommendedGameCpuIndices.Count);
        Assert.All(topo.RecommendedGameCpuIndices, idx => Assert.InRange(idx, (ushort)0, (ushort)15));
        Assert.Equal(16, topo.RecommendedBackgroundCpuIndices.Count);
        Assert.All(topo.RecommendedBackgroundCpuIndices, idx => Assert.InRange(idx, (ushort)16, (ushort)31));
        Assert.Equal([16, 18], topo.RecommendedIrqCpuIndices);
    }

    [Fact]
    public void ClassifyAndRecommend_IntelHybridPE()
    {
        var cpus = new List<LogicalCpuInfo>();
        // 4 P-cores (EfficiencyClass = 1, SMT) -> logical 0..7
        for (ushort core = 0; core < 4; core++)
        {
            ushort p = (ushort)(core * 2);
            ushort s = (ushort)(core * 2 + 1);
            cpus.Add(new LogicalCpuInfo(p, 0, core, 0, 0, 0, 1, false, false, p, 3400, 5500));
            cpus.Add(new LogicalCpuInfo(s, 0, core, 0, 0, 0, 1, false, true, p, 3400, 5500));
        }
        // 4 E-cores (EfficiencyClass = 0, no SMT) -> logical 8..11
        for (ushort i = 0; i < 4; i++)
        {
            ushort idx = (ushort)(8 + i);
            cpus.Add(new LogicalCpuInfo(idx, 0, (ushort)(4 + i), 0, 0, 0, 0, false, false, idx, 2500, 4200));
        }

        CpuTopologySnapshot topo = Win32TopologyService.ClassifyAndRecommend(cpus, "Intel Core i7-14700K", "GenuineIntel");

        Assert.Equal(CpuArchitectureClass.HybridPE, topo.ArchitectureClass);
        Assert.True(topo.HasHybridCores);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], topo.RecommendedGameCpuIndices);
        Assert.Equal([8, 9, 10, 11], topo.RecommendedBackgroundCpuIndices);
        Assert.Equal([8, 9], topo.RecommendedIrqCpuIndices);
    }

    [Fact]
    public void ClassifyAndRecommend_EmptyList_ReturnsSafeEmptySnapshot()
    {
        CpuTopologySnapshot topo = Win32TopologyService.ClassifyAndRecommend([], "Empty", "None");
        Assert.Equal(CpuArchitectureClass.UniformSmp, topo.ArchitectureClass);
        Assert.Equal(0, topo.PhysicalCoreCount);
        Assert.Empty(topo.RecommendedGameCpuIndices);
    }
}

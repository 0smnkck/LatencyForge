namespace LatencyForge.Core.Models;

public enum CpuArchitectureClass
{
    UniformSmp = 0,
    SingleCcd = 1,
    DualCcdAsymmetric = 2,
    HybridPE = 3
}

public sealed record LogicalCpuInfo(
    ushort LogicalIndex,
    ushort ProcessorGroup,
    ushort CoreIndex,
    ushort NumaNode,
    ushort CcdIndex,
    ushort L3CacheId,
    byte EfficiencyClass,
    bool Has3DVCache,
    bool IsSmtSibling,
    ushort PrimarySiblingIndex,
    uint BaseClockMHz,
    uint MaxClockMHz);

public sealed record CpuTopologySnapshot(
    string CpuName,
    string Vendor,
    CpuArchitectureClass ArchitectureClass,
    int PhysicalCoreCount,
    int LogicalProcessorCount,
    int NumaNodeCount,
    int CcdCount,
    bool HasHybridCores,
    bool HasAsymmetric3DVCache,
    IReadOnlyList<ushort> RecommendedGameCpuIndices,
    IReadOnlyList<ushort> RecommendedIrqCpuIndices,
    IReadOnlyList<ushort> RecommendedBackgroundCpuIndices,
    IReadOnlyList<LogicalCpuInfo> LogicalCpus);

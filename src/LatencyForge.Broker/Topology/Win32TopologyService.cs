using System.Buffers.Binary;
using System.Runtime.InteropServices;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using Microsoft.Win32;

namespace LatencyForge.Broker.Topology;

public sealed partial class Win32TopologyService : ITopologyService
{
    private const int ErrorInsufficientBuffer = 122;
    private const int RelationProcessorCore = 0;
    private const int RelationCache = 2;
    private const int RelationGroup = 4;
    private const int RelationAll = 0xFFFF;

    private readonly object _cacheLock = new();
    private CpuTopologySnapshot? _cachedSnapshot;
    private Dictionary<ushort, uint> _logicalToCpuSetId = new();

    public Task<CpuTopologySnapshot> GetTopologyAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        lock (_cacheLock)
        {
            if (!forceRefresh && _cachedSnapshot is not null)
            {
                return Task.FromResult(_cachedSnapshot);
            }
        }

        CpuTopologySnapshot snapshot = ProbeLiveTopology();
        lock (_cacheLock)
        {
            _cachedSnapshot = snapshot;
        }

        return Task.FromResult(snapshot);
    }

    /// <summary>
    /// Maps logical CPU indices to opaque Win32 SYSTEM_CPU_SET_INFORMATION IDs for SetProcessDefaultCpuSets.
    /// </summary>
    public uint[] ResolveCpuSetIds(IReadOnlyList<ushort> logicalCpuIndices)
    {
        if (_logicalToCpuSetId.Count == 0)
        {
            _ = ProbeLiveTopology();
        }

        lock (_cacheLock)
        {
            var ids = new List<uint>(logicalCpuIndices.Count);
            foreach (ushort idx in logicalCpuIndices)
            {
                if (_logicalToCpuSetId.TryGetValue(idx, out uint id))
                {
                    ids.Add(id);
                }
            }

            return [.. ids];
        }
    }

    /// <summary>
    /// Reverse-maps Win32 SYSTEM_CPU_SET_INFORMATION IDs back to logical CPU indices.
    /// </summary>
    public ushort[] ResolveLogicalCpuIndices(ReadOnlySpan<uint> cpuSetIds)
    {
        if (cpuSetIds.IsEmpty)
        {
            return [];
        }

        if (_logicalToCpuSetId.Count == 0)
        {
            _ = ProbeLiveTopology();
        }

        lock (_cacheLock)
        {
            var reverse = new Dictionary<uint, ushort>(_logicalToCpuSetId.Count);
            foreach ((ushort logicalIdx, uint setId) in _logicalToCpuSetId)
            {
                reverse[setId] = logicalIdx;
            }

            var indices = new List<ushort>(cpuSetIds.Length);
            foreach (uint id in cpuSetIds)
            {
                if (reverse.TryGetValue(id, out ushort idx))
                {
                    indices.Add(idx);
                }
            }

            indices.Sort();
            return [.. indices];
        }
    }

    /// <summary>
    /// Pure, deterministic classifier & core recommender so unit tests can validate SingleCcd,
    /// DualCcdAsymmetric (X3D), HybridPE (Intel P/E), and UniformSmp topologies without Win32 calls.
    /// </summary>
    public static CpuTopologySnapshot ClassifyAndRecommend(
        IReadOnlyList<LogicalCpuInfo> cpus,
        string cpuName = "Unknown CPU",
        string vendor = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(cpus);
        if (cpus.Count == 0)
        {
            return new CpuTopologySnapshot(
                CpuName: cpuName,
                Vendor: vendor,
                ArchitectureClass: CpuArchitectureClass.UniformSmp,
                PhysicalCoreCount: 0,
                LogicalProcessorCount: 0,
                NumaNodeCount: 0,
                CcdCount: 0,
                HasHybridCores: false,
                HasAsymmetric3DVCache: false,
                RecommendedGameCpuIndices: [],
                RecommendedIrqCpuIndices: [],
                RecommendedBackgroundCpuIndices: [],
                LogicalCpus: []);
        }

        int physicalCores = cpus.Select(c => (c.ProcessorGroup, c.CoreIndex)).Distinct().Count();
        int numaNodes = cpus.Select(c => c.NumaNode).Distinct().Count();
        int ccdCount = cpus.Select(c => c.CcdIndex).Distinct().Count();
        byte minEff = cpus.Min(c => c.EfficiencyClass);
        byte maxEff = cpus.Max(c => c.EfficiencyClass);
        bool hasHybrid = maxEff > minEff;

        bool has3DV = cpus.Any(c => c.Has3DVCache);
        bool hasNon3DV = cpus.Any(c => !c.Has3DVCache);
        bool hasAsymmetric3DV = has3DV && hasNon3DV;

        CpuArchitectureClass archClass;
        if (hasHybrid)
        {
            archClass = CpuArchitectureClass.HybridPE;
        }
        else if (hasAsymmetric3DV || (ccdCount >= 2 && IsAmdVendor(vendor, cpuName)))
        {
            archClass = hasAsymmetric3DV ? CpuArchitectureClass.DualCcdAsymmetric : CpuArchitectureClass.UniformSmp;
        }
        else if (ccdCount == 1 && physicalCores > 0)
        {
            archClass = CpuArchitectureClass.SingleCcd;
        }
        else
        {
            archClass = CpuArchitectureClass.UniformSmp;
        }

        List<ushort> gameCpus;
        List<ushort> irqCpus;
        List<ushort> backgroundCpus;

        if (archClass == CpuArchitectureClass.HybridPE)
        {
            // Intel Hybrid P/E: Game on P-cores (highest EfficiencyClass), Background on E-cores, IRQ on dedicated P-core or first E-core.
            var pCores = cpus.Where(c => c.EfficiencyClass == maxEff).OrderBy(c => c.LogicalIndex).ToList();
            var eCores = cpus.Where(c => c.EfficiencyClass < maxEff).OrderBy(c => c.LogicalIndex).ToList();

            gameCpus = pCores.Select(c => c.LogicalIndex).ToList();
            backgroundCpus = eCores.Select(c => c.LogicalIndex).ToList();
            irqCpus = eCores.Count >= 2
                ? eCores.Where(c => !c.IsSmtSibling).Take(2).Select(c => c.LogicalIndex).ToList()
                : pCores.Where(c => !c.IsSmtSibling).TakeLast(Math.Min(2, pCores.Count)).Select(c => c.LogicalIndex).ToList();
        }
        else if (archClass == CpuArchitectureClass.DualCcdAsymmetric)
        {
            // AMD Dual-CCD X3D (e.g. 7950X3D / 9950X3D): Game on 3D V-Cache CCD, Background + IRQ on non-3D frequency CCD.
            var vcacheCpus = cpus.Where(c => c.Has3DVCache).OrderBy(c => c.LogicalIndex).ToList();
            var freqCpus = cpus.Where(c => !c.Has3DVCache).OrderBy(c => c.LogicalIndex).ToList();

            gameCpus = vcacheCpus.Select(c => c.LogicalIndex).ToList();
            backgroundCpus = freqCpus.Select(c => c.LogicalIndex).ToList();
            irqCpus = freqCpus.Where(c => !c.IsSmtSibling).Take(2).Select(c => c.LogicalIndex).ToList();
        }
        else
        {
            // Single-CCD or Uniform SMP: keep CPU 0 avoided for heavy IRQ if possible; reserve last physical core(s) for IRQ/background.
            var ordered = cpus.OrderBy(c => c.LogicalIndex).ToList();
            var physicalPrimary = ordered.Where(c => !c.IsSmtSibling).ToList();

            if (physicalPrimary.Count >= 4)
            {
                ushort lastPrimary = physicalPrimary[^1].LogicalIndex;
                ushort secondLastPrimary = physicalPrimary[^2].LogicalIndex;
                irqCpus = [secondLastPrimary, lastPrimary];
                backgroundCpus = ordered
                    .Where(c => c.PrimarySiblingIndex == lastPrimary || c.PrimarySiblingIndex == secondLastPrimary)
                    .Select(c => c.LogicalIndex)
                    .ToList();
                gameCpus = ordered
                    .Where(c => !backgroundCpus.Contains(c.LogicalIndex))
                    .Select(c => c.LogicalIndex)
                    .ToList();
            }
            else
            {
                gameCpus = ordered.Select(c => c.LogicalIndex).ToList();
                irqCpus = physicalPrimary.TakeLast(1).Select(c => c.LogicalIndex).ToList();
                backgroundCpus = ordered.TakeLast(1).Select(c => c.LogicalIndex).ToList();
            }
        }

        return new CpuTopologySnapshot(
            CpuName: cpuName,
            Vendor: vendor,
            ArchitectureClass: archClass,
            PhysicalCoreCount: physicalCores,
            LogicalProcessorCount: cpus.Count,
            NumaNodeCount: Math.Max(1, numaNodes),
            CcdCount: Math.Max(1, ccdCount),
            HasHybridCores: hasHybrid,
            HasAsymmetric3DVCache: hasAsymmetric3DV,
            RecommendedGameCpuIndices: gameCpus,
            RecommendedIrqCpuIndices: irqCpus,
            RecommendedBackgroundCpuIndices: backgroundCpus,
            LogicalCpus: cpus);
    }

    private CpuTopologySnapshot ProbeLiveTopology()
    {
        (string cpuName, string vendor, uint baseMHz) = ReadCpuIdentityFromRegistry();

        var cpuSets = QuerySystemCpuSets();
        var l3Clusters = QueryL3CacheClusters(out var coreInfoByCpu);

        var logicalCpus = new List<LogicalCpuInfo>();
        var idMap = new Dictionary<ushort, uint>();

        if (cpuSets.Count > 0)
        {
            // Determine L3 cache sizes per cluster to detect asymmetric 3D V-Cache (e.g. 96MB vs 32MB).
            var l3SizeByCpu = new Dictionary<(ushort Group, byte Logical), uint>();
            var l3ClusterIdByCpu = new Dictionary<(ushort Group, byte Logical), ushort>();
            for (int cIdx = 0; cIdx < l3Clusters.Count; cIdx++)
            {
                L3Cluster cluster = l3Clusters[cIdx];
                foreach ((ushort grp, byte lp) in cluster.Members)
                {
                    l3SizeByCpu[(grp, lp)] = cluster.CacheSizeBytes;
                    l3ClusterIdByCpu[(grp, lp)] = (ushort)cIdx;
                }
            }

            uint maxL3Bytes = l3Clusters.Count > 0 ? l3Clusters.Max(c => c.CacheSizeBytes) : 0;
            uint minL3Bytes = l3Clusters.Count > 0 ? l3Clusters.Min(c => c.CacheSizeBytes) : 0;
            bool asymmetricL3 = l3Clusters.Count >= 2 && maxL3Bytes > minL3Bytes;
            bool isKnownSingleCcdX3D = !asymmetricL3 && maxL3Bytes >= 64 * 1024 * 1024 && cpuName.Contains("X3D", StringComparison.OrdinalIgnoreCase);

            // Group by (Group, CoreIndex) to identify primary vs SMT sibling
            var primaryByCore = new Dictionary<(ushort Group, byte Core), ushort>();
            var orderedSets = cpuSets
                .OrderBy(s => s.Group)
                .ThenBy(s => s.LogicalProcessorIndex)
                .ToList();

            ushort globalIdx = 0;
            foreach (CpuSetEntry entry in orderedSets)
            {
                ushort idx = entry.Group == 0 ? entry.LogicalProcessorIndex : globalIdx;
                globalIdx++;

                var coreKey = (entry.Group, entry.CoreIndex);
                bool isSmt;
                ushort primaryIdx;
                if (primaryByCore.TryGetValue(coreKey, out ushort existingPrimary))
                {
                    isSmt = true;
                    primaryIdx = existingPrimary;
                }
                else
                {
                    isSmt = false;
                    primaryIdx = idx;
                    primaryByCore[coreKey] = idx;
                }

                ushort ccdIdx = l3ClusterIdByCpu.TryGetValue((entry.Group, entry.LogicalProcessorIndex), out ushort mappedCcd)
                    ? mappedCcd
                    : entry.LastLevelCacheIndex;

                uint l3Bytes = l3SizeByCpu.TryGetValue((entry.Group, entry.LogicalProcessorIndex), out uint bytes) ? bytes : 0;
                bool has3DV = (asymmetricL3 && l3Bytes == maxL3Bytes) || isKnownSingleCcdX3D;

                byte effClass = entry.EfficiencyClass;
                if (effClass == 0 && coreInfoByCpu.TryGetValue((entry.Group, entry.LogicalProcessorIndex), out byte coreEff))
                {
                    effClass = coreEff;
                }

                idMap[idx] = entry.Id;
                logicalCpus.Add(new LogicalCpuInfo(
                    LogicalIndex: idx,
                    ProcessorGroup: entry.Group,
                    CoreIndex: entry.CoreIndex,
                    NumaNode: entry.NumaNodeIndex,
                    CcdIndex: ccdIdx,
                    L3CacheId: entry.LastLevelCacheIndex,
                    EfficiencyClass: effClass,
                    Has3DVCache: has3DV,
                    IsSmtSibling: isSmt,
                    PrimarySiblingIndex: primaryIdx,
                    BaseClockMHz: baseMHz,
                    MaxClockMHz: baseMHz));
            }
        }
        else
        {
            // Fallback if GetSystemCpuSetInformation returns empty
            int count = Environment.ProcessorCount;
            for (ushort i = 0; i < count; i++)
            {
                logicalCpus.Add(new LogicalCpuInfo(
                    LogicalIndex: i,
                    ProcessorGroup: 0,
                    CoreIndex: i,
                    NumaNode: 0,
                    CcdIndex: 0,
                    L3CacheId: 0,
                    EfficiencyClass: 0,
                    Has3DVCache: false,
                    IsSmtSibling: false,
                    PrimarySiblingIndex: i,
                    BaseClockMHz: baseMHz,
                    MaxClockMHz: baseMHz));
            }
        }

        lock (_cacheLock)
        {
            _logicalToCpuSetId = idMap;
        }

        return ClassifyAndRecommend(logicalCpus, cpuName, vendor);
    }

    /// <summary>
    /// Safe span-based parser for GetSystemCpuSetInformation (SYSTEM_CPU_SET_INFORMATION x64 layout:
    /// [0..4] Size, [4..8] Type=0, [8..12] Id, [12..14] Group, [14] LogicalProcessorIndex,
    /// [15] CoreIndex, [16] LastLevelCacheIndex, [17] NumaNodeIndex, [18] EfficiencyClass, [19] AllFlags).
    /// </summary>
    private static List<CpuSetEntry> QuerySystemCpuSets()
    {
        var results = new List<CpuSetEntry>();
        uint bufferLength = 0;
        GetSystemCpuSetInformation(IntPtr.Zero, 0, ref bufferLength, IntPtr.Zero, 0);
        if (bufferLength == 0)
        {
            return results;
        }

        byte[] buffer = [];
        for (int attempt = 0; attempt < 4; attempt++)
        {
            buffer = new byte[bufferLength];
            unsafe
            {
                fixed (byte* ptr = buffer)
                {
                    if (GetSystemCpuSetInformation((IntPtr)ptr, bufferLength, ref bufferLength, IntPtr.Zero, 0))
                    {
                        break;
                    }
                }
            }

            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            {
                return results;
            }
        }

        ReadOnlySpan<byte> span = buffer.AsSpan(0, (int)Math.Min(bufferLength, (uint)buffer.Length));
        while (!span.IsEmpty)
        {
            if (span.Length < 8)
            {
                break;
            }

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(span);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);

            if (size < 8 || size > (uint)span.Length)
            {
                break;
            }

            if (type == 0 && size >= 32)
            {
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(span[8..]);
                ushort group = BinaryPrimitives.ReadUInt16LittleEndian(span[12..]);
                byte lpIdx = span[14];
                byte coreIdx = span[15];
                byte llcIdx = span[16];
                byte numaIdx = span[17];
                byte effClass = span[18];
                byte allFlags = span[19];

                results.Add(new CpuSetEntry(id, group, lpIdx, coreIdx, llcIdx, numaIdx, effClass, allFlags));
            }

            span = span[(int)size..];
        }

        return results;
    }

    /// <summary>
    /// Safe span-based parser for GetLogicalProcessorInformationEx (RelationProcessorCore, RelationCache, RelationGroup).
    /// Handles legacy 56-byte CACHE_RELATIONSHIP records where GroupCount==0 means 1 GroupMask at offset 40.
    /// </summary>
    private static List<L3Cluster> QueryL3CacheClusters(out Dictionary<(ushort Group, byte Logical), byte> coreEfficiencyByCpu)
    {
        coreEfficiencyByCpu = new Dictionary<(ushort, byte), byte>();
        var l3Clusters = new List<L3Cluster>();

        uint bufferLength = 0;
        GetLogicalProcessorInformationEx(RelationAll, IntPtr.Zero, ref bufferLength);
        if (bufferLength == 0)
        {
            return l3Clusters;
        }

        byte[] buffer = [];
        for (int attempt = 0; attempt < 4; attempt++)
        {
            buffer = new byte[bufferLength];
            unsafe
            {
                fixed (byte* ptr = buffer)
                {
                    if (GetLogicalProcessorInformationEx(RelationAll, (IntPtr)ptr, ref bufferLength))
                    {
                        break;
                    }
                }
            }

            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            {
                return l3Clusters;
            }
        }

        ReadOnlySpan<byte> span = buffer.AsSpan(0, (int)Math.Min(bufferLength, (uint)buffer.Length));
        while (!span.IsEmpty)
        {
            if (span.Length < 8)
            {
                break;
            }

            int relationship = BinaryPrimitives.ReadInt32LittleEndian(span);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);

            if (size < 8 || size > (uint)span.Length)
            {
                break;
            }

            ReadOnlySpan<byte> record = span[..(int)size];
            if (relationship == RelationProcessorCore && size >= 48)
            {
                byte effClass = record[9];
                ushort groupCount = BinaryPrimitives.ReadUInt16LittleEndian(record[30..]);
                int maxGroups = ((int)size - 32) / 16;
                int count = Math.Min(groupCount, maxGroups);
                for (int g = 0; g < count; g++)
                {
                    int off = 32 + g * 16;
                    ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(record[off..]);
                    ushort group = BinaryPrimitives.ReadUInt16LittleEndian(record[(off + 8)..]);
                    for (byte bit = 0; bit < 64; bit++)
                    {
                        if ((mask & (1UL << bit)) != 0)
                        {
                            coreEfficiencyByCpu[(group, bit)] = effClass;
                        }
                    }
                }
            }
            else if (relationship == RelationCache && size >= 56)
            {
                byte level = record[8];
                uint cacheSizeBytes = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
                ushort groupCount = BinaryPrimitives.ReadUInt16LittleEndian(record[38..]);
                // Legacy 56-byte CACHE_RELATIONSHIP has GroupCount == 0 and a single GroupMask at offset 40.
                int effectiveCount = groupCount == 0 ? 1 : groupCount;
                int maxGroups = ((int)size - 40) / 16;
                int count = Math.Min(effectiveCount, maxGroups);

                if (level == 3 && count > 0)
                {
                    var members = new List<(ushort Group, byte Logical)>();
                    for (int g = 0; g < count; g++)
                    {
                        int off = 40 + g * 16;
                        ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(record[off..]);
                        ushort group = BinaryPrimitives.ReadUInt16LittleEndian(record[(off + 8)..]);
                        for (byte bit = 0; bit < 64; bit++)
                        {
                            if ((mask & (1UL << bit)) != 0)
                            {
                                members.Add((group, bit));
                            }
                        }
                    }

                    if (members.Count > 0)
                    {
                        l3Clusters.Add(new L3Cluster(cacheSizeBytes, members));
                    }
                }
            }
            else if (relationship == RelationGroup && size >= 80)
            {
                // Validated active group layout (offset 8: MaxGroupCount, 10: ActiveGroupCount, 32: GroupInfo[48])
                // Currently parsed for completeness and future multi-group diagnostics.
            }

            span = span[(int)size..];
        }

        return l3Clusters;
    }

    private static (string CpuName, string Vendor, uint BaseClockMHz) ReadCpuIdentityFromRegistry()
    {
        try
        {
            using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? cpu0 = hklm.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", false);
            string name = cpu0?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "Unknown CPU";
            string vendor = cpu0?.GetValue("VendorIdentifier")?.ToString()?.Trim() ?? "Unknown";
            uint mhz = cpu0?.GetValue("~MHz") is int m ? (uint)Math.Max(0, m) : 0;
            return (name, vendor, mhz);
        }
        catch
        {
            return ("Unknown CPU", "Unknown", 0);
        }
    }

    private static bool IsAmdVendor(string vendor, string cpuName) =>
        vendor.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
        cpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
        cpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase);

    private readonly record struct CpuSetEntry(
        uint Id,
        ushort Group,
        byte LogicalProcessorIndex,
        byte CoreIndex,
        byte LastLevelCacheIndex,
        byte NumaNodeIndex,
        byte EfficiencyClass,
        byte AllFlags);

    private readonly record struct L3Cluster(
        uint CacheSizeBytes,
        List<(ushort Group, byte Logical)> Members);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLogicalProcessorInformationEx(
        int relationshipType,
        IntPtr buffer,
        ref uint returnedLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemCpuSetInformation(
        IntPtr information,
        uint bufferLength,
        ref uint returnedLength,
        IntPtr process,
        uint flags);
}

using System.Runtime.InteropServices;

namespace LatencyForge.Collector.Etw;

/// <summary>
/// Represents a loaded kernel driver/module address range with QPC lifetime bounds.
/// </summary>
public readonly record struct KernelModuleEntry(
    ulong BaseAddress,
    ulong EndAddress,
    string DriverName,
    string ImagePath,
    long LoadQpc,
    long UnloadQpc)
{
    public ulong Size => EndAddress > BaseAddress ? EndAddress - BaseAddress : 0;

    public bool Contains(ulong address) => address >= BaseAddress && address < EndAddress;

    public bool IsActiveAt(long qpc) =>
        (LoadQpc == 0 || qpc >= LoadQpc) &&
        (UnloadQpc == 0 || qpc <= UnloadQpc);
}

/// <summary>
/// Lock-free hot-path kernel module map using immutable sorted snapshots and binary search O(log n).
/// Tracks QPC lifetimes to handle kernel address reuse and filters Win11 24H2+ NULL driver bases.
/// </summary>
public sealed partial class KernelModuleMap
{
    private const ulong MinValidKernelAddress = 0xFFFF_0000_0000_0000UL;
    private const int MaxRetiredEntries = 512;

    private readonly object _writeLock = new();
    private Snapshot _snapshot = Snapshot.Empty;

    public int ActiveCount => Volatile.Read(ref _snapshot).Active.Length;

    /// <summary>
    /// Seeds the map with currently loaded kernel modules via NtQuerySystemInformation(SystemModuleInformation),
    /// with fallback to psapi.dll EnumDeviceDrivers. Filters out NULL / non-kernel addresses (Win11 24H2+ mitigation).
    /// </summary>
    public int SeedFromRunningKernel(long seedQpc)
    {
        List<KernelModuleEntry> discovered = EnumerateViaNtQuerySystemInformation(seedQpc);
        if (discovered.Count == 0)
        {
            discovered = EnumerateViaPsapiFallback(seedQpc);
        }

        if (discovered.Count == 0)
        {
            return 0;
        }

        lock (_writeLock)
        {
            var merged = new List<KernelModuleEntry>(_snapshot.Active.Length + discovered.Count);
            merged.AddRange(_snapshot.Active);

            foreach (KernelModuleEntry entry in discovered)
            {
                if (!IsValidKernelRange(entry.BaseAddress, entry.EndAddress))
                {
                    continue;
                }

                // Do not overwrite entries already populated by ETW DCStart/ImageLoad.
                bool overlapsExisting = false;
                for (int i = 0; i < merged.Count; i++)
                {
                    if (RangesOverlap(merged[i], entry))
                    {
                        overlapsExisting = true;
                        break;
                    }
                }

                if (!overlapsExisting)
                {
                    merged.Add(entry);
                }
            }

            merged.Sort(static (a, b) => a.BaseAddress.CompareTo(b.BaseAddress));
            Volatile.Write(ref _snapshot, new Snapshot(merged.ToArray(), _snapshot.Retired));
            return discovered.Count;
        }
    }

    /// <summary>
    /// Registers a kernel module load (ETW ImageLoad or DCStart).
    /// Moves any previously overlapping entry into the retired list with UnloadQpc stamped.
    /// </summary>
    public void RegisterLoad(ulong baseAddress, ulong imageSize, string? rawImagePath, long loadQpc)
    {
        if (baseAddress < MinValidKernelAddress || imageSize == 0)
        {
            return;
        }

        ulong endAddress = unchecked(baseAddress + imageSize);
        if (endAddress <= baseAddress)
        {
            return;
        }

        string normalizedPath = NormalizeKernelPath(rawImagePath);
        string driverName = ExtractDriverName(normalizedPath, baseAddress);
        var newEntry = new KernelModuleEntry(baseAddress, endAddress, driverName, normalizedPath, loadQpc, 0);

        lock (_writeLock)
        {
            Snapshot current = _snapshot;
            var active = new List<KernelModuleEntry>(current.Active.Length + 1);
            var retired = new List<KernelModuleEntry>(current.Retired);

            foreach (KernelModuleEntry existing in current.Active)
            {
                if (RangesOverlap(existing, newEntry))
                {
                    if (existing.BaseAddress == newEntry.BaseAddress &&
                        existing.EndAddress == newEntry.EndAddress &&
                        string.Equals(existing.DriverName, newEntry.DriverName, StringComparison.OrdinalIgnoreCase))
                    {
                        // Duplicate DCStart/Load for same module; keep earliest LoadQpc.
                        long earliestLoad = existing.LoadQpc > 0 && (loadQpc == 0 || existing.LoadQpc < loadQpc)
                            ? existing.LoadQpc
                            : loadQpc;
                        newEntry = newEntry with { LoadQpc = earliestLoad };
                        continue;
                    }

                    long unloadStamp = loadQpc > 0 ? loadQpc : existing.LoadQpc;
                    retired.Add(existing with { UnloadQpc = unloadStamp });
                }
                else
                {
                    active.Add(existing);
                }
            }

            active.Add(newEntry);
            active.Sort(static (a, b) => a.BaseAddress.CompareTo(b.BaseAddress));

            if (retired.Count > MaxRetiredEntries)
            {
                retired.RemoveRange(0, retired.Count - MaxRetiredEntries);
            }

            Volatile.Write(ref _snapshot, new Snapshot(active.ToArray(), retired.ToArray()));
        }
    }

    /// <summary>
    /// Marks a kernel module as unloaded at unloadQpc, preserving it in the retired set for in-flight samples.
    /// </summary>
    public void RegisterUnload(ulong baseAddress, long unloadQpc)
    {
        if (baseAddress < MinValidKernelAddress)
        {
            return;
        }

        lock (_writeLock)
        {
            Snapshot current = _snapshot;
            int idx = BinarySearchBase(current.Active, baseAddress);
            if (idx < 0)
            {
                return;
            }

            KernelModuleEntry target = current.Active[idx];
            var nextActive = new KernelModuleEntry[current.Active.Length - 1];
            if (idx > 0)
            {
                Array.Copy(current.Active, 0, nextActive, 0, idx);
            }
            if (idx < current.Active.Length - 1)
            {
                Array.Copy(current.Active, idx + 1, nextActive, idx, current.Active.Length - idx - 1);
            }

            var retired = new List<KernelModuleEntry>(current.Retired.Length + 1);
            retired.AddRange(current.Retired);
            retired.Add(target with { UnloadQpc = unloadQpc });
            if (retired.Count > MaxRetiredEntries)
            {
                retired.RemoveRange(0, retired.Count - MaxRetiredEntries);
            }

            Volatile.Write(ref _snapshot, new Snapshot(nextActive, retired.ToArray()));
        }
    }

    /// <summary>
    /// Lock-free O(log n) resolution of a kernel instruction pointer at a given QPC timestamp.
    /// </summary>
    public bool TryResolve(ulong address, long eventQpc, out KernelModuleEntry entry)
    {
        if (address < MinValidKernelAddress)
        {
            entry = default;
            return false;
        }

        Snapshot snap = Volatile.Read(ref _snapshot);
        KernelModuleEntry[] active = snap.Active;

        int lo = 0;
        int hi = active.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            KernelModuleEntry candidate = active[mid];
            if (address < candidate.BaseAddress)
            {
                hi = mid - 1;
            }
            else if (address >= candidate.EndAddress)
            {
                lo = mid + 1;
            }
            else
            {
                if (eventQpc <= 0 || candidate.IsActiveAt(eventQpc))
                {
                    entry = candidate;
                    return true;
                }

                // Event predates reload at same base; fall through to retired lookup.
                break;
            }
        }

        // Check retired modules in reverse chronological order for address reuse or delayed samples.
        KernelModuleEntry[] retired = snap.Retired;
        for (int i = retired.Length - 1; i >= 0; i--)
        {
            KernelModuleEntry candidate = retired[i];
            if (candidate.Contains(address) && (eventQpc <= 0 || candidate.IsActiveAt(eventQpc)))
            {
                entry = candidate;
                return true;
            }
        }

        // Last resort: if an active module contains the address even with slight clock skew, return it.
        lo = 0;
        hi = active.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            KernelModuleEntry candidate = active[mid];
            if (address < candidate.BaseAddress)
            {
                hi = mid - 1;
            }
            else if (address >= candidate.EndAddress)
            {
                lo = mid + 1;
            }
            else
            {
                entry = candidate;
                return true;
            }
        }

        entry = default;
        return false;
    }

    public IReadOnlyList<KernelModuleEntry> GetActiveSnapshot() => Volatile.Read(ref _snapshot).Active;

    private static int BinarySearchBase(KernelModuleEntry[] entries, ulong baseAddress)
    {
        int lo = 0;
        int hi = entries.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ulong midBase = entries[mid].BaseAddress;
            if (midBase == baseAddress)
            {
                return mid;
            }
            if (midBase < baseAddress)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return -1;
    }

    private static bool IsValidKernelRange(ulong baseAddress, ulong endAddress) =>
        baseAddress >= MinValidKernelAddress && endAddress > baseAddress;

    private static bool RangesOverlap(in KernelModuleEntry a, in KernelModuleEntry b) =>
        a.BaseAddress < b.EndAddress && b.BaseAddress < a.EndAddress;

    public static string NormalizeKernelPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        string p = rawPath.Trim('\0', ' ');
        if (p.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return Path.Combine(winDir, p[@"\SystemRoot\".Length..]);
        }

        if (p.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return p[4..];
        }

        return p;
    }

    public static string ExtractDriverName(string? path, ulong baseAddress)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            string fileName = Path.GetFileName(path);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return fileName;
            }
        }

        return $"unknown_0x{baseAddress:X16}";
    }

    private static unsafe List<KernelModuleEntry> EnumerateViaNtQuerySystemInformation(long seedQpc)
    {
        const int SystemModuleInformation = 11;
        const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

        var result = new List<KernelModuleEntry>();
        uint bufferSize = 256 * 1024;

        for (int attempt = 0; attempt < 4; attempt++)
        {
            nint buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                int status = NtQuerySystemInformation(SystemModuleInformation, buffer, bufferSize, out uint returnLength);
                if (status == StatusInfoLengthMismatch)
                {
                    bufferSize = Math.Max(returnLength + 4096, bufferSize * 2);
                    continue;
                }

                if (status != 0)
                {
                    return result;
                }

                uint moduleCount = *(uint*)buffer;
                // On x64, RTL_PROCESS_MODULES has uint32 NumberOfModules + 4 bytes padding, then RTL_PROCESS_MODULE_INFORMATION[0] at offset 8.
                int entrySize = sizeof(RtlProcessModuleInformation);
                byte* entryPtr = (byte*)buffer + 8;

                for (uint i = 0; i < moduleCount; i++)
                {
                    RtlProcessModuleInformation* mod = (RtlProcessModuleInformation*)(entryPtr + (i * entrySize));
                    ulong baseAddr = mod->ImageBase;
                    ulong size = mod->ImageSize;
                    if (baseAddr < MinValidKernelAddress || size == 0)
                    {
                        continue;
                    }

                    string rawPath = Marshal.PtrToStringAnsi((nint)mod->FullPathName) ?? string.Empty;
                    string normPath = NormalizeKernelPath(rawPath);
                    string name = ExtractDriverName(normPath, baseAddr);
                    ulong endAddr = unchecked(baseAddr + size);
                    if (endAddr > baseAddr)
                    {
                        result.Add(new KernelModuleEntry(baseAddr, endAddr, name, normPath, seedQpc, 0));
                    }
                }

                return result;
            }
            catch
            {
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return result;
    }

    private static unsafe List<KernelModuleEntry> EnumerateViaPsapiFallback(long seedQpc)
    {
        var result = new List<KernelModuleEntry>();
        try
        {
            if (!EnumDeviceDrivers(null, 0, out uint needed) || needed == 0)
            {
                return result;
            }

            int count = (int)(needed / (uint)sizeof(nuint));
            nuint[] bases = new nuint[count];
            fixed (nuint* pBases = bases)
            {
                if (!EnumDeviceDrivers(pBases, needed, out uint actualNeeded))
                {
                    return result;
                }
                count = (int)(actualNeeded / (uint)sizeof(nuint));
            }

            // Collect valid non-null kernel bases (Win11 24H2 returns 0 when non-elevated).
            var valid = new List<(ulong Base, string Name, string Path)>(count);
            char* nameBuf = stackalloc char[260];
            char* pathBuf = stackalloc char[520];

            for (int i = 0; i < count; i++)
            {
                ulong addr = bases[i];
                if (addr < MinValidKernelAddress)
                {
                    continue;
                }

                uint nameLen = GetDeviceDriverBaseNameW(bases[i], nameBuf, 260);
                uint pathLen = GetDeviceDriverFileNameW(bases[i], pathBuf, 520);
                string rawPath = pathLen > 0 ? new string(pathBuf, 0, (int)pathLen) : string.Empty;
                string normPath = NormalizeKernelPath(rawPath);
                string name = nameLen > 0
                    ? new string(nameBuf, 0, (int)nameLen)
                    : ExtractDriverName(normPath, addr);
                valid.Add((addr, name, normPath));
            }

            if (valid.Count == 0)
            {
                return result;
            }

            valid.Sort(static (a, b) => a.Base.CompareTo(b.Base));
            for (int i = 0; i < valid.Count; i++)
            {
                ulong start = valid[i].Base;
                // Approximate upper bound using next driver base (capped at 16 MiB) since psapi omits ImageSize.
                ulong maxSpan = 16UL * 1024 * 1024;
                ulong end = (i + 1 < valid.Count)
                    ? Math.Min(valid[i + 1].Base, unchecked(start + maxSpan))
                    : unchecked(start + (4UL * 1024 * 1024));

                if (end > start)
                {
                    result.Add(new KernelModuleEntry(start, end, valid[i].Name, valid[i].Path, seedQpc, 0));
                }
            }
        }
        catch
        {
            // Non-fatal fallback
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RtlProcessModuleInformation
    {
        public nuint Section;
        public nuint MappedBase;
        public ulong ImageBase;
        public uint ImageSize;
        public uint Flags;
        public ushort LoadOrderIndex;
        public ushort InitOrderIndex;
        public ushort LoadCount;
        public ushort OffsetToFileName;
        public fixed byte FullPathName[256];
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(
        int systemInformationClass,
        nint systemInformation,
        uint systemInformationLength,
        out uint returnLength);

    [LibraryImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDeviceDrivers(
        nuint* lpImageBase,
        uint cb,
        out uint lpcbNeeded);

    [LibraryImport("psapi.dll", EntryPoint = "GetDeviceDriverBaseNameW")]
    private static unsafe partial uint GetDeviceDriverBaseNameW(
        nuint imageBase,
        char* lpBaseName,
        uint nSize);

    [LibraryImport("psapi.dll", EntryPoint = "GetDeviceDriverFileNameW")]
    private static unsafe partial uint GetDeviceDriverFileNameW(
        nuint imageBase,
        char* lpFilename,
        uint nSize);

    private sealed class Snapshot(KernelModuleEntry[] active, KernelModuleEntry[] retired)
    {
        public static readonly Snapshot Empty = new([], []);
        public KernelModuleEntry[] Active { get; } = active;
        public KernelModuleEntry[] Retired { get; } = retired;
    }
}

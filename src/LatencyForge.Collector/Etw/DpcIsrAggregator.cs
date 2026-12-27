using LatencyForge.Core.Clock;
using LatencyForge.Core.Models;

namespace LatencyForge.Collector.Etw;

/// <summary>
/// Consumes RawKernelSample events from the SPSC ring buffer and computes:
/// - Per-driver DPC/ISR inclusive & exclusive latency stats (subtracting nested ISR intervals from interrupted DPCs).
/// - Per-CPU DPC/ISR, HardPageFault, CSwitch, and DPC load % stats.
/// - ReadyThread -> CSwitch wakeup latency (handling TID reuse, cross-CPU migration, and missing events).
/// - ProcessStart/Stop dispatch callback.
/// </summary>
public sealed class DpcIsrAggregator
{
    private const int MaxTrackedCpus = 256;
    private const int PerCpuNestedHistorySize = 64;
    private const int MaxPendingReadyThreads = 16_384;
    private const int PercentileReservoirSize = 2048;
    private const double MaxValidWakeupUs = 250_000.0; // Discard stale/reused TID pairs > 250ms
    private const double MaxValidInterruptUs = 500_000.0; // Guard against corrupt QPC delta > 500ms

    private readonly KernelModuleMap _moduleMap;
    private readonly object _snapshotLock = new();

    private readonly Dictionary<string, DriverAccumulator> _drivers = new(StringComparer.OrdinalIgnoreCase);
    private readonly CpuAccumulator[] _cpus;
    private readonly NestedIntervalRing[] _perCpuIsrHistory;
    private readonly Dictionary<uint, ReadyThreadEntry> _pendingReadyThreads = new(4096);
    private readonly PercentileReservoir _wakeupReservoir = new(PercentileReservoirSize);

    private long _sessionStartQpc;
    private long _totalSamplesProcessed;
    private long _totalHardFaults;
    private double _totalDiskIoMs;
    private uint _targetProcessId;

    // Wakeup latency aggregates
    private long _wakeupCount;
    private double _wakeupSumUs;
    private double _wakeupMaxUs;

    public event Action<uint, uint, bool, long>? ProcessLifecycleEvent; // (pid, parentPid, isStart, qpc)

    public long TotalSamplesProcessed => Volatile.Read(ref _totalSamplesProcessed);

    public DpcIsrAggregator(KernelModuleMap moduleMap)
    {
        _moduleMap = moduleMap ?? throw new ArgumentNullException(nameof(moduleMap));
        int cpuSlots = Math.Clamp(Environment.ProcessorCount, 1, MaxTrackedCpus);
        _cpus = new CpuAccumulator[cpuSlots];
        _perCpuIsrHistory = new NestedIntervalRing[cpuSlots];
        for (int i = 0; i < cpuSlots; i++)
        {
            _cpus[i] = new CpuAccumulator((ushort)i);
            _perCpuIsrHistory[i] = new NestedIntervalRing(PerCpuNestedHistorySize);
        }

        _sessionStartQpc = QpcClock.GetTimestamp();
    }

    public void SetTargetProcessId(uint pid) => Volatile.Write(ref _targetProcessId, pid);

    public void Reset()
    {
        lock (_snapshotLock)
        {
            _drivers.Clear();
            for (int i = 0; i < _cpus.Length; i++)
            {
                _cpus[i].Reset();
                _perCpuIsrHistory[i].Clear();
            }
            _pendingReadyThreads.Clear();
            _wakeupReservoir.Clear();
            _wakeupCount = 0;
            _wakeupSumUs = 0;
            _wakeupMaxUs = 0;
            _totalHardFaults = 0;
            _totalDiskIoMs = 0;
            _sessionStartQpc = QpcClock.GetTimestamp();
        }
    }

    /// <summary>
    /// Processes one RawKernelSample on the consumer thread. Returns the resolved driver name if DPC/ISR.
    /// </summary>
    public string? ProcessSample(in RawKernelSample sample)
    {
        Interlocked.Increment(ref _totalSamplesProcessed);

        switch (sample.Kind)
        {
            case KernelEventKind.Isr:
                return ProcessIsr(in sample);
            case KernelEventKind.Dpc:
                return ProcessDpc(in sample);
            case KernelEventKind.ReadyThread:
                ProcessReadyThread(in sample);
                return null;
            case KernelEventKind.CSwitch:
                ProcessCSwitch(in sample);
                return null;
            case KernelEventKind.HardPageFault:
                ProcessHardFault(in sample);
                return null;
            case KernelEventKind.DiskIo:
                ProcessDiskIo(in sample);
                return null;
            case KernelEventKind.ProcessStart:
                ProcessLifecycleEvent?.Invoke(sample.ProcessId, (uint)sample.AuxValue, true, sample.EndQpc);
                return null;
            case KernelEventKind.ProcessStop:
                ProcessLifecycleEvent?.Invoke(sample.ProcessId, (uint)sample.AuxValue, false, sample.EndQpc);
                return null;
            default:
                return null;
        }
    }

    private string ProcessIsr(in RawKernelSample sample)
    {
        long startQpc = sample.StartQpc;
        long endQpc = sample.EndQpc;
        if (endQpc <= startQpc) return "unknown";

        double durationUs = QpcClock.ToMicroseconds(endQpc - startQpc);
        if (durationUs <= 0 || durationUs > MaxValidInterruptUs) return "unknown";

        string driverName = ResolveDriver(sample.RoutineOrBase, endQpc, out ulong imageBase, out string? imagePath);

        lock (_snapshotLock)
        {
            // Record completed ISR interval on this CPU so any enclosing DPC that completes later
            // can subtract the nested ISR overlap to compute its true exclusive duration.
            if (sample.CpuIndex < _perCpuIsrHistory.Length)
            {
                _perCpuIsrHistory[sample.CpuIndex].Add(startQpc, endQpc);
                _cpus[sample.CpuIndex].AddIsr(durationUs);
            }

            DriverAccumulator acc = GetOrCreateDriverLocked(driverName, imageBase, imagePath);
            acc.AddIsr(sample.CpuIndex, durationUs, endQpc);
        }

        return driverName;
    }

    private string ProcessDpc(in RawKernelSample sample)
    {
        long startQpc = sample.StartQpc;
        long endQpc = sample.EndQpc;
        if (endQpc <= startQpc) return "unknown";

        long inclusiveQpc = endQpc - startQpc;
        double inclusiveUs = QpcClock.ToMicroseconds(inclusiveQpc);
        if (inclusiveUs <= 0 || inclusiveUs > MaxValidInterruptUs) return "unknown";

        string driverName = ResolveDriver(sample.RoutineOrBase, endQpc, out ulong imageBase, out string? imagePath);

        lock (_snapshotLock)
        {
            long nestedIsrQpc = 0;
            if (sample.CpuIndex < _perCpuIsrHistory.Length)
            {
                nestedIsrQpc = _perCpuIsrHistory[sample.CpuIndex].ComputeOverlapAndConsume(startQpc, endQpc);
            }

            long exclusiveQpc = Math.Max(0, inclusiveQpc - nestedIsrQpc);
            double exclusiveUs = QpcClock.ToMicroseconds(exclusiveQpc);

            if (sample.CpuIndex < _cpus.Length)
            {
                _cpus[sample.CpuIndex].AddDpc(exclusiveUs);
            }

            DriverAccumulator acc = GetOrCreateDriverLocked(driverName, imageBase, imagePath);
            acc.AddDpc(sample.CpuIndex, inclusiveUs, exclusiveUs, endQpc);
        }

        return driverName;
    }

    private void ProcessReadyThread(in RawKernelSample sample)
    {
        if (sample.ThreadId == 0) return;

        lock (_snapshotLock)
        {
            // Guard against unbounded map growth if CSwitch events are dropped.
            if (_pendingReadyThreads.Count >= MaxPendingReadyThreads)
            {
                _pendingReadyThreads.Clear();
            }

            _pendingReadyThreads[sample.ThreadId] = new ReadyThreadEntry(sample.EndQpc, sample.ProcessId);
        }
    }

    private void ProcessCSwitch(in RawKernelSample sample)
    {
        lock (_snapshotLock)
        {
            if (sample.CpuIndex < _cpus.Length)
            {
                _cpus[sample.CpuIndex].ContextSwitchCount++;
            }

            uint newTid = sample.ThreadId;
            if (newTid != 0 && _pendingReadyThreads.Remove(newTid, out ReadyThreadEntry ready))
            {
                long deltaQpc = sample.EndQpc - ready.ReadyQpc;
                if (deltaQpc >= 0)
                {
                    double wakeupUs = QpcClock.ToMicroseconds(deltaQpc);
                    if (wakeupUs <= MaxValidWakeupUs)
                    {
                        uint targetPid = Volatile.Read(ref _targetProcessId);
                        if (targetPid == 0 || ready.ProcessId == targetPid || sample.ProcessId == targetPid)
                        {
                            _wakeupCount++;
                            _wakeupSumUs += wakeupUs;
                            if (wakeupUs > _wakeupMaxUs) _wakeupMaxUs = wakeupUs;
                            _wakeupReservoir.Add(wakeupUs);
                        }
                    }
                }
            }
        }
    }

    private void ProcessHardFault(in RawKernelSample sample)
    {
        lock (_snapshotLock)
        {
            _totalHardFaults++;
            if (sample.CpuIndex < _cpus.Length)
            {
                _cpus[sample.CpuIndex].HardPageFaultCount++;
            }
        }
    }

    private void ProcessDiskIo(in RawKernelSample sample)
    {
        double ms = QpcClock.ToMilliseconds(sample.DurationQpc);
        if (ms > 0 && ms < 60_000.0)
        {
            lock (_snapshotLock)
            {
                _totalDiskIoMs += ms;
            }
        }
    }

    public (IReadOnlyList<DriverLatencyStats> Drivers, IReadOnlyList<CpuLatencyStats> Cpus, WakeupLatencyStats? Wakeup, double DurationSeconds) BuildStatsSnapshot()
    {
        lock (_snapshotLock)
        {
            long nowQpc = QpcClock.GetTimestamp();
            double durationSeconds = Math.Max(0.001, QpcClock.ToMicroseconds(nowQpc - _sessionStartQpc) / 1_000_000.0);
            double elapsedUs = durationSeconds * 1_000_000.0;

            var driverList = new List<DriverLatencyStats>(_drivers.Count);
            foreach (DriverAccumulator d in _drivers.Values)
            {
                driverList.Add(d.ToRecord());
            }
            driverList.Sort(static (a, b) => b.MaxDpcUs.CompareTo(a.MaxDpcUs));

            var cpuList = new List<CpuLatencyStats>(_cpus.Length);
            for (int i = 0; i < _cpus.Length; i++)
            {
                cpuList.Add(_cpus[i].ToRecord(elapsedUs));
            }

            WakeupLatencyStats? wakeup = null;
            if (_wakeupCount > 0)
            {
                (double p50, double p95, double p99, double p999) = _wakeupReservoir.ComputePercentiles();
                wakeup = new WakeupLatencyStats(
                    TargetProcessId: Volatile.Read(ref _targetProcessId),
                    SampleCount: _wakeupCount,
                    MeanUs: _wakeupSumUs / _wakeupCount,
                    P50Us: p50,
                    P95Us: p95,
                    P99Us: p99,
                    P999Us: p999,
                    MaxUs: _wakeupMaxUs);
            }

            return (driverList, cpuList, wakeup, durationSeconds);
        }
    }

    public IReadOnlyList<string> GetTopDriverNames(int count = 5)
    {
        lock (_snapshotLock)
        {
            return _drivers.Values
                .OrderByDescending(static d => d.MaxExclusiveDpcUs)
                .Take(count)
                .Select(static d => d.DriverName)
                .ToArray();
        }
    }

    private string ResolveDriver(ulong routineAddress, long eventQpc, out ulong imageBase, out string? imagePath)
    {
        if (_moduleMap.TryResolve(routineAddress, eventQpc, out KernelModuleEntry mod))
        {
            imageBase = mod.BaseAddress;
            imagePath = mod.ImagePath;
            return mod.DriverName;
        }

        imageBase = routineAddress;
        imagePath = null;
        return $"unknown_0x{routineAddress:X16}";
    }

    private DriverAccumulator GetOrCreateDriverLocked(string driverName, ulong imageBase, string? imagePath)
    {
        if (!_drivers.TryGetValue(driverName, out DriverAccumulator? acc))
        {
            acc = new DriverAccumulator(driverName, imageBase, imagePath, _cpus.Length);
            _drivers[driverName] = acc;
        }
        return acc;
    }

    private readonly record struct ReadyThreadEntry(long ReadyQpc, uint ProcessId);

    /// <summary>
    /// Bounded per-CPU circular buffer of recently completed ISR intervals [StartQpc, EndQpc).
    /// Because ETW emits completion events, any ISR that preempted a DPC finishes BEFORE the outer DPC
    /// completion event arrives. Computes the exact merged union |Union_i (D ∩ I_i)| so nested ISRs
    /// (an ISR preempting another ISR inside a DPC) are never double-subtracted.
    /// </summary>
    private sealed class NestedIntervalRing(int capacity)
    {
        private readonly (long Start, long End)[] _items = new (long, long)[capacity];
        private readonly (long Start, long End)[] _clippedScratch = new (long, long)[capacity];
        private int _writeIdx;
        private int _count;

        public void Add(long startQpc, long endQpc)
        {
            if (endQpc <= startQpc) return;
            _items[_writeIdx] = (startQpc, endQpc);
            _writeIdx = (_writeIdx + 1) % _items.Length;
            if (_count < _items.Length) _count++;
        }

        public long ComputeOverlapAndConsume(long outerStartQpc, long outerEndQpc)
        {
            int clipCount = 0;
            int n = _count;
            for (int i = 0; i < n; i++)
            {
                (long s, long e) = _items[i];
                if (e <= outerStartQpc || s >= outerEndQpc) continue;
                long ovStart = s > outerStartQpc ? s : outerStartQpc;
                long ovEnd = e < outerEndQpc ? e : outerEndQpc;
                if (ovEnd > ovStart)
                {
                    _clippedScratch[clipCount++] = (ovStart, ovEnd);
                }
            }

            if (clipCount == 0) return 0;
            if (clipCount == 1) return _clippedScratch[0].End - _clippedScratch[0].Start;

            // Sort clipped intervals by Start and merge overlapping/nested ISR intervals before summing.
            Array.Sort(_clippedScratch, 0, clipCount, StartComparer.Instance);

            long totalOverlap = 0;
            long curStart = _clippedScratch[0].Start;
            long curEnd = _clippedScratch[0].End;
            for (int i = 1; i < clipCount; i++)
            {
                (long nextStart, long nextEnd) = _clippedScratch[i];
                if (nextStart <= curEnd)
                {
                    if (nextEnd > curEnd) curEnd = nextEnd;
                }
                else
                {
                    totalOverlap += curEnd - curStart;
                    curStart = nextStart;
                    curEnd = nextEnd;
                }
            }

            totalOverlap += curEnd - curStart;
            return Math.Min(totalOverlap, outerEndQpc - outerStartQpc);
        }

        public void Clear()
        {
            _writeIdx = 0;
            _count = 0;
        }

        private sealed class StartComparer : IComparer<(long Start, long End)>
        {
            public static readonly StartComparer Instance = new();
            public int Compare((long Start, long End) x, (long Start, long End) y) => x.Start.CompareTo(y.Start);
        }
    }

    private sealed class DriverAccumulator(string driverName, ulong imageBase, string? imagePath, int cpuSlots)
    {
        public string DriverName { get; } = driverName;
        public ulong ImageBase { get; } = imageBase;
        public string? ImagePath { get; } = imagePath;

        public long DpcCount;
        public long IsrCount;
        public double TotalInclusiveDpcUs;
        public double TotalExclusiveDpcUs;
        public double TotalIsrUs;
        public double MaxExclusiveDpcUs;
        public double MaxIsrUs;
        public long LastSeenQpc;

        private readonly double[] _perCpuTotalUs = new double[Math.Max(1, cpuSlots)];
        private ushort? _peakDpcCpuIndex;
        private readonly PercentileReservoir _dpcReservoir = new(512);

        public void AddDpc(ushort cpuIndex, double inclusiveUs, double exclusiveUs, long qpc)
        {
            DpcCount++;
            TotalInclusiveDpcUs += inclusiveUs;
            TotalExclusiveDpcUs += exclusiveUs;
            if (cpuIndex < _perCpuTotalUs.Length)
            {
                _perCpuTotalUs[cpuIndex] += exclusiveUs;
            }
            if (exclusiveUs > MaxExclusiveDpcUs)
            {
                MaxExclusiveDpcUs = exclusiveUs;
                _peakDpcCpuIndex = cpuIndex;
            }
            if (qpc > LastSeenQpc) LastSeenQpc = qpc;
            _dpcReservoir.Add(exclusiveUs);
        }

        public void AddIsr(ushort cpuIndex, double durationUs, long qpc)
        {
            IsrCount++;
            TotalIsrUs += durationUs;
            if (cpuIndex < _perCpuTotalUs.Length)
            {
                _perCpuTotalUs[cpuIndex] += durationUs;
            }
            if (durationUs > MaxIsrUs) MaxIsrUs = durationUs;
            if (qpc > LastSeenQpc) LastSeenQpc = qpc;
        }

        public DriverLatencyStats ToRecord()
        {
            (_, double p95, double p99, double p999) = _dpcReservoir.ComputePercentiles();

            ushort? primaryCpu = null;
            double maxCpuUs = 0;
            double sumCpuUs = 0;
            int activeCpuCount = 0;
            for (int i = 0; i < _perCpuTotalUs.Length; i++)
            {
                double val = _perCpuTotalUs[i];
                if (val > 0)
                {
                    activeCpuCount++;
                    sumCpuUs += val;
                    if (val > maxCpuUs)
                    {
                        maxCpuUs = val;
                        primaryCpu = (ushort)i;
                    }
                }
            }

            double? primaryShare = sumCpuUs > 0 ? Math.Clamp((maxCpuUs / sumCpuUs) * 100.0, 0.0, 100.0) : null;

            return new DriverLatencyStats(
                DriverName: DriverName,
                ImageBase: ImageBase,
                ImagePath: ImagePath,
                DpcCount: DpcCount,
                IsrCount: IsrCount,
                TotalDpcUs: TotalExclusiveDpcUs,
                TotalIsrUs: TotalIsrUs,
                MaxDpcUs: MaxExclusiveDpcUs,
                MaxIsrUs: MaxIsrUs,
                P95DpcUs: p95,
                P99DpcUs: p99,
                P999DpcUs: p999,
                LastSeenQpc: LastSeenQpc,
                PrimaryCpuIndex: primaryCpu,
                PeakDpcCpuIndex: _peakDpcCpuIndex,
                TotalInclusiveDpcUs: TotalInclusiveDpcUs,
                TotalExclusiveDpcUs: TotalExclusiveDpcUs,
                ActiveCpuCount: activeCpuCount,
                PrimaryCpuSharePercent: primaryShare);
        }
    }

    private sealed class CpuAccumulator(ushort cpuIndex)
    {
        public ushort CpuIndex { get; } = cpuIndex;
        public long DpcCount;
        public long IsrCount;
        public double TotalDpcUs;
        public double TotalIsrUs;
        public double MaxDpcUs;
        public double MaxIsrUs;
        public long HardPageFaultCount;
        public long ContextSwitchCount;

        public void AddDpc(double exclusiveUs)
        {
            DpcCount++;
            TotalDpcUs += exclusiveUs;
            if (exclusiveUs > MaxDpcUs) MaxDpcUs = exclusiveUs;
        }

        public void AddIsr(double durationUs)
        {
            IsrCount++;
            TotalIsrUs += durationUs;
            if (durationUs > MaxIsrUs) MaxIsrUs = durationUs;
        }

        public void Reset()
        {
            DpcCount = 0;
            IsrCount = 0;
            TotalDpcUs = 0;
            TotalIsrUs = 0;
            MaxDpcUs = 0;
            MaxIsrUs = 0;
            HardPageFaultCount = 0;
            ContextSwitchCount = 0;
        }

        public CpuLatencyStats ToRecord(double elapsedUs)
        {
            double loadPct = elapsedUs > 0 ? Math.Clamp(((TotalDpcUs + TotalIsrUs) / elapsedUs) * 100.0, 0.0, 100.0) : 0.0;
            return new CpuLatencyStats(
                CpuIndex: CpuIndex,
                DpcCount: DpcCount,
                IsrCount: IsrCount,
                TotalDpcUs: TotalDpcUs,
                TotalIsrUs: TotalIsrUs,
                MaxDpcUs: MaxDpcUs,
                MaxIsrUs: MaxIsrUs,
                HardPageFaultCount: HardPageFaultCount,
                ContextSwitchCount: ContextSwitchCount,
                DpcLoadPercent: loadPct);
        }
    }

    private sealed class PercentileReservoir(int capacity)
    {
        private readonly double[] _samples = new double[capacity];
        private int _writeIdx;
        private int _count;

        public void Add(double value)
        {
            _samples[_writeIdx] = value;
            _writeIdx = (_writeIdx + 1) % _samples.Length;
            if (_count < _samples.Length) _count++;
        }

        public void Clear()
        {
            _writeIdx = 0;
            _count = 0;
        }

        public (double P50, double P95, double P99, double P999) ComputePercentiles()
        {
            if (_count == 0) return (0, 0, 0, 0);
            double[] sorted = new double[_count];
            Array.Copy(_samples, 0, sorted, 0, _count);
            Array.Sort(sorted);
            return (
                Pick(sorted, 0.50),
                Pick(sorted, 0.95),
                Pick(sorted, 0.99),
                Pick(sorted, 0.999));
        }

        private static double Pick(double[] sorted, double p)
        {
            int idx = Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
            return sorted[idx];
        }
    }
}

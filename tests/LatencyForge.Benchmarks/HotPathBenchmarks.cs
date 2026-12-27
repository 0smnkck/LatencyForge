using BenchmarkDotNet.Attributes;
using LatencyForge.Collector.Etw;
using LatencyForge.Core.Models;

namespace LatencyForge.Benchmarks;

[MemoryDiagnoser]
public class HotPathBenchmarks
{
    private UnmanagedSpscRingBuffer _ring = null!;
    private KernelModuleMap _moduleMap = null!;
    private RawKernelSample _sample;
    private ulong[] _lookupAddresses = null!;
    private int _lookupCursor;

    [GlobalSetup]
    public void Setup()
    {
        _ring = new UnmanagedSpscRingBuffer(capacity: 65_536);
        _sample = new RawKernelSample
        {
            Kind = KernelEventKind.Dpc,
            CpuIndex = 2,
            ProcessId = 4,
            ThreadId = 128,
            StartQpc = 10_000_000,
            EndQpc = 10_000_250,
            RoutineOrBase = 0xFFFFF800_20001234UL
        };

        _moduleMap = new KernelModuleMap();
        const int moduleCount = 256;
        _lookupAddresses = new ulong[moduleCount];
        for (int i = 0; i < moduleCount; i++)
        {
            ulong baseAddr = 0xFFFFF800_10000000UL + ((ulong)i * 0x0020_0000UL);
            _moduleMap.RegisterLoad(baseAddr, 0x0010_0000UL, $@"\SystemRoot\System32\drivers\drv{i:D3}.sys", loadQpc: 1000);
            _lookupAddresses[i] = baseAddr + 0x0001_2340UL;
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _ring.Dispose();
    }

    [Benchmark(Description = "SPSC Ring TryWrite + TryRead")]
    public bool SpscRing_TryWrite_TryRead()
    {
        _ring.TryWrite(in _sample);
        return _ring.TryRead(out _);
    }

    [Benchmark(Description = "KernelModuleMap TryResolve (256 modules)")]
    public bool KernelModuleMap_TryResolve()
    {
        ulong addr = _lookupAddresses[_lookupCursor++ & 255];
        return _moduleMap.TryResolve(addr, eventQpc: 5000, out _);
    }
}

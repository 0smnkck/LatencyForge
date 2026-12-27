using System.Runtime.InteropServices;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Models;

namespace LatencyForge.Collector.Telemetry;

/// <summary>
/// Dynamic NVML (nvml.dll) telemetry watcher.
/// Polls GPU utilization, clocks, temperature, power draw, VRAM, P-state, and throttle flags.
/// 2 Hz continuous / ~6.6 Hz when flight recorder is armed. Graceful no-op on non-NVIDIA systems.
/// </summary>
public sealed class NvmlWatcher : IDisposable
{
    private static readonly string[] CandidatePaths =
    [
        Path.Combine(Environment.SystemDirectory, "nvml.dll"),
        @"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll",
        "nvml.dll"
    ];

    private const int HistoryCapacity = 256;
    private const uint NvmlClockGraphics = 0;
    private const uint NvmlClockMemory = 2;
    private const uint NvmlTempGpu = 0;

    private readonly object _sync = new();
    private readonly object _nvmlCallLock = new();
    private readonly Queue<GpuTelemetrySample> _history = new(HistoryCapacity);

    private nint _libHandle;
    private nint _deviceHandle;
    private bool _nvmlInitialized;
    private volatile bool _armedMode;
    private bool _disposed;

    private unsafe delegate* unmanaged[Cdecl]<int> _nvmlInit;
    private unsafe delegate* unmanaged[Cdecl]<int> _nvmlShutdown;
    private unsafe delegate* unmanaged[Cdecl]<uint*, int> _nvmlDeviceGetCount;
    private unsafe delegate* unmanaged[Cdecl]<uint, nint*, int> _nvmlDeviceGetHandleByIndex;
    private unsafe delegate* unmanaged[Cdecl]<nint, NvmlUtilization*, int> _nvmlDeviceGetUtilizationRates;
    private unsafe delegate* unmanaged[Cdecl]<nint, uint, uint*, int> _nvmlDeviceGetClockInfo;
    private unsafe delegate* unmanaged[Cdecl]<nint, uint, uint*, int> _nvmlDeviceGetTemperature;
    private unsafe delegate* unmanaged[Cdecl]<nint, uint*, int> _nvmlDeviceGetPowerUsage;
    private unsafe delegate* unmanaged[Cdecl]<nint, NvmlMemory*, int> _nvmlDeviceGetMemoryInfo;
    private unsafe delegate* unmanaged[Cdecl]<nint, ulong*, int> _nvmlDeviceGetThrottleReasons;
    private unsafe delegate* unmanaged[Cdecl]<nint, uint*, int> _nvmlDeviceGetPerformanceState;

    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private GpuTelemetrySample? _latestSample;

    public bool IsAvailable { get; private set; }
    public string? LastError { get; private set; }
    public GpuTelemetrySample? LatestSample => Volatile.Read(ref _latestSample);

    public bool TryStart()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            if (IsAvailable && _pollTask != null)
            {
                return true;
            }

            if (!TryLoadAndInitLocked())
            {
                IsAvailable = false;
                return false;
            }

            IsAvailable = true;
            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;
            _pollTask = Task.Run(() => PollLoopAsync(ct), ct);
            return true;
        }
    }

    public void SetArmedMode(bool armed) => _armedMode = armed;

    public IReadOnlyList<GpuTelemetrySample> GetRecentSamples(int maxCount = 64)
    {
        lock (_sync)
        {
            if (_history.Count == 0)
            {
                return [];
            }

            GpuTelemetrySample[] arr = _history.ToArray();
            if (arr.Length <= maxCount)
            {
                return arr;
            }

            var slice = new GpuTelemetrySample[maxCount];
            Array.Copy(arr, arr.Length - maxCount, slice, 0, maxCount);
            return slice;
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                GpuTelemetrySample? sample = PollOnce();
                if (sample != null)
                {
                    Volatile.Write(ref _latestSample, sample);
                    lock (_sync)
                    {
                        if (_history.Count >= HistoryCapacity)
                        {
                            _history.Dequeue();
                        }
                        _history.Enqueue(sample);
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }

            int delayMs = _armedMode ? 150 : 500;
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private unsafe GpuTelemetrySample? PollOnce()
    {
        lock (_nvmlCallLock)
        {
            if (_disposed || !_nvmlInitialized)
            {
                return null;
            }

            nint dev = _deviceHandle;
            if (dev == 0)
            {
                return null;
            }

            double gpuBusy = 0;
            if (_nvmlDeviceGetUtilizationRates != null)
            {
                NvmlUtilization util = default;
                if (_nvmlDeviceGetUtilizationRates(dev, &util) == 0)
                {
                    gpuBusy = util.Gpu;
                }
            }

            double gpuClock = 0;
            double memClock = 0;
            if (_nvmlDeviceGetClockInfo != null)
            {
                uint clk = 0;
                if (_nvmlDeviceGetClockInfo(dev, NvmlClockGraphics, &clk) == 0) gpuClock = clk;
                if (_nvmlDeviceGetClockInfo(dev, NvmlClockMemory, &clk) == 0) memClock = clk;
            }

            double tempC = 0;
            if (_nvmlDeviceGetTemperature != null)
            {
                uint t = 0;
                if (_nvmlDeviceGetTemperature(dev, NvmlTempGpu, &t) == 0) tempC = t;
            }

            double powerW = 0;
            if (_nvmlDeviceGetPowerUsage != null)
            {
                uint mw = 0;
                if (_nvmlDeviceGetPowerUsage(dev, &mw) == 0) powerW = mw / 1000.0;
            }

            double vramUsedMb = 0;
            double vramTotalMb = 0;
            if (_nvmlDeviceGetMemoryInfo != null)
            {
                NvmlMemory mem = default;
                if (_nvmlDeviceGetMemoryInfo(dev, &mem) == 0)
                {
                    vramUsedMb = mem.Used / (1024.0 * 1024.0);
                    vramTotalMb = mem.Total / (1024.0 * 1024.0);
                }
            }

            uint pState = 32;
            if (_nvmlDeviceGetPerformanceState != null)
            {
                uint ps = 32;
                if (_nvmlDeviceGetPerformanceState(dev, &ps) == 0) pState = ps;
            }

            ulong throttleBits = 0;
            if (_nvmlDeviceGetThrottleReasons != null)
            {
                _nvmlDeviceGetThrottleReasons(dev, &throttleBits);
            }

            string? throttleText = FormatThrottleAndPState(throttleBits, pState);

            return new GpuTelemetrySample(
                TimestampQpc: QpcClock.GetTimestamp(),
                TimestampUtc: DateTimeOffset.UtcNow,
                GpuBusyPercent: gpuBusy,
                GpuClockMHz: gpuClock,
                MemoryClockMHz: memClock,
                TemperatureC: tempC,
                PowerWatts: powerW,
                VramUsedMb: vramUsedMb,
                VramBudgetMb: vramTotalMb,
                ThrottleReasons: throttleText);
        }
    }

    private unsafe bool TryLoadAndInitLocked()
    {
        foreach (string path in CandidatePaths)
        {
            if (!NativeLibrary.TryLoad(path, out nint handle))
            {
                continue;
            }

            if (!BindExports(handle))
            {
                NativeLibrary.Free(handle);
                continue;
            }

            if (_nvmlInit() != 0)
            {
                NativeLibrary.Free(handle);
                continue;
            }

            uint count = 0;
            if (_nvmlDeviceGetCount(&count) != 0 || count == 0)
            {
                _nvmlShutdown();
                NativeLibrary.Free(handle);
                continue;
            }

            nint dev = 0;
            if (_nvmlDeviceGetHandleByIndex(0, &dev) != 0 || dev == 0)
            {
                _nvmlShutdown();
                NativeLibrary.Free(handle);
                continue;
            }

            _libHandle = handle;
            _deviceHandle = dev;
            _nvmlInitialized = true;
            LastError = null;
            return true;
        }

        LastError = "NVML not available (non-NVIDIA GPU or nvml.dll missing).";
        return false;
    }

    private unsafe bool BindExports(nint handle)
    {
        if ((!NativeLibrary.TryGetExport(handle, "nvmlInit_v2", out nint initPtr) &&
             !NativeLibrary.TryGetExport(handle, "nvmlInit", out initPtr)) ||
            !NativeLibrary.TryGetExport(handle, "nvmlShutdown", out nint shutdownPtr) ||
            (!NativeLibrary.TryGetExport(handle, "nvmlDeviceGetCount_v2", out nint countPtr) &&
             !NativeLibrary.TryGetExport(handle, "nvmlDeviceGetCount", out countPtr)) ||
            (!NativeLibrary.TryGetExport(handle, "nvmlDeviceGetHandleByIndex_v2", out nint handlePtr) &&
             !NativeLibrary.TryGetExport(handle, "nvmlDeviceGetHandleByIndex", out handlePtr)))
        {
            return false;
        }

        _nvmlInit = (delegate* unmanaged[Cdecl]<int>)initPtr;
        _nvmlShutdown = (delegate* unmanaged[Cdecl]<int>)shutdownPtr;
        _nvmlDeviceGetCount = (delegate* unmanaged[Cdecl]<uint*, int>)countPtr;
        _nvmlDeviceGetHandleByIndex = (delegate* unmanaged[Cdecl]<uint, nint*, int>)handlePtr;

        if (NativeLibrary.TryGetExport(handle, "nvmlDeviceGetUtilizationRates", out nint utilPtr))
            _nvmlDeviceGetUtilizationRates = (delegate* unmanaged[Cdecl]<nint, NvmlUtilization*, int>)utilPtr;
        if (NativeLibrary.TryGetExport(handle, "nvmlDeviceGetClockInfo", out nint clkPtr))
            _nvmlDeviceGetClockInfo = (delegate* unmanaged[Cdecl]<nint, uint, uint*, int>)clkPtr;
        if (NativeLibrary.TryGetExport(handle, "nvmlDeviceGetTemperature", out nint tempPtr))
            _nvmlDeviceGetTemperature = (delegate* unmanaged[Cdecl]<nint, uint, uint*, int>)tempPtr;
        if (NativeLibrary.TryGetExport(handle, "nvmlDeviceGetPowerUsage", out nint pwrPtr))
            _nvmlDeviceGetPowerUsage = (delegate* unmanaged[Cdecl]<nint, uint*, int>)pwrPtr;
        if (NativeLibrary.TryGetExport(handle, "nvmlDeviceGetMemoryInfo", out nint memPtr))
            _nvmlDeviceGetMemoryInfo = (delegate* unmanaged[Cdecl]<nint, NvmlMemory*, int>)memPtr;
        if (NativeLibrary.TryGetExport(handle, "nvmlDeviceGetCurrentClocksEventReasons", out nint thrPtr) ||
            NativeLibrary.TryGetExport(handle, "nvmlDeviceGetCurrentClocksThrottleReasons", out thrPtr))
            _nvmlDeviceGetThrottleReasons = (delegate* unmanaged[Cdecl]<nint, ulong*, int>)thrPtr;
        if (NativeLibrary.TryGetExport(handle, "nvmlDeviceGetPerformanceState", out nint psPtr))
            _nvmlDeviceGetPerformanceState = (delegate* unmanaged[Cdecl]<nint, uint*, int>)psPtr;

        return true;
    }

    private static string? FormatThrottleAndPState(ulong bits, uint pState)
    {
        var parts = new List<string>(4);
        if (pState <= 15) parts.Add($"P{pState}");
        if ((bits & 0x0000_0000_0000_0004UL) != 0) parts.Add("SwPowerCap");
        if ((bits & 0x0000_0000_0000_0008UL) != 0) parts.Add("HwSlowdown");
        if ((bits & 0x0000_0000_0000_0020UL) != 0) parts.Add("SwThermal");
        if ((bits & 0x0000_0000_0000_0040UL) != 0) parts.Add("HwThermal");
        if ((bits & 0x0000_0000_0000_0080UL) != 0) parts.Add("HwPowerBrake");
        if ((bits & 0x0000_0000_0000_0001UL) != 0 && parts.Count <= 1) parts.Add("GpuIdle");
        return parts.Count > 0 ? string.Join(",", parts) : null;
    }

    public unsafe void Dispose()
    {
        CancellationTokenSource? ctsToCancel;
        Task? pollTaskToWait;

        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            ctsToCancel = _cts;
            _cts = null;
            pollTaskToWait = _pollTask;
            _pollTask = null;
        }

        try { ctsToCancel?.Cancel(); } catch { }

        // Wait for the background polling loop to exit BEFORE unloading nvml.dll.
        if (pollTaskToWait != null)
        {
            try { pollTaskToWait.Wait(TimeSpan.FromSeconds(3)); } catch { }
        }

        ctsToCancel?.Dispose();

        lock (_nvmlCallLock)
        {
            lock (_sync)
            {
                if (_nvmlInitialized && _nvmlShutdown != null)
                {
                    try { _nvmlShutdown(); } catch { }
                    _nvmlInitialized = false;
                }

                _nvmlInit = null;
                _nvmlShutdown = null;
                _nvmlDeviceGetCount = null;
                _nvmlDeviceGetHandleByIndex = null;
                _nvmlDeviceGetUtilizationRates = null;
                _nvmlDeviceGetClockInfo = null;
                _nvmlDeviceGetTemperature = null;
                _nvmlDeviceGetPowerUsage = null;
                _nvmlDeviceGetMemoryInfo = null;
                _nvmlDeviceGetThrottleReasons = null;
                _nvmlDeviceGetPerformanceState = null;

                if (_libHandle != 0)
                {
                    NativeLibrary.Free(_libHandle);
                    _libHandle = 0;
                }

                _deviceHandle = 0;
                IsAvailable = false;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Models;

namespace LatencyForge.Collector.Telemetry;

public enum PresentMonStatus
{
    Unavailable = 0,
    Degraded = 1,
    Connected = 2
}

public readonly record struct FrameSample(
    uint ProcessId,
    string ProcessName,
    ulong SwapChainAddress,
    string PresentMode,
    long CpuStartQpc,
    double FrameTimeMs,
    double CpuBusyMs,
    double GpuBusyMs,
    double DisplayLatencyMs,
    double DisplayedFrameTimeMs,
    bool Dropped);

/// <summary>
/// Dynamic PresentMonAPI2 bridge (Intel PresentMon 2.6.1.0 / API v3.4).
/// Gracefully reports Unavailable/Degraded if PresentMonSharedService or DLLs are absent.
/// </summary>
public sealed class PresentMonBridge : IDisposable
{
    private static readonly string[] CandidateDllPaths =
    [
        @"C:\Program Files\Intel\PresentMon\SDK\PresentMonAPI2Loader.dll",
        @"C:\Program Files\Intel\PresentMonSharedService\PresentMonAPI2.dll",
        "PresentMonAPI2Loader.dll",
        "PresentMonAPI2.dll"
    ];

    private const int RollingWindowCapacity = 2048;

    private readonly object _sync = new();
    private readonly double[] _frameTimesMs = new double[RollingWindowCapacity];
    private int _ringWritePos;
    private int _ringCount;

    private nint _libHandle;
    private nint _sessionHandle;
    private nint _frameQueryHandle;
    private uint _blobSize;
    private byte[] _blobBuffer = [];
    private PmQueryElement[] _queryElements = [];

    private unsafe delegate* unmanaged[Cdecl]<nint*, int> _pmOpenSession;
    private unsafe delegate* unmanaged[Cdecl]<nint, int> _pmCloseSession;
    private unsafe delegate* unmanaged[Cdecl]<nint, uint, int> _pmStartTrackingProcess;
    private unsafe delegate* unmanaged[Cdecl]<nint, uint, int> _pmStopTrackingProcess;
    private unsafe delegate* unmanaged[Cdecl]<nint, nint*, PmQueryElement*, ulong, uint*, int> _pmRegisterFrameQuery;
    private unsafe delegate* unmanaged[Cdecl]<nint, uint, byte*, uint*, int> _pmConsumeFrames;
    private unsafe delegate* unmanaged[Cdecl]<nint, int> _pmFreeFrameQuery;
    private unsafe delegate* unmanaged[Cdecl]<nint, uint, int> _pmSetEtwFlushPeriod;
    private unsafe delegate* unmanaged[Cdecl]<PmVersion*, int> _pmGetApiVersion;

    private uint _trackedPid;
    private string _trackedProcessName = string.Empty;
    private ulong _lastSwapChain;
    private string _lastPresentMode = "Unknown";
    private long _totalFrames;
    private long _droppedFrames;
    private double _sumCpuBusyMs;
    private double _sumGpuBusyMs;
    private double _sumDisplayLatencyMs;
    private long _lastFrameQpc;

    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private bool _disposed;

    public PresentMonStatus Status { get; private set; } = PresentMonStatus.Unavailable;
    public bool IsConnected => Status == PresentMonStatus.Connected;
    public string? LoadedDllPath { get; private set; }
    public string? ApiVersionString { get; private set; }
    public string? LastError { get; private set; }

    public event Action<FrameSample>? FrameReceived;

    /// <summary>
    /// Attempts to load PresentMonAPI2 and open a session to PresentMonSharedService.
    /// Never throws; sets Status and LastError on failure.
    /// </summary>
    public unsafe bool TryInitialize()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            if (Status == PresentMonStatus.Connected && _sessionHandle != 0)
            {
                return true;
            }

            if (!TryLoadLibrary())
            {
                Status = PresentMonStatus.Unavailable;
                return false;
            }

            if (_pmGetApiVersion != null)
            {
                PmVersion ver = default;
                if (_pmGetApiVersion(&ver) == (int)PmStatus.Success)
                {
                    ApiVersionString = $"{ver.Major}.{ver.Minor}.{ver.Patch}";
                }
            }

            nint session = 0;
            int openStatus = _pmOpenSession(&session);
            if (openStatus != (int)PmStatus.Success || session == 0)
            {
                Status = PresentMonStatus.Degraded;
                LastError = $"pmOpenSession failed: {(PmStatus)openStatus} ({openStatus}). Is PresentMonSharedService running?";
                return false;
            }

            _sessionHandle = session;

            // Request low-latency 16ms ETW flush period if supported (best-effort).
            if (_pmSetEtwFlushPeriod != null)
            {
                _pmSetEtwFlushPeriod(_sessionHandle, 16);
            }

            if (!RegisterFrameQueryLocked())
            {
                _pmCloseSession(_sessionHandle);
                _sessionHandle = 0;
                Status = PresentMonStatus.Degraded;
                return false;
            }

            Status = PresentMonStatus.Connected;
            LastError = null;
            return true;
        }
    }

    public unsafe bool StartTracking(uint processId, string? processName = null)
    {
        lock (_sync)
        {
            if (_disposed || Status != PresentMonStatus.Connected || _sessionHandle == 0 || processId == 0)
            {
                return false;
            }

            if (_trackedPid != 0 && _trackedPid != processId)
            {
                StopTrackingLocked();
            }

            int status = _pmStartTrackingProcess(_sessionHandle, processId);
            if (status != (int)PmStatus.Success && status != (int)PmStatus.AlreadyTrackingProcess)
            {
                LastError = $"pmStartTrackingProcess({processId}) failed: {(PmStatus)status}";
                return false;
            }

            _trackedPid = processId;
            _trackedProcessName = string.IsNullOrWhiteSpace(processName)
                ? ResolveProcessName(processId)
                : processName;
            ResetMetricsLocked();

            _pollCts?.Cancel();
            _pollCts?.Dispose();
            _pollCts = new CancellationTokenSource();
            CancellationToken ct = _pollCts.Token;
            _pollTask = Task.Run(() => PollLoopAsync(ct), ct);
            return true;
        }
    }

    public void StopTracking()
    {
        lock (_sync)
        {
            StopTrackingLocked();
        }
    }

    public void ResetMetrics()
    {
        lock (_sync)
        {
            ResetMetricsLocked();
        }
    }

    public FrameTimeMetrics? GetSnapshot()
    {
        lock (_sync)
        {
            if (_trackedPid == 0 || _ringCount == 0)
            {
                return null;
            }

            double[] copy = new double[_ringCount];
            if (_ringCount < RollingWindowCapacity)
            {
                Array.Copy(_frameTimesMs, 0, copy, 0, _ringCount);
            }
            else
            {
                Array.Copy(_frameTimesMs, 0, copy, 0, RollingWindowCapacity);
            }

            Array.Sort(copy);
            double sum = 0;
            for (int i = 0; i < copy.Length; i++)
            {
                sum += copy[i];
            }

            double meanMs = sum / copy.Length;
            double p95Ms = Percentile(copy, 0.95);
            double p99Ms = Percentile(copy, 0.99);
            double p999Ms = Percentile(copy, 0.999);
            double maxMs = copy[^1];

            double avgFps = meanMs > 0.0001 ? 1000.0 / meanMs : 0;
            double onePercentLowFps = p99Ms > 0.0001 ? 1000.0 / p99Ms : 0;
            double pointOnePercentLowFps = p999Ms > 0.0001 ? 1000.0 / p999Ms : 0;

            double denom = Math.Max(1, _totalFrames);
            return new FrameTimeMetrics(
                ProcessId: _trackedPid,
                ProcessName: _trackedProcessName,
                SwapChainAddress: _lastSwapChain,
                PresentMode: _lastPresentMode,
                FrameCount: _totalFrames,
                AverageFps: avgFps,
                OnePercentLowFps: onePercentLowFps,
                PointOnePercentLowFps: pointOnePercentLowFps,
                MeanFrameTimeMs: meanMs,
                P95FrameTimeMs: p95Ms,
                P99FrameTimeMs: p99Ms,
                P999FrameTimeMs: p999Ms,
                MaxFrameTimeMs: maxMs,
                CpuBusyMs: _sumCpuBusyMs / denom,
                GpuBusyMs: _sumGpuBusyMs / denom,
                DisplayLatencyMs: _sumDisplayLatencyMs / denom,
                DroppedFrames: _droppedFrames,
                LastFrameQpc: _lastFrameQpc);
        }
    }

    /// <summary>
    /// Computes the rolling median frame time in ms for spike detection.
    /// </summary>
    public double GetCurrentMedianFrameTimeMs()
    {
        lock (_sync)
        {
            if (_ringCount == 0)
            {
                return 0;
            }

            double[] copy = new double[_ringCount];
            Array.Copy(_frameTimesMs, 0, copy, 0, _ringCount);
            Array.Sort(copy);
            return copy[copy.Length / 2];
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        const uint batchSize = 256;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                int consumed = ConsumeBatch(batchSize);
                if (consumed == 0)
                {
                    await Task.Delay(16, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = $"PresentMon poll error: {ex.Message}";
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private unsafe int ConsumeBatch(uint maxFrames)
    {
        List<FrameSample>? emitted = null;

        lock (_sync)
        {
            if (_disposed || _frameQueryHandle == 0 || _trackedPid == 0 || _blobSize == 0)
            {
                return 0;
            }

            int requiredBytes = checked((int)(_blobSize * maxFrames));
            if (_blobBuffer.Length < requiredBytes)
            {
                _blobBuffer = new byte[requiredBytes];
            }

            uint numFrames = maxFrames;
            int status;
            fixed (byte* pBuf = _blobBuffer)
            {
                status = _pmConsumeFrames(_frameQueryHandle, _trackedPid, pBuf, &numFrames);
                if (status != (int)PmStatus.Success || numFrames == 0)
                {
                    return 0;
                }

                emitted = new List<FrameSample>((int)numFrames);
                for (uint i = 0; i < numFrames; i++)
                {
                    byte* framePtr = pBuf + (i * _blobSize);
                    ulong swapChain = ReadUInt64(framePtr, _queryElements[0]);
                    int presentModeRaw = ReadInt32(framePtr, _queryElements[1]);
                    long cpuStartQpc = (long)ReadUInt64(framePtr, _queryElements[2]);
                    double cpuFrameTimeMs = ReadDouble(framePtr, _queryElements[3]);
                    double cpuBusyMs = ReadDouble(framePtr, _queryElements[4]);
                    double gpuBusyMs = ReadDouble(framePtr, _queryElements[5]);
                    double displayLatencyMs = ReadDouble(framePtr, _queryElements[6]);
                    double displayedTimeMs = ReadDouble(framePtr, _queryElements[7]);
                    bool dropped = double.IsNaN(displayedTimeMs) || displayedTimeMs <= 0.0;

                    double effectiveFrameMs = cpuFrameTimeMs;

                    if (double.IsNaN(effectiveFrameMs) || double.IsInfinity(effectiveFrameMs) || effectiveFrameMs <= 0)
                    {
                        continue;
                    }

                    string modeName = FormatPresentMode(presentModeRaw);
                    _lastSwapChain = swapChain;
                    _lastPresentMode = modeName;
                    _lastFrameQpc = cpuStartQpc > 0 ? cpuStartQpc : QpcClock.GetTimestamp();
                    _totalFrames++;
                    if (dropped)
                    {
                        _droppedFrames++;
                    }
                    if (!double.IsNaN(cpuBusyMs) && cpuBusyMs >= 0) _sumCpuBusyMs += cpuBusyMs;
                    if (!double.IsNaN(gpuBusyMs) && gpuBusyMs >= 0) _sumGpuBusyMs += gpuBusyMs;
                    if (!double.IsNaN(displayLatencyMs) && displayLatencyMs >= 0) _sumDisplayLatencyMs += displayLatencyMs;

                    _frameTimesMs[_ringWritePos] = effectiveFrameMs;
                    _ringWritePos = (_ringWritePos + 1) % RollingWindowCapacity;
                    if (_ringCount < RollingWindowCapacity)
                    {
                        _ringCount++;
                    }

                    emitted.Add(new FrameSample(
                        ProcessId: _trackedPid,
                        ProcessName: _trackedProcessName,
                        SwapChainAddress: swapChain,
                        PresentMode: modeName,
                        CpuStartQpc: _lastFrameQpc,
                        FrameTimeMs: effectiveFrameMs,
                        CpuBusyMs: double.IsNaN(cpuBusyMs) ? 0 : cpuBusyMs,
                        GpuBusyMs: double.IsNaN(gpuBusyMs) ? 0 : gpuBusyMs,
                        DisplayLatencyMs: double.IsNaN(displayLatencyMs) ? 0 : displayLatencyMs,
                        DisplayedFrameTimeMs: double.IsNaN(displayedTimeMs) ? 0 : displayedTimeMs,
                        Dropped: dropped));
                }
            }
        }

        if (emitted is { Count: > 0 })
        {
            Action<FrameSample>? handler = FrameReceived;
            if (handler != null)
            {
                for (int i = 0; i < emitted.Count; i++)
                {
                    handler(emitted[i]);
                }
            }

            return emitted.Count;
        }

        return 0;
    }

    private bool TryLoadLibrary()
    {
        if (_libHandle != 0)
        {
            return true;
        }

        foreach (string path in CandidateDllPaths)
        {
            if (NativeLibrary.TryLoad(path, out nint handle))
            {
                if (BindExports(handle))
                {
                    _libHandle = handle;
                    LoadedDllPath = path;
                    return true;
                }

                NativeLibrary.Free(handle);
            }
        }

        LastError = "PresentMonAPI2Loader.dll / PresentMonAPI2.dll not found or missing required exports.";
        return false;
    }

    private unsafe bool BindExports(nint handle)
    {
        if (!NativeLibrary.TryGetExport(handle, "pmOpenSession", out nint openPtr) ||
            !NativeLibrary.TryGetExport(handle, "pmCloseSession", out nint closePtr) ||
            !NativeLibrary.TryGetExport(handle, "pmStartTrackingProcess", out nint startPtr) ||
            !NativeLibrary.TryGetExport(handle, "pmStopTrackingProcess", out nint stopPtr) ||
            !NativeLibrary.TryGetExport(handle, "pmRegisterFrameQuery", out nint regPtr) ||
            !NativeLibrary.TryGetExport(handle, "pmConsumeFrames", out nint consumePtr) ||
            !NativeLibrary.TryGetExport(handle, "pmFreeFrameQuery", out nint freePtr))
        {
            return false;
        }

        _pmOpenSession = (delegate* unmanaged[Cdecl]<nint*, int>)openPtr;
        _pmCloseSession = (delegate* unmanaged[Cdecl]<nint, int>)closePtr;
        _pmStartTrackingProcess = (delegate* unmanaged[Cdecl]<nint, uint, int>)startPtr;
        _pmStopTrackingProcess = (delegate* unmanaged[Cdecl]<nint, uint, int>)stopPtr;
        _pmRegisterFrameQuery = (delegate* unmanaged[Cdecl]<nint, nint*, PmQueryElement*, ulong, uint*, int>)regPtr;
        _pmConsumeFrames = (delegate* unmanaged[Cdecl]<nint, uint, byte*, uint*, int>)consumePtr;
        _pmFreeFrameQuery = (delegate* unmanaged[Cdecl]<nint, int>)freePtr;

        if (NativeLibrary.TryGetExport(handle, "pmSetEtwFlushPeriod", out nint flushPtr))
        {
            _pmSetEtwFlushPeriod = (delegate* unmanaged[Cdecl]<nint, uint, int>)flushPtr;
        }

        if (NativeLibrary.TryGetExport(handle, "pmGetApiVersion", out nint verPtr))
        {
            _pmGetApiVersion = (delegate* unmanaged[Cdecl]<PmVersion*, int>)verPtr;
        }

        return true;
    }

    private unsafe bool RegisterFrameQueryLocked()
    {
        _queryElements =
        [
            new PmQueryElement { Metric = PmMetric.SwapChainAddress, Stat = PmStat.None },
            new PmQueryElement { Metric = PmMetric.PresentMode, Stat = PmStat.None },
            new PmQueryElement { Metric = PmMetric.CpuStartQpc, Stat = PmStat.None },
            new PmQueryElement { Metric = PmMetric.CpuFrameTime, Stat = PmStat.None },
            new PmQueryElement { Metric = PmMetric.CpuBusy, Stat = PmStat.None },
            new PmQueryElement { Metric = PmMetric.GpuBusy, Stat = PmStat.None },
            new PmQueryElement { Metric = PmMetric.DisplayLatency, Stat = PmStat.None },
            new PmQueryElement { Metric = PmMetric.DisplayedTime, Stat = PmStat.None }
        ];

        nint queryHandle = 0;
        uint blobSize = 0;
        fixed (PmQueryElement* pElements = _queryElements)
        {
            int status = _pmRegisterFrameQuery(_sessionHandle, &queryHandle, pElements, (ulong)_queryElements.Length, &blobSize);
            if (status != (int)PmStatus.Success || queryHandle == 0 || blobSize == 0)
            {
                LastError = $"pmRegisterFrameQuery failed: {(PmStatus)status} ({status})";
                return false;
            }
        }

        _frameQueryHandle = queryHandle;
        _blobSize = blobSize;
        return true;
    }

    private unsafe void StopTrackingLocked()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;

        if (_trackedPid != 0 && _sessionHandle != 0 && _pmStopTrackingProcess != null)
        {
            _pmStopTrackingProcess(_sessionHandle, _trackedPid);
        }

        _trackedPid = 0;
        _trackedProcessName = string.Empty;
    }

    private void ResetMetricsLocked()
    {
        _ringWritePos = 0;
        _ringCount = 0;
        _totalFrames = 0;
        _droppedFrames = 0;
        _sumCpuBusyMs = 0;
        _sumGpuBusyMs = 0;
        _sumDisplayLatencyMs = 0;
        _lastFrameQpc = 0;
    }

    private static unsafe ulong ReadUInt64(byte* basePtr, in PmQueryElement el) =>
        el.DataSize >= 8 ? *(ulong*)(basePtr + el.DataOffset) : 0;

    private static unsafe int ReadInt32(byte* basePtr, in PmQueryElement el) =>
        el.DataSize >= 4 ? *(int*)(basePtr + el.DataOffset) : 0;

    private static unsafe double ReadDouble(byte* basePtr, in PmQueryElement el) =>
        el.DataSize >= 8 ? *(double*)(basePtr + el.DataOffset) : double.NaN;

    private static unsafe bool ReadBool(byte* basePtr, in PmQueryElement el) =>
        el.DataSize >= 1 && *(basePtr + el.DataOffset) != 0;

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        int idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        idx = Math.Clamp(idx, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static string ResolveProcessName(uint pid)
    {
        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return $"pid-{pid}";
        }
    }

    private static string FormatPresentMode(int mode) => mode switch
    {
        1 => "Hardware: Legacy Flip",
        2 => "Hardware: Legacy Copy",
        3 => "Hardware: Independent Flip",
        4 => "Composed: Flip",
        5 => "Composed: Copy (GPU GDI)",
        6 => "Composed: Copy (CPU GDI)",
        8 => "Hardware Composed: Independent Flip",
        _ => "Unknown"
    };

    public unsafe void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopTrackingLocked();

            if (_frameQueryHandle != 0 && _pmFreeFrameQuery != null)
            {
                _pmFreeFrameQuery(_frameQueryHandle);
                _frameQueryHandle = 0;
            }

            if (_sessionHandle != 0 && _pmCloseSession != null)
            {
                _pmCloseSession(_sessionHandle);
                _sessionHandle = 0;
            }

            if (_libHandle != 0)
            {
                NativeLibrary.Free(_libHandle);
                _libHandle = 0;
            }

            Status = PresentMonStatus.Unavailable;
        }
    }

    private enum PmStatus : int
    {
        Success = 0,
        AlreadyTrackingProcess = 7
    }

    // Exact enum values from PresentMonAPI.h (Intel PresentMon 2.6.1.0 / API v3.4)
    private enum PmMetric : int
    {
        SwapChainAddress = 1,
        CpuStartQpc = 7,
        CpuFrameTime = 8,
        CpuBusy = 9,
        GpuBusy = 14,
        DisplayedTime = 17,
        PresentMode = 20,
        DisplayLatency = 24
    }

    private enum PmStat : int
    {
        None = 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PmQueryElement
    {
        public PmMetric Metric;
        public PmStat Stat;
        public uint DeviceId;
        public uint ArrayIndex;
        public ulong DataOffset;
        public ulong DataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PmVersion
    {
        public ushort Major;
        public ushort Minor;
        public ushort Patch;
        public fixed byte Tag[22];
        public fixed byte Hash[8];
        public fixed byte Config[4];
    }
}

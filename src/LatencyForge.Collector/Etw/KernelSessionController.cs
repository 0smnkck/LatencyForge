using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Models;

namespace LatencyForge.Collector.Etw;

public readonly record struct EtwSessionCounters(
    bool IsActive,
    long EventsReceived,
    uint EventsLost,
    uint RealTimeBuffersLost,
    uint BuffersWritten,
    long BuffersRead,
    string? LastError);

/// <summary>
/// Manages LatencyForge's private Windows 11 System Logger ETW session
/// (EVENT_TRACE_SYSTEM_LOGGER_MODE | EVENT_TRACE_REAL_TIME_MODE, QPC raw timestamps).
/// Zero managed allocations on the [UnmanagedCallersOnly] hot event callback path.
/// Never stops foreign sessions (LatencyMon, WPR, etc.).
/// </summary>
public sealed unsafe class KernelSessionController : IDisposable
{
    public const string OwnSessionName = "LatencyForge_KernelTelemetry_v1";
    private const string GlobalSessionMutexName = @"Global\LatencyForge_KernelTelemetry_v1_Owner";
    private const string LocalSessionMutexName = @"Local\LatencyForge_KernelTelemetry_v1_Owner";
    public static readonly Guid OwnSessionGuid = new("A7D41B2E-9F53-4E81-B1C6-3E92A4F07D19");

    private const int PropertiesBufferSize = 1024;
    private const uint DefaultEnableFlags =
        NativeEtw.EventTraceFlagDpc |
        NativeEtw.EventTraceFlagInterrupt |
        NativeEtw.EventTraceFlagMemoryHardFaults |
        NativeEtw.EventTraceFlagCSwitch |
        NativeEtw.EventTraceFlagDispatcher |
        NativeEtw.EventTraceFlagDiskIo |
        NativeEtw.EventTraceFlagImageLoad |
        NativeEtw.EventTraceFlagProcess;

    private readonly UnmanagedSpscRingBuffer _ring;
    private readonly KernelModuleMap _moduleMap;
    private readonly object _lifecycleLock = new();

    private Mutex? _ownerMutex;
    private ulong _sessionHandle;
    private ulong _traceHandle = NativeEtw.InvalidProcessTraceHandle;
    private Thread? _processThread;
    private volatile bool _stopRequested;
    private volatile bool _isActive;
    private bool _disposed;

    private long _eventsReceived;
    private long _buffersRead;
    private string? _lastError;

    public bool IsActive => _isActive;
    public string? LastError => _lastError;
    public long EventsReceived => Volatile.Read(ref _eventsReceived);
    public long BuffersRead => Volatile.Read(ref _buffersRead);

    public KernelSessionController(UnmanagedSpscRingBuffer ring, KernelModuleMap moduleMap)
    {
        _ring = ring ?? throw new ArgumentNullException(nameof(ring));
        _moduleMap = moduleMap ?? throw new ArgumentNullException(nameof(moduleMap));
    }

    /// <summary>
    /// Starts the private System Logger ETW session. Handles stale OWN session cleanup,
    /// access denied, and 8-session kernel logger slot exhaustion gracefully without throwing.
    /// </summary>
    public bool TryStart(out string? errorMessage)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                errorMessage = "Controller is disposed.";
                return false;
            }

            if (_isActive)
            {
                errorMessage = null;
                return true;
            }

            if (!TryAcquireOwnerMutex(out string? mutexErr))
            {
                _lastError = mutexErr;
                errorMessage = _lastError;
                return false;
            }

            _stopRequested = false;
            _lastError = null;

            // Seed kernel module map before ETW starts so early DPC/ISR addresses resolve immediately.
            _moduleMap.SeedFromRunningKernel(QpcClock.GetTimestamp());

            // Clean up ONLY our own stale session now that we exclusively hold the collector owner mutex.
            StopOwnStaleSession();

            byte* propMem = (byte*)NativeMemory.AllocZeroed(PropertiesBufferSize);
            try
            {
                InitializeProperties(propMem, DefaultEnableFlags);
                uint startStatus = NativeEtw.StartTraceW(out ulong sessionHandle, OwnSessionName, (NativeEtw.EventTraceProperties*)propMem);

                if (startStatus == NativeEtw.ErrorAlreadyExists)
                {
                    StopOwnStaleSession();
                    NativeMemory.Clear(propMem, PropertiesBufferSize);
                    InitializeProperties(propMem, DefaultEnableFlags);
                    startStatus = NativeEtw.StartTraceW(out sessionHandle, OwnSessionName, (NativeEtw.EventTraceProperties*)propMem);
                }

                if (startStatus != NativeEtw.ErrorSuccess)
                {
                    ReleaseOwnerMutexLocked();
                    _lastError = TranslateStartError(startStatus);
                    errorMessage = _lastError;
                    return false;
                }

                _sessionHandle = sessionHandle;
            }
            finally
            {
                NativeMemory.Free(propMem);
            }

            GCHandle callbackHandle = GCHandle.Alloc(this, GCHandleType.Normal);
            ulong openedTraceHandle;

            fixed (char* pLoggerName = OwnSessionName)
            {
                NativeEtw.EventTraceLogfileW logfile = default;
                logfile.LoggerName = pLoggerName;
                logfile.ProcessTraceMode =
                    NativeEtw.ProcessTraceModeRealTime |
                    NativeEtw.ProcessTraceModeEventRecord |
                    NativeEtw.ProcessTraceModeRawTimestamp;
                logfile.EventRecordCallback = &OnEventRecordCallback;
                logfile.BufferCallback = &OnBufferCallback;
                logfile.Context = GCHandle.ToIntPtr(callbackHandle);

                openedTraceHandle = NativeEtw.OpenTraceW(&logfile);
            }

            if (openedTraceHandle == NativeEtw.InvalidProcessTraceHandle)
            {
                int err = Marshal.GetLastWin32Error();
                _lastError = $"OpenTraceW failed with Win32 error {err}.";
                callbackHandle.Free();
                StopSessionByHandle(_sessionHandle);
                _sessionHandle = 0;
                ReleaseOwnerMutexLocked();
                errorMessage = _lastError;
                return false;
            }

            _traceHandle = openedTraceHandle;
            _isActive = true;
            _processThread = new Thread(() => ProcessTraceThreadProc(openedTraceHandle, callbackHandle))
            {
                Name = "LatencyForge.ETW.Consumer",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _processThread.Start();

            errorMessage = null;
            return true;
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _stopRequested = true;
            _isActive = false;

            if (_traceHandle != NativeEtw.InvalidProcessTraceHandle)
            {
                NativeEtw.CloseTrace(_traceHandle);
                _traceHandle = NativeEtw.InvalidProcessTraceHandle;
            }

            if (_sessionHandle != 0)
            {
                StopSessionByHandle(_sessionHandle);
                _sessionHandle = 0;
            }

            Thread? threadToJoin = _processThread;
            _processThread = null;

            if (threadToJoin != null && threadToJoin.IsAlive && threadToJoin != Thread.CurrentThread)
            {
                // ProcessTraceThreadProc owns and frees its own GCHandle in its finally block once it exits.
                threadToJoin.Join(TimeSpan.FromSeconds(5));
            }

            ReleaseOwnerMutexLocked();
        }
    }

    public EtwSessionCounters QueryCounters()
    {
        uint eventsLost = 0;
        uint rtBuffersLost = 0;
        uint buffersWritten = 0;

        ulong handle = _sessionHandle;
        if (handle != 0 && _isActive)
        {
            byte* propMem = (byte*)NativeMemory.AllocZeroed(PropertiesBufferSize);
            try
            {
                var props = (NativeEtw.EventTraceProperties*)propMem;
                props->Wnode.BufferSize = PropertiesBufferSize;
                props->LoggerNameOffset = (uint)sizeof(NativeEtw.EventTraceProperties);

                if (NativeEtw.ControlTraceW(handle, null, props, NativeEtw.EventTraceControlQuery) == NativeEtw.ErrorSuccess)
                {
                    eventsLost = props->EventsLost;
                    rtBuffersLost = props->RealTimeBuffersLost;
                    buffersWritten = props->BuffersWritten;
                }
            }
            finally
            {
                NativeMemory.Free(propMem);
            }
        }

        return new EtwSessionCounters(
            IsActive: _isActive,
            EventsReceived: Volatile.Read(ref _eventsReceived),
            EventsLost: eventsLost,
            RealTimeBuffersLost: rtBuffersLost,
            BuffersWritten: buffersWritten,
            BuffersRead: Volatile.Read(ref _buffersRead),
            LastError: _lastError);
    }

    private void ProcessTraceThreadProc(ulong traceHandle, GCHandle callbackHandle)
    {
        try
        {
            if (traceHandle == NativeEtw.InvalidProcessTraceHandle)
            {
                return;
            }

            uint status = NativeEtw.ProcessTrace(&traceHandle, 1, null, null);
            if (status != NativeEtw.ErrorSuccess && status != NativeEtw.ErrorCtxClosePending && !_stopRequested)
            {
                _lastError = $"ProcessTrace exited with Win32 error {status}.";
            }
        }
        finally
        {
            _isActive = false;
            if (callbackHandle.IsAllocated)
            {
                callbackHandle.Free();
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnBufferCallback(NativeEtw.EventTraceLogfileW* logfile)
    {
        if (logfile == null || logfile->Context == 0)
        {
            return 0;
        }

        GCHandle handle = GCHandle.FromIntPtr(logfile->Context);
        if (handle.Target is not KernelSessionController controller)
        {
            return 0;
        }

        Interlocked.Increment(ref controller._buffersRead);
        return controller._stopRequested ? 0u : 1u;
    }

    /// <summary>
    /// Hot-path ETW callback. ZERO managed heap allocations for DPC/ISR/HardFault/CSwitch/ReadyThread/DiskIO/Process events.
    /// ImageLoad/Unload (rare cold path) updates KernelModuleMap directly.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnEventRecordCallback(NativeEtw.EventRecord* record)
    {
        if (record == null || record->UserContext == 0)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr(record->UserContext);
        if (handle.Target is not KernelSessionController controller)
        {
            return;
        }

        controller.HandleEventRecord(record);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void HandleEventRecord(NativeEtw.EventRecord* record)
    {
        Interlocked.Increment(ref _eventsReceived);

        Guid provider = record->EventHeader.ProviderId;
        byte opcode = record->EventHeader.EventDescriptor.Opcode;
        byte* data = record->UserData;
        ushort len = record->UserDataLength;
        long timestamp = record->EventHeader.TimeStamp;
        ushort cpu = NativeEtw.GetProcessorIndex(record);

        if (provider == NativeEtw.PerfInfoGuid)
        {
            // DPC (66=ThreadedDPC, 68=DPC, 69=TimerDPC) & ISR (67=ISR, 50=MSI ISR)
            // Guard for 64-bit payload pointers (x64 kernel); x64 payload: [0..7] InitialTime (QPC), [8..15] Routine (PVOID)
            if (len < 16 || data == null || (record->EventHeader.Flags & NativeEtw.EventHeaderFlag32BitHeader) != 0) return;

            if (opcode == NativeEtw.OpcodeDpc || opcode == NativeEtw.OpcodeDpcThreaded || opcode == NativeEtw.OpcodeDpcTimer)
            {
                long initialTime = *(long*)data;
                ulong routine = *(ulong*)(data + 8);
                RawKernelSample sample = new()
                {
                    Kind = KernelEventKind.Dpc,
                    CpuIndex = cpu,
                    ProcessId = record->EventHeader.ProcessId,
                    ThreadId = record->EventHeader.ThreadId,
                    StartQpc = initialTime,
                    EndQpc = timestamp,
                    RoutineOrBase = routine,
                    AuxValue = opcode
                };
                _ring.TryWrite(in sample);
            }
            else if (opcode == NativeEtw.OpcodeIsr || opcode == NativeEtw.OpcodeIsrMsi)
            {
                long initialTime = *(long*)data;
                ulong routine = *(ulong*)(data + 8);
                byte vector = len >= 18 ? *(data + 17) : (byte)0;
                RawKernelSample sample = new()
                {
                    Kind = KernelEventKind.Isr,
                    CpuIndex = cpu,
                    ProcessId = record->EventHeader.ProcessId,
                    ThreadId = record->EventHeader.ThreadId,
                    StartQpc = initialTime,
                    EndQpc = timestamp,
                    RoutineOrBase = routine,
                    AuxValue = vector
                };
                _ring.TryWrite(in sample);
            }
            return;
        }

        if (provider == NativeEtw.ThreadGuid)
        {
            if (data == null) return;

            if (opcode == NativeEtw.OpcodeCSwitch && len >= 8)
            {
                // x64 CSwitch: [0..3] NewThreadId, [4..7] OldThreadId
                uint newTid = *(uint*)data;
                uint oldTid = *(uint*)(data + 4);
                RawKernelSample sample = new()
                {
                    Kind = KernelEventKind.CSwitch,
                    CpuIndex = cpu,
                    ProcessId = record->EventHeader.ProcessId,
                    ThreadId = newTid,
                    StartQpc = timestamp,
                    EndQpc = timestamp,
                    RoutineOrBase = 0,
                    AuxValue = oldTid
                };
                _ring.TryWrite(in sample);
            }
            else if (opcode == NativeEtw.OpcodeReadyThread && len >= 4)
            {
                // x64 ReadyThread: [0..3] TThreadId
                uint targetTid = *(uint*)data;
                RawKernelSample sample = new()
                {
                    Kind = KernelEventKind.ReadyThread,
                    CpuIndex = cpu,
                    ProcessId = record->EventHeader.ProcessId,
                    ThreadId = targetTid,
                    StartQpc = timestamp,
                    EndQpc = timestamp,
                    RoutineOrBase = 0,
                    AuxValue = record->EventHeader.ThreadId
                };
                _ring.TryWrite(in sample);
            }
            return;
        }

        if (provider == NativeEtw.PageFaultGuid)
        {
            // HardFault (opcode 32): [0..7] InitialTime, [8..15] ReadOffset, [16..23] VirtualAddress,
            // [24..31] FileObject, [32..35] TThreadId, [36..39] ByteCount
            if (opcode == NativeEtw.OpcodeHardFault && data != null && len >= 40)
            {
                long initialTime = *(long*)data;
                ulong virtualAddr = *(ulong*)(data + 16);
                uint tThreadId = *(uint*)(data + 32);
                uint byteCount = *(uint*)(data + 36);
                RawKernelSample sample = new()
                {
                    Kind = KernelEventKind.HardPageFault,
                    CpuIndex = cpu,
                    ProcessId = record->EventHeader.ProcessId,
                    ThreadId = tThreadId,
                    StartQpc = initialTime,
                    EndQpc = timestamp,
                    RoutineOrBase = virtualAddr,
                    AuxValue = byteCount
                };
                _ring.TryWrite(in sample);
            }
            return;
        }

        if (provider == NativeEtw.DiskIoGuid)
        {
            // DiskIo Read(10)/Write(11) TypeGroup1 (v2/v3 x64):
            // [0..3] DiskNumber, [4..7] IrpFlags, [8..11] TransferSize, [12..15] Reserved,
            // [16..23] ByteOffset, [24..31] FileObject, [32..39] Irp, [40..47] HighResResponseTime, [48..51] IssuingThreadId
            if ((opcode == NativeEtw.OpcodeDiskRead || opcode == NativeEtw.OpcodeDiskWrite) && data != null && len >= 48)
            {
                uint transferSize = *(uint*)(data + 8);
                long highResResponseQpc = *(long*)(data + 40);
                uint issuingTid = len >= 52 ? *(uint*)(data + 48) : record->EventHeader.ThreadId;
                long startQpc = highResResponseQpc > 0 && timestamp >= highResResponseQpc
                    ? timestamp - highResResponseQpc
                    : timestamp;
                RawKernelSample sample = new()
                {
                    Kind = KernelEventKind.DiskIo,
                    CpuIndex = cpu,
                    ProcessId = record->EventHeader.ProcessId,
                    ThreadId = issuingTid,
                    StartQpc = startQpc,
                    EndQpc = timestamp,
                    RoutineOrBase = opcode,
                    AuxValue = transferSize
                };
                _ring.TryWrite(in sample);
            }
            return;
        }

        if (provider == NativeEtw.ProcessGuid)
        {
            // Process Start(1)/End(2)/DCStart(3) x64:
            // [0..7] UniqueProcessKey, [8..11] ProcessId, [12..15] ParentId
            if ((opcode == NativeEtw.OpcodeProcessStart || opcode == NativeEtw.OpcodeProcessEnd || opcode == NativeEtw.OpcodeProcessDcStart) &&
                data != null && len >= 16)
            {
                uint pid = *(uint*)(data + 8);
                uint parentId = *(uint*)(data + 12);
                RawKernelSample sample = new()
                {
                    Kind = opcode == NativeEtw.OpcodeProcessEnd ? KernelEventKind.ProcessStop : KernelEventKind.ProcessStart,
                    CpuIndex = cpu,
                    ProcessId = pid,
                    ThreadId = record->EventHeader.ThreadId,
                    StartQpc = timestamp,
                    EndQpc = timestamp,
                    RoutineOrBase = 0,
                    AuxValue = parentId
                };
                _ring.TryWrite(in sample);
            }
            return;
        }

        if (provider == NativeEtw.ImageLoadGuid)
        {
            // Cold path: kernel driver image load/unload/DCStart.
            // x64 Image_V2/V3: [0..7] ImageBase, [8..15] ImageSize, [16..19] ProcessId, ... FileName at 56 (v2+) or 20 (v1).
            if (data != null && len >= 20 && (record->EventHeader.Flags & NativeEtw.EventHeaderFlag32BitHeader) == 0)
            {
                ulong imageBase = *(ulong*)data;
                ulong imageSize = *(ulong*)(data + 8);
                uint pid = *(uint*)(data + 16);

                // Kernel-mode modules have ProcessId == 0 and high-canonical kernel address.
                if (pid == 0 && imageBase >= 0xFFFF_0000_0000_0000UL)
                {
                    if (opcode == NativeEtw.OpcodeImageUnload)
                    {
                        _moduleMap.RegisterUnload(imageBase, timestamp);
                    }
                    else if (opcode == NativeEtw.OpcodeImageLoad || opcode == NativeEtw.OpcodeImageDcStart)
                    {
                        int nameOffset = record->EventHeader.EventDescriptor.Version >= 2 ? 56 : 20;
                        string? fileName = null;
                        if (len > nameOffset + 2)
                        {
                            int maxChars = (len - nameOffset) / 2;
                            fileName = Marshal.PtrToStringUni((nint)(data + nameOffset), maxChars);
                            int nullIdx = fileName.IndexOf('\0');
                            if (nullIdx >= 0) fileName = fileName[..nullIdx];
                        }

                        _moduleMap.RegisterLoad(imageBase, imageSize, fileName, timestamp);
                    }
                }
            }
        }
    }

    private static void InitializeProperties(byte* propMem, uint enableFlags)
    {
        var props = (NativeEtw.EventTraceProperties*)propMem;
        props->Wnode.BufferSize = PropertiesBufferSize;
        props->Wnode.Flags = NativeEtw.WnodeFlagTracedGuid;
        props->Wnode.ClientContext = 1; // QPC timestamps
        props->Wnode.Guid = OwnSessionGuid;
        props->BufferSize = 128; // 128 KB per ETW buffer
        props->MinimumBuffers = (uint)Math.Clamp(Environment.ProcessorCount * 2, 16, 64);
        props->MaximumBuffers = (uint)Math.Clamp(Environment.ProcessorCount * 4, 64, 256);
        props->FlushTimer = 1; // 1 second flush
        props->LogFileMode = NativeEtw.EventTraceRealTimeMode | NativeEtw.EventTraceSystemLoggerMode;
        props->EnableFlags = enableFlags;
        props->LoggerNameOffset = (uint)sizeof(NativeEtw.EventTraceProperties);
    }

    private static void StopOwnStaleSession()
    {
        byte* propMem = (byte*)NativeMemory.AllocZeroed(PropertiesBufferSize);
        try
        {
            var props = (NativeEtw.EventTraceProperties*)propMem;
            props->Wnode.BufferSize = PropertiesBufferSize;
            props->LoggerNameOffset = (uint)sizeof(NativeEtw.EventTraceProperties);
            NativeEtw.ControlTraceW(0, OwnSessionName, props, NativeEtw.EventTraceControlStop);
        }
        finally
        {
            NativeMemory.Free(propMem);
        }
    }

    private static void StopSessionByHandle(ulong sessionHandle)
    {
        byte* propMem = (byte*)NativeMemory.AllocZeroed(PropertiesBufferSize);
        try
        {
            var props = (NativeEtw.EventTraceProperties*)propMem;
            props->Wnode.BufferSize = PropertiesBufferSize;
            props->LoggerNameOffset = (uint)sizeof(NativeEtw.EventTraceProperties);
            NativeEtw.ControlTraceW(sessionHandle, null, props, NativeEtw.EventTraceControlStop);
        }
        finally
        {
            NativeMemory.Free(propMem);
        }
    }

    private bool TryAcquireOwnerMutex(out string? error)
    {
        if (_ownerMutex != null)
        {
            error = null;
            return true;
        }

        Mutex? candidate = null;
        try
        {
            candidate = new Mutex(initiallyOwned: false, name: GlobalSessionMutexName);
        }
        catch (UnauthorizedAccessException)
        {
            // Another elevated collector instance owns the global mutex.
            error = "Another active LatencyForge.Collector instance owns the ETW kernel session.";
            return false;
        }
        catch
        {
            candidate = new Mutex(initiallyOwned: false, name: LocalSessionMutexName);
        }

        bool acquired = false;
        try
        {
            acquired = candidate.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // Previous owner crashed; safe to reclaim our own stale ETW session.
            acquired = true;
        }

        if (!acquired)
        {
            candidate.Dispose();
            error = "Another active LatencyForge.Collector instance owns the ETW kernel session.";
            return false;
        }

        _ownerMutex = candidate;
        error = null;
        return true;
    }

    private void ReleaseOwnerMutexLocked()
    {
        if (_ownerMutex != null)
        {
            try { _ownerMutex.ReleaseMutex(); } catch { }
            _ownerMutex.Dispose();
            _ownerMutex = null;
        }
    }

    private static string TranslateStartError(uint errorCode) => errorCode switch
    {
        NativeEtw.ErrorAccessDenied =>
            "Access denied (Win32 error 5). Administrator privileges or Performance Log Users + SeSystemProfilePrivilege are required for kernel ETW.",
        NativeEtw.ErrorNoSystemResources =>
            "Kernel ETW system logger slot limit reached (Windows allows at most 8 concurrent System Logger sessions; close other kernel tracers like LatencyMon/WPR).",
        NativeEtw.ErrorAlreadyExists =>
            $"ETW session '{OwnSessionName}' already exists and could not be reclaimed.",
        _ => $"StartTraceW failed with Win32 error {errorCode}."
    };

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Stop();
    }
}

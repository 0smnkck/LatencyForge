using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LatencyForge.Collector.Etw;

/// <summary>
/// Native x64 Windows ETW (advapi32.dll) declarations, struct layouts, kernel provider GUIDs,
/// opcodes, and enable flags for Windows 10/11 (including 24H2/26H2).
/// </summary>
internal static unsafe partial class NativeEtw
{
    public const ulong InvalidProcessTraceHandle = ulong.MaxValue;

    // WNODE flags
    public const uint WnodeFlagTracedGuid = 0x0002_0000;

    // EVENT_TRACE_PROPERTIES.LogFileMode flags
    public const uint EventTraceRealTimeMode = 0x0000_0100;
    public const uint EventTraceSystemLoggerMode = 0x0200_0000;

    // EVENT_TRACE_LOGFILEW.ProcessTraceMode flags
    public const uint ProcessTraceModeRealTime = 0x0000_0100;
    public const uint ProcessTraceModeEventRecord = 0x1000_0000;
    public const uint ProcessTraceModeRawTimestamp = 0x0000_1000;

    // EVENT_HEADER.Flags
    public const ushort EventHeaderFlag32BitHeader = 0x0020;
    public const ushort EventHeaderFlag64BitHeader = 0x0040;
    public const ushort EventHeaderFlagProcessorIndex = 0x0200;

    // ControlTrace codes
    public const uint EventTraceControlQuery = 0;
    public const uint EventTraceControlStop = 1;
    public const uint EventTraceControlFlush = 3;

    // TraceSetInformation class
    public const int TraceSystemTraceEnableFlagsInfo = 4;

    // Kernel EnableFlags
    public const uint EventTraceFlagProcess = 0x0000_0001;
    public const uint EventTraceFlagThread = 0x0000_0002;
    public const uint EventTraceFlagImageLoad = 0x0000_0004;
    public const uint EventTraceFlagDiskIo = 0x0000_0100;
    public const uint EventTraceFlagMemoryHardFaults = 0x0000_2000;
    public const uint EventTraceFlagCSwitch = 0x0000_0010;
    public const uint EventTraceFlagDpc = 0x0000_0020;
    public const uint EventTraceFlagInterrupt = 0x0000_0040;
    public const uint EventTraceFlagDispatcher = 0x0000_0800;

    // Common Win32 error codes for ETW
    public const uint ErrorSuccess = 0;
    public const uint ErrorAccessDenied = 5;
    public const uint ErrorAlreadyExists = 183;
    public const uint ErrorNoSystemResources = 1450;
    public const uint ErrorWmiInstanceNotFound = 4201;
    public const uint ErrorCtxClosePending = 7007;

    // Well-known Windows Kernel ETW Provider GUIDs
    public static readonly Guid PerfInfoGuid = new("CE1DBFB4-137E-4DA6-87B0-3F59AA102CBC");
    public static readonly Guid PageFaultGuid = new("3D6FA8D3-FE05-11D0-9DDA-00C04FD7BA7C");
    public static readonly Guid ThreadGuid = new("3D6FA8D1-FE05-11D0-9DDA-00C04FD7BA7C");
    public static readonly Guid DiskIoGuid = new("3D6FA8D4-FE05-11D0-9DDA-00C04FD7BA7C");
    public static readonly Guid ImageLoadGuid = new("2CB15D1D-5FC1-11D2-ABE1-00A0C911F518");
    public static readonly Guid ProcessGuid = new("3D6FA8D0-FE05-11D0-9DDA-00C04FD7BA7C");

    // Kernel ETW Event Opcodes (PerfInfo opcode 50 = MSI ISR; opcode 51 is SysCallEnter!)
    public const byte OpcodeIsrMsi = 50;
    public const byte OpcodeDpcThreaded = 66;
    public const byte OpcodeIsr = 67;
    public const byte OpcodeDpc = 68;
    public const byte OpcodeDpcTimer = 69;

    public const byte OpcodeHardFault = 32;
    public const byte OpcodeCSwitch = 36;
    public const byte OpcodeReadyThread = 50;

    public const byte OpcodeDiskRead = 10;
    public const byte OpcodeDiskWrite = 11;

    public const byte OpcodeImageLoad = 10;
    public const byte OpcodeImageUnload = 2;
    public const byte OpcodeImageDcStart = 3;
    public const byte OpcodeImageDcEnd = 4;

    public const byte OpcodeProcessStart = 1;
    public const byte OpcodeProcessEnd = 2;
    public const byte OpcodeProcessDcStart = 3;

    static NativeEtw()
    {
        if (Unsafe.SizeOf<WnodeHeader>() != 48)
            throw new InvalidOperationException($"WnodeHeader size mismatch: {Unsafe.SizeOf<WnodeHeader>()}");
        if (Unsafe.SizeOf<EventTraceProperties>() != 120)
            throw new InvalidOperationException($"EventTraceProperties size mismatch: {Unsafe.SizeOf<EventTraceProperties>()}");
        if (Unsafe.SizeOf<EventHeader>() != 80)
            throw new InvalidOperationException($"EventHeader size mismatch: {Unsafe.SizeOf<EventHeader>()}");
        if (Unsafe.SizeOf<EventRecord>() != 112)
            throw new InvalidOperationException($"EventRecord size mismatch: {Unsafe.SizeOf<EventRecord>()}");
        if (Unsafe.SizeOf<EventTraceLogfileW>() != 448)
            throw new InvalidOperationException($"EventTraceLogfileW size mismatch: {Unsafe.SizeOf<EventTraceLogfileW>()}");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WnodeHeader
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext; // 1 = QPC
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EventTraceProperties
    {
        public WnodeHeader Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public nint LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EventDescriptor
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EventHeader
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EventDescriptor EventDescriptor;
        public uint KernelTime;
        public uint UserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 4)]
    internal struct EtwBufferContext
    {
        [FieldOffset(0)]
        public byte ProcessorNumber;
        [FieldOffset(1)]
        public byte Alignment;
        [FieldOffset(0)]
        public ushort ProcessorIndex;
        [FieldOffset(2)]
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EventRecord
    {
        public EventHeader EventHeader;
        public EtwBufferContext BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public nint ExtendedData;
        public byte* UserData;
        public nint UserContext;
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    internal struct EventTraceLogfileW
    {
        [FieldOffset(0)]
        public char* LogFileName;
        [FieldOffset(8)]
        public char* LoggerName;
        [FieldOffset(16)]
        public long CurrentTime;
        [FieldOffset(24)]
        public uint BuffersRead;
        [FieldOffset(28)]
        public uint ProcessTraceMode;
        // 32..119: EVENT_TRACE CurrentEvent (88 bytes)
        // 120..399: TRACE_LOGFILE_HEADER LogfileHeader (280 bytes)
        [FieldOffset(400)]
        public delegate* unmanaged[Stdcall]<EventTraceLogfileW*, uint> BufferCallback;
        [FieldOffset(408)]
        public uint BufferSize;
        [FieldOffset(412)]
        public uint Filled;
        [FieldOffset(416)]
        public uint EventsLost;
        [FieldOffset(424)]
        public delegate* unmanaged[Stdcall]<EventRecord*, void> EventRecordCallback;
        [FieldOffset(432)]
        public uint IsKernelTrace;
        [FieldOffset(440)]
        public nint Context;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ushort GetProcessorIndex(in EventRecord* record)
    {
        return (record->EventHeader.Flags & EventHeaderFlagProcessorIndex) != 0
            ? record->BufferContext.ProcessorIndex
            : record->BufferContext.ProcessorNumber;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "StartTraceW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint StartTraceW(
        out ulong traceHandle,
        string instanceName,
        EventTraceProperties* properties);

    [LibraryImport("advapi32.dll", EntryPoint = "ControlTraceW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint ControlTraceW(
        ulong traceHandle,
        string? instanceName,
        EventTraceProperties* properties,
        uint controlCode);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenTraceW", SetLastError = true)]
    internal static partial ulong OpenTraceW(EventTraceLogfileW* logfile);

    [LibraryImport("advapi32.dll", EntryPoint = "ProcessTrace")]
    internal static partial uint ProcessTrace(
        ulong* handleArray,
        uint handleCount,
        long* startTime,
        long* endTime);

    [LibraryImport("advapi32.dll", EntryPoint = "CloseTrace")]
    internal static partial uint CloseTrace(ulong traceHandle);

    [LibraryImport("advapi32.dll", EntryPoint = "TraceSetInformation")]
    internal static partial uint TraceSetInformation(
        ulong sessionHandle,
        int informationClass,
        void* traceInformation,
        uint informationLength);
}

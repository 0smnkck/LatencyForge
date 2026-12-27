namespace LatencyForge.Core.Models;

public sealed record DriverLatencyStats(
    string DriverName,
    ulong ImageBase,
    string? ImagePath,
    long DpcCount,
    long IsrCount,
    double TotalDpcUs,
    double TotalIsrUs,
    double MaxDpcUs,
    double MaxIsrUs,
    double P95DpcUs,
    double P99DpcUs,
    double P999DpcUs,
    long LastSeenQpc,
    ushort? PrimaryCpuIndex = null,
    ushort? PeakDpcCpuIndex = null,
    double? TotalInclusiveDpcUs = null,
    double? TotalExclusiveDpcUs = null,
    int ActiveCpuCount = 0,
    double? PrimaryCpuSharePercent = null);

public sealed record CpuLatencyStats(
    ushort CpuIndex,
    long DpcCount,
    long IsrCount,
    double TotalDpcUs,
    double TotalIsrUs,
    double MaxDpcUs,
    double MaxIsrUs,
    long HardPageFaultCount,
    long ContextSwitchCount,
    double DpcLoadPercent);

public sealed record WakeupLatencyStats(
    uint TargetProcessId,
    long SampleCount,
    double MeanUs,
    double P50Us,
    double P95Us,
    double P99Us,
    double P999Us,
    double MaxUs);

public sealed record FrameTimeMetrics(
    uint ProcessId,
    string ProcessName,
    ulong SwapChainAddress,
    string PresentMode,
    long FrameCount,
    double AverageFps,
    double OnePercentLowFps,
    double PointOnePercentLowFps,
    double MeanFrameTimeMs,
    double P95FrameTimeMs,
    double P99FrameTimeMs,
    double P999FrameTimeMs,
    double MaxFrameTimeMs,
    double CpuBusyMs,
    double GpuBusyMs,
    double DisplayLatencyMs,
    long DroppedFrames,
    long LastFrameQpc);

public sealed record StutterEvent(
    string EventId,
    long StartQpc,
    long EndQpc,
    DateTimeOffset TimestampUtc,
    double FrameTimeMs,
    double BaselineFrameTimeMs,
    double SeverityRatio,
    uint ProcessId,
    string ProcessName,
    ushort PrimaryCpuIndex,
    IReadOnlyList<string> CorrelatedDrivers,
    int HardPageFaultsInWindow,
    double DiskIoMsInWindow,
    double WakeupMaxUsInWindow,
    string Summary);

public sealed record GpuTelemetrySample(
    long TimestampQpc,
    DateTimeOffset TimestampUtc,
    double GpuBusyPercent,
    double GpuClockMHz,
    double MemoryClockMHz,
    double TemperatureC,
    double PowerWatts,
    double VramUsedMb,
    double VramBudgetMb,
    string? ThrottleReasons);

public sealed record EventLogIncident(
    DateTimeOffset TimestampUtc,
    long TimestampQpc,
    string LogName,
    string ProviderName,
    int EventId,
    string Level,
    string Message);

public sealed record CollectorSelfHealth(
    bool IsRunning,
    bool IsElevated,
    bool PresentMonConnected,
    bool EtwSessionActive,
    long EventsProcessedTotal,
    long EventsDroppedTotal,
    double RingBufferUtilizationPercent,
    double CollectorCpuPercent,
    double CollectorWorkingSetMb,
    double UptimeSeconds,
    long LastHeartbeatQpc,
    IReadOnlyList<string> ActiveWarnings);

public sealed record SessionSnapshot(
    string SessionId,
    DateTimeOffset CapturedAtUtc,
    long CapturedAtQpc,
    double DurationSeconds,
    uint? TargetProcessId,
    string? TargetProcessName,
    FrameTimeMetrics? FrameMetrics,
    IReadOnlyList<DriverLatencyStats> DriverStats,
    IReadOnlyList<CpuLatencyStats> CpuStats,
    WakeupLatencyStats? WakeupStats,
    IReadOnlyList<StutterEvent> RecentStutters,
    GpuTelemetrySample? LatestGpuSample,
    IReadOnlyList<EventLogIncident> RecentIncidents,
    CollectorSelfHealth Health);

public sealed record FlightRecorderBundle(
    string BundleId,
    string SchemaVersion,
    DateTimeOffset CreatedAtUtc,
    string MachineName,
    string OsVersion,
    CpuTopologySnapshot CpuTopology,
    SessionSnapshot Snapshot,
    IReadOnlyList<StutterEvent> StutterEvents,
    IReadOnlyList<RootCauseFinding> Findings,
    IReadOnlyList<OptimizerTweakState> AppliedTweaks,
    string? Notes);

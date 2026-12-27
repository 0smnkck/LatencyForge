using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LatencyForge.Collector.Etw;
using LatencyForge.Collector.FlightRecorder;
using LatencyForge.Collector.Telemetry;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using LatencyForge.Core.Security;

namespace LatencyForge.Collector.Ipc;

/// <summary>
/// Hosts the full LatencyForge.Collector telemetry pipeline, Shared Memory snapshot publisher,
/// and ACL-restricted Named Pipe command server.
/// </summary>
public sealed class CollectorHost : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly UtcQpcCalibrator _calibrator = new();
    private readonly UnmanagedSpscRingBuffer _ring = new(65_536);
    private readonly KernelModuleMap _moduleMap = new();
    private readonly KernelSessionController _etw;
    private readonly DpcIsrAggregator _aggregator;
    private readonly BlackBoxRecorder _blackBox;
    private readonly PresentMonBridge _presentMon = new();
    private readonly NvmlWatcher _nvml = new();
    private readonly EventLogWatcher _eventLog;

    private readonly DateTimeOffset _startTimeUtc = DateTimeOffset.UtcNow;
    private readonly bool _isElevated;
    private readonly string _pipeName;
    private readonly Func<uint, string?, bool> _clientAuthorizer;
    private string _sessionId = $"sess_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}";
    private uint? _targetProcessId;
    private string? _targetProcessName;

    // Self-health CPU measurement
    private TimeSpan _lastCpuTime;
    private long _lastCpuSampleQpc;
    private double _collectorCpuPercent;

    // Shared memory state
    private MemoryMappedFile? _shmFile;
    private MemoryMappedViewAccessor? _shmView;
    private long _shmWriteSeq;
    private string _activeShmName = string.Empty;

    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _hostCts;
    private Thread? _drainThread;
    private Task? _shmPublishTask;
    private Task? _pipeServerTask;
    private volatile bool _isRunning;
    private bool _disposed;

    public bool IsElevated => _isElevated;
    public bool IsRunning => _isRunning;
    public string ActiveShmName => _activeShmName;
    public BlackBoxRecorder BlackBox => _blackBox;
    public PresentMonBridge PresentMon => _presentMon;
    public NvmlWatcher Nvml => _nvml;
    public EventLogWatcher EventLog => _eventLog;
    public KernelSessionController Etw => _etw;
    public DpcIsrAggregator Aggregator => _aggregator;
    public KernelModuleMap ModuleMap => _moduleMap;
    public UnmanagedSpscRingBuffer Ring => _ring;

    public CollectorHost()
        : this(pipeName: null, clientAuthorizer: null)
    {
    }

    internal CollectorHost(string? pipeName = null, Func<uint, string?, bool>? clientAuthorizer = null)
    {
        _isElevated = PipeClientAuthenticator.IsCurrentProcessElevated();
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? IpcConstants.CollectorPipeName : pipeName;
        _clientAuthorizer = clientAuthorizer
            ?? (static (_, imagePath) => PipeClientAuthenticator.IsAllowedUiClientPath(imagePath, AppContext.BaseDirectory));
        _etw = new KernelSessionController(_ring, _moduleMap);
        _aggregator = new DpcIsrAggregator(_moduleMap);
        _blackBox = new BlackBoxRecorder();
        _eventLog = new EventLogWatcher(_calibrator);

        _blackBox.SetSnapshotProvider(BuildSnapshot);
        _presentMon.FrameReceived += OnFrameReceived;

        using Process self = Process.GetCurrentProcess();
        _lastCpuTime = self.TotalProcessorTime;
        _lastCpuSampleQpc = QpcClock.GetTimestamp();
    }

    /// <summary>
    /// Starts all telemetry subsystems (ETW if elevated, PresentMon, NVML, EventLog),
    /// the SPSC ring consumer thread, Shared Memory publisher, and Named Pipe IPC server.
    /// </summary>
    public void Start(bool startIpcServer = true, bool armFlightRecorder = false, uint? targetPid = null, string? targetProcessName = null)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _isRunning) return;

            _hostCts = new CancellationTokenSource();
            CancellationToken ct = _hostCts.Token;
            _isRunning = true;

            _moduleMap.SeedFromRunningKernel(QpcClock.GetTimestamp());
            _presentMon.TryInitialize();
            _nvml.TryStart();
            _eventLog.TryStart();

            if (armFlightRecorder)
            {
                _blackBox.Arm();
                _nvml.SetArmedMode(true);
            }

            // Start SPSC consumer drain thread
            _drainThread = new Thread(() => DrainRingLoop(ct))
            {
                Name = "LatencyForge.Ring.Consumer",
                IsBackground = true
            };
            _drainThread.Start();

            // Start live ETW session (degrades gracefully if non-elevated or slots full)
            _etw.TryStart(out _);

            if (targetPid.HasValue || !string.IsNullOrWhiteSpace(targetProcessName))
            {
                SetTargetProcess(targetPid, targetProcessName);
            }

            if (startIpcServer)
            {
                InitializeSharedMemory();
                _shmPublishTask = Task.Run(() => ShmPublishLoopAsync(ct), ct);
                _pipeServerTask = Task.Run(() => PipeServerLoopAsync(ct), ct);
            }
        }
    }

    public async Task RunUntilCancelledAsync(CancellationToken externalCt)
    {
        if (_hostCts == null) return;
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_hostCts.Token, externalCt);
        try
        {
            await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public void Stop()
    {
        Thread? drainThread;
        Task? shmTask;
        Task? pipeTask;

        lock (_lifecycleLock)
        {
            if (!_isRunning) return;
            _isRunning = false;

            _etw.Stop();
            _presentMon.StopTracking();
            _hostCts?.Cancel();

            drainThread = _drainThread;
            _drainThread = null;
            shmTask = _shmPublishTask;
            _shmPublishTask = null;
            pipeTask = _pipeServerTask;
            _pipeServerTask = null;
        }

        if (drainThread != null && drainThread.IsAlive && drainThread != Thread.CurrentThread)
        {
            drainThread.Join(TimeSpan.FromSeconds(5));
        }

        try { shmTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        try { pipeTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    public void SetTargetProcess(uint? pid, string? processName)
    {
        uint resolvedPid = pid ?? 0;
        if (resolvedPid == 0 && !string.IsNullOrWhiteSpace(processName))
        {
            string cleanName = Path.GetFileNameWithoutExtension(processName);
            Process[] procs = Process.GetProcessesByName(cleanName);
            if (procs.Length > 0)
            {
                resolvedPid = (uint)procs[0].Id;
                processName = procs[0].ProcessName;
            }
            foreach (Process p in procs) p.Dispose();
        }

        _targetProcessId = resolvedPid > 0 ? resolvedPid : null;
        _targetProcessName = processName;
        _aggregator.SetTargetProcessId(resolvedPid);

        if (resolvedPid > 0 && _presentMon.IsConnected)
        {
            _presentMon.StartTracking(resolvedPid, processName);
        }
    }

    public CollectorSelfHealth BuildHealth()
    {
        EtwSessionCounters etwCounters = _etw.QueryCounters();
        UpdateCpuPercent();

        double workingSetMb = 0;
        try
        {
            using Process self = Process.GetCurrentProcess();
            workingSetMb = self.WorkingSet64 / (1024.0 * 1024.0);
        }
        catch
        {
            // Ignore
        }

        long totalDropped = etwCounters.EventsLost + etwCounters.RealTimeBuffersLost + _ring.DropCount;
        var warnings = new List<string>(4);
        if (!_isElevated)
        {
            warnings.Add("Collector is not elevated; kernel ETW capture requires Administrator privileges.");
        }
        if (!etwCounters.IsActive && !string.IsNullOrWhiteSpace(etwCounters.LastError))
        {
            warnings.Add($"ETW inactive: {etwCounters.LastError}");
        }
        if (!_presentMon.IsConnected && !string.IsNullOrWhiteSpace(_presentMon.LastError))
        {
            warnings.Add($"PresentMon {_presentMon.Status}: {_presentMon.LastError}");
        }
        if (totalDropped > 0)
        {
            warnings.Add($"Capture integrity degraded: {totalDropped} events/buffers dropped (ETW lost={etwCounters.EventsLost}, RTBufLost={etwCounters.RealTimeBuffersLost}, RingDrops={_ring.DropCount}).");
        }

        return new CollectorSelfHealth(
            IsRunning: _isRunning,
            IsElevated: _isElevated,
            PresentMonConnected: _presentMon.IsConnected,
            EtwSessionActive: etwCounters.IsActive,
            EventsProcessedTotal: _aggregator.TotalSamplesProcessed,
            EventsDroppedTotal: totalDropped,
            RingBufferUtilizationPercent: _ring.UtilizationPercent,
            CollectorCpuPercent: _collectorCpuPercent,
            CollectorWorkingSetMb: workingSetMb,
            UptimeSeconds: Math.Max(0, (DateTimeOffset.UtcNow - _startTimeUtc).TotalSeconds),
            LastHeartbeatQpc: QpcClock.GetTimestamp(),
            ActiveWarnings: warnings);
    }

    public SessionSnapshot BuildSnapshot()
    {
        (IReadOnlyList<DriverLatencyStats> drivers,
         IReadOnlyList<CpuLatencyStats> cpus,
         WakeupLatencyStats? wakeup,
         double durationSeconds) = _aggregator.BuildStatsSnapshot();

        return new SessionSnapshot(
            SessionId: _sessionId,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            CapturedAtQpc: QpcClock.GetTimestamp(),
            DurationSeconds: durationSeconds,
            TargetProcessId: _targetProcessId,
            TargetProcessName: _targetProcessName,
            FrameMetrics: _presentMon.GetSnapshot(),
            DriverStats: drivers,
            CpuStats: cpus,
            WakeupStats: wakeup,
            RecentStutters: _blackBox.GetRecentStutters(),
            LatestGpuSample: _nvml.LatestSample,
            RecentIncidents: _eventLog.GetRecentIncidents(),
            Health: BuildHealth());
    }

    private void DrainRingLoop(CancellationToken ct)
    {
        var spinner = new SpinWait();
        while (!ct.IsCancellationRequested)
        {
            int drained = 0;
            while (_ring.TryRead(out RawKernelSample sample))
            {
                string? driverName = _aggregator.ProcessSample(in sample);
                if (sample.Kind is KernelEventKind.Dpc or KernelEventKind.Isr or KernelEventKind.HardPageFault or KernelEventKind.DiskIo)
                {
                    _blackBox.RecordKernelSample(in sample, driverName);
                }

                drained++;
                if (drained >= 4096) break;
            }

            if (drained == 0)
            {
                if (spinner.Count < 10)
                {
                    spinner.SpinOnce();
                }
                else
                {
                    Thread.Sleep(1);
                    spinner.Reset();
                }
            }
            else
            {
                spinner.Reset();
            }
        }
    }

    private void OnFrameReceived(FrameSample frame)
    {
        double median = _presentMon.GetCurrentMedianFrameTimeMs();
        if (median > 0.1)
        {
            _blackBox.RecordFrameSample(in frame, median, _aggregator.GetTopDriverNames(3));
        }
    }

    private void UpdateCpuPercent()
    {
        long nowQpc = QpcClock.GetTimestamp();
        double elapsedSec = QpcClock.ToMicroseconds(nowQpc - _lastCpuSampleQpc) / 1_000_000.0;
        if (elapsedSec < 0.25) return;

        try
        {
            using Process self = Process.GetCurrentProcess();
            TimeSpan nowCpu = self.TotalProcessorTime;
            double cpuDeltaSec = (nowCpu - _lastCpuTime).TotalSeconds;
            _collectorCpuPercent = Math.Clamp((cpuDeltaSec / (elapsedSec * Environment.ProcessorCount)) * 100.0, 0.0, 100.0);
            _lastCpuTime = nowCpu;
            _lastCpuSampleQpc = nowQpc;
        }
        catch
        {
            // Ignore
        }
    }

    private void InitializeSharedMemory()
    {
        string preferredName = _isElevated ? IpcConstants.GlobalTelemetryShmName : IpcConstants.LocalTelemetryShmName;
        if (TryOpenSharedMemory(preferredName))
        {
            return;
        }

        if (preferredName != IpcConstants.LocalTelemetryShmName)
        {
            TryOpenSharedMemory(IpcConstants.LocalTelemetryShmName);
        }
    }

    private bool TryOpenSharedMemory(string name)
    {
        MemoryMappedFile? file = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            file = MemoryMappedFile.CreateOrOpen(name, IpcConstants.DefaultTelemetryShmBytes, MemoryMappedFileAccess.ReadWrite);
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                if (identity.User is not null)
                {
                    CrossIntegritySecurity.TrySetSharedMemoryReadDaclAndMediumLabel(
                        file.SafeMemoryMappedFileHandle,
                        identity.User.Value,
                        out _);
                }
            }
            view = file.CreateViewAccessor(0, IpcConstants.DefaultTelemetryShmBytes, MemoryMappedFileAccess.ReadWrite);
            _shmFile = file;
            _shmView = view;
            _activeShmName = name;
            return true;
        }
        catch
        {
            view?.Dispose();
            file?.Dispose();
            return false;
        }
    }

    private async Task ShmPublishLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                PublishSnapshotToSharedMemory(BuildSnapshot());
            }
            catch
            {
                // Non-fatal SHM write hiccup
            }

            try
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal void PublishSnapshotToSharedMemory(SessionSnapshot snapshot)
    {
        if (_shmView == null) return;

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        int maxPayload = IpcConstants.DefaultTelemetryShmBytes - SharedTelemetryHeader.ExpectedByteSize;
        if (payload.Length > maxPayload) return;

        uint crc = ComputeCrc32(payload);
        long oddSeq = _shmWriteSeq + 1;
        long evenSeq = oddSeq + 1;

        var header = new SharedTelemetryHeader
        {
            Magic = SharedTelemetryHeader.MagicValue,
            Version = SharedTelemetryHeader.CurrentVersion,
            WriteSequence = oddSeq,
            LastUpdateQpc = snapshot.CapturedAtQpc,
            PayloadOffset = SharedTelemetryHeader.ExpectedByteSize,
            PayloadLength = (uint)payload.Length,
            RingCapacity = (uint)_ring.Capacity,
            DroppedEvents = (uint)Math.Min(uint.MaxValue, snapshot.Health.EventsDroppedTotal),
            Flags = (snapshot.Health.EtwSessionActive ? 1u : 0u) |
                    (snapshot.Health.PresentMonConnected ? 2u : 0u) |
                    (_blackBox.IsArmed ? 4u : 0u),
            PayloadCrc32 = crc
        };

        // Seqlock write protocol: odd seq -> payload -> MemoryBarrier -> even seq
        _shmView.Write(0, ref header);
        Thread.MemoryBarrier();
        _shmView.WriteArray(SharedTelemetryHeader.ExpectedByteSize, payload, 0, payload.Length);
        Thread.MemoryBarrier();
        header.WriteSequence = evenSeq;
        _shmView.Write(0, ref header);
        _shmWriteSeq = evenSeq;
    }

    private async Task PipeServerLoopAsync(CancellationToken ct)
    {
        PipeSecurity security = CreateRestrictedPipeSecurity(_isElevated);

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    pipeName: _pipeName,
                    direction: PipeDirection.InOut,
                    maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
                    transmissionMode: PipeTransmissionMode.Byte,
                    options: PipeOptions.Asynchronous,
                    inBufferSize: 65536,
                    outBufferSize: 65536,
                    pipeSecurity: security);

                CrossIntegritySecurity.TrySetMediumIntegrityLabel(server.SafePipeHandle, out _);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (!PipeClientAuthenticator.TryGetClientProcessIdentity(server.SafePipeHandle, out uint clientPid, out string? clientPath) ||
                    !_clientAuthorizer(clientPid, clientPath))
                {
                    server.Dispose();
                    server = null;
                    continue;
                }

                NamedPipeServerStream connectedPipe = server;
                server = null;
                _ = Task.Run(() => HandlePipeClientAsync(connectedPipe, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task HandlePipeClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            while (pipe.IsConnected && !ct.IsCancellationRequested)
            {
                PipeRequest? request = await ReadFramedJsonAsync<PipeRequest>(pipe, ct).ConfigureAwait(false);
                if (request == null) break;

                PipeResponse response = await DispatchCommandAsync(request, ct).ConfigureAwait(false);
                await WriteFramedJsonAsync(pipe, response, ct).ConfigureAwait(false);

                if (string.Equals(request.Command, "Shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    _hostCts?.Cancel();
                    break;
                }
            }
        }
    }

    private async Task<PipeResponse> DispatchCommandAsync(PipeRequest req, CancellationToken ct)
    {
        try
        {
            string cmd = req.Command?.Trim() ?? string.Empty;
            switch (cmd.ToUpperInvariant())
            {
                case "GETHEALTH":
                    return Ok(req.RequestId, BuildHealth());

                case "GETSNAPSHOT":
                case "GETLIVESNAPSHOT":
                    return Ok(req.RequestId, BuildSnapshot());

                case "START":
                case "STARTSESSION":
                    StartSessionPayload? startArgs = string.IsNullOrWhiteSpace(req.PayloadJson)
                        ? null
                        : JsonSerializer.Deserialize<StartSessionPayload>(req.PayloadJson, JsonOptions);
                    _sessionId = $"sess_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}";
                    _aggregator.Reset();
                    _ring.ResetDropCount();
                    _etw.TryStart(out _);
                    SetTargetProcess(startArgs?.TargetProcessId, startArgs?.TargetProcessName);
                    SessionSnapshot startSnap = BuildSnapshot();
                    PublishSnapshotToSharedMemory(startSnap);
                    return Ok(req.RequestId, startSnap.Health);

                case "STOP":
                case "STOPSESSION":
                    SessionSnapshot finalSnap = BuildSnapshot();
                    _etw.Stop();
                    _presentMon.StopTracking();
                    PublishSnapshotToSharedMemory(BuildSnapshot());
                    return Ok(req.RequestId, finalSnap);

                case "RESET":
                case "RESETCOUNTERS":
                    _aggregator.Reset();
                    _presentMon.ResetMetrics();
                    _blackBox.Reset();
                    _ring.ResetDropCount();
                    SessionSnapshot resetSnap = BuildSnapshot();
                    PublishSnapshotToSharedMemory(resetSnap);
                    return Ok(req.RequestId, resetSnap.Health);

                case "ARMFLIGHTRECORDER":
                    ArmPayload? armArgs = string.IsNullOrWhiteSpace(req.PayloadJson)
                        ? null
                        : JsonSerializer.Deserialize<ArmPayload>(req.PayloadJson, JsonOptions);
                    _blackBox.Arm(armArgs?.DpcThresholdUs);
                    _nvml.SetArmedMode(true);
                    if (!_etw.IsActive)
                    {
                        _etw.TryStart(out _);
                    }
                    PublishSnapshotToSharedMemory(BuildSnapshot());
                    return Ok(req.RequestId, new
                    {
                        Armed = _blackBox.IsArmed,
                        EtwActive = _etw.IsActive,
                        ThresholdUs = _blackBox.DpcThresholdUs,
                        BundlesDirectory = IpcConstants.DefaultBundlesDirectory
                    });

                case "DISARMFLIGHTRECORDER":
                    _blackBox.Disarm();
                    _nvml.SetArmedMode(false);
                    PublishSnapshotToSharedMemory(BuildSnapshot());
                    return Ok(req.RequestId, new { Armed = false, EtwActive = _etw.IsActive });

                case "GETFLIGHTRECORDERSTATUS":
                    return Ok(req.RequestId, new
                    {
                        IsArmed = _blackBox.IsArmed,
                        EtwActive = _etw.IsActive,
                        ThresholdUs = _blackBox.DpcThresholdUs,
                        IsPostTriggerCapturing = _blackBox.IsPostTriggerCapturing,
                        BundlesDirectory = IpcConstants.DefaultBundlesDirectory
                    });

                case "TRIGGERBLACKBOX":
                case "CAPTUREFLIGHTRECORDER":
                    TriggerPayload? trigArgs = string.IsNullOrWhiteSpace(req.PayloadJson)
                        ? null
                        : JsonSerializer.Deserialize<TriggerPayload>(req.PayloadJson, JsonOptions);
                    FlightRecorderBundle bundle = await _blackBox.CaptureBundleNowAsync(BuildSnapshot(), trigArgs?.Notes, ct).ConfigureAwait(false);
                    return Ok(req.RequestId, bundle);

                case "SHUTDOWN":
                    return Ok(req.RequestId, new { ShuttingDown = true });

                default:
                    return Fail(req.RequestId, "UNKNOWN_COMMAND", $"Unknown collector command: '{req.Command}'.");
            }
        }
        catch (Exception ex)
        {
            return Fail(req.RequestId, "INTERNAL_ERROR", ex.Message);
        }
    }

    private static PipeResponse Ok(string requestId, object payload) => new(
        RequestId: requestId,
        Success: true,
        ErrorCode: null,
        ErrorMessage: null,
        PayloadJson: JsonSerializer.Serialize(payload, JsonOptions),
        TimestampQpc: QpcClock.GetTimestamp());

    private static PipeResponse Fail(string requestId, string code, string message) => new(
        RequestId: requestId,
        Success: false,
        ErrorCode: code,
        ErrorMessage: message,
        PayloadJson: null,
        TimestampQpc: QpcClock.GetTimestamp());

    private static PipeSecurity CreateRestrictedPipeSecurity(bool isElevated)
    {
        var security = new PipeSecurity();

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (identity.User != null)
        {
            PipeAccessRights userRights = isElevated
                ? PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize
                : PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance;
            security.AddAccessRule(new PipeAccessRule(identity.User, userRights, AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        return security;
    }

    private static async Task<T?> ReadFramedJsonAsync<T>(Stream stream, CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false)) return default;

        int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (len <= 0 || len > IpcConstants.MaxIpcMessageBytes) return default;

        byte[] payload = new byte[len];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false)) return default;

        return JsonSerializer.Deserialize<T>(payload, JsonOptions);
    }

    private static async Task WriteFramedJsonAsync<T>(Stream stream, T value, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        byte[] lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
        await stream.WriteAsync(lenBuf, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc = Crc32Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? (poly ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        // Stop producers, drain thread, SHM publisher, and IPC server BEFORE disposing unmanaged ring/SHM/NVML.
        Stop();

        _presentMon.FrameReceived -= OnFrameReceived;
        _etw.Dispose();
        _presentMon.Dispose();
        _nvml.Dispose();
        _eventLog.Dispose();
        _blackBox.Dispose();
        _ring.Dispose();
        _shmView?.Dispose();
        _shmFile?.Dispose();
        _hostCts?.Dispose();
    }

    private sealed record StartSessionPayload(uint? TargetProcessId, string? TargetProcessName);
    private sealed record ArmPayload(double? DpcThresholdUs);
    private sealed record TriggerPayload(string? Notes);
}

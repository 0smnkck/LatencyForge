using System.Text.Json;
using LatencyForge.Collector.Telemetry;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;

namespace LatencyForge.Collector.FlightRecorder;

public sealed record BlackBoxTriggerInfo(
    string TriggerId,
    string Reason,
    long TriggerQpc,
    DateTimeOffset TriggerUtc,
    double? FrameTimeMs,
    double? MedianFrameTimeMs,
    double? DpcDurationUs,
    string? DriverName,
    string? OutputPath);

/// <summary>
/// Armed 2-tier in-memory circular flight recorder retaining 10s pre-trigger + 5s post-trigger
/// on frame-time spikes (frameMs > max(2 * median, median + 5.0)), DPC > threshold (default 1500 us),
/// or manual triggers, with asynchronous JSON dump.
/// </summary>
public sealed class BlackBoxRecorder : IDisposable
{
    public const double DefaultDpcThresholdUs = 1500.0;
    public const double PreTriggerWindowSeconds = 10.0;
    public const double PostTriggerWindowSeconds = 5.0;
    private const int MaxPreTriggerSamples = 65_536;
    private const int MaxRecentStutters = 128;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _sync = new();
    private readonly RawKernelSample[] _preRing = new RawKernelSample[MaxPreTriggerSamples];
    private int _preWriteIndex;
    private int _preCount;

    private readonly Queue<StutterEvent> _recentStutters = new(MaxRecentStutters);
    private readonly string _bundlesDirectory;

    private volatile bool _isArmed;
    private double _dpcThresholdUs = DefaultDpcThresholdUs;
    private long _lastAutoTriggerQpc;
    private readonly long _cooldownQpc = QpcClock.MicrosecondsToQpc(6_000_000); // 6s cooldown between auto-triggers

    // Tier-2 active post-trigger capture state
    private ActiveCapture? _activeCapture;
    private readonly List<BlackBoxTriggerInfo> _completedTriggers = new();
    private Func<SessionSnapshot>? _snapshotProvider;
    private bool _disposed;

    public bool IsArmed => _isArmed;
    public double DpcThresholdUs => _dpcThresholdUs;
    public bool IsPostTriggerCapturing => Volatile.Read(ref _activeCapture) != null;

    public event Action<BlackBoxTriggerInfo>? BundleWritten;

    public BlackBoxRecorder(string? bundlesDirectory = null)
    {
        _bundlesDirectory = string.IsNullOrWhiteSpace(bundlesDirectory)
            ? IpcConstants.DefaultBundlesDirectory
            : bundlesDirectory;
    }

    public void SetSnapshotProvider(Func<SessionSnapshot> provider)
    {
        _snapshotProvider = provider;
    }

    public void Arm(double? dpcThresholdUs = null)
    {
        if (dpcThresholdUs is > 0)
        {
            _dpcThresholdUs = dpcThresholdUs.Value;
        }
        _isArmed = true;
    }

    public void Disarm()
    {
        _isArmed = false;
    }

    /// <summary>
    /// Tier-1 ingestion for raw kernel samples (DPC/ISR/HardFault/DiskIO).
    /// Also checks DPC threshold trigger when armed.
    /// </summary>
    public void RecordKernelSample(in RawKernelSample sample, string? resolvedDriverName = null)
    {
        if (_disposed) return;

        double dpcUs = 0;
        bool shouldTriggerDpc = false;

        lock (_sync)
        {
            _preRing[_preWriteIndex] = sample;
            _preWriteIndex = (_preWriteIndex + 1) & (MaxPreTriggerSamples - 1);
            if (_preCount < MaxPreTriggerSamples)
            {
                _preCount++;
            }

            if (_activeCapture != null)
            {
                _activeCapture.PostSamples.Add(sample);
            }

            if (sample.Kind == KernelEventKind.Dpc)
            {
                dpcUs = QpcClock.ToMicroseconds(sample.DurationQpc);
                if (_isArmed && dpcUs > _dpcThresholdUs &&
                    _activeCapture == null &&
                    sample.EndQpc - _lastAutoTriggerQpc >= _cooldownQpc)
                {
                    shouldTriggerDpc = true;
                }
            }
        }

        if (shouldTriggerDpc)
        {
            long nowQpc = sample.EndQpc > 0 ? sample.EndQpc : QpcClock.GetTimestamp();
            string driver = string.IsNullOrWhiteSpace(resolvedDriverName) ? "unknown" : resolvedDriverName;
            var stutter = new StutterEvent(
                EventId: Guid.NewGuid().ToString("N")[..12],
                StartQpc: sample.StartQpc,
                EndQpc: nowQpc,
                TimestampUtc: DateTimeOffset.UtcNow,
                FrameTimeMs: 0,
                BaselineFrameTimeMs: 0,
                SeverityRatio: dpcUs / Math.Max(1.0, _dpcThresholdUs),
                ProcessId: sample.ProcessId,
                ProcessName: string.Empty,
                PrimaryCpuIndex: sample.CpuIndex,
                CorrelatedDrivers: [driver],
                HardPageFaultsInWindow: 0,
                DiskIoMsInWindow: 0,
                WakeupMaxUsInWindow: 0,
                Summary: $"DPC spike {dpcUs:F0} us in {driver} on CPU {sample.CpuIndex}");

            AddStutterEvent(stutter);
            BeginPostTriggerCapture(
                reason: $"DPC spike > {_dpcThresholdUs:F0} us ({dpcUs:F0} us in {driver})",
                triggerQpc: nowQpc,
                frameTimeMs: null,
                medianFrameMs: null,
                dpcUs: dpcUs,
                driverName: driver,
                notes: stutter.Summary);
        }
    }

    /// <summary>
    /// Evaluates an incoming frame sample against the frame-time spike rule:
    /// frameMs > max(2 * median, median + 5.0).
    /// </summary>
    public void RecordFrameSample(in FrameSample frame, double medianFrameTimeMs, IReadOnlyList<string>? recentDrivers = null)
    {
        if (_disposed || medianFrameTimeMs <= 0.1)
        {
            return;
        }

        double threshold = Math.Max(2.0 * medianFrameTimeMs, medianFrameTimeMs + 5.0);
        if (frame.FrameTimeMs <= threshold)
        {
            return;
        }

        long qpc = frame.CpuStartQpc > 0 ? frame.CpuStartQpc : QpcClock.GetTimestamp();
        double ratio = frame.FrameTimeMs / medianFrameTimeMs;
        var stutter = new StutterEvent(
            EventId: Guid.NewGuid().ToString("N")[..12],
            StartQpc: qpc - QpcClock.MicrosecondsToQpc(frame.FrameTimeMs * 1000.0),
            EndQpc: qpc,
            TimestampUtc: DateTimeOffset.UtcNow,
            FrameTimeMs: frame.FrameTimeMs,
            BaselineFrameTimeMs: medianFrameTimeMs,
            SeverityRatio: ratio,
            ProcessId: frame.ProcessId,
            ProcessName: frame.ProcessName,
            PrimaryCpuIndex: 0,
            CorrelatedDrivers: recentDrivers ?? [],
            HardPageFaultsInWindow: 0,
            DiskIoMsInWindow: 0,
            WakeupMaxUsInWindow: 0,
            Summary: $"Frame spike {frame.FrameTimeMs:F1} ms (median {medianFrameTimeMs:F1} ms, {ratio:F1}x) in {frame.ProcessName}");

        AddStutterEvent(stutter);

        if (_isArmed)
        {
            BeginPostTriggerCapture(
                reason: $"Frame-time spike ({frame.FrameTimeMs:F1} ms vs median {medianFrameTimeMs:F1} ms)",
                triggerQpc: qpc,
                frameTimeMs: frame.FrameTimeMs,
                medianFrameMs: medianFrameTimeMs,
                dpcUs: null,
                driverName: recentDrivers is { Count: > 0 } ? recentDrivers[0] : null,
                notes: stutter.Summary);
        }
    }

    /// <summary>
    /// Starts an asynchronous 10s pre + 5s post flight recorder capture immediately (manual trigger).
    /// </summary>
    public BlackBoxTriggerInfo TriggerManual(string? notes = null)
    {
        long nowQpc = QpcClock.GetTimestamp();
        return BeginPostTriggerCapture(
            reason: "Manual trigger",
            triggerQpc: nowQpc,
            frameTimeMs: null,
            medianFrameMs: null,
            dpcUs: null,
            driverName: null,
            notes: notes,
            bypassCooldown: true);
    }

    /// <summary>
    /// Builds a FlightRecorderBundle immediately and persists it asynchronously to disk.
    /// Used by IPC CaptureFlightRecorderAsync.
    /// </summary>
    public async Task<FlightRecorderBundle> CaptureBundleNowAsync(
        SessionSnapshot snapshot,
        string? notes = null,
        CancellationToken ct = default)
    {
        FlightRecorderBundle bundle = BuildBundle(snapshot, notes);
        string outputPath = BuildOutputPath(bundle.BundleId);
        await PersistBundleAsync(bundle, outputPath, ct).ConfigureAwait(false);
        return bundle;
    }

    public IReadOnlyList<StutterEvent> GetRecentStutters()
    {
        lock (_sync)
        {
            return _recentStutters.ToArray();
        }
    }

    public IReadOnlyList<BlackBoxTriggerInfo> GetCompletedTriggers()
    {
        lock (_sync)
        {
            return _completedTriggers.ToArray();
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _preWriteIndex = 0;
            _preCount = 0;
            _recentStutters.Clear();
        }
    }

    private void AddStutterEvent(StutterEvent stutter)
    {
        lock (_sync)
        {
            if (_recentStutters.Count >= MaxRecentStutters)
            {
                _recentStutters.Dequeue();
            }
            _recentStutters.Enqueue(stutter);
        }
    }

    private BlackBoxTriggerInfo BeginPostTriggerCapture(
        string reason,
        long triggerQpc,
        double? frameTimeMs,
        double? medianFrameMs,
        double? dpcUs,
        string? driverName,
        string? notes,
        bool bypassCooldown = false)
    {
        ActiveCapture capture;
        lock (_sync)
        {
            if (!bypassCooldown && (_activeCapture != null || triggerQpc - _lastAutoTriggerQpc < _cooldownQpc))
            {
                return new BlackBoxTriggerInfo(
                    TriggerId: "skipped",
                    Reason: reason,
                    TriggerQpc: triggerQpc,
                    TriggerUtc: DateTimeOffset.UtcNow,
                    FrameTimeMs: frameTimeMs,
                    MedianFrameTimeMs: medianFrameMs,
                    DpcDurationUs: dpcUs,
                    DriverName: driverName,
                    OutputPath: null);
            }

            _lastAutoTriggerQpc = triggerQpc;
            long preWindowStartQpc = triggerQpc - QpcClock.MicrosecondsToQpc(PreTriggerWindowSeconds * 1_000_000.0);
            List<RawKernelSample> preSlice = ExtractPreTriggerSliceLocked(preWindowStartQpc);

            string triggerId = $"bb_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
            capture = new ActiveCapture(
                TriggerId: triggerId,
                Reason: reason,
                TriggerQpc: triggerQpc,
                TriggerUtc: DateTimeOffset.UtcNow,
                FrameTimeMs: frameTimeMs,
                MedianFrameTimeMs: medianFrameMs,
                DpcDurationUs: dpcUs,
                DriverName: driverName,
                Notes: notes,
                PreSamples: preSlice);

            _activeCapture = capture;
        }

        // Schedule 5-second post-trigger completion asynchronously without blocking hot path.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(PostTriggerWindowSeconds)).ConfigureAwait(false);
                await FinalizeActiveCaptureAsync(capture).ConfigureAwait(false);
            }
            catch
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_activeCapture, capture))
                    {
                        _activeCapture = null;
                    }
                }
            }
        });

        return new BlackBoxTriggerInfo(
            TriggerId: capture.TriggerId,
            Reason: capture.Reason,
            TriggerQpc: capture.TriggerQpc,
            TriggerUtc: capture.TriggerUtc,
            FrameTimeMs: capture.FrameTimeMs,
            MedianFrameTimeMs: capture.MedianFrameTimeMs,
            DpcDurationUs: capture.DpcDurationUs,
            DriverName: capture.DriverName,
            OutputPath: BuildOutputPath(capture.TriggerId));
    }

    private async Task FinalizeActiveCaptureAsync(ActiveCapture capture)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_activeCapture, capture))
            {
                _activeCapture = null;
            }
        }

        SessionSnapshot? snapshot = _snapshotProvider?.Invoke();
        if (snapshot == null)
        {
            return;
        }

        string combinedNotes =
            $"Trigger: {capture.Reason} | PreSamples(10s): {capture.PreSamples.Count} | PostSamples(5s): {capture.PostSamples.Count}" +
            (string.IsNullOrWhiteSpace(capture.Notes) ? string.Empty : $" | {capture.Notes}");

        FlightRecorderBundle bundle = BuildBundle(snapshot, combinedNotes, capture.TriggerId);
        string outputPath = BuildOutputPath(capture.TriggerId);
        await PersistBundleAsync(bundle, outputPath, CancellationToken.None).ConfigureAwait(false);

        var info = new BlackBoxTriggerInfo(
            TriggerId: capture.TriggerId,
            Reason: capture.Reason,
            TriggerQpc: capture.TriggerQpc,
            TriggerUtc: capture.TriggerUtc,
            FrameTimeMs: capture.FrameTimeMs,
            MedianFrameTimeMs: capture.MedianFrameTimeMs,
            DpcDurationUs: capture.DpcDurationUs,
            DriverName: capture.DriverName,
            OutputPath: outputPath);

        lock (_sync)
        {
            _completedTriggers.Add(info);
        }

        BundleWritten?.Invoke(info);
    }

    private List<RawKernelSample> ExtractPreTriggerSliceLocked(long minQpc)
    {
        var result = new List<RawKernelSample>(Math.Min(_preCount, 4096));
        int start = (_preWriteIndex - _preCount + MaxPreTriggerSamples) & (MaxPreTriggerSamples - 1);
        for (int i = 0; i < _preCount; i++)
        {
            RawKernelSample s = _preRing[(start + i) & (MaxPreTriggerSamples - 1)];
            if (s.EndQpc >= minQpc || s.StartQpc >= minQpc)
            {
                result.Add(s);
            }
        }
        return result;
    }

    private FlightRecorderBundle BuildBundle(SessionSnapshot snapshot, string? notes, string? bundleId = null)
    {
        int logicalCount = Environment.ProcessorCount;
        var fallbackTopology = new CpuTopologySnapshot(
            CpuName: Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "x64 Processor",
            Vendor: "Unknown",
            ArchitectureClass: CpuArchitectureClass.UniformSmp,
            PhysicalCoreCount: Math.Max(1, logicalCount / 2),
            LogicalProcessorCount: logicalCount,
            NumaNodeCount: 1,
            CcdCount: 1,
            HasHybridCores: false,
            HasAsymmetric3DVCache: false,
            RecommendedGameCpuIndices: [],
            RecommendedIrqCpuIndices: [],
            RecommendedBackgroundCpuIndices: [],
            LogicalCpus: []);

        return new FlightRecorderBundle(
            BundleId: bundleId ?? $"bb_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}",
            SchemaVersion: "1.0.0",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            MachineName: Environment.MachineName,
            OsVersion: Environment.OSVersion.VersionString,
            CpuTopology: fallbackTopology,
            Snapshot: snapshot,
            StutterEvents: GetRecentStutters(),
            Findings: [],
            AppliedTweaks: [],
            Notes: notes);
    }

    private string BuildOutputPath(string bundleId) =>
        Path.Combine(_bundlesDirectory, $"{bundleId}.json");

    private static async Task PersistBundleAsync(FlightRecorderBundle bundle, string outputPath, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = outputPath + ".tmp";
        await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(fs, bundle, JsonOptions, ct).ConfigureAwait(false);
        }

        File.Move(tempPath, outputPath, overwrite: true);
    }

    public void Dispose()
    {
        _disposed = true;
        _isArmed = false;
    }

    private sealed class ActiveCapture(
        string TriggerId,
        string Reason,
        long TriggerQpc,
        DateTimeOffset TriggerUtc,
        double? FrameTimeMs,
        double? MedianFrameTimeMs,
        double? DpcDurationUs,
        string? DriverName,
        string? Notes,
        List<RawKernelSample> PreSamples)
    {
        public string TriggerId { get; } = TriggerId;
        public string Reason { get; } = Reason;
        public long TriggerQpc { get; } = TriggerQpc;
        public DateTimeOffset TriggerUtc { get; } = TriggerUtc;
        public double? FrameTimeMs { get; } = FrameTimeMs;
        public double? MedianFrameTimeMs { get; } = MedianFrameTimeMs;
        public double? DpcDurationUs { get; } = DpcDurationUs;
        public string? DriverName { get; } = DriverName;
        public string? Notes { get; } = Notes;
        public List<RawKernelSample> PreSamples { get; } = PreSamples;
        public List<RawKernelSample> PostSamples { get; } = new(4096);
    }
}

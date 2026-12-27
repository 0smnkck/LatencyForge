using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;

namespace LatencyForge.UI.Services;

public static class IpcJsonOptions
{
    public static readonly JsonSerializerOptions Default = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
}

internal static class PipeTransport
{
    public static async Task<PipeResponse?> SendAsync(
        string pipeName,
        string command,
        object? payload = null,
        CancellationToken ct = default)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.None,
                HandleInheritability.None);
            await pipe.ConnectAsync(IpcConstants.DefaultPipeConnectTimeoutMs, ct).ConfigureAwait(false);

            string? payloadJson = payload is null
                ? null
                : JsonSerializer.Serialize(payload, IpcJsonOptions.Default);

            var request = new PipeRequest(
                Guid.NewGuid().ToString("N"),
                command,
                payloadJson,
                QpcClock.GetTimestamp());

            byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(request, IpcJsonOptions.Default);
            if (reqBytes.Length > IpcConstants.MaxIpcMessageBytes)
            {
                return null;
            }

            byte[] lenBuf = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, reqBytes.Length);
            await pipe.WriteAsync(lenBuf, ct).ConfigureAwait(false);
            await pipe.WriteAsync(reqBytes, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(IpcConstants.DefaultPipeReadTimeoutMs);

            if (!await ReadExactAsync(pipe, lenBuf, readCts.Token).ConfigureAwait(false))
            {
                return null;
            }

            int respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (respLen <= 0 || respLen > IpcConstants.MaxIpcMessageBytes)
            {
                return null;
            }

            byte[] respBytes = new byte[respLen];
            if (!await ReadExactAsync(pipe, respBytes, readCts.Token).ConfigureAwait(false))
            {
                return null;
            }

            return JsonSerializer.Deserialize<PipeResponse>(respBytes, IpcJsonOptions.Default);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    public static string? LocateSiblingExecutable(string exeName, string siblingProjectName)
    {
        string baseDir = AppContext.BaseDirectory;
        string direct = Path.Combine(baseDir, exeName);
        if (File.Exists(direct))
        {
            return direct;
        }

        // Walk up from bin/(x64/)Release|Debug/net10.0-windows to src/ or solution root
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && dir is not null; i++)
        {
            string[] candidates =
            [
                Path.Combine(dir.FullName, siblingProjectName, "bin", "Release", "net10.0-windows", exeName),
                Path.Combine(dir.FullName, "src", siblingProjectName, "bin", "Release", "net10.0-windows", exeName),
                Path.Combine(dir.FullName, siblingProjectName, "bin", "x64", "Release", "net10.0-windows", exeName),
                Path.Combine(dir.FullName, "src", siblingProjectName, "bin", "x64", "Release", "net10.0-windows", exeName),
                Path.Combine(dir.FullName, siblingProjectName, "bin", "Debug", "net10.0-windows", exeName),
                Path.Combine(dir.FullName, "src", siblingProjectName, "bin", "Debug", "net10.0-windows", exeName),
                Path.Combine(dir.FullName, siblingProjectName, "bin", "x64", "Debug", "net10.0-windows", exeName),
                Path.Combine(dir.FullName, "src", siblingProjectName, "bin", "x64", "Debug", "net10.0-windows", exeName)
            ];

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            dir = dir.Parent;
        }

        return null;
    }

    public static bool TryLaunchElevated(string exePath, string arguments, out string? error)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
            };
            Process.Start(psi);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static async Task<string?> RunReadOnlyCliAsync(string exePath, string arguments, CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            string stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout : null;
        }
        catch
        {
            return null;
        }
    }
}

public sealed class CollectorIpcClient : ICollectorClient, IDisposable
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private readonly object _shmLock = new();

    public bool IsConnected { get; private set; }
    public bool IsFlightRecorderArmed { get; private set; }
    public bool LastCaptureSucceeded { get; private set; }
    public string LastStatusMessage { get; private set; } = "Toplayıcı bağlı değil (Çevrimdışı)";

    public static CollectorSelfHealth OfflineHealth() => new(
        IsRunning: false,
        IsElevated: false,
        PresentMonConnected: false,
        EtwSessionActive: false,
        EventsProcessedTotal: 0,
        EventsDroppedTotal: 0,
        RingBufferUtilizationPercent: 0,
        CollectorCpuPercent: 0,
        CollectorWorkingSetMb: 0,
        UptimeSeconds: 0,
        LastHeartbeatQpc: 0,
        ActiveWarnings: new[] { "Toplayıcı servisi çalışmıyor. Canlı ETW verisi için 'Yönetici Toplayıcıyı Başlat' butonunu kullanın." });

    public static SessionSnapshot OfflineSnapshot() => new(
        SessionId: "offline",
        CapturedAtUtc: DateTimeOffset.UtcNow,
        CapturedAtQpc: QpcClock.GetTimestamp(),
        DurationSeconds: 0,
        TargetProcessId: null,
        TargetProcessName: null,
        FrameMetrics: null,
        DriverStats: Array.Empty<DriverLatencyStats>(),
        CpuStats: Array.Empty<CpuLatencyStats>(),
        WakeupStats: null,
        RecentStutters: Array.Empty<StutterEvent>(),
        LatestGpuSample: null,
        RecentIncidents: Array.Empty<EventLogIncident>(),
        Health: OfflineHealth());

    public bool TryLaunchElevatedCollector(string arguments, out string? error)
    {
        string? exe = PipeTransport.LocateSiblingExecutable("LatencyForge.Collector.exe", "LatencyForge.Collector");
        if (exe is null)
        {
            error = "LatencyForge.Collector.exe bulunamadı. Önce çözümü derleyin.";
            return false;
        }

        return PipeTransport.TryLaunchElevated(exe, arguments, out error);
    }

    public SessionSnapshot? TryReadSharedMemorySnapshot()
    {
        lock (_shmLock)
        {
            try
            {
                if (_mmf is null || _accessor is null)
                {
                    if (!TryOpenShm(IpcConstants.GlobalTelemetryShmName) &&
                        !TryOpenShm(IpcConstants.LocalTelemetryShmName))
                    {
                        return null;
                    }
                }

                if (_accessor is null)
                {
                    return null;
                }

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    _accessor.Read(0, out SharedTelemetryHeader headerBefore);
                    if (headerBefore.Magic != SharedTelemetryHeader.MagicValue ||
                        (headerBefore.WriteSequence & 1) != 0 ||
                        headerBefore.PayloadLength == 0 ||
                        headerBefore.PayloadLength > IpcConstants.DefaultTelemetryShmBytes - SharedTelemetryHeader.ExpectedByteSize)
                    {
                        continue;
                    }

                    byte[] payload = new byte[headerBefore.PayloadLength];
                    _accessor.ReadArray(headerBefore.PayloadOffset, payload, 0, payload.Length);

                    _accessor.Read(0, out SharedTelemetryHeader headerAfter);
                    if (headerBefore.WriteSequence != headerAfter.WriteSequence)
                    {
                        continue;
                    }

                    var snapshot = JsonSerializer.Deserialize<SessionSnapshot>(payload, IpcJsonOptions.Default);
                    if (snapshot is not null)
                    {
                        IsConnected = true;
                        IsFlightRecorderArmed = (headerBefore.Flags & 4u) != 0;
                        LastStatusMessage = IsFlightRecorderArmed
                            ? "Paylaşılan Bellek (SHM) canlı — Oyun Kayıt Modu Aktif"
                            : "Paylaşılan Bellek (SHM) canlı akış aktif";
                        return snapshot;
                    }
                }
            }
            catch
            {
                ResetShm();
            }

            return null;
        }
    }

    private bool TryOpenShm(string name)
    {
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            _accessor = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            return true;
        }
        catch
        {
            ResetShm();
            return false;
        }
    }

    private void ResetShm()
    {
        _accessor?.Dispose();
        _accessor = null;
        _mmf?.Dispose();
        _mmf = null;
    }

    public async Task<bool> WaitUntilConnectedAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "GetHealth", null, ct).ConfigureAwait(false);
            if (resp is { Success: true })
            {
                IsConnected = true;
                LastStatusMessage = "Toplayıcı IPC bağlı";
                return true;
            }

            try
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return false;
    }

    public async Task<CollectorSelfHealth> GetHealthAsync(CancellationToken ct = default)
    {
        var shmSnapshot = TryReadSharedMemorySnapshot();
        if (shmSnapshot is not null)
        {
            return shmSnapshot.Health;
        }

        var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "GetHealth", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var health = JsonSerializer.Deserialize<CollectorSelfHealth>(resp.PayloadJson, IpcJsonOptions.Default);
            if (health is not null)
            {
                IsConnected = true;
                LastStatusMessage = "Toplayıcı IPC bağlı";
                return health;
            }
        }

        IsConnected = false;
        LastStatusMessage = "Toplayıcı bağlı değil (Çevrimdışı)";
        return OfflineHealth();
    }

    public async Task<SessionSnapshot> GetLiveSnapshotAsync(CancellationToken ct = default)
    {
        var shmSnapshot = TryReadSharedMemorySnapshot();
        if (shmSnapshot is not null)
        {
            return shmSnapshot;
        }

        var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "GetSnapshot", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var snapshot = JsonSerializer.Deserialize<SessionSnapshot>(resp.PayloadJson, IpcJsonOptions.Default);
            if (snapshot is not null)
            {
                IsConnected = true;
                LastStatusMessage = "Toplayıcı IPC canlı";
                return snapshot;
            }
        }

        IsConnected = false;
        LastStatusMessage = "Toplayıcı bağlı değil (Çevrimdışı)";
        return OfflineSnapshot();
    }

    public async Task StartSessionAsync(uint? targetProcessId = null, string? targetProcessName = null, CancellationToken ct = default)
    {
        var payload = new { TargetProcessId = targetProcessId, TargetProcessName = targetProcessName };
        var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "Start", payload, ct).ConfigureAwait(false);
        IsConnected = resp?.Success == true;
        LastStatusMessage = IsConnected ? "ETW kayıt oturumu başlatıldı" : (resp?.ErrorMessage ?? "Toplayıcıya ulaşılamadı");
    }

    public async Task<SessionSnapshot> StopSessionAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "Stop", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var snapshot = JsonSerializer.Deserialize<SessionSnapshot>(resp.PayloadJson, IpcJsonOptions.Default);
            if (snapshot is not null)
            {
                LastStatusMessage = "Kayıt durduruldu";
                return snapshot;
            }
        }

        LastStatusMessage = resp?.ErrorMessage ?? "Toplayıcıya ulaşılamadı";
        return OfflineSnapshot();
    }

    public async Task<(bool Success, bool EtwActive, string Message)> ArmFlightRecorderAsync(
        double? dpcThresholdUs = null,
        CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(
            IpcConstants.CollectorPipeName,
            "ArmFlightRecorder",
            new { dpcThresholdUs },
            ct).ConfigureAwait(false);

        if (resp is { Success: true, PayloadJson: not null })
        {
            IsConnected = true;
            try
            {
                using var doc = JsonDocument.Parse(resp.PayloadJson);
                bool armed = doc.RootElement.TryGetProperty("armed", out var a) && a.GetBoolean();
                bool etwActive = doc.RootElement.TryGetProperty("etwActive", out var e) && e.GetBoolean();
                IsFlightRecorderArmed = armed;
                LastStatusMessage = armed && etwActive
                    ? "Kara Kutu (Flight Recorder) kuruldu ve ETW aktif."
                    : "Kara Kutu kuruldu ancak ETW oturumu aktif değil (yönetici yetkisi gerekir).";
                return (armed, etwActive, LastStatusMessage);
            }
            catch
            {
                IsFlightRecorderArmed = true;
                return (true, false, "Kara Kutu yanıtı ayrıştırılamadı.");
            }
        }

        LastStatusMessage = resp?.ErrorMessage ?? "Toplayıcıya ulaşılamadı.";
        return (false, false, LastStatusMessage);
    }

    public async Task<bool> DisarmFlightRecorderAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "DisarmFlightRecorder", null, ct).ConfigureAwait(false);
        if (resp is { Success: true })
        {
            IsFlightRecorderArmed = false;
            LastStatusMessage = "Kara Kutu devre dışı bırakıldı.";
            return true;
        }

        return false;
    }

    public async Task<bool> GetFlightRecorderStatusAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "GetFlightRecorderStatus", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            IsConnected = true;
            try
            {
                using var doc = JsonDocument.Parse(resp.PayloadJson);
                bool armed = doc.RootElement.TryGetProperty("isArmed", out var a) && a.GetBoolean();
                IsFlightRecorderArmed = armed;
                return armed;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    public async Task<bool> ShutdownCollectorAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "Shutdown", null, ct).ConfigureAwait(false);
        lock (_shmLock)
        {
            ResetShm();
        }
        IsConnected = false;
        IsFlightRecorderArmed = false;
        LastStatusMessage = resp is { Success: true }
            ? "Toplayıcı güvenli biçimde kapatıldı."
            : "Toplayıcı zaten kapalı veya ulaşılamadı.";
        return resp is { Success: true };
    }

    public async Task<FlightRecorderBundle> CaptureFlightRecorderAsync(string? notes = null, CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "TriggerBlackBox", new { Notes = notes }, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var bundle = JsonSerializer.Deserialize<FlightRecorderBundle>(resp.PayloadJson, IpcJsonOptions.Default);
            if (bundle is not null)
            {
                LastCaptureSucceeded = true;
                LastStatusMessage = $"Kara Kutu paketi yakalandı ({bundle.BundleId})";
                return bundle;
            }
        }

        LastCaptureSucceeded = false;
        LastStatusMessage = resp?.ErrorMessage ?? "Kara Kutu tetiklenemedi (Toplayıcı çevrimdışı)";
        return new FlightRecorderBundle(
            BundleId: $"offline-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}",
            SchemaVersion: "1.0",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            MachineName: Environment.MachineName,
            OsVersion: Environment.OSVersion.VersionString,
            CpuTopology: BrokerIpcClient.CreateFallbackTopology(),
            Snapshot: OfflineSnapshot(),
            StutterEvents: Array.Empty<StutterEvent>(),
            Findings: Array.Empty<RootCauseFinding>(),
            AppliedTweaks: Array.Empty<OptimizerTweakState>(),
            Notes: notes ?? "Çevrimdışı anlık görüntü");
    }

    public async Task ResetCountersAsync(CancellationToken ct = default)
    {
        await PipeTransport.SendAsync(IpcConstants.CollectorPipeName, "ResetCounters", null, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_shmLock)
        {
            ResetShm();
        }
    }
}

public sealed class BrokerIpcClient : IBrokerClient
{
    public bool IsConnected { get; private set; }
    public string LastStatusMessage { get; private set; } = "Broker bağlı değil (Salt-okunur mod)";

    public bool TryLaunchElevatedBroker(string arguments, out string? error)
    {
        string? exe = PipeTransport.LocateSiblingExecutable("LatencyForge.Broker.exe", "LatencyForge.Broker");
        if (exe is null)
        {
            error = "LatencyForge.Broker.exe bulunamadı. Önce çözümü derleyin.";
            return false;
        }

        return PipeTransport.TryLaunchElevated(exe, arguments, out error);
    }

    public async Task<bool> WaitUntilConnectedAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (await PingAsync(ct).ConfigureAwait(false))
            {
                return true;
            }

            try
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return false;
    }

    public async Task<bool> ShutdownBrokerAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "Shutdown", null, ct).ConfigureAwait(false);
        IsConnected = false;
        LastStatusMessage = resp is { Success: true }
            ? "Broker güvenli biçimde kapatıldı."
            : "Broker zaten kapalı.";
        return resp is { Success: true };
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "Ping", null, ct).ConfigureAwait(false);
        IsConnected = resp?.Success == true;
        LastStatusMessage = IsConnected ? "Broker (Yönetici IPC) bağlı" : "Broker çevrimdışı (Salt-okunur CLI modu)";
        return IsConnected;
    }

    public async Task<CpuTopologySnapshot> GetTopologyAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "GetTopology", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var topo = JsonSerializer.Deserialize<CpuTopologySnapshot>(resp.PayloadJson, IpcJsonOptions.Default);
            if (topo is not null)
            {
                IsConnected = true;
                return topo;
            }
        }

        // Read-only CLI fallback (--dump-topology)
        string? brokerExe = PipeTransport.LocateSiblingExecutable("LatencyForge.Broker.exe", "LatencyForge.Broker");
        if (brokerExe is not null)
        {
            string? json = await PipeTransport.RunReadOnlyCliAsync(brokerExe, "--dump-topology", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var topo = JsonSerializer.Deserialize<CpuTopologySnapshot>(json, IpcJsonOptions.Default);
                    if (topo is not null)
                    {
                        LastStatusMessage = "Topoloji salt-okunur CLI ile yüklendi";
                        return topo;
                    }
                }
                catch
                {
                    // Fallback below
                }
            }
        }

        return CreateFallbackTopology();
    }

    public async Task<IReadOnlyList<PciDeviceIrqInfo>> ListPciDevicesAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "ListPciDevices", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var list = JsonSerializer.Deserialize<List<PciDeviceIrqInfo>>(resp.PayloadJson, IpcJsonOptions.Default);
            if (list is not null)
            {
                IsConnected = true;
                return list;
            }
        }

        // Read-only CLI fallback (--dump-pci)
        string? brokerExe = PipeTransport.LocateSiblingExecutable("LatencyForge.Broker.exe", "LatencyForge.Broker");
        if (brokerExe is not null)
        {
            string? json = await PipeTransport.RunReadOnlyCliAsync(brokerExe, "--dump-pci", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var list = JsonSerializer.Deserialize<List<PciDeviceIrqInfo>>(json, IpcJsonOptions.Default);
                    if (list is not null)
                    {
                        return list;
                    }
                }
                catch
                {
                    // Fallback empty
                }
            }
        }

        return Array.Empty<PciDeviceIrqInfo>();
    }

    public async Task<IReadOnlyList<DriverToPciCandidate>> ResolveDriverToPciAsync(string driverImageName, CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(
            IpcConstants.BrokerPipeName,
            "ResolveDriverToPci",
            new { DriverImageName = driverImageName },
            ct).ConfigureAwait(false);

        if (resp is { Success: true, PayloadJson: not null })
        {
            var list = JsonSerializer.Deserialize<List<DriverToPciCandidate>>(resp.PayloadJson, IpcJsonOptions.Default);
            if (list is not null)
            {
                return list;
            }
        }

        return Array.Empty<DriverToPciCandidate>();
    }

    public Task<RollbackTransaction> ApplyInterruptPolicyAsync(InterruptPolicyUpdateRequest request, CancellationToken ct = default)
        => ApplyInterruptPolicyAsync(request, expertModeConfirmed: false, allowGuardrailOverride: false, ct);

    public async Task<RollbackTransaction> ApplyInterruptPolicyAsync(
        InterruptPolicyUpdateRequest request,
        bool expertModeConfirmed,
        bool allowGuardrailOverride = false,
        CancellationToken ct = default)
    {
        var payload = new
        {
            deviceInstanceId = request.DeviceInstanceId,
            enableMsi = request.EnableMsi,
            msiMessageLimit = request.MsiMessageLimit,
            targetCpuIndices = request.TargetCpuIndices,
            devicePriority = request.DevicePriority,
            createRollbackEntry = request.CreateRollbackEntry,
            expertModeConfirmed,
            allowGuardrailOverride
        };

        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "ApplyInterruptPolicy", payload, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var tx = JsonSerializer.Deserialize<RollbackTransaction>(resp.PayloadJson, IpcJsonOptions.Default);
            if (tx is not null)
            {
                return tx;
            }
        }

        throw new InvalidOperationException(resp?.ErrorMessage ?? "Broker servisi çalışmıyor. Değişiklik uygulamak için yönetici Broker'ı başlatın.");
    }

    public async Task<IReadOnlyList<PowerPlanSettingState>> GetPowerPlanSettingsAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "GetPowerPlanSettings", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var list = JsonSerializer.Deserialize<List<PowerPlanSettingState>>(resp.PayloadJson, IpcJsonOptions.Default);
            if (list is not null)
            {
                IsConnected = true;
                return list;
            }
        }

        string? brokerExe = PipeTransport.LocateSiblingExecutable("LatencyForge.Broker.exe", "LatencyForge.Broker");
        if (brokerExe is not null)
        {
            string? json = await PipeTransport.RunReadOnlyCliAsync(brokerExe, "--dump-power", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var list = JsonSerializer.Deserialize<List<PowerPlanSettingState>>(json, IpcJsonOptions.Default);
                    if (list is not null)
                    {
                        return list;
                    }
                }
                catch
                {
                    // Fallback empty
                }
            }
        }

        return Array.Empty<PowerPlanSettingState>();
    }

    public async Task<IReadOnlyList<DriverAgeReport>> InspectDriverAgesAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "InspectDriverAges", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var list = JsonSerializer.Deserialize<List<DriverAgeReport>>(resp.PayloadJson, IpcJsonOptions.Default);
            if (list is not null)
            {
                IsConnected = true;
                return list;
            }
        }

        string? brokerExe = PipeTransport.LocateSiblingExecutable("LatencyForge.Broker.exe", "LatencyForge.Broker");
        if (brokerExe is not null)
        {
            string? json = await PipeTransport.RunReadOnlyCliAsync(brokerExe, "--dump-drivers", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var list = JsonSerializer.Deserialize<List<DriverAgeReport>>(json, IpcJsonOptions.Default);
                    if (list is not null)
                    {
                        return list;
                    }
                }
                catch
                {
                    // Fallback empty
                }
            }
        }

        return Array.Empty<DriverAgeReport>();
    }

    public async Task<IReadOnlyList<PreFlightCheckItem>> RunPreFlightChecksAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "RunPreFlightChecks", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var list = JsonSerializer.Deserialize<List<PreFlightCheckItem>>(resp.PayloadJson, IpcJsonOptions.Default);
            if (list is not null)
            {
                IsConnected = true;
                return list;
            }
        }

        string? brokerExe = PipeTransport.LocateSiblingExecutable("LatencyForge.Broker.exe", "LatencyForge.Broker");
        if (brokerExe is not null)
        {
            string? json = await PipeTransport.RunReadOnlyCliAsync(brokerExe, "--dump-preflight", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var list = JsonSerializer.Deserialize<List<PreFlightCheckItem>>(json, IpcJsonOptions.Default);
                    if (list is not null)
                    {
                        return list;
                    }
                }
                catch
                {
                    // Fallback empty
                }
            }
        }

        return Array.Empty<PreFlightCheckItem>();
    }

    public async Task<IReadOnlyList<ProcessInfoDto>> ListProcessesAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "ListProcesses", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var list = JsonSerializer.Deserialize<List<ProcessInfoDto>>(resp.PayloadJson, IpcJsonOptions.Default);
            if (list is not null)
            {
                return list;
            }
        }

        // Safe read-only local fallback using System.Diagnostics.Process (no privileged handles)
        return await Task.Run(EnumerateProcessesReadOnly, ct).ConfigureAwait(false);
    }

    public async Task ApplyProcessRuleAsync(ProcessRule rule, CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "ApplyProcessRule", rule, ct).ConfigureAwait(false);
        if (resp is null || !resp.Success)
        {
            throw new InvalidOperationException(resp?.ErrorMessage ?? "Kural yerel olarak kaydedildi ancak canlı uygulama için yönetici Broker gerekiyor.");
        }
    }

    public async Task<IReadOnlyList<OptimizerTweakState>> ListOptimizerTweaksAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "ListOptimizerTweaks", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var list = JsonSerializer.Deserialize<List<OptimizerTweakState>>(resp.PayloadJson, IpcJsonOptions.Default);
            if (list is not null)
            {
                return list;
            }
        }

        string? brokerExe = PipeTransport.LocateSiblingExecutable("LatencyForge.Broker.exe", "LatencyForge.Broker");
        if (brokerExe is not null)
        {
            string? json = await PipeTransport.RunReadOnlyCliAsync(brokerExe, "--dump-tweaks", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var list = JsonSerializer.Deserialize<List<OptimizerTweakState>>(json, IpcJsonOptions.Default);
                    if (list is not null)
                    {
                        return list;
                    }
                }
                catch
                {
                    // Fallback below
                }
            }
        }

        return Array.Empty<OptimizerTweakState>();
    }

    public async Task<RollbackTransaction> ApplyOptimizerTweakAsync(string tweakId, bool enable, CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(
            IpcConstants.BrokerPipeName,
            "ApplyOptimizerTweak",
            new { TweakId = tweakId, Enable = enable },
            ct).ConfigureAwait(false);

        if (resp is { Success: true, PayloadJson: not null })
        {
            var tx = JsonSerializer.Deserialize<RollbackTransaction>(resp.PayloadJson, IpcJsonOptions.Default);
            if (tx is not null)
            {
                return tx;
            }
        }

        throw new InvalidOperationException(resp?.ErrorMessage ?? "Broker servisi bağlı değil. Optimizasyon uygulamak için yönetici Broker'ı başlatın.");
    }

    public async Task<IReadOnlyList<RollbackTransaction>> ListRollbackTransactionsAsync(CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(IpcConstants.BrokerPipeName, "ListRollbackTransactions", null, ct).ConfigureAwait(false);
        if (resp is { Success: true, PayloadJson: not null })
        {
            var list = JsonSerializer.Deserialize<List<RollbackTransaction>>(resp.PayloadJson, IpcJsonOptions.Default);
            if (list is not null)
            {
                return list;
            }
        }

        // Read-only fallback directly from WAL directory if present
        return await Task.Run(ReadLocalRollbackTransactions, ct).ConfigureAwait(false);
    }

    public async Task<RollbackTransaction> RollbackTransactionAsync(string transactionId, CancellationToken ct = default)
    {
        var resp = await PipeTransport.SendAsync(
            IpcConstants.BrokerPipeName,
            "RollbackTransaction",
            new { TransactionId = transactionId },
            ct).ConfigureAwait(false);

        if (resp is { Success: true, PayloadJson: not null })
        {
            var tx = JsonSerializer.Deserialize<RollbackTransaction>(resp.PayloadJson, IpcJsonOptions.Default);
            if (tx is not null)
            {
                return tx;
            }
        }

        throw new InvalidOperationException(resp?.ErrorMessage ?? "Geri alma işlemi için yönetici Broker gereklidir.");
    }

    public static CpuTopologySnapshot CreateFallbackTopology()
    {
        int logicalCount = Math.Max(1, Environment.ProcessorCount);
        int physicalCount = Math.Max(1, logicalCount / 2);
        var cpus = new List<LogicalCpuInfo>(logicalCount);
        var gameCpus = new List<ushort>();
        var irqCpus = new List<ushort>();
        var bgCpus = new List<ushort>();

        for (ushort i = 0; i < logicalCount; i++)
        {
            ushort coreIdx = (ushort)(i / 2);
            bool isSmt = (i % 2) == 1 && logicalCount > 2;
            ushort primary = (ushort)(coreIdx * 2);

            cpus.Add(new LogicalCpuInfo(
                LogicalIndex: i,
                ProcessorGroup: 0,
                CoreIndex: coreIdx,
                NumaNode: 0,
                CcdIndex: 0,
                L3CacheId: 0,
                EfficiencyClass: 0,
                Has3DVCache: false,
                IsSmtSibling: isSmt,
                PrimarySiblingIndex: primary,
                BaseClockMHz: 0,
                MaxClockMHz: 0));

            if (i == 0 || i == 2)
            {
                irqCpus.Add(i);
            }
            else if (i >= logicalCount - 2)
            {
                bgCpus.Add(i);
            }
            else
            {
                gameCpus.Add(i);
            }
        }

        return new CpuTopologySnapshot(
            CpuName: $"{logicalCount} Mantıksal İşlemci (Yerel Özet)",
            Vendor: RuntimeInformation.ProcessArchitecture.ToString(),
            ArchitectureClass: CpuArchitectureClass.UniformSmp,
            PhysicalCoreCount: physicalCount,
            LogicalProcessorCount: logicalCount,
            NumaNodeCount: 1,
            CcdCount: 1,
            HasHybridCores: false,
            HasAsymmetric3DVCache: false,
            RecommendedGameCpuIndices: gameCpus,
            RecommendedIrqCpuIndices: irqCpus,
            RecommendedBackgroundCpuIndices: bgCpus,
            LogicalCpus: cpus);
    }

    private static readonly string[] ProtectedNames =
    [
        "vgk", "vgc", "valorant", "league of legends", "easyanticheat", "eac",
        "beservice", "battleye", "faceit", "ricochet",
        "system", "idle", "csrss", "lsass", "smss", "wininit", "services", "dwm", "audiodg", "winlogon"
    ];

    private static IReadOnlyList<ProcessInfoDto> EnumerateProcessesReadOnly()
    {
        var result = new List<ProcessInfoDto>();
        try
        {
            foreach (var proc in Process.GetProcesses().OrderByDescending(p => SafeWorkingSet(p)).Take(60))
            {
                try
                {
                    string name = proc.ProcessName;
                    string lower = name.ToLowerInvariant();
                    bool isProtected = ProtectedNames.Any(k => lower.Contains(k, StringComparison.Ordinal));
                    var antiCheat = new AntiCheatAssessment(
                        IsProtected: isProtected,
                        DetectedAntiCheats: isProtected ? new[] { name } : Array.Empty<string>(),
                        AllowedModes: isProtected
                            ? Array.Empty<ProcessScheduleMode>()
                            : new[] { ProcessScheduleMode.CpuSets, ProcessScheduleMode.EcoQoS, ProcessScheduleMode.HardAffinity },
                        BlockedReason: isProtected ? "Sistem / Anti-Cheat korumalı süreç — dokunulmaz." : null,
                        RiskLevel: isProtected ? "Protected" : "Safe");

                    result.Add(new ProcessInfoDto(
                        ProcessId: (uint)proc.Id,
                        ProcessName: name + ".exe",
                        ExecutablePath: null,
                        SessionId: proc.SessionId,
                        IsElevated: false,
                        IsSystemProcess: proc.SessionId == 0,
                        CurrentScheduleMode: null,
                        AssignedCpuIndices: Array.Empty<ushort>(),
                        EcoQoSEnabled: false,
                        WorkingSetMb: Math.Round(SafeWorkingSet(proc) / (1024.0 * 1024.0), 1),
                        CpuPercent: 0,
                        AntiCheat: antiCheat));
                }
                catch
                {
                    // Skip inaccessible processes without touching handles
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore enumeration failure
        }

        return result;
    }

    private static long SafeWorkingSet(Process p)
    {
        try { return p.WorkingSet64; } catch { return 0; }
    }

    private static IReadOnlyList<RollbackTransaction> ReadLocalRollbackTransactions()
    {
        var list = new List<RollbackTransaction>();
        try
        {
            string dir = IpcConstants.DefaultRollbackDirectory;
            if (!Directory.Exists(dir))
            {
                return list;
            }

            foreach (string file in Directory.EnumerateFiles(dir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc))
            {
                try
                {
                    string json = File.ReadAllText(file);
                    var tx = JsonSerializer.Deserialize<RollbackTransaction>(json, IpcJsonOptions.Default);
                    if (tx is not null)
                    {
                        list.Add(tx);
                    }
                }
                catch
                {
                    // Skip malformed file
                }
            }
        }
        catch
        {
            // Ignore
        }

        return list;
    }
}

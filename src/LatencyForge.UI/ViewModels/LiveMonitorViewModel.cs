using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using LatencyForge.Core.Models;
using LatencyForge.UI.Services;

namespace LatencyForge.UI.ViewModels;

public sealed class CoreTileViewModel : ObservableObject
{
    private double _maxDpcUs;
    private double _dpcLoadPercent;
    private long _dpcCount;
    private long _hardPageFaults;

    public ushort LogicalIndex { get; }
    public string CpuLabel => $"CPU {LogicalIndex}";
    public string TopologyBadge { get; }
    public string RoleBadge { get; }

    public double MaxDpcUs
    {
        get => _maxDpcUs;
        set
        {
            if (SetProperty(ref _maxDpcUs, value))
            {
                OnPropertyChanged(nameof(DpcDisplay));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public double DpcLoadPercent
    {
        get => _dpcLoadPercent;
        set
        {
            if (SetProperty(ref _dpcLoadPercent, value))
            {
                OnPropertyChanged(nameof(LoadDisplay));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public long DpcCount
    {
        get => _dpcCount;
        set
        {
            if (SetProperty(ref _dpcCount, value))
            {
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public long HardPageFaults
    {
        get => _hardPageFaults;
        set
        {
            if (SetProperty(ref _hardPageFaults, value))
            {
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public string DpcDisplay => $"{MaxDpcUs:F0} µs";
    public string LoadDisplay => $"{DpcLoadPercent:F1}%";
    public string TooltipText =>
        $"CPU {LogicalIndex} ({TopologyBadge} / {RoleBadge})\nMax DPC: {MaxDpcUs:F1} µs | DPC Yükü: {DpcLoadPercent:F1}%\nDPC Sayısı: {DpcCount:N0} | Hard Pagefault: {HardPageFaults:N0}";

    public CoreTileViewModel(LogicalCpuInfo info, CpuTopologySnapshot topology)
    {
        LogicalIndex = info.LogicalIndex;

        string smt = info.IsSmtSibling ? "SMT" : "FİZ";
        string arch = topology.HasHybridCores
            ? (info.EfficiencyClass > 0 ? "P" : "E")
            : (topology.CcdCount > 1 ? $"CCD{info.CcdIndex}" : smt);

        if (info.Has3DVCache)
        {
            arch = "3D";
        }

        TopologyBadge = topology.HasHybridCores ? $"{arch}·{smt}" : (topology.CcdCount > 1 ? $"{arch}·{smt}" : smt);

        RoleBadge = topology.RecommendedIrqCpuIndices.Contains(info.LogicalIndex)
            ? "IRQ"
            : topology.RecommendedBackgroundCpuIndices.Contains(info.LogicalIndex)
                ? "ARKA"
                : "OYUN";
    }
}

public sealed class DriverRowViewModel : ObservableObject
{
    public string DriverName { get; }
    public string ImagePath { get; }
    public double InclusiveDpcUs { get; }
    public double ExclusiveDpcUs { get; }
    public double MaxDpcUs { get; }
    public double MaxIsrUs { get; }
    public double P99DpcUs { get; }
    public long DpcCount { get; }
    public long IsrCount { get; }
    public string PrimaryCpuDisplay { get; }
    public string CpuDetailTooltip { get; }
    public ICommand AssignCpuCommand { get; }

    public DriverRowViewModel(
        DriverLatencyStats stats,
        Action<string> onAssignCpu)
    {
        DriverName = stats.DriverName;
        ImagePath = stats.ImagePath ?? "-";
        InclusiveDpcUs = Math.Round(stats.TotalInclusiveDpcUs ?? stats.TotalDpcUs, 1);
        ExclusiveDpcUs = Math.Round(stats.TotalExclusiveDpcUs ?? stats.TotalDpcUs, 1);
        MaxDpcUs = Math.Round(stats.MaxDpcUs, 1);
        MaxIsrUs = Math.Round(stats.MaxIsrUs, 1);
        P99DpcUs = Math.Round(stats.P99DpcUs, 1);
        DpcCount = stats.DpcCount;
        IsrCount = stats.IsrCount;

        if (stats.PrimaryCpuIndex is null)
        {
            PrimaryCpuDisplay = "—";
            CpuDetailTooltip = "Bu sürücü için çekirdek dağılımı henüz ölçülmedi.";
        }
        else
        {
            PrimaryCpuDisplay = stats.PrimaryCpuSharePercent is { } pct
                ? $"CPU {stats.PrimaryCpuIndex} (%{pct:F0})"
                : $"CPU {stats.PrimaryCpuIndex}";
            string peakText = stats.PeakDpcCpuIndex is { } pk ? $"CPU {pk}" : "—";
            CpuDetailTooltip =
                $"En yoğun CPU: CPU {stats.PrimaryCpuIndex} (%{(stats.PrimaryCpuSharePercent ?? 0):F1})\n" +
                $"Zirve (Max) DPC CPU: {peakText}\n" +
                $"Aktif CPU sayısı: {stats.ActiveCpuCount}";
        }

        AssignCpuCommand = new RelayCommand(() => onAssignCpu(DriverName));
    }
}

public sealed class LiveMonitorViewModel : ObservableObject
{
    private readonly CollectorIpcClient _collectorClient;
    private readonly BrokerIpcClient _brokerClient;
    private readonly TrayService _trayService;
    private readonly Action<string> _onAssignDriverCpu;
    private readonly Action<string> _setStatus;
    private readonly Action<SessionSnapshot, bool>? _onSnapshotUpdated;
    private readonly Action? _onGameModeStoppedInspect;
    private readonly Action? _markExitingToGameMode;

    private double _maxDpcUs;
    private double _maxIsrUs;
    private long _hardPageFaults;
    private double _wakeupLatencyUs;
    private double _collectorCpuPercent;
    private long _eventsLost;
    private bool _presentMonConnected;
    private bool _isRecording;
    private bool _isGameModeActive;
    private bool _isCollectorOnline;
    private string _collectorHealthSummary = "Çevrimdışı — Yönetici Toplayıcı başlatılmadı";
    private string _topologySummary = "Topoloji yükleniyor...";
    private SessionSnapshot _latestSnapshot = CollectorIpcClient.OfflineSnapshot();

    public ObservableCollection<CoreTileViewModel> CpuCores { get; } = new();
    public ObservableCollection<DriverRowViewModel> Drivers { get; } = new();

    public SessionSnapshot LatestSnapshot => _latestSnapshot;

    public double MaxDpcUs { get => _maxDpcUs; set => SetProperty(ref _maxDpcUs, value); }
    public double MaxIsrUs { get => _maxIsrUs; set => SetProperty(ref _maxIsrUs, value); }
    public long HardPageFaults { get => _hardPageFaults; set => SetProperty(ref _hardPageFaults, value); }
    public double WakeupLatencyUs { get => _wakeupLatencyUs; set => SetProperty(ref _wakeupLatencyUs, value); }
    public double CollectorCpuPercent { get => _collectorCpuPercent; set => SetProperty(ref _collectorCpuPercent, value); }
    public long EventsLost { get => _eventsLost; set => SetProperty(ref _eventsLost, value); }

    public bool PresentMonConnected
    {
        get => _presentMonConnected;
        set
        {
            if (SetProperty(ref _presentMonConnected, value))
            {
                OnPropertyChanged(nameof(PresentMonBadgeText));
            }
        }
    }

    public string PresentMonBadgeText => PresentMonConnected ? "PresentMon: Aktif" : "PresentMon: Beklemede";

    public bool IsRecording
    {
        get => _isRecording;
        set
        {
            if (SetProperty(ref _isRecording, value))
            {
                OnPropertyChanged(nameof(RecordButtonText));
            }
        }
    }

    public string RecordButtonText => IsRecording ? "Kaydı Durdur" : "Kaydı Başlat";

    public bool IsGameModeActive
    {
        get => _isGameModeActive;
        set => SetProperty(ref _isGameModeActive, value);
    }

    public bool IsCollectorOnline
    {
        get => _isCollectorOnline;
        set => SetProperty(ref _isCollectorOnline, value);
    }

    public string CollectorHealthSummary
    {
        get => _collectorHealthSummary;
        set => SetProperty(ref _collectorHealthSummary, value);
    }

    public string TopologySummary
    {
        get => _topologySummary;
        set => SetProperty(ref _topologySummary, value);
    }

    public ICommand ToggleRecordingCommand { get; }
    public ICommand GameRecordingModeCommand { get; }
    public ICommand StopGameModeAndInspectCommand { get; }
    public ICommand TriggerBlackBoxCommand { get; }
    public ICommand LaunchCollectorCommand { get; }
    public ICommand ShutdownCollectorCommand { get; }
    public ICommand ResetCountersCommand { get; }

    public LiveMonitorViewModel(
        CollectorIpcClient collectorClient,
        BrokerIpcClient brokerClient,
        TrayService trayService,
        Action<string> onAssignDriverCpu,
        Action<string> setStatus,
        Action<SessionSnapshot, bool>? onSnapshotUpdated = null,
        Action? onGameModeStoppedInspect = null,
        Action? markExitingToGameMode = null)
    {
        _collectorClient = collectorClient;
        _brokerClient = brokerClient;
        _trayService = trayService;
        _onAssignDriverCpu = onAssignDriverCpu;
        _setStatus = setStatus;
        _onSnapshotUpdated = onSnapshotUpdated;
        _onGameModeStoppedInspect = onGameModeStoppedInspect;
        _markExitingToGameMode = markExitingToGameMode;

        ToggleRecordingCommand = new AsyncRelayCommand(ToggleRecordingAsync);
        GameRecordingModeCommand = new AsyncRelayCommand(EnterGameRecordingModeAsync);
        StopGameModeAndInspectCommand = new AsyncRelayCommand(StopGameModeAndInspectAsync);
        TriggerBlackBoxCommand = new AsyncRelayCommand(TriggerBlackBoxAsync);
        LaunchCollectorCommand = new AsyncRelayCommand(LaunchCollectorAsync);
        ShutdownCollectorCommand = new AsyncRelayCommand(ShutdownCollectorAsync);
        ResetCountersCommand = new AsyncRelayCommand(ResetCountersAsync);
    }

    public void ApplyTopology(CpuTopologySnapshot topology)
    {
        CpuCores.Clear();
        foreach (var cpu in topology.LogicalCpus)
        {
            CpuCores.Add(new CoreTileViewModel(cpu, topology));
        }

        string archText = topology.ArchitectureClass switch
        {
            CpuArchitectureClass.DualCcdAsymmetric => "Çift CCD (Asimetrik 3D V-Cache)",
            CpuArchitectureClass.HybridPE => "Hibrit P/E Çekirdek",
            CpuArchitectureClass.SingleCcd => "Tek CCD",
            _ => "Standart SMP"
        };

        TopologySummary = $"{topology.CpuName} • {topology.PhysicalCoreCount} Fiziksel / {topology.LogicalProcessorCount} Mantıksal • {archText}";
    }

    public void UpdateFromSnapshot(SessionSnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        IsCollectorOnline = snapshot.Health.IsRunning;
        IsGameModeActive = snapshot.Health.IsRunning && _collectorClient.IsFlightRecorderArmed;
        if (snapshot.Health.IsRunning)
        {
            IsRecording = snapshot.Health.EtwSessionActive;
        }
        else if (snapshot.SessionId == "offline")
        {
            IsRecording = false;
            IsGameModeActive = false;
        }
        PresentMonConnected = snapshot.Health.PresentMonConnected;
        CollectorCpuPercent = Math.Round(snapshot.Health.CollectorCpuPercent, 2);
        EventsLost = snapshot.Health.EventsDroppedTotal;

        MaxDpcUs = snapshot.DriverStats.Count > 0
            ? Math.Round(snapshot.DriverStats.Max(d => d.MaxDpcUs), 1)
            : 0;
        MaxIsrUs = snapshot.DriverStats.Count > 0
            ? Math.Round(snapshot.DriverStats.Max(d => d.MaxIsrUs), 1)
            : 0;
        HardPageFaults = snapshot.CpuStats.Sum(c => c.HardPageFaultCount);
        WakeupLatencyUs = snapshot.WakeupStats is { } w ? Math.Round(w.P99Us, 1) : 0;

        CollectorHealthSummary = snapshot.Health.IsRunning
            ? $"Aktif • CPU: {CollectorCpuPercent:F2}% • Kayıp Olay: {EventsLost:N0} • Halka: {snapshot.Health.RingBufferUtilizationPercent:F0}%"
            : "Çevrimdışı — Canlı ETW verisi için Yönetici Toplayıcıyı başlatın";

        // Update CPU heatmap tiles
        var cpuLookup = snapshot.CpuStats.ToDictionary(c => c.CpuIndex);
        foreach (var tile in CpuCores)
        {
            if (cpuLookup.TryGetValue(tile.LogicalIndex, out var stat))
            {
                tile.MaxDpcUs = stat.MaxDpcUs;
                tile.DpcLoadPercent = stat.DpcLoadPercent;
                tile.DpcCount = stat.DpcCount;
                tile.HardPageFaults = stat.HardPageFaultCount;
            }
        }

        Drivers.Clear();
        foreach (var drv in snapshot.DriverStats.OrderByDescending(d => d.MaxDpcUs).Take(30))
        {
            Drivers.Add(new DriverRowViewModel(drv, _onAssignDriverCpu));
        }
    }

    public void LoadPreviewState(CpuTopologySnapshot topology)
    {
        ApplyTopology(topology);

        var cpuStats = new List<CpuLatencyStats>();
        for (int i = 0; i < topology.LogicalCpus.Count; i++)
        {
            double maxDpc = i switch
            {
                0 => 482.5,
                2 => 264.0,
                4 => 118.4,
                _ => 42.0 + (i * 9 % 65)
            };
            cpuStats.Add(new CpuLatencyStats(
                CpuIndex: (ushort)i,
                DpcCount: 1200 + i * 180,
                IsrCount: 450 + i * 70,
                TotalDpcUs: maxDpc * 14,
                TotalIsrUs: maxDpc * 2.1,
                MaxDpcUs: maxDpc,
                MaxIsrUs: maxDpc * 0.28,
                HardPageFaultCount: i == 0 ? 4 : 0,
                ContextSwitchCount: 45000,
                DpcLoadPercent: i == 0 ? 4.2 : 0.8 + (i % 4) * 0.3));
        }

        var drivers = new List<DriverLatencyStats>
        {
            new("nvlddmkm.sys", 0, @"C:\Windows\System32\DriverStore\nvlddmkm.sys", 18420, 4210, 400450, 48200, 482.5, 96.4, 185.0, 310.2, 468.0, 0,
                PrimaryCpuIndex: 0, PeakDpcCpuIndex: 0, TotalInclusiveDpcUs: 412500, TotalExclusiveDpcUs: 400450, ActiveCpuCount: 2, PrimaryCpuSharePercent: 86),
            new("ndis.sys", 0, @"C:\Windows\System32\drivers\ndis.sys", 9310, 2100, 160800, 18400, 264.0, 62.1, 98.4, 172.0, 255.0, 0,
                PrimaryCpuIndex: 2, PeakDpcCpuIndex: 2, TotalInclusiveDpcUs: 165400, TotalExclusiveDpcUs: 160800, ActiveCpuCount: 4, PrimaryCpuSharePercent: 52),
            new("dxgkrnl.sys", 0, @"C:\Windows\System32\drivers\dxgkrnl.sys", 12100, 900, 146100, 11200, 198.2, 41.0, 74.0, 134.5, 191.0, 0,
                PrimaryCpuIndex: 0, PeakDpcCpuIndex: 0, TotalInclusiveDpcUs: 148900, TotalExclusiveDpcUs: 146100, ActiveCpuCount: 3, PrimaryCpuSharePercent: 74),
            new("stornvme.sys", 0, @"C:\Windows\System32\drivers\stornvme.sys", 6400, 1520, 60275, 8100, 118.4, 34.2, 48.0, 86.0, 115.0, 0,
                PrimaryCpuIndex: 8, PeakDpcCpuIndex: 8, TotalInclusiveDpcUs: 62300, TotalExclusiveDpcUs: 60275, ActiveCpuCount: 6, PrimaryCpuSharePercent: 28),
            new("HDAudBus.sys", 0, @"C:\Windows\System32\drivers\HDAudBus.sys", 3120, 780, 23050, 4200, 82.6, 22.8, 35.1, 64.0, 80.2, 0,
                PrimaryCpuIndex: 1, PeakDpcCpuIndex: 1, TotalInclusiveDpcUs: 24100, TotalExclusiveDpcUs: 23050, ActiveCpuCount: 2, PrimaryCpuSharePercent: 91)
        };

        var preview = new SessionSnapshot(
            SessionId: "preview-idle",
            CapturedAtUtc: DateTimeOffset.UtcNow,
            CapturedAtQpc: 0,
            DurationSeconds: 15.0,
            TargetProcessId: null,
            TargetProcessName: "Önizleme (Toplayıcı Bekleniyor)",
            FrameMetrics: new FrameTimeMetrics(
                ProcessId: 0,
                ProcessName: "Örnek Oyun Oturumu",
                SwapChainAddress: 0,
                PresentMode: "Hardware: Independent Flip",
                FrameCount: 3600,
                AverageFps: 241.4,
                OnePercentLowFps: 186.2,
                PointOnePercentLowFps: 142.8,
                MeanFrameTimeMs: 4.14,
                P95FrameTimeMs: 5.10,
                P99FrameTimeMs: 5.37,
                P999FrameTimeMs: 7.01,
                MaxFrameTimeMs: 9.84,
                CpuBusyMs: 3.12,
                GpuBusyMs: 3.88,
                DisplayLatencyMs: 6.42,
                DroppedFrames: 0,
                LastFrameQpc: 0),
            DriverStats: drivers,
            CpuStats: cpuStats,
            WakeupStats: new WakeupLatencyStats(0, 8500, 24.5, 18.0, 42.0, 68.4, 112.0, 148.0),
            RecentStutters: Array.Empty<StutterEvent>(),
            LatestGpuSample: null,
            RecentIncidents: Array.Empty<EventLogIncident>(),
            Health: new CollectorSelfHealth(
                IsRunning: false,
                IsElevated: false,
                PresentMonConnected: false,
                EtwSessionActive: false,
                EventsProcessedTotal: 0,
                EventsDroppedTotal: 0,
                RingBufferUtilizationPercent: 0,
                CollectorCpuPercent: 0.0,
                CollectorWorkingSetMb: 0,
                UptimeSeconds: 0,
                LastHeartbeatQpc: 0,
                ActiveWarnings: new[] { "Canlı veri için Yönetici Toplayıcıyı başlatın." }));

        UpdateFromSnapshot(preview);
    }

    private async Task ToggleRecordingAsync()
    {
        if (!IsRecording)
        {
            await _collectorClient.GetHealthAsync();
            if (!_collectorClient.IsConnected)
            {
                if (!_collectorClient.TryLaunchElevatedCollector("--headless", out string? error))
                {
                    string msg = $"Yönetici Toplayıcı başlatılamadı: {error}";
                    _setStatus(msg);
                    MessageBox.Show(msg, "LatencyForge — Kaydı Başlat", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                _setStatus("Yönetici Toplayıcı başlatılıyor (UAC onayı bekleniyor)...");
                bool connected = await _collectorClient.WaitUntilConnectedAsync(TimeSpan.FromSeconds(10));
                if (!connected)
                {
                    string msg = "Yönetici Toplayıcıya bağlanılamadı (UAC iptal edilmiş olabilir veya zaman aşımı).";
                    _setStatus(msg);
                    MessageBox.Show(msg, "LatencyForge — Kaydı Başlat", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            await _collectorClient.StartSessionAsync();
            var snap = await _collectorClient.GetLiveSnapshotAsync();
            UpdateFromSnapshot(snap);
            IsRecording = snap.Health.IsRunning && (snap.Health.EtwSessionActive || _collectorClient.IsConnected);
            _onSnapshotUpdated?.Invoke(snap, _collectorClient.IsConnected);
            _setStatus(snap.Health.EtwSessionActive
                ? "ETW kayıt oturumu canlı olarak başlatıldı."
                : _collectorClient.LastStatusMessage);
        }
        else
        {
            var finalSnap = await _collectorClient.StopSessionAsync();
            IsRecording = false;
            UpdateFromSnapshot(finalSnap);
            _onSnapshotUpdated?.Invoke(finalSnap, _collectorClient.IsConnected);
            _setStatus(_collectorClient.LastStatusMessage);
        }
    }

    private async Task EnterGameRecordingModeAsync()
    {
        var (_, msg) = await _trayService.EnterGameRecordingModeAsync(
            _brokerClient,
            _setStatus,
            () => _markExitingToGameMode?.Invoke());
        _setStatus(msg);
    }

    private async Task StopGameModeAndInspectAsync()
    {
        _setStatus("Final Kara Kutu raporu kaydediliyor ve Oyun Kayıt Modu durduruluyor...");
        var bundle = await _collectorClient.CaptureFlightRecorderAsync("Oyun Kayıt Modu sonu (kullanıcı durdurdu)");
        await _collectorClient.DisarmFlightRecorderAsync();
        var finalSnap = await _collectorClient.StopSessionAsync();
        IsGameModeActive = false;
        IsRecording = false;
        UpdateFromSnapshot(finalSnap);
        _onSnapshotUpdated?.Invoke(finalSnap, _collectorClient.IsConnected);
        _onGameModeStoppedInspect?.Invoke();
        _setStatus(_collectorClient.LastCaptureSucceeded
            ? $"Oyun kaydı durduruldu ve rapor kaydedildi ({bundle.BundleId})."
            : "Oyun kaydı durduruldu (son anlık görüntü yüklendi).");
    }

    private async Task ShutdownCollectorAsync()
    {
        await _collectorClient.ShutdownCollectorAsync();
        IsCollectorOnline = false;
        IsRecording = false;
        IsGameModeActive = false;
        var offline = CollectorIpcClient.OfflineSnapshot();
        UpdateFromSnapshot(offline);
        _onSnapshotUpdated?.Invoke(offline, false);
        _setStatus(_collectorClient.LastStatusMessage);
    }

    private async Task TriggerBlackBoxAsync()
    {
        var bundle = await _collectorClient.CaptureFlightRecorderAsync("Kullanıcı manuel tetikleme");
        _setStatus($"Kara Kutu: {bundle.BundleId} — {_collectorClient.LastStatusMessage}");
    }

    private async Task LaunchCollectorAsync()
    {
        if (!_collectorClient.TryLaunchElevatedCollector("--headless", out string? error))
        {
            string msg = $"Toplayıcı başlatılamadı: {error}";
            _setStatus(msg);
            MessageBox.Show(msg, "LatencyForge — Toplayıcı", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _setStatus("Yönetici Toplayıcı başlatılıyor (UAC onayı bekleniyor)...");
        bool connected = await _collectorClient.WaitUntilConnectedAsync(TimeSpan.FromSeconds(10));
        if (!connected)
        {
            _setStatus("Yönetici Toplayıcıya bağlanılamadı (UAC iptal edilmiş olabilir veya zaman aşımı).");
            return;
        }

        var snap = await _collectorClient.GetLiveSnapshotAsync();
        UpdateFromSnapshot(snap);
        _onSnapshotUpdated?.Invoke(snap, true);
        _setStatus("Yönetici Toplayıcı bağlandı.");
    }

    private async Task ResetCountersAsync()
    {
        await _collectorClient.ResetCountersAsync();
        _setStatus("Toplayıcı sayaçları sıfırlandı.");
    }
}

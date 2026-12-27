using System.Security.Principal;
using System.Windows.Input;
using System.Windows.Threading;
using LatencyForge.Core.Correlation;
using LatencyForge.Core.Export;
using LatencyForge.Core.Models;
using LatencyForge.UI.Services;

namespace LatencyForge.UI.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly CollectorIpcClient _collectorClient;
    private readonly BrokerIpcClient _brokerClient;
    private readonly TrayService _trayService;
    private readonly DispatcherTimer _pollTimer;

    private int _selectedTabIndex;
    private int _pollTickCount;
    private bool _collectorConnected;
    private bool _brokerConnected;
    private bool _isExitingToGameMode;
    private string _statusMessage = "LatencyForge hazır. Canlı ETW verisi için Yönetici Toplayıcıyı başlatabilirsiniz.";
    private CpuTopologySnapshot _topology = BrokerIpcClient.CreateFallbackTopology();

    public bool IsExitingToGameMode => _isExitingToGameMode;
    public bool HasActiveBackgroundRecording => CollectorConnected && (LiveMonitor.IsRecording || LiveMonitor.IsGameModeActive);
    public bool HasAnyConnectedHelper => CollectorConnected || BrokerConnected;

    public LiveMonitorViewModel LiveMonitor { get; }
    public DiagnosticsViewModel Diagnostics { get; }
    public CpuAssignmentViewModel CpuAssignment { get; }
    public WindowsOptimizerViewModel WindowsOptimizer { get; }
    public RollbackViewModel Rollback { get; }

    public bool IsUiElevated { get; }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public bool CollectorConnected
    {
        get => _collectorConnected;
        set
        {
            if (SetProperty(ref _collectorConnected, value))
            {
                OnPropertyChanged(nameof(CollectorPillText));
            }
        }
    }

    public bool BrokerConnected
    {
        get => _brokerConnected;
        set
        {
            if (SetProperty(ref _brokerConnected, value))
            {
                OnPropertyChanged(nameof(BrokerPillText));
            }
        }
    }

    public string CollectorPillText => CollectorConnected ? "Toplayıcı: Bağlı" : "Toplayıcı: Çevrimdışı";
    public string BrokerPillText => BrokerConnected ? "Broker: Yönetici Bağlı" : "Broker: Salt-Okunur";

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public ICommand LaunchBrokerCommand { get; }
    public ICommand ShutdownBrokerCommand { get; }
    public ICommand RefreshConnectionsCommand { get; }

    public MainViewModel()
    {
        _collectorClient = new CollectorIpcClient();
        _brokerClient = new BrokerIpcClient();
        _trayService = new TrayService(_collectorClient);

        IsUiElevated = CheckIsElevated();

        LiveMonitor = new LiveMonitorViewModel(
            _collectorClient,
            _brokerClient,
            _trayService,
            NavigateToCpuAssignForDriver,
            SetStatus,
            OnCollectorSnapshotUpdated,
            OnGameModeStoppedInspect,
            () => _isExitingToGameMode = true);
        Diagnostics = new DiagnosticsViewModel(
            NavigateFromFinding,
            SetStatus,
            new RootCauseCorrelator(),
            new SessionDiffEngine(),
            new ReportExporter());
        Rollback = new RollbackViewModel(_brokerClient, SetStatus);
        CpuAssignment = new CpuAssignmentViewModel(_brokerClient, SetStatus, () => _ = Rollback.RefreshAsync());
        WindowsOptimizer = new WindowsOptimizerViewModel(_brokerClient, SetStatus, () => _ = Rollback.RefreshAsync());

        LaunchBrokerCommand = new AsyncRelayCommand(LaunchBrokerAsync);
        ShutdownBrokerCommand = new AsyncRelayCommand(ShutdownBrokerAsync);
        RefreshConnectionsCommand = new AsyncRelayCommand(InitializeAsync);

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _pollTimer.Tick += async (_, _) => await PollLiveTelemetryAsync();
    }

    public async Task InitializeAsync()
    {
        try
        {
            BrokerConnected = await _brokerClient.PingAsync();
            _topology = await _brokerClient.GetTopologyAsync();

            LiveMonitor.ApplyTopology(_topology);
            CpuAssignment.ApplyTopology(_topology);

            await Task.WhenAll(
                CpuAssignment.RefreshAsync(),
                WindowsOptimizer.RefreshAsync(),
                Rollback.RefreshAsync());

            var snapshot = await _collectorClient.GetLiveSnapshotAsync();
            CollectorConnected = _collectorClient.IsConnected;

            if (CollectorConnected)
            {
                await _collectorClient.GetFlightRecorderStatusAsync();
                LiveMonitor.UpdateFromSnapshot(snapshot);
                Diagnostics.UpdateFromSnapshot(snapshot, _topology);
                if (_collectorClient.IsFlightRecorderArmed)
                {
                    SetStatus("Arka planda Oyun Kayıt Modu aktif! Bitirmek için yeşil banner'daki 'Oyun Kaydını Durdur & Raporu İncele' butonuna tıklayın.");
                }
            }
            else
            {
                var offline = CollectorIpcClient.OfflineSnapshot();
                LiveMonitor.UpdateFromSnapshot(offline);
                Diagnostics.UpdateFromSnapshot(offline, _topology);
                Diagnostics.RefreshSavedBundles();
                SetStatus("Toplayıcı çevrimdışı. Canlı ETW kaydı için 'Kaydı Başlat' butonuna tıklayın (UAC izni otomatik istenir).");
            }

            _pollTimer.Start();
        }
        catch (Exception ex)
        {
            SetStatus($"Başlatma uyarısı: {ex.Message}");
        }
    }

    public void PrepareSmokeTestState(int initialTab = 0)
    {
        // Use realistic 12-core Dual-CCD Zen topology so worst-case badge widths (CPU 10 + CCD1·SMT) are visually tested
        var baseTopo = BrokerIpcClient.CreateFallbackTopology();
        var dualCcdCpus = baseTopo.LogicalCpus.Select(c => c with
        {
            CcdIndex = (ushort)(c.LogicalIndex >= 6 ? 1 : 0),
            L3CacheId = (ushort)(c.LogicalIndex >= 6 ? 1 : 0)
        }).ToList();

        _topology = baseTopo with
        {
            CpuName = "Generic 6C/12T Dual-CCX CPU (Preview)",
            ArchitectureClass = CpuArchitectureClass.DualCcdAsymmetric,
            CcdCount = 2,
            LogicalCpus = dualCcdCpus
        };

        LiveMonitor.LoadPreviewState(_topology);
        CpuAssignment.ApplyTopology(_topology);
        Diagnostics.UpdateFromSnapshot(LiveMonitor.LatestSnapshot, _topology);
        SelectedTabIndex = Math.Clamp(initialTab, 0, 4);
    }

    public async Task ShutdownHelpersAsync(bool keepArmedCollector)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var tasks = new List<Task>(2);
        if (!keepArmedCollector && CollectorConnected)
        {
            tasks.Add(_collectorClient.ShutdownCollectorAsync(cts.Token));
        }
        if (BrokerConnected)
        {
            tasks.Add(_brokerClient.ShutdownBrokerAsync(cts.Token));
        }

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks);
            }
            catch
            {
                // Best-effort bounded shutdown
            }
        }
    }

    private void OnGameModeStoppedInspect()
    {
        Diagnostics.RefreshSavedBundles();
        SelectedTabIndex = 1;
    }

    private void OnCollectorSnapshotUpdated(SessionSnapshot snapshot, bool isConnected)
    {
        CollectorConnected = isConnected;
        Diagnostics.UpdateFromSnapshot(snapshot, _topology);
    }

    private async Task PollLiveTelemetryAsync()
    {
        try
        {
            _pollTickCount++;
            SessionSnapshot? snap = _collectorClient.TryReadSharedMemorySnapshot();
            if (snap is null && (CollectorConnected || _pollTickCount % 3 == 0))
            {
                var pipeSnap = await _collectorClient.GetLiveSnapshotAsync();
                if (_collectorClient.IsConnected)
                {
                    snap = pipeSnap;
                }
                else if (CollectorConnected)
                {
                    CollectorConnected = false;
                    var offline = CollectorIpcClient.OfflineSnapshot();
                    LiveMonitor.UpdateFromSnapshot(offline);
                    Diagnostics.UpdateFromSnapshot(offline, _topology);
                    return;
                }
            }

            if (snap is not null)
            {
                CollectorConnected = true;
                LiveMonitor.UpdateFromSnapshot(snap);
                Diagnostics.UpdateFromSnapshot(snap, _topology);
            }
        }
        catch
        {
            // Keep polling quiet when offline
        }
    }

    private async void NavigateToCpuAssignForDriver(string driverName)
    {
        SelectedTabIndex = 2;
        await CpuAssignment.PreselectDriverAsync(driverName);
    }

    private async void NavigateFromFinding(int targetTab, string? component)
    {
        SelectedTabIndex = Math.Clamp(targetTab, 0, 4);
        if (targetTab == 2 && !string.IsNullOrWhiteSpace(component))
        {
            await CpuAssignment.PreselectDriverAsync(component);
        }
    }

    private async Task LaunchBrokerAsync()
    {
        if (!_brokerClient.TryLaunchElevatedBroker("--headless", out string? error))
        {
            SetStatus($"Broker başlatılamadı: {error}");
            return;
        }

        SetStatus("Yönetici Broker başlatılıyor (UAC onayı bekleniyor)...");
        bool connected = await _brokerClient.WaitUntilConnectedAsync(TimeSpan.FromSeconds(10));
        BrokerConnected = connected;
        if (!connected)
        {
            SetStatus("Yönetici Broker'a bağlanılamadı (UAC iptal edilmiş olabilir veya zaman aşımı).");
            return;
        }

        _topology = await _brokerClient.GetTopologyAsync();
        LiveMonitor.ApplyTopology(_topology);
        CpuAssignment.ApplyTopology(_topology);
        await Task.WhenAll(
            CpuAssignment.RefreshAsync(),
            WindowsOptimizer.RefreshAsync(),
            Rollback.RefreshAsync());
        SetStatus("Yönetici Broker bağlandı ve tüm sekmeler güncellendi.");
    }

    private async Task ShutdownBrokerAsync()
    {
        await _brokerClient.ShutdownBrokerAsync();
        BrokerConnected = false;
        SetStatus(_brokerClient.LastStatusMessage);
    }

    private void SetStatus(string message)
    {
        StatusMessage = $"[{DateTime.Now:HH:mm:ss}] {message}";
    }

    private static bool CheckIsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _pollTimer.Stop();
        _collectorClient.Dispose();
    }
}

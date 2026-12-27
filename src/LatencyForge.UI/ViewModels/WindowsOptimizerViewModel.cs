using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using LatencyForge.Core.Diagnostics;
using LatencyForge.Core.Models;
using LatencyForge.UI.Services;

namespace LatencyForge.UI.ViewModels;

public sealed class PowerSettingRowViewModel : ObservableObject
{
    private string _selectedAcOption;
    private string _selectedDcOption;

    public string TweakId { get; }
    public string Name { get; }
    public string Description { get; }
    public IReadOnlyList<string> Options { get; }
    public string RecommendedAc { get; }

    public string SelectedAcOption
    {
        get => _selectedAcOption;
        set => SetProperty(ref _selectedAcOption, value);
    }

    public string SelectedDcOption
    {
        get => _selectedDcOption;
        set => SetProperty(ref _selectedDcOption, value);
    }

    public PowerSettingRowViewModel(
        string tweakId,
        string name,
        string description,
        IReadOnlyList<string> options,
        string currentAc,
        string currentDc,
        string recommendedAc)
    {
        TweakId = tweakId;
        Name = name;
        Description = description;
        Options = options;
        _selectedAcOption = currentAc;
        _selectedDcOption = currentDc;
        RecommendedAc = recommendedAc;
    }
}

public sealed class OptimizerTweakRowViewModel : ObservableObject
{
    private OptimizerTweakState _state;

    public OptimizerTweakState State => _state;
    public string TweakId => _state.TweakId;
    public string Name => _state.Name;
    public string Category => _state.Category;
    public string Description => _state.Description;
    public string ScienceRationale => _state.ScienceRationale;
    public bool IsApplied => _state.IsApplied;
    public string CurrentValue => _state.CurrentValue;
    public string RecommendedValue => _state.RecommendedValue;
    public bool RequiresReboot => _state.RequiresReboot;
    public string RiskLevel => _state.RiskLevel;
    public bool IsWarningTweak => _state.TweakId.Contains("mpo", StringComparison.OrdinalIgnoreCase) ||
                                  _state.RiskLevel.Equals("Caution", StringComparison.OrdinalIgnoreCase);
    public string ToggleButtonText => IsApplied ? "Varsayılana Döndür" : "Uygula";

    public ICommand ToggleCommand { get; }

    public OptimizerTweakRowViewModel(OptimizerTweakState state, Func<OptimizerTweakRowViewModel, Task> onToggle)
    {
        _state = state;
        ToggleCommand = new AsyncRelayCommand(() => onToggle(this));
    }

    public void UpdateState(OptimizerTweakState updated)
    {
        _state = updated;
        OnPropertyChanged(string.Empty);
    }
}

public sealed class WindowsOptimizerViewModel : ObservableObject
{
    private readonly BrokerIpcClient _brokerClient;
    private readonly Action<string> _setStatus;
    private readonly Action _onTransactionsChanged;

    private string _clonedPlanNotice =
        "Orijinal Windows güç planınız kesinlikle değiştirilmez veya silinmez. Tüm AC/DC güç ayarları klonlanmış 'LatencyForge Performance' planına uygulanır ve WAL kaydıyla geri alınabilir.";

    public string ClonedPlanNotice
    {
        get => _clonedPlanNotice;
        set => SetProperty(ref _clonedPlanNotice, value);
    }

    public ObservableCollection<PowerSettingRowViewModel> PowerSettings { get; } = new();
    public ObservableCollection<OptimizerTweakRowViewModel> OsGraphicsTweaks { get; } = new();
    public ObservableCollection<PreFlightCheckItem> PreFlightChecks { get; } = new();
    public ObservableCollection<DriverAgeReport> DriverAgeReports { get; } = new();
    public ObservableCollection<SnakeOilItem> ProhibitedSettings { get; } = new();

    public string NvidiaOfficialUrl => DriverAuditRules.NvidiaOfficialDriversUrl;
    public string AmdOfficialUrl => DriverAuditRules.AmdOfficialDriversUrl;
    public string IntelOfficialUrl => DriverAuditRules.IntelOfficialDriversUrl;

    public ICommand RefreshCommand { get; }
    public ICommand ApplyPowerPlanCommand { get; }
    public ICommand OpenUrlCommand { get; }

    public WindowsOptimizerViewModel(
        BrokerIpcClient brokerClient,
        Action<string> setStatus,
        Action onTransactionsChanged)
    {
        _brokerClient = brokerClient;
        _setStatus = setStatus;
        _onTransactionsChanged = onTransactionsChanged;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ApplyPowerPlanCommand = new AsyncRelayCommand(ApplyPowerSettingsAsync);
        OpenUrlCommand = new RelayCommand<string>(OpenExternalUrl);

        PopulatePowerSettingsDefaults();
        PopulateProhibitedSettings();
        PopulatePreFlightChecksLocal();
        PopulateDriverAgeDefaults();
    }

    public async Task RefreshAsync()
    {
        var tweaksTask = _brokerClient.ListOptimizerTweaksAsync();
        var powerTask = _brokerClient.GetPowerPlanSettingsAsync();
        var driversTask = _brokerClient.InspectDriverAgesAsync();
        var preFlightTask = _brokerClient.RunPreFlightChecksAsync();

        await Task.WhenAll(tweaksTask, powerTask, driversTask, preFlightTask);

        var tweaks = tweaksTask.Result;
        OsGraphicsTweaks.Clear();
        var source = tweaks.Count > 0 ? tweaks : CreateDefaultOsGraphicsTweaks();
        foreach (var t in source)
        {
            OsGraphicsTweaks.Add(new OptimizerTweakRowViewModel(t, ToggleTweakAsync));
        }

        ApplyPowerPlanSettingsSnapshot(powerTask.Result);

        var preFlight = preFlightTask.Result;
        if (preFlight.Count > 0)
        {
            PreFlightChecks.Clear();
            foreach (var item in preFlight)
            {
                PreFlightChecks.Add(item);
            }
        }
        else
        {
            PopulatePreFlightChecksLocal();
        }

        var drivers = driversTask.Result;
        if (drivers.Count > 0)
        {
            DriverAgeReports.Clear();
            foreach (var report in drivers)
            {
                DriverAgeReports.Add(report);
            }
        }
    }

    private void ApplyPowerPlanSettingsSnapshot(IReadOnlyList<PowerPlanSettingState> settings)
    {
        if (settings.Count == 0)
        {
            return;
        }

        var first = settings[0];
        ClonedPlanNotice =
            $"Aktif Plan: {first.SchemeName} • Orijinal güç planınız silinmez; değişiklikler klonlanmış plana WAL kaydıyla uygulanır.";

        foreach (var s in settings)
        {
            PowerSettingRowViewModel? row = s.SettingName switch
            {
                var n when n.Contains("USB", StringComparison.OrdinalIgnoreCase) =>
                    PowerSettings.FirstOrDefault(p => p.TweakId == "power_usb_suspend_off"),
                var n when n.Contains("ASPM", StringComparison.OrdinalIgnoreCase) =>
                    PowerSettings.FirstOrDefault(p => p.TweakId == "power_pcie_aspm_off"),
                var n when n.Contains("NVMe Primary", StringComparison.OrdinalIgnoreCase) =>
                    PowerSettings.FirstOrDefault(p => p.TweakId == "power_nvme_apst_off"),
                var n when n.Contains("Disk Idle", StringComparison.OrdinalIgnoreCase) =>
                    PowerSettings.FirstOrDefault(p => p.TweakId == "power_disk_idle"),
                var n when n.Contains("Boost", StringComparison.OrdinalIgnoreCase) =>
                    PowerSettings.FirstOrDefault(p => p.TweakId == "power_cpu_boost"),
                _ => null
            };

            if (row is null)
            {
                continue;
            }

            if (row.TweakId == "power_usb_suspend_off")
            {
                row.SelectedAcOption = s.AcValue == 0 ? "Devre Dışı" : "Etkin";
                row.SelectedDcOption = s.DcValue == 0 ? "Devre Dışı" : "Etkin";
            }
            else if (row.TweakId == "power_pcie_aspm_off")
            {
                row.SelectedAcOption = s.AcValue switch { 0 => "Kapalı", 1 => "Orta Güç Tasarrufu", _ => "Maksimum Güç Tasarrufu" };
                row.SelectedDcOption = s.DcValue switch { 0 => "Kapalı", 1 => "Orta Güç Tasarrufu", _ => "Maksimum Güç Tasarrufu" };
            }
            else if (row.TweakId == "power_nvme_apst_off")
            {
                row.SelectedAcOption = s.AcValue == 0 ? "Kapalı (0 ms)" : (s.AcValue <= 500 ? "Kısa (500 ms)" : "Varsayılan");
                row.SelectedDcOption = s.DcValue == 0 ? "Kapalı (0 ms)" : (s.DcValue <= 500 ? "Kısa (500 ms)" : "Varsayılan");
            }
        }
    }

    private async Task ToggleTweakAsync(OptimizerTweakRowViewModel row)
    {
        try
        {
            bool targetEnable = !row.IsApplied;
            var tx = await _brokerClient.ApplyOptimizerTweakAsync(row.TweakId, targetEnable);
            _setStatus($"'{row.Name}' güncellendi (WAL: {tx.TransactionId}, Durum: {tx.State}).");
            _onTransactionsChanged();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _setStatus(ex.Message);
        }
    }

    private async Task ApplyPowerSettingsAsync()
    {
        if (!await _brokerClient.PingAsync())
        {
            _setStatus("Broker bağlı değil. Güç planı ayarlarını uygulamak için önce 'Yönetici Broker Başlat' butonuna tıklayın.");
            return;
        }

        try
        {
            var targets = new (string TweakId, bool Enable)[]
            {
                ("power_usb_suspend_off", PowerSettings.FirstOrDefault(p => p.TweakId == "power_usb_suspend_off")?.SelectedAcOption == "Devre Dışı"),
                ("power_pcie_aspm_off", PowerSettings.FirstOrDefault(p => p.TweakId == "power_pcie_aspm_off")?.SelectedAcOption == "Kapalı"),
                ("power_nvme_apst_off", PowerSettings.FirstOrDefault(p => p.TweakId == "power_nvme_apst_off")?.SelectedAcOption == "Kapalı (0 ms)")
            };

            string? lastTxId = null;
            foreach (var (tweakId, enable) in targets)
            {
                var tx = await _brokerClient.ApplyOptimizerTweakAsync(tweakId, enable);
                lastTxId = tx.TransactionId;
            }

            _setStatus($"Klonlanmış LatencyForge AC güç planı ayarları uygulandı (Son WAL: {lastTxId}).");
            _onTransactionsChanged();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _setStatus($"Güç planı uygulanamadı: {ex.Message}");
        }
    }

    private void OpenExternalUrl(string? url)
    {
        if (!DriverAuditRules.TryValidateOfficialSupportUrl(url, out Uri? validatedUri) || validatedUri is null)
        {
            _setStatus("Güvenlik uyarısı: Yalnızca doğrulanmış resmi HTTPS sürücü bağlantıları açılabilir.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = validatedUri.AbsoluteUri, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _setStatus($"Bağlantı açılamadı: {ex.Message}");
        }
    }

    private void PopulatePowerSettingsDefaults()
    {
        PowerSettings.Clear();
        PowerSettings.Add(new PowerSettingRowViewModel(
            "power_usb_suspend_off",
            "USB Seçmeli Askıya Alma",
            "Fare/klavye/DAC uyanma takılmalarını önlemek için AC modunda devre dışı bırakılır.",
            ["Devre Dışı", "Etkin"],
            "Devre Dışı",
            "Etkin",
            "Devre Dışı"));

        PowerSettings.Add(new PowerSettingRowViewModel(
            "power_pcie_aspm_off",
            "PCIe Bağlantı Durumu Güç Yönetimi (ASPM)",
            "GPU ve NVMe PCIe veri yolu uyanma gecikmesini önlemek için AC modunda kapatılır.",
            ["Kapalı", "Orta Güç Tasarrufu", "Maksimum Güç Tasarrufu"],
            "Kapalı",
            "Maksimum Güç Tasarrufu",
            "Kapalı"));

        PowerSettings.Add(new PowerSettingRowViewModel(
            "power_nvme_apst_off",
            "NVMe APST (Birincil/İkincil Boşta Kalma)",
            "NVMe sürücünün oyun içi ani okumalarda D3/PS4 uykusundan uyanma takılmasını engeller.",
            ["Kapalı (0 ms)", "Kısa (500 ms)", "Varsayılan"],
            "Kapalı (0 ms)",
            "Varsayılan",
            "Kapalı (0 ms)"));

        PowerSettings.Add(new PowerSettingRowViewModel(
            "power_disk_idle",
            "Sabit Diski Kapatma Süresi (Disk Idle)",
            "AC modunda depolama aygıtlarının uyku moduna geçmesini engeller.",
            ["Hiçbir Zaman (0 dk)", "10 Dakika", "20 Dakika"],
            "Hiçbir Zaman (0 dk)",
            "10 Dakika",
            "Hiçbir Zaman (0 dk)"));

        PowerSettings.Add(new PowerSettingRowViewModel(
            "power_cpu_boost",
            "İşlemci Performans Artırma (CPU Boost)",
            "AC modunda Agresif / Etkin, pilde verimli mod önerilir.",
            ["Agresif", "Etkin", "Verimli Agresif", "Devre Dışı"],
            "Agresif",
            "Verimli Agresif",
            "Agresif"));
    }

    private static IReadOnlyList<OptimizerTweakState> CreateDefaultOsGraphicsTweaks() =>
    [
        new("fast_startup_off", "Hızlı Başlatma (Fast Startup / Hiberboot)", "OS Hijyeni",
            "Kapatma sırasında çekirdek oturumunu hazırda bekletmeye alır; uzun çalışma sürelerinde sürücü DPC şişmesine yol açabilir.",
            "Temiz soğuk önyükleme çekirdek sürücü durumlarını sıfırlar.", false, "Etkin (Varsayılan)", "Devre Dışı", true, "Low", true, null),
        new("game_mode_on", "Windows Oyun Modu (Game Mode)", "OS Hijyeni",
            "Oyun sırasında Windows Update bildirimlerini ve arka plan bakım görevlerini bastırır.",
            "Modern Windows 11 24H2+ sürümlerinde açık kalması önerilir.", true, "Etkin", "Etkin", false, "Low", true, null),
        new("hags_on", "Donanım Hızlandırmalı GPU Zamanlama (HAGS)", "Grafik",
            "GPU bellek/kuyruk yönetimini VRAM zamanlayıcısına devreder; DLSS Frame Generation için gereklidir.",
            "A/B testi ile oyun bazında doğrulanması önerilir.", true, "Etkin", "Etkin (DLSS FG için)", true, "Low", true, null),
        new("mpo_disable", "Multi-Plane Overlay (MPO — OverlayTestMode)", "Grafik",
            "UYARI: MPO'yu kapatmak pencere gecikmesini artırabilir ve VRR/FreeSync/G-Sync davranışını etkileyebilir. Yalnızca sürücü kaynaklı titreme/siyah ekran varsa test edin.",
            "Varsayılan olarak etkin bırakılması önerilir; yalnızca sorun giderme içindir.", false, "Etkin (Varsayılan)", "Varsayılan (Etkin)", true, "Medium", true, null)
    ];

    private void PopulatePreFlightChecksLocal()
    {
        PreFlightChecks.Clear();

        TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        bool uptimeOk = uptime.TotalHours < 72;
        PreFlightChecks.Add(new PreFlightCheckItem(
            "preflight.uptime",
            "Sistem Çalışma Süresi (Uptime)",
            uptimeOk,
            uptimeOk ? FindingSeverity.Info : FindingSeverity.Medium,
            $"{uptime.Days}g {uptime.Hours}s {uptime.Minutes}dk",
            "< 72 saat",
            uptimeOk ? null : "Uzun uptime sürücü bellek/DPC birikimine yol açabilir; temiz yeniden başlatma önerilir."));

        bool pendingReboot = false;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
            pendingReboot = key is not null;
        }
        catch
        {
            // Ignore
        }

        PreFlightChecks.Add(new PreFlightCheckItem(
            "preflight.reboot",
            "Bekleyen Yeniden Başlatma (Pending Reboot)",
            !pendingReboot,
            pendingReboot ? FindingSeverity.High : FindingSeverity.Info,
            pendingReboot ? "Yeniden Başlatma Bekliyor" : "Temiz",
            "Temiz",
            pendingReboot ? "Ölçümden veya sürücü değişikliğinden önce sistemi yeniden başlatın." : null));

        string[] overlayNames = ["RTSS", "Discord", "NVIDIA Overlay", "GeForceExperience", "Overwolf", "GameBar"];
        var activeOverlays = Process.GetProcesses()
            .Select(p => { try { return p.ProcessName; } finally { p.Dispose(); } })
            .Where(n => overlayNames.Any(o => n.Contains(o, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        PreFlightChecks.Add(new PreFlightCheckItem(
            "preflight.overlays",
            "Aktif Ekran Yerleşimleri (Overlays)",
            activeOverlays.Count == 0,
            activeOverlays.Count == 0 ? FindingSeverity.Info : FindingSeverity.Low,
            activeOverlays.Count == 0 ? "Tespit Edilmedi" : string.Join(", ", activeOverlays),
            "Minimum / Kapalı",
            activeOverlays.Count == 0 ? null : "A/B gecikme testi sırasında gereksiz overlay'leri kapatın."));

        try
        {
            var sysDrive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            double freePct = sysDrive.TotalSize > 0 ? (double)sysDrive.AvailableFreeSpace / sysDrive.TotalSize * 100.0 : 100.0;
            bool spaceOk = freePct >= 15.0;
            PreFlightChecks.Add(new PreFlightCheckItem(
                "preflight.nvme_space",
                $"Sistem Diski Boş Alan ({sysDrive.Name})",
                spaceOk,
                spaceOk ? FindingSeverity.Info : FindingSeverity.High,
                $"%{freePct:F1} boş ({sysDrive.AvailableFreeSpace / (1024.0 * 1024 * 1024):F1} GB)",
                ">= %15 boş",
                spaceOk ? null : "NVMe SLC önbellek doygunluğu takılmaya yol açar; en az %15 boş alan bırakın."));
        }
        catch
        {
            // Ignore drive check failure
        }
    }

    private void PopulateDriverAgeDefaults()
    {
        DriverAgeReports.Clear();
        DriverAuditInput[] baselineInputs =
        [
            new("NVIDIA GeForce GPU", "Display", "nvlddmkm.sys", "Broker taraması bekleniyor", null, "NVIDIA"),
            new("AMD Radeon / Chipset", "Display", "amdkmdag.sys", "Broker taraması bekleniyor", null, "AMD"),
            new("Intel Wi-Fi / Ağ Denetleyici", "Net", "Netwtw10.sys", "Broker taraması bekleniyor", null, "Intel")
        ];

        foreach (var report in DriverAuditRules.EvaluateAll(baselineInputs))
        {
            DriverAgeReports.Add(report);
        }
    }

    private void PopulateProhibitedSettings()
    {
        ProhibitedSettings.Clear();
        foreach (var item in SnakeOilCatalog.Items)
        {
            ProhibitedSettings.Add(item);
        }
    }
}

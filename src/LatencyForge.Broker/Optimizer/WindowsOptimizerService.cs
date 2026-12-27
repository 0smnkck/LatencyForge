using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LatencyForge.Broker.Rollback;
using LatencyForge.Broker.Safety;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using Microsoft.Win32;

namespace LatencyForge.Broker.Optimizer;

public sealed partial class WindowsOptimizerService : IWindowsOptimizerService
{
    // Power subgroup & setting GUIDs
    private static readonly Guid SubgroupUsb = new("2a737441-1930-4402-8d77-b2bebba308a3");
    private static readonly Guid SettingUsbSelectiveSuspend = new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226");

    private static readonly Guid SubgroupPcie = new("501a4d13-42af-4429-9fd1-a8218c268e20");
    private static readonly Guid SettingPcieAspm = new("ee12f906-d277-404b-b6da-e5fa1a576df5");

    private static readonly Guid SubgroupDisk = new("0012ee47-9041-4b5d-9b77-535fba8b1442");
    private static readonly Guid SettingNvmePrimaryIdle = new("d639518a-e56d-4345-8af2-b9f32fb26109");
    private static readonly Guid SettingNvmeSecondaryIdle = new("d3d55efd-c1ff-424e-9dc3-441be7833010");
    private static readonly Guid SettingDiskIdleTimeout = new("6738e2c4-e8a5-4a42-b16a-e040e769756e");

    private static readonly Guid SubgroupProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid SettingCpuMinState = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid SettingCpuMaxState = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid SettingCpuBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");

    private static readonly (Guid Subgroup, Guid Setting, string Name, uint RecommendedAc)[] TrackedPowerSettings =
    [
        (SubgroupUsb, SettingUsbSelectiveSuspend, "USB Selective Suspend", 0),
        (SubgroupPcie, SettingPcieAspm, "PCIe Link State Power Management (ASPM)", 0),
        (SubgroupDisk, SettingNvmePrimaryIdle, "NVMe Primary Idle Timeout (ms)", 0),
        (SubgroupDisk, SettingNvmeSecondaryIdle, "NVMe Secondary Idle Timeout (ms)", 0),
        (SubgroupDisk, SettingDiskIdleTimeout, "Disk Idle Timeout (s)", 0),
        (SubgroupProcessor, SettingCpuMinState, "Processor Minimum State (%)", 100),
        (SubgroupProcessor, SettingCpuMaxState, "Processor Maximum State (%)", 100),
        (SubgroupProcessor, SettingCpuBoostMode, "Processor Performance Boost Mode", 2)
    ];

    private static readonly string[] InspectedDeviceClassGuids =
    [
        "{4d36e968-e325-11ce-bfc1-08002be10318}", // Display
        "{4d36e972-e325-11ce-bfc1-08002be10318}", // Net
        "{4d36e96c-e325-11ce-bfc1-08002be10318}", // Media (Audio)
        "{4d36e97b-e325-11ce-bfc1-08002be10318}", // SCSIAdapter / NVMe
        "{36fc9e60-c465-11cf-8056-444553540000}"  // USB Controllers
    ];

    private static readonly string[] KnownOverlayProcesses =
    [
        "discord", "overwolf", "rtss", "rivatuner", "nvidia overlay", "nvcontainer",
        "gamebar", "xboxgamebar", "radeonsoftware", "amdow", "medal", "outplayed", "obs64"
    ];

    private readonly TransactionalJournal _journal;
    private readonly AntiCheatGuard _antiCheatGuard;

    public WindowsOptimizerService(TransactionalJournal journal, AntiCheatGuard antiCheatGuard)
    {
        _journal = journal;
        _antiCheatGuard = antiCheatGuard;
    }

    public async Task<IReadOnlyList<OptimizerTweakState>> GetTweaksAsync(CancellationToken ct = default)
    {
        var tweaks = new List<OptimizerTweakState>();

        int? hiberboot = ReadDword(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled");
        tweaks.Add(new OptimizerTweakState(
            TweakId: "fast_startup_off",
            Name: "Hızlı Başlatmayı Kapat (Fast Startup)",
            Category: "OS Hygiene",
            Description: "Windows Fast Startup (hiberboot) çekirdek oturumunu dondurarak sürücü bellek sızıntılarını ve DPC sapmalarını sonraki açılışa taşıyabilir.",
            ScienceRationale: "Tam soğuk çekirdek başlatması, sürücü zamanlayıcılarını ve PnP/ACPI durumlarını sıfırlar.",
            IsApplied: hiberboot == 0,
            CurrentValue: hiberboot.HasValue ? (hiberboot == 0 ? "Kapalı (0)" : $"Açık ({hiberboot})") : "Varsayılan (Açık)",
            RecommendedValue: "Kapalı (0)",
            RequiresReboot: true,
            RiskLevel: "Low",
            IsSupportedOnCurrentOs: true,
            UnsupportedReason: null));

        int? gameMode = ReadDword(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled");
        tweaks.Add(new OptimizerTweakState(
            TweakId: "game_mode_on",
            Name: "Windows Oyun Modu (Game Mode)",
            Category: "OS Hygiene",
            Description: "Oyun sırasında Windows Update bildirimlerini ve arka plan bakım görevlerini bastırır.",
            ScienceRationale: "Arka plan servislerinin oyun iş parçacıklarından CPU zamanı çalmasını azaltır.",
            IsApplied: gameMode is null or 1,
            CurrentValue: gameMode == 0 ? "Kapalı (0)" : "Açık (1)",
            RecommendedValue: "Açık (1)",
            RequiresReboot: false,
            RiskLevel: "Low",
            IsSupportedOnCurrentOs: true,
            UnsupportedReason: null));

        int? hags = ReadDword(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
        tweaks.Add(new OptimizerTweakState(
            TweakId: "hags_on",
            Name: "Donanım Hızlandırmalı GPU Zamanlama (HAGS)",
            Category: "Graphics",
            Description: "GPU komut kuyruğu yönetimini CPU'dan GPU'nun kendi zamanlayıcısına devreder (WDDM 2.7+).",
            ScienceRationale: "DLSS 3 Frame Generation gereksinimidir ve bazı sistemlerde CPU-GPU işleme gecikmesini düşürür; A/B testi ile doğrulanmalıdır.",
            IsApplied: hags == 2,
            CurrentValue: hags switch { 2 => "Açık (2)", 1 => "Kapalı (1)", _ => "Sistem Varsayılanı" },
            RecommendedValue: "Açık (2) — A/B Testi Önerilir",
            RequiresReboot: true,
            RiskLevel: "Low",
            IsSupportedOnCurrentOs: Environment.OSVersion.Version.Build >= 19041,
            UnsupportedReason: Environment.OSVersion.Version.Build < 19041 ? "Windows 10 2004+ (Build 19041) gerekir." : null));

        int? mpo = ReadDword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode");
        tweaks.Add(new OptimizerTweakState(
            TweakId: "mpo_disable",
            Name: "Multi-Plane Overlay (MPO) Devre Dışı [Dikkatli Kullanım]",
            Category: "Graphics",
            Description: "DWM MPO katmanlarını devre dışı bırakır (OverlayTestMode=5). Sadece siyah ekran / tarayıcı takılması yaşayan eski sürücüler için A/B testiyle kullanılmalıdır.",
            ScienceRationale: "UYARI: Modern WDDM 3.1+ sürücülerde MPO kapalıyken pencereli/borderless flip-model ve VRR optimizasyonları olumsuz etkilenebilir.",
            IsApplied: mpo == 5,
            CurrentValue: mpo == 5 ? "Devre Dışı (5)" : "Açık (Varsayılan)",
            RecommendedValue: "Açık (Varsayılan) — Yalnızca Sorun Varsa Kapatın",
            RequiresReboot: true,
            RiskLevel: "Medium",
            IsSupportedOnCurrentOs: true,
            UnsupportedReason: null));

        IReadOnlyList<PowerPlanSettingState> powerSettings = await GetPowerPlanSettingsAsync(ct).ConfigureAwait(false);
        PowerPlanSettingState? usb = powerSettings.FirstOrDefault(p => p.SettingGuid == SettingUsbSelectiveSuspend);
        PowerPlanSettingState? pcie = powerSettings.FirstOrDefault(p => p.SettingGuid == SettingPcieAspm);
        PowerPlanSettingState? nvme = powerSettings.FirstOrDefault(p => p.SettingGuid == SettingNvmePrimaryIdle);

        tweaks.Add(new OptimizerTweakState(
            TweakId: "power_usb_suspend_off",
            Name: "USB Seçmeli Askıya Alma Kapalı (AC - Klon Güç Planı)",
            Category: "Power Plan",
            Description: "Oyun faresi/ses kartı USB portlarının uyku durumuna geçip uyanma gecikmesi üretmesini engeller. Mevcut planınız silinmez; klon plan oluşturulur.",
            ScienceRationale: "USB xHCI güç geçişleri (U1/U2/Suspend) 1-5ms arası giriş gecikmesi sıçramalarına yol açabilir.",
            IsApplied: usb is not null && usb.AcValue == 0,
            CurrentValue: usb is not null ? $"AC={usb.AcValue}, DC={usb.DcValue}" : "Okunamadı",
            RecommendedValue: "AC=0 (Devre Dışı)",
            RequiresReboot: false,
            RiskLevel: "Low",
            IsSupportedOnCurrentOs: true,
            UnsupportedReason: null));

        tweaks.Add(new OptimizerTweakState(
            TweakId: "power_pcie_aspm_off",
            Name: "PCIe ASPM Güç Tasarrufu Kapalı (AC - Klon Güç Planı)",
            Category: "Power Plan",
            Description: "GPU, NVMe ve ağ kartı PCIe hatlarının L0s/L1 düşük güç durumlarına girmesini AC güçte kapatır.",
            ScienceRationale: "PCIe link uyanma gecikmesi DPC ve frame-time mikro takılmalarını artırabilir.",
            IsApplied: pcie is not null && pcie.AcValue == 0,
            CurrentValue: pcie is not null ? $"AC={pcie.AcValue}, DC={pcie.DcValue}" : "Okunamadı",
            RecommendedValue: "AC=0 (Kapalı)",
            RequiresReboot: false,
            RiskLevel: "Low",
            IsSupportedOnCurrentOs: true,
            UnsupportedReason: null));

        tweaks.Add(new OptimizerTweakState(
            TweakId: "power_nvme_apst_off",
            Name: "NVMe Boşta Bekleme Zaman Aşımı Kapalı (AC - Klon Güç Planı)",
            Category: "Power Plan",
            Description: "NVMe SSD'nin yüksek gecikmeli güç durumlarına (APST PS3/PS4) geçmesini AC güçte engeller.",
            ScienceRationale: "Oyun içi varlık akışı (asset streaming) sırasında NVMe uyanma gecikmesi 10-50ms takılmalara neden olabilir.",
            IsApplied: nvme is not null && nvme.AcValue == 0,
            CurrentValue: nvme is not null ? $"AC={nvme.AcValue}ms, DC={nvme.DcValue}ms" : "Okunamadı",
            RecommendedValue: "AC=0ms",
            RequiresReboot: false,
            RiskLevel: "Low",
            IsSupportedOnCurrentOs: true,
            UnsupportedReason: null));

        return tweaks;
    }

    public async Task<RollbackTransaction> ApplyTweakAsync(string tweakId, bool enable, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tweakId);

        if (_antiCheatGuard.IsProtectedSessionActive() && !tweakId.Equals("game_mode_on", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Aktif anti-cheat oturumu tespit edildi. Sistem/güç/kayıt defteri değişiklikleri güvenlik için donduruldu.");
        }

        RollbackTransaction tx = await _journal.BeginTransactionAsync(
            title: $"Optimizer Tweak: {tweakId} ({(enable ? "Enable" : "Disable")})",
            initiatedBy: "WindowsOptimizerService",
            ct).ConfigureAwait(false);

        try
        {
            bool requiresReboot = false;
            switch (tweakId.ToLowerInvariant())
            {
                case "fast_startup_off":
                    requiresReboot = true;
                    await _journal.WriteRegistryValueTransactionalAsync(
                        tx.TransactionId,
                        RegistryHive.LocalMachine,
                        @"SYSTEM\CurrentControlSet\Control\Session Manager\Power",
                        "HiberbootEnabled",
                        enable ? 0 : 1,
                        RegistryValueKind.DWord,
                        enable ? "Disable Fast Startup (HiberbootEnabled=0)" : "Enable Fast Startup (HiberbootEnabled=1)",
                        requiresReboot: true,
                        ct).ConfigureAwait(false);
                    break;

                case "game_mode_on":
                    await _journal.WriteRegistryValueTransactionalAsync(
                        tx.TransactionId,
                        RegistryHive.CurrentUser,
                        @"Software\Microsoft\GameBar",
                        "AutoGameModeEnabled",
                        enable ? 1 : 0,
                        RegistryValueKind.DWord,
                        enable ? "Enable Windows Game Mode" : "Disable Windows Game Mode",
                        requiresReboot: false,
                        ct).ConfigureAwait(false);
                    break;

                case "hags_on":
                    requiresReboot = true;
                    await _journal.WriteRegistryValueTransactionalAsync(
                        tx.TransactionId,
                        RegistryHive.LocalMachine,
                        @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
                        "HwSchMode",
                        enable ? 2 : 1,
                        RegistryValueKind.DWord,
                        enable ? "Enable HAGS (HwSchMode=2)" : "Disable HAGS (HwSchMode=1)",
                        requiresReboot: true,
                        ct).ConfigureAwait(false);
                    break;

                case "mpo_disable":
                    requiresReboot = true;
                    await _journal.WriteRegistryValueTransactionalAsync(
                        tx.TransactionId,
                        RegistryHive.LocalMachine,
                        @"SOFTWARE\Microsoft\Windows\Dwm",
                        "OverlayTestMode",
                        enable ? 5 : null,
                        RegistryValueKind.DWord,
                        enable ? "Disable MPO (OverlayTestMode=5)" : "Restore Default MPO (Delete OverlayTestMode)",
                        requiresReboot: true,
                        ct).ConfigureAwait(false);
                    break;

                case "power_usb_suspend_off":
                    await ApplyClonedPowerSettingAcAsync(tx.TransactionId, SubgroupUsb, SettingUsbSelectiveSuspend, enable ? 0u : 1u, "USB Selective Suspend (AC)", ct).ConfigureAwait(false);
                    break;

                case "power_pcie_aspm_off":
                    await ApplyClonedPowerSettingAcAsync(tx.TransactionId, SubgroupPcie, SettingPcieAspm, enable ? 0u : 2u, "PCIe ASPM (AC)", ct).ConfigureAwait(false);
                    break;

                case "power_nvme_apst_off":
                    await ApplyClonedPowerSettingAcAsync(tx.TransactionId, SubgroupDisk, SettingNvmePrimaryIdle, enable ? 0u : 100u, "NVMe Primary Idle Timeout (AC)", ct).ConfigureAwait(false);
                    break;

                default:
                    throw new ArgumentException($"Unknown tweakId: '{tweakId}'.", nameof(tweakId));
            }

            return await _journal.TransitionStateAsync(
                tx.TransactionId,
                requiresReboot ? RollbackState.PendingReboot : RollbackState.Applied,
                null,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await _journal.RollbackAsync(tx.TransactionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve original exception if rollback also reports an error.
            }

            throw new InvalidOperationException($"Optimizer tweak '{tweakId}' failed: {ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyList<PowerPlanSettingState>> GetPowerPlanSettingsAsync(CancellationToken ct = default)
    {
        (Guid activeGuid, string activeName) = await GetActivePowerSchemeAsync(ct).ConfigureAwait(false);
        if (activeGuid == Guid.Empty)
        {
            return [];
        }

        var results = new List<PowerPlanSettingState>(TrackedPowerSettings.Length);
        foreach ((Guid subgroup, Guid setting, string name, uint recommendedAc) in TrackedPowerSettings)
        {
            ct.ThrowIfCancellationRequested();
            (uint ac, uint dc, bool ok) = await QueryPowerSettingAsync(activeGuid, subgroup, setting, ct).ConfigureAwait(false);
            if (!ok)
            {
                continue;
            }

            results.Add(new PowerPlanSettingState(
                SchemeGuid: activeGuid,
                SchemeName: activeName,
                SubgroupGuid: subgroup,
                SettingGuid: setting,
                SettingName: name,
                AcValue: ac,
                DcValue: dc,
                RecommendedAcValue: recommendedAc,
                IsActiveScheme: true));
        }

        return results;
    }

    public Task<IReadOnlyList<DriverAgeReport>> InspectDriverAgesAsync(CancellationToken ct = default)
    {
        var reports = new List<DriverAgeReport>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        foreach (string classGuid in InspectedDeviceClassGuids)
        {
            ct.ThrowIfCancellationRequested();
            string classPath = $@"SYSTEM\CurrentControlSet\Control\Class\{classGuid}";
            using RegistryKey? classKey = hklm.OpenSubKey(classPath, writable: false);
            if (classKey is null)
            {
                continue;
            }

            string className = classKey.GetValue("Class")?.ToString() ?? classGuid;
            foreach (string sub in classKey.GetSubKeyNames())
            {
                if (sub.Length != 4 || !int.TryParse(sub, out _))
                {
                    continue;
                }

                using RegistryKey? devKey = classKey.OpenSubKey(sub, writable: false);
                if (devKey is null)
                {
                    continue;
                }

                string? desc = devKey.GetValue("DriverDesc")?.ToString();
                if (string.IsNullOrWhiteSpace(desc))
                {
                    continue;
                }

                string version = devKey.GetValue("DriverVersion")?.ToString() ?? "Unknown";
                string provider = devKey.GetValue("ProviderName")?.ToString() ?? "Unknown";
                string inf = devKey.GetValue("InfPath")?.ToString() ?? string.Empty;
                string? dateStr = devKey.GetValue("DriverDate")?.ToString();

                DateTimeOffset? parsedDate = ParseDriverDate(dateStr);
                int? ageDays = parsedDate.HasValue ? (int)(now - parsedDate.Value).TotalDays : null;
                bool isOutdated = ageDays.HasValue && ageDays.Value > 365 &&
                    !provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase);

                string recommendation = BuildDriverVendorRecommendation(desc, provider, isOutdated);

                reports.Add(new DriverAgeReport(
                    DeviceName: desc,
                    DeviceClass: className,
                    DriverName: string.IsNullOrWhiteSpace(inf) ? provider : $"{provider} ({inf})",
                    DriverVersion: version,
                    DriverDateUtc: parsedDate,
                    AgeDays: ageDays,
                    IsOutdated: isOutdated,
                    Recommendation: recommendation));
            }
        }

        return Task.FromResult<IReadOnlyList<DriverAgeReport>>(reports);
    }

    public async Task<IReadOnlyList<PreFlightCheckItem>> RunPreFlightChecksAsync(CancellationToken ct = default)
    {
        var items = new List<PreFlightCheckItem>();

        // 1. System Uptime
        TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        bool uptimeOk = uptime.TotalDays < 7;
        items.Add(new PreFlightCheckItem(
            CheckId: "uptime",
            Name: "Sistem Çalışma Süresi (Uptime)",
            Passed: uptimeOk,
            Severity: uptimeOk ? FindingSeverity.Info : FindingSeverity.Medium,
            CurrentState: $"{uptime.Days}g {uptime.Hours}s {uptime.Minutes}dk",
            ExpectedState: "< 7 gün (temiz çekirdek durumu)",
            RemediationHint: uptimeOk ? null : "Uzun uptime sonrası tam Yeniden Başlatma (Restart) önerilir."));

        // 2. Pending Reboot
        bool pendingReboot = IsRebootPending();
        items.Add(new PreFlightCheckItem(
            CheckId: "pending_reboot",
            Name: "Bekleyen Sistem Yeniden Başlatması",
            Passed: !pendingReboot,
            Severity: pendingReboot ? FindingSeverity.High : FindingSeverity.Info,
            CurrentState: pendingReboot ? "Bekleyen Yeniden Başlatma Var" : "Temiz",
            ExpectedState: "Temiz",
            RemediationHint: pendingReboot ? "A/B gecikme ölçümünden önce sistemi yeniden başlatın." : null));

        // 3. OS / NVMe Free Space < 15%
        try
        {
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var drive = new DriveInfo(sysRoot);
            if (drive.IsReady && drive.TotalSize > 0)
            {
                double freePct = (double)drive.AvailableFreeSpace / drive.TotalSize * 100.0;
                bool spaceOk = freePct >= 15.0;
                items.Add(new PreFlightCheckItem(
                    CheckId: "nvme_free_space",
                    Name: $"Sistem Sürücüsü ({drive.Name}) Boş Alan",
                    Passed: spaceOk,
                    Severity: spaceOk ? FindingSeverity.Info : FindingSeverity.High,
                    CurrentState: $"%{freePct:F1} boş ({drive.AvailableFreeSpace / (1024d * 1024 * 1024):F1} GB)",
                    ExpectedState: ">= %15 boş alan (SLC önbellek sağlığı)",
                    RemediationHint: spaceOk ? null : "NVMe SLC önbelleğinin yavaşlamaması için en az %15 boş alan açın."));
            }
        }
        catch
        {
            // Ignore drive probe failures.
        }

        // 4. Running Overlays
        List<string> activeOverlays = DetectRunningOverlays();
        bool overlaysOk = activeOverlays.Count == 0;
        items.Add(new PreFlightCheckItem(
            CheckId: "active_overlays",
            Name: "Aktif Ekran Katmanları (Overlays)",
            Passed: overlaysOk,
            Severity: overlaysOk ? FindingSeverity.Info : FindingSeverity.Medium,
            CurrentState: overlaysOk ? "Tespit Edilmedi" : string.Join(", ", activeOverlays),
            ExpectedState: "Benchmark sırasında kapalı",
            RemediationHint: overlaysOk ? null : "Frame-time sapmalarını önlemek için ölçüm öncesi overlay yazılımlarını kapatın."));

        // 5. OEM Power Plan Hijack (Event ID 12)
        (bool hijackDetected, string hijackDetail) = await DetectOemPowerPlanHijackAsync(ct).ConfigureAwait(false);
        items.Add(new PreFlightCheckItem(
            CheckId: "oem_power_hijack",
            Name: "OEM Güç Planı Değişikliği (Event ID 12)",
            Passed: !hijackDetected,
            Severity: hijackDetected ? FindingSeverity.Medium : FindingSeverity.Info,
            CurrentState: hijackDetail,
            ExpectedState: "Son 24 saatte beklenmeyen plan değişimi yok",
            RemediationHint: hijackDetected ? "Armoury Crate / Vantage / Dragon Center gibi OEM yazılımlarının güç planını ezmediğinden emin olun." : null));

        // 6. Anti-Cheat Freeze Status
        IReadOnlyList<string> activeAntiCheats = _antiCheatGuard.GetActiveAntiCheats();
        bool acClear = activeAntiCheats.Count == 0;
        items.Add(new PreFlightCheckItem(
            CheckId: "anticheat_active",
            Name: "Aktif Anti-Cheat Koruması",
            Passed: acClear,
            Severity: acClear ? FindingSeverity.Info : FindingSeverity.High,
            CurrentState: acClear ? "Aktif anti-cheat yok" : $"Aktif: {string.Join(", ", activeAntiCheats)}",
            ExpectedState: "Donanım/IRQ değişikliği öncesi kapalı",
            RemediationHint: acClear ? null : "Anti-cheat aktifken çekirdek/PCI değişiklikleri güvenlik nedeniyle kilitlidir."));

        // 7. Startup Items Count
        int startupCount = CountStartupEntries();
        bool startupOk = startupCount <= 12;
        items.Add(new PreFlightCheckItem(
            CheckId: "startup_items",
            Name: "Başlangıç Programları (Run Keys)",
            Passed: startupOk,
            Severity: startupOk ? FindingSeverity.Info : FindingSeverity.Low,
            CurrentState: $"{startupCount} kayıt",
            ExpectedState: "<= 12 kayıt",
            RemediationHint: startupOk ? null : "Gereksiz başlangıç yazılımlarını Görev Yöneticisi üzerinden devre dışı bırakın."));

        await Task.CompletedTask;
        return items;
    }

    public IReadOnlyList<SnakeOilItem> GetSnakeOilCatalog()
    {
        return
        [
            new SnakeOilItem(
                MythId: "bcdedit_useplatformclock",
                Name: "bcdedit /set useplatformclock true (HPET Zorlama)",
                ClaimedBenefit: "Giriş gecikmesini ve FPS istikrarını artırdığı iddia edilir.",
                RealitySummary: "Windows'u hızlı Invariant TSC yerine yavaş HPET donanım sayacına zorlayarak QPC okuma maliyetini 10-30x artırır ve FPS/frame-time performansını düşürür.",
                EvidenceReferences: ["Microsoft Windows Hardware Timing Docs", "TSC vs HPET QPC Benchmark"],
                RiskIfApplied: "High — Ölçülebilir FPS düşüşü ve mikro takılma artışı."),
            new SnakeOilItem(
                MythId: "timer_resolution_05ms",
                Name: "Global TimerResolution 0.5ms Sabitleme",
                ClaimedBenefit: "Her oyunda input lag düşürdüğü iddia edilir.",
                RealitySummary: "Windows 11 22H2+ sistemlerde GlobalTimerResolutionRequests varsayılan olarak süreç bazlı izole edilmiştir; sürekli 0.5ms kesme fırtınası CPU C-state/boost verimliliğini bozabilir.",
                EvidenceReferences: ["Windows 11 Timer Resolution Architecture (Microsoft)"],
                RiskIfApplied: "Medium — Gereksiz güç tüketimi, ısınma ve boost frekansı kaybı."),
            new SnakeOilItem(
                MythId: "disable_paging_executive",
                Name: "DisablePagingExecutive = 1",
                ClaimedBenefit: "Çekirdeği RAM'de kilitleyerek hızlandırdığı iddia edilir.",
                RealitySummary: "Modern 16GB+ x64 sistemlerde Windows zaten aktif çekirdek kodunu bellek baskısı olmadıkça disk belleğine atmaz; kanıtlanmış frame-time kazancı yoktur.",
                EvidenceReferences: ["Windows Internals 7th Ed."],
                RiskIfApplied: "Low — Bellek baskısı altında stabilite riski, sıfır kazanç."),
            new SnakeOilItem(
                MythId: "hard_affinity_anticheat",
                Name: "Anti-Cheat Korumalı Oyunlara Hard Affinity / Process Handle Enjeksiyonu",
                ClaimedBenefit: "Oyunu belirli çekirdeklere kilitleyerek FPS artırdığı iddia edilir.",
                RealitySummary: "Vanguard, EAC, BattlEye ve FACEIT korumalı süreçlere müdahale etmeye çalışmak oyun çökmesine veya güvenlik ihlali uyarısına yol açabilir. LatencyForge bu süreçlere asla dokunmaz.",
                EvidenceReferences: ["PPL Protection & Anti-Cheat Safety Policy"],
                RiskIfApplied: "Critical — Oyun çökmesi veya anti-cheat güvenlik uyarısı."),
            new SnakeOilItem(
                MythId: "nagle_tcp_placebo",
                Name: "TcpAckFrequency / TCPNoDelay ile UDP Oyun Ping Düşürme",
                ClaimedBenefit: "Valorant/CS2/Apex pingini düşürdüğü iddia edilir.",
                RealitySummary: "Rekabetçi FPS oyunları gerçek zamanlı paketler için TCP değil UDP kullanır; Nagle algoritması UDP trafiğine hiç etki etmez.",
                EvidenceReferences: ["RFC 896 / Modern Game Networking Architecture"],
                RiskIfApplied: "Low — Normal TCP indirmelerinde gereksiz paket yükü.")
        ];
    }

    /// <summary>
    /// Ensures a safe LatencyForge cloned power scheme exists (never deletes or modifies existing user schemes)
    /// and updates its AC value with WAL rollback metadata.
    /// </summary>
    private async Task ApplyClonedPowerSettingAcAsync(
        string transactionId,
        Guid subgroup,
        Guid setting,
        uint newAcValue,
        string description,
        CancellationToken ct)
    {
        (Guid activeGuid, string activeName) = await GetActivePowerSchemeAsync(ct).ConfigureAwait(false);
        if (activeGuid == Guid.Empty)
        {
            throw new InvalidOperationException("Aktif Windows güç planı okunamadı.");
        }

        Guid targetScheme = activeGuid;
        if (!activeName.Contains("LatencyForge", StringComparison.OrdinalIgnoreCase))
        {
            // Backup current active plan as .pow first
            string powBackup = Path.Combine(_journal.BaseDirectory, $"power_backup_{activeGuid:N}_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}.pow");
            await TransactionalJournal.ExportPowerSchemeAsync(activeGuid, powBackup, ct).ConfigureAwait(false);

            // Clone active scheme so user's original plan is untouched
            (int dupExit, string dupOut, string dupErr) = await TransactionalJournal.RunPowerCfgAsync($"/duplicatescheme {activeGuid:D}", ct).ConfigureAwait(false);
            if (dupExit != 0)
            {
                throw new InvalidOperationException($"Güç planı klonlanamadı: {dupErr.Trim()}");
            }

            Match m = GuidRegex().Match(dupOut);
            if (!m.Success || !Guid.TryParse(m.Value, out targetScheme))
            {
                throw new InvalidOperationException($"Klonlanan güç planı GUID'i ayrıştırılamadı: {dupOut.Trim()}");
            }

            (int nameExit, _, string nameErr) = await TransactionalJournal.RunPowerCfgAsync(
                $"/changename {targetScheme:D} \"LatencyForge Low-Latency (Cloned)\" \"Safe cloned power scheme created by LatencyForge\"", ct).ConfigureAwait(false);
            if (nameExit != 0)
            {
                throw new InvalidOperationException($"Klonlanan güç planı adlandırılamadı: {nameErr.Trim()}");
            }

            await _journal.RecordOperationAsync(transactionId, new RollbackOperation(
                OperationId: $"op_{Guid.NewGuid().ToString("N")[..10]}",
                OperationType: "PowerPlanExport",
                TargetIdentifier: targetScheme.ToString("D"),
                Description: $"Cloned power scheme from '{activeName}' ({activeGuid:D})",
                BeforeRegistry: null,
                AfterRegistry: null,
                BeforePayloadJson: JsonSerializer.Serialize(new { powPath = powBackup, previousActiveScheme = activeGuid.ToString("D"), clonedScheme = targetScheme.ToString("D") }),
                AfterPayloadJson: JsonSerializer.Serialize(new { clonedScheme = targetScheme.ToString("D") }),
                RequiresReboot: false,
                ExecutedAtUtc: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
        }

        (uint beforeAc, uint beforeDc, bool queryOk) = await QueryPowerSettingAsync(targetScheme, subgroup, setting, ct).ConfigureAwait(false);
        if (!queryOk)
        {
            throw new InvalidOperationException($"Güç ayarı okunamadığı için değişiklik iptal edildi: {subgroup:D}/{setting:D}");
        }

        await _journal.RecordOperationAsync(transactionId, new RollbackOperation(
            OperationId: $"op_{Guid.NewGuid().ToString("N")[..10]}",
            OperationType: "PowerPlanValue",
            TargetIdentifier: $"{targetScheme:D}/{subgroup:D}/{setting:D}",
            Description: description,
            BeforeRegistry: null,
            AfterRegistry: null,
            BeforePayloadJson: JsonSerializer.Serialize(new { schemeGuid = targetScheme.ToString("D"), subgroupGuid = subgroup.ToString("D"), settingGuid = setting.ToString("D"), acValue = beforeAc, dcValue = beforeDc }),
            AfterPayloadJson: JsonSerializer.Serialize(new { schemeGuid = targetScheme.ToString("D"), subgroupGuid = subgroup.ToString("D"), settingGuid = setting.ToString("D"), acValue = newAcValue, dcValue = beforeDc }),
            RequiresReboot: false,
            ExecutedAtUtc: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        (int setExit, _, string setErr) = await TransactionalJournal.RunPowerCfgAsync(
            $"/setacvalueindex {targetScheme:D} {subgroup:D} {setting:D} {newAcValue}", ct).ConfigureAwait(false);
        if (setExit != 0)
        {
            throw new InvalidOperationException($"powercfg /setacvalueindex failed: {setErr.Trim()}");
        }

        (int activeExit, _, string activeErr) = await TransactionalJournal.RunPowerCfgAsync($"/setactive {targetScheme:D}", ct).ConfigureAwait(false);
        if (activeExit != 0)
        {
            throw new InvalidOperationException($"powercfg /setactive failed: {activeErr.Trim()}");
        }
    }

    private static async Task<(Guid SchemeGuid, string SchemeName)> GetActivePowerSchemeAsync(CancellationToken ct)
    {
        (int exit, string stdout, _) = await TransactionalJournal.RunPowerCfgAsync("/getactivescheme", ct).ConfigureAwait(false);
        if (exit != 0)
        {
            return (Guid.Empty, string.Empty);
        }

        Match m = GuidRegex().Match(stdout);
        if (!m.Success || !Guid.TryParse(m.Value, out Guid guid))
        {
            return (Guid.Empty, string.Empty);
        }

        Match nameMatch = ParenNameRegex().Match(stdout);
        string name = nameMatch.Success ? nameMatch.Groups[1].Value.Trim() : guid.ToString("D");
        return (guid, name);
    }

    private static async Task<(uint Ac, uint Dc, bool Success)> QueryPowerSettingAsync(Guid scheme, Guid subgroup, Guid setting, CancellationToken ct)
    {
        (int exit, string stdout, _) = await TransactionalJournal.RunPowerCfgAsync($"/query {scheme:D} {subgroup:D} {setting:D}", ct).ConfigureAwait(false);
        if (exit != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return (0, 0, false);
        }

        // Works across English and localized Windows (matches hex 0xXXXXXXXX lines at the end of setting block).
        MatchCollection hexMatches = HexValueRegex().Matches(stdout);
        if (hexMatches.Count < 2)
        {
            return (0, 0, false);
        }

        string acHex = hexMatches[^2].Groups[1].Value;
        string dcHex = hexMatches[^1].Groups[1].Value;
        if (uint.TryParse(acHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint ac) &&
            uint.TryParse(dcHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint dc))
        {
            return (ac, dc, true);
        }

        return (0, 0, false);
    }

    private static async Task<(bool HijackDetected, string Detail)> DetectOemPowerPlanHijackAsync(CancellationToken ct)
    {
        try
        {
            const string xpath = "*[System[Provider[@Name='Microsoft-Windows-UserModePowerService'] and (EventID=12) and TimeCreated[timediff(@SystemTime) <= 86400000]]]";
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "wevtutil.exe",
                    Arguments = $"qe System /q:\"{xpath}\" /c:10 /f:Xml",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            proc.Start();
            string stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);

            int count = 0;
            int idx = 0;
            while ((idx = stdout.IndexOf("<Event ", idx, StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx += 7;
            }

            if (count > 2)
            {
                return (true, $"Son 24 saatte {count} kez güç planı değişikliği (Event ID 12) algılandı.");
            }

            return (false, count == 0 ? "Temiz (0 olay)" : $"Normal ({count} olay)");
        }
        catch
        {
            return (false, "Event Log okunamadı (yetki veya servis kısıtı)");
        }
    }

    private static bool IsRebootPending()
    {
        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? cbs = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", false);
        if (cbs is not null)
        {
            return true;
        }

        using RegistryKey? wu = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", false);
        if (wu is not null)
        {
            return true;
        }

        using RegistryKey? sm = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager", false);
        if (sm?.GetValue("PendingFileRenameOperations") is string[] pending && pending.Length > 0)
        {
            return true;
        }

        return false;
    }

    private static List<string> DetectRunningOverlays()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Process proc in Process.GetProcesses())
        {
            try
            {
                string name = proc.ProcessName;
                foreach (string overlay in KnownOverlayProcesses)
                {
                    if (name.Contains(overlay, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(name);
                    }
                }
            }
            catch
            {
                // Ignore exited/inaccessible processes.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return [.. found];
    }

    private static int CountStartupEntries()
    {
        int count = 0;
        count += CountKeyValues(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run");
        count += CountKeyValues(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
        count += CountKeyValues(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run");
        return count;
    }

    private static int CountKeyValues(RegistryHive hive, string subKey)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using RegistryKey? key = baseKey.OpenSubKey(subKey, false);
            return key?.ValueCount ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private static int? ReadDword(RegistryHive hive, string subKey, string valueName)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using RegistryKey? key = baseKey.OpenSubKey(subKey, false);
            object? val = key?.GetValue(valueName);
            return val is null ? null : Convert.ToInt32(val, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset? ParseDriverDate(string? dateStr)
    {
        if (string.IsNullOrWhiteSpace(dateStr))
        {
            return null;
        }

        string[] formats = ["M-d-yyyy", "MM-dd-yyyy", "yyyy-MM-dd", "M/d/yyyy"];
        if (DateTime.TryParseExact(dateStr.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTime dt))
        {
            return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
        }

        return null;
    }

    private static string BuildDriverVendorRecommendation(string desc, string provider, bool isOutdated)
    {
        if (!isOutdated)
        {
            return "Güncel (365 günden yeni).";
        }

        string combined = $"{desc} {provider}";
        if (combined.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
        {
            return "Eski sürücü (>1 yıl). Resmi NVIDIA sürücüsünü indirin: https://www.nvidia.com/Download/index.aspx";
        }
        if (combined.Contains("AMD", StringComparison.OrdinalIgnoreCase) || combined.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
        {
            return "Eski sürücü (>1 yıl). Resmi AMD Adrenalin/Chipset sürücüsünü indirin: https://www.amd.com/en/support";
        }
        if (combined.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            return "Eski sürücü (>1 yıl). Resmi Intel sürücü destek sayfasını kontrol edin: https://www.intel.com/content/www/us/en/download-center/home.html";
        }
        if (combined.Contains("Realtek", StringComparison.OrdinalIgnoreCase))
        {
            return "Eski sürücü (>1 yıl). Anakart üreticisi veya resmi Realtek ağ/ses sürücüsünü güncelleyin.";
        }

        return "Eski sürücü (>1 yıl). Donanım üreticisinin resmi destek sayfasından güncel sürümü kontrol edin.";
    }

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"\(([^)]+)\)")]
    private static partial Regex ParenNameRegex();

    [GeneratedRegex(@"0x([0-9a-fA-F]{8})")]
    private static partial Regex HexValueRegex();
}

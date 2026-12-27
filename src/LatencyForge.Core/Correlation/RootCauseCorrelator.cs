using System.Globalization;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;

namespace LatencyForge.Core.Correlation;

/// <summary>
/// Correlates ETW DPC/ISR spikes, CPU 0 saturation, ReadyThread-&gt;CSwitch wakeup delays,
/// hard pagefaults/Disk I/O stalls, GPU telemetry throttling, Event Log incidents, and
/// capture health onto a unified QPC timeline to produce ranked root-cause findings.
/// </summary>
public sealed class RootCauseCorrelator : IRootCauseCorrelator
{
    private const double Cpu0DpcLoadWarningPercent = 5.0;
    private const double Cpu0DpcLoadHighPercent = 10.0;
    private const double Cpu0DpcLoadCriticalPercent = 15.0;

    private const double DriverDpcMediumUs = 500.0;
    private const double DriverDpcHighUs = 1_000.0;
    private const double DriverDpcCriticalUs = 2_000.0;
    private const double DriverIsrHighUs = 500.0;
    private const double DriverIsrCriticalUs = 1_000.0;

    private const double WakeupP99MediumUs = 500.0;
    private const double WakeupP99HighUs = 1_000.0;
    private const double WakeupMaxMediumUs = 2_000.0;
    private const double WakeupMaxHighUs = 4_000.0;

    private const double RingUtilizationWarningPercent = 85.0;
    private const double GpuTempHighC = 85.0;
    private const double GpuTempCriticalC = 92.0;
    private const double VramPressureRatio = 0.92;

    private static readonly long StutterQpcTolerance = QpcClock.MicrosecondsToQpc(5_000.0);        // ±5 ms
    private static readonly long IncidentQpcTolerance = QpcClock.MicrosecondsToQpc(500_000.0);   // ±500 ms
    private static readonly TimeSpan IncidentUtcTolerance = TimeSpan.FromMilliseconds(500);

    public IReadOnlyList<RootCauseFinding> Analyze(
        SessionSnapshot snapshot,
        CpuTopologySnapshot? topology = null,
        IReadOnlyList<PciDeviceIrqInfo>? pciDevices = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        List<RootCauseFinding> findings = [];
        IReadOnlyList<StutterEvent> stutters = snapshot.RecentStutters ?? [];
        IReadOnlyList<DriverLatencyStats> drivers = snapshot.DriverStats ?? [];
        IReadOnlyList<CpuLatencyStats> cpus = snapshot.CpuStats ?? [];
        IReadOnlyList<EventLogIncident> incidents = snapshot.RecentIncidents ?? [];

        AnalyzeCaptureValidity(snapshot.Health, findings);
        AnalyzeDriverDpcIsrSpikes(drivers, stutters, topology, pciDevices, findings);
        AnalyzeCpu0Saturation(cpus, snapshot.DurationSeconds, stutters, findings);
        AnalyzeWakeupLatency(snapshot.WakeupStats, stutters, topology, findings);
        AnalyzeMemoryAndDiskStalls(cpus, snapshot.DurationSeconds, stutters, findings);
        AnalyzeEventLogIncidents(incidents, stutters, findings);
        AnalyzeGpuTelemetry(snapshot.LatestGpuSample, stutters, findings);
        AnalyzeFramePacingSummary(snapshot.FrameMetrics, stutters, findings);

        return findings
            .OrderByDescending(static f => f.Severity)
            .ThenByDescending(static f => f.ConfidenceScore)
            .ThenByDescending(static f => f.RelatedStutterEventIds.Count)
            .ThenBy(static f => f.FindingId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsCaptureValid(CollectorSelfHealth? health)
    {
        if (health is null)
        {
            return false;
        }

        return health.IsRunning
            && health.IsElevated
            && health.EtwSessionActive
            && health.EventsDroppedTotal == 0
            && health.RingBufferUtilizationPercent < RingUtilizationWarningPercent
            && (health.ActiveWarnings is null || health.ActiveWarnings.Count == 0);
    }

    private static void AnalyzeCaptureValidity(CollectorSelfHealth? health, List<RootCauseFinding> findings)
    {
        if (health is null)
        {
            findings.Add(new RootCauseFinding(
                FindingId: "CAPTURE-HEALTH-MISSING",
                Category: "CaptureHealth",
                Severity: FindingSeverity.High,
                Title: "Ölçüm Toplayıcı Sağlık Verisi Eksik",
                EvidenceSummary: "Toplayıcı sağlık telemetrisi alınamadı; oturum verilerinin bütünlüğü doğrulanamıyor.",
                ConfidenceScore: 0.95,
                AffectedDriverOrComponent: "LatencyForge.Collector",
                RecommendedAction: "Ölçümü yönetici (Administrator) yetkisiyle yeniden başlatın ve ETW oturum durumunu doğrulayın.",
                IsAutoFixable: false,
                RelatedStutterEventIds: []));
            return;
        }

        List<string> issues = [];
        FindingSeverity severity = FindingSeverity.Info;

        if (!health.IsElevated)
        {
            issues.Add("Yönetici (Administrator) yetkisi yok; çekirdek ETW olayları eksik olabilir");
            severity = MaxSeverity(severity, FindingSeverity.High);
        }

        if (!health.IsRunning || !health.EtwSessionActive)
        {
            issues.Add("ETW çekirdek oturumu etkin değil veya toplayıcı durmuş");
            severity = MaxSeverity(severity, FindingSeverity.High);
        }

        if (health.EventsDroppedTotal > 0)
        {
            issues.Add($"{health.EventsDroppedTotal:N0} ETW olayı düşürüldü (EventsLost/RingDrops)");
            severity = MaxSeverity(severity, health.EventsDroppedTotal >= 100 ? FindingSeverity.High : FindingSeverity.Medium);
        }

        if (health.RingBufferUtilizationPercent >= RingUtilizationWarningPercent)
        {
            issues.Add($"Ring buffer doluluk oranı %{health.RingBufferUtilizationPercent:F1} (taşma riski)");
            severity = MaxSeverity(severity, FindingSeverity.Medium);
        }

        if (health.ActiveWarnings is { Count: > 0 })
        {
            issues.Add($"Aktif toplayıcı uyarıları: {string.Join("; ", health.ActiveWarnings)}");
            severity = MaxSeverity(severity, FindingSeverity.Medium);
        }

        if (issues.Count == 0)
        {
            return;
        }

        findings.Add(new RootCauseFinding(
            FindingId: "CAPTURE-VALIDITY-WARNING",
            Category: "CaptureHealth",
            Severity: severity,
            Title: "Ölçüm Geçerliliği Uyarısı (Eksik veya Düşürülen Olaylar)",
            EvidenceSummary: $"Ölçüm bütünlüğü etkilendi: {string.Join(" | ", issues)}. Bu oturum A/B karşılaştırmalarında dikkatle değerlendirilmelidir.",
            ConfidenceScore: 0.98,
            AffectedDriverOrComponent: "LatencyForge.Collector",
            RecommendedAction: "Arka plandaki yoğun I/O veya diğer ETW izleyicilerini kapatarak ölçümü yeniden alın.",
            IsAutoFixable: false,
            RelatedStutterEventIds: []));
    }

    private static void AnalyzeDriverDpcIsrSpikes(
        IReadOnlyList<DriverLatencyStats> drivers,
        IReadOnlyList<StutterEvent> stutters,
        CpuTopologySnapshot? topology,
        IReadOnlyList<PciDeviceIrqInfo>? pciDevices,
        List<RootCauseFinding> findings)
    {
        foreach (DriverLatencyStats driver in drivers)
        {
            if (string.IsNullOrWhiteSpace(driver.DriverName))
            {
                continue;
            }

            List<string> correlatedStutters = FindDriverCorrelatedStutters(driver, stutters);
            bool hasSevereDpc = driver.MaxDpcUs >= DriverDpcMediumUs || driver.P99DpcUs >= 250.0;
            bool hasSevereIsr = driver.MaxIsrUs >= DriverIsrHighUs;

            if (!hasSevereDpc && !hasSevereIsr && correlatedStutters.Count == 0)
            {
                continue;
            }

            FindingSeverity severity = FindingSeverity.Low;
            if (driver.MaxDpcUs >= DriverDpcCriticalUs || driver.MaxIsrUs >= DriverIsrCriticalUs || driver.P99DpcUs >= DriverDpcHighUs)
            {
                severity = FindingSeverity.Critical;
            }
            else if (driver.MaxDpcUs >= DriverDpcHighUs || driver.MaxIsrUs >= DriverIsrHighUs || driver.P99DpcUs >= DriverDpcMediumUs || correlatedStutters.Count >= 2)
            {
                severity = FindingSeverity.High;
            }
            else if (driver.MaxDpcUs >= DriverDpcMediumUs || correlatedStutters.Count == 1)
            {
                severity = FindingSeverity.Medium;
            }

            double confidence = 0.55;
            if (driver.MaxDpcUs >= DriverDpcHighUs || driver.MaxIsrUs >= DriverIsrHighUs)
            {
                confidence += 0.15;
            }
            if (correlatedStutters.Count > 0)
            {
                confidence += Math.Min(0.25, 0.12 + correlatedStutters.Count * 0.04);
            }

            PciDeviceIrqInfo? matchedPci = MatchPciDevice(driver.DriverName, pciDevices);
            bool pciMsiMissing = matchedPci is { MsiSupported: true, MsiEnabled: false };
            bool pciOnCpu0OrGameCore = matchedPci is not null && IsDeviceSharingCpu0OrGameCores(matchedPci, topology);
            if (pciMsiMissing || pciOnCpu0OrGameCore)
            {
                confidence += 0.08;
            }

            confidence = Math.Clamp(confidence, 0.1, 0.99);

            List<string> evidenceParts =
            [
                $"Maks DPC: {driver.MaxDpcUs:F0} µs",
                $"P99 DPC: {driver.P99DpcUs:F0} µs",
                $"Maks ISR: {driver.MaxIsrUs:F0} µs",
                $"Toplam DPC: {driver.TotalDpcUs / 1000.0:F2} ms ({driver.DpcCount:N0} çağrı)"
            ];

            if (correlatedStutters.Count > 0)
            {
                evidenceParts.Add($"{correlatedStutters.Count} kare takılması (stutter) ile QPC zaman çizelgesinde örtüştü");
            }

            if (matchedPci is not null)
            {
                if (pciMsiMissing)
                {
                    evidenceParts.Add($"PCI aygıtı ({matchedPci.FriendlyName}) MSI destekliyor ancak MSI devre dışı");
                }
                if (pciOnCpu0OrGameCore)
                {
                    evidenceParts.Add($"IRQ kesmeleri CPU 0 veya oyun çekirdekleriyle çakışıyor (CPU: {string.Join(",", matchedPci.AssignedCpuIndices)})");
                }
            }

            string normalized = NormalizeDriverKey(driver.DriverName);
            bool isAutoFixable = matchedPci is not null && (pciMsiMissing || pciOnCpu0OrGameCore);
            string recommendedAction = BuildDriverRecommendation(normalized, matchedPci, pciMsiMissing, pciOnCpu0OrGameCore);

            findings.Add(new RootCauseFinding(
                FindingId: $"DPC-{normalized.ToUpperInvariant()}",
                Category: "DriverDpcIsr",
                Severity: severity,
                Title: $"Yüksek DPC/ISR Gecikmesi: {driver.DriverName}",
                EvidenceSummary: string.Join(" | ", evidenceParts) + ".",
                ConfidenceScore: Math.Round(confidence, 2),
                AffectedDriverOrComponent: driver.DriverName,
                RecommendedAction: recommendedAction,
                IsAutoFixable: isAutoFixable,
                RelatedStutterEventIds: correlatedStutters));
        }
    }

    private static void AnalyzeCpu0Saturation(
        IReadOnlyList<CpuLatencyStats> cpus,
        double durationSeconds,
        IReadOnlyList<StutterEvent> stutters,
        List<RootCauseFinding> findings)
    {
        CpuLatencyStats? cpu0 = cpus.FirstOrDefault(static c => c.CpuIndex == 0);
        if (cpu0 is null)
        {
            return;
        }

        double dpcLoadPercent = ComputeCpuDpcLoadPercent(cpu0, durationSeconds);
        double totalAllCpuDpcUs = cpus.Sum(static c => c.TotalDpcUs);
        double cpu0SharePercent = totalAllCpuDpcUs > 0 ? (cpu0.TotalDpcUs / totalAllCpuDpcUs) * 100.0 : 0.0;

        if (dpcLoadPercent <= Cpu0DpcLoadWarningPercent)
        {
            return;
        }

        FindingSeverity severity = dpcLoadPercent >= Cpu0DpcLoadCriticalPercent
            ? FindingSeverity.Critical
            : dpcLoadPercent >= Cpu0DpcLoadHighPercent
                ? FindingSeverity.High
                : FindingSeverity.Medium;

        List<string> cpu0Stutters = stutters
            .Where(static s => s.PrimaryCpuIndex == 0)
            .Select(static s => s.EventId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        double confidence = Math.Clamp(0.72 + (dpcLoadPercent >= 10.0 ? 0.12 : 0.05) + (cpu0Stutters.Count > 0 ? 0.10 : 0.0), 0.1, 0.99);

        string evidence =
            $"CPU 0 toplam DPC yükü %{dpcLoadPercent:F2} (eşik: >%{Cpu0DpcLoadWarningPercent:F0}), " +
            $"toplam DPC süresi {cpu0.TotalDpcUs / 1000.0:F2} ms, maks DPC {cpu0.MaxDpcUs:F0} µs" +
            (cpus.Count > 1 ? $", tüm çekirdek DPC yükünün %{cpu0SharePercent:F1} kadarı CPU 0 üzerinde" : string.Empty) +
            (cpu0Stutters.Count > 0 ? $", {cpu0Stutters.Count} stutter olayı CPU 0 kaynaklı" : string.Empty) + ".";

        findings.Add(new RootCauseFinding(
            FindingId: "CPU0-DPC-SATURATION",
            Category: "CpuSaturation",
            Severity: severity,
            Title: $"CPU 0 DPC Doygunluğu (%{dpcLoadPercent:F1})",
            EvidenceSummary: evidence,
            ConfidenceScore: Math.Round(confidence, 2),
            AffectedDriverOrComponent: "CPU 0",
            RecommendedAction: "CPU Atama Merkezi sekmesinden yüksek DPC üreten PCIe aygıtlarının (GPU/Ağ/USB) kesmelerini CPU 0 dışındaki önerilen IRQ çekirdeklerine dağıtın.",
            IsAutoFixable: true,
            RelatedStutterEventIds: cpu0Stutters));
    }

    private static void AnalyzeWakeupLatency(
        WakeupLatencyStats? wakeupStats,
        IReadOnlyList<StutterEvent> stutters,
        CpuTopologySnapshot? topology,
        List<RootCauseFinding> findings)
    {
        List<string> wakeupStutters = stutters
            .Where(static s => s.WakeupMaxUsInWindow >= WakeupP99HighUs)
            .Select(static s => s.EventId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        bool hasWakeupIssue = wakeupStats is not null &&
                              (wakeupStats.P99Us >= WakeupP99MediumUs || wakeupStats.MaxUs >= WakeupMaxMediumUs);

        if (!hasWakeupIssue && wakeupStutters.Count == 0)
        {
            return;
        }

        double p99Us = wakeupStats?.P99Us ?? 0.0;
        double maxUs = Math.Max(wakeupStats?.MaxUs ?? 0.0, stutters.Count > 0 ? stutters.Max(static s => s.WakeupMaxUsInWindow) : 0.0);

        FindingSeverity severity = (p99Us >= WakeupP99HighUs || maxUs >= WakeupMaxHighUs || wakeupStutters.Count >= 3)
            ? FindingSeverity.High
            : FindingSeverity.Medium;

        double confidence = Math.Clamp(0.65 + (wakeupStutters.Count > 0 ? 0.20 : 0.0) + (p99Us >= WakeupP99HighUs ? 0.10 : 0.0), 0.1, 0.98);

        string topologyHint = topology?.ArchitectureClass switch
        {
            CpuArchitectureClass.DualCcdAsymmetric => " Çift CCD / asimetrik 3D V-Cache topolojisinde iş parçacıklarının CCD'ler arası geçişi uyanma gecikmesini artırabilir.",
            CpuArchitectureClass.HybridPE => " Hibrit P-Core/E-Core mimarisinde oyun iş parçacıklarının E-Core çekirdeklerine düşmesi gecikme yaratabilir.",
            _ => string.Empty
        };

        string evidence = wakeupStats is not null
            ? $"ReadyThread -> CSwitch uyanma gecikmesi P99: {wakeupStats.P99Us:F0} µs, Maks: {maxUs:F0} µs, Ortalama: {wakeupStats.MeanUs:F0} µs ({wakeupStats.SampleCount:N0} örnek)."
            : $"Takılma pencerelerinde ReadyThread -> CSwitch uyanma gecikmesi {maxUs:F0} µs seviyesine ulaştı ({wakeupStutters.Count} takılma).";

        findings.Add(new RootCauseFinding(
            FindingId: "SCHEDULER-WAKEUP-DELAY",
            Category: "SchedulerWakeup",
            Severity: severity,
            Title: "İş Parçacığı Uyanma Gecikmesi (ReadyThread -> CSwitch)",
            EvidenceSummary: evidence + topologyHint,
            ConfidenceScore: Math.Round(confidence, 2),
            AffectedDriverOrComponent: "Windows Zamanlayıcı (Scheduler)",
            RecommendedAction: "CPU Atama Merkezi üzerinden oyun sürecini önerilen performans/V-Cache çekirdeklerine sabitleyin ve Windows Optimizasyon sekmesinden güç planı ayarlarını doğrulayın.",
            IsAutoFixable: true,
            RelatedStutterEventIds: wakeupStutters));
    }

    private static void AnalyzeMemoryAndDiskStalls(
        IReadOnlyList<CpuLatencyStats> cpus,
        double durationSeconds,
        IReadOnlyList<StutterEvent> stutters,
        List<RootCauseFinding> findings)
    {
        long totalHardPageFaults = cpus.Sum(static c => c.HardPageFaultCount);
        double faultsPerSecond = durationSeconds > 0.5 ? totalHardPageFaults / durationSeconds : 0.0;

        List<StutterEvent> memoryStutters = stutters
            .Where(static s => s.HardPageFaultsInWindow >= 5 || s.DiskIoMsInWindow >= 15.0)
            .ToList();

        if (memoryStutters.Count == 0 && faultsPerSecond < 20.0 && totalHardPageFaults < 200)
        {
            return;
        }

        int maxFaultsInWindow = memoryStutters.Count > 0 ? memoryStutters.Max(static s => s.HardPageFaultsInWindow) : 0;
        double maxDiskIoMs = memoryStutters.Count > 0 ? memoryStutters.Max(static s => s.DiskIoMsInWindow) : 0.0;

        FindingSeverity severity = (maxDiskIoMs >= 50.0 || maxFaultsInWindow >= 25 || memoryStutters.Count >= 3)
            ? FindingSeverity.High
            : FindingSeverity.Medium;

        double confidence = Math.Clamp(0.62 + (memoryStutters.Count > 0 ? 0.24 : 0.05), 0.1, 0.96);

        string evidence =
            $"Oturum boyunca {totalHardPageFaults:N0} hard pagefault ({faultsPerSecond:F1}/sn) kaydedildi" +
            (memoryStutters.Count > 0
                ? $"; {memoryStutters.Count} takılma penceresinde en fazla {maxFaultsInWindow} hard pagefault ve {maxDiskIoMs:F1} ms Disk I/O beklemesi görüldü."
                : ".");

        findings.Add(new RootCauseFinding(
            FindingId: "STORAGE-PAGEFAULT-STALL",
            Category: "MemoryAndDisk",
            Severity: severity,
            Title: "Hard Pagefault ve Disk I/O Kaynaklı Takılma",
            EvidenceSummary: evidence,
            ConfidenceScore: Math.Round(confidence, 2),
            AffectedDriverOrComponent: "Depolama / Bellek Yönetimi",
            RecommendedAction: "Windows Optimizasyon sekmesinden arka plan disk yükünü ve bellek baskısını kontrol edin; sanal belleği (pagefile) kapatmayın, NVMe sürücü ve firmware güncelliğini doğrulayın.",
            IsAutoFixable: false,
            RelatedStutterEventIds: memoryStutters.Select(static s => s.EventId).Distinct(StringComparer.Ordinal).ToArray()));
    }

    private static void AnalyzeEventLogIncidents(
        IReadOnlyList<EventLogIncident> incidents,
        IReadOnlyList<StutterEvent> stutters,
        List<RootCauseFinding> findings)
    {
        if (incidents.Count == 0)
        {
            return;
        }

        // Group known high-signal incidents by signature so repeated logs produce one concise finding.
        Dictionary<string, List<EventLogIncident>> grouped = new(StringComparer.OrdinalIgnoreCase);

        foreach (EventLogIncident incident in incidents)
        {
            string? signature = ClassifyIncidentSignature(incident);
            if (signature is null)
            {
                continue;
            }

            if (!grouped.TryGetValue(signature, out List<EventLogIncident>? list))
            {
                list = [];
                grouped[signature] = list;
            }

            list.Add(incident);
        }

        foreach ((string signature, List<EventLogIncident> group) in grouped)
        {
            List<string> correlatedStutters = FindIncidentCorrelatedStutters(group, stutters);
            EventLogIncident sample = group[0];

            (FindingSeverity severity, string title, string component, string action, bool autoFixable, double baseConfidence) = signature switch
            {
                "EVENTLOG-WHEA" => (
                    FindingSeverity.Critical,
                    $"Donanım/PCIe Hatası (WHEA-Logger, {group.Count} olay)",
                    "WHEA-Logger",
                    "Resmi Sürücü Güncelleme sekmesinden anakart BIOS ve yonga seti (Chipset) güncellemelerini kontrol edin; CPU/RAM hız aşırtma veya PCIe kararlılığını test edin.",
                    false,
                    0.94),

                "EVENTLOG-NETWTW-6062" => (
                    FindingSeverity.High,
                    $"Intel Wi-Fi Bağlantı/Firmware Sıfırlaması ({sample.ProviderName} Event 6062, {group.Count} olay)",
                    sample.ProviderName,
                    "Resmi Sürücü Güncelleme sekmesinden güncel resmi Intel Wi-Fi sürücüsünü kurun; CPU Atama Merkezi üzerinden ağ bağdaştırıcısı kesmelerini CPU 0 dışına taşıyın.",
                    false,
                    0.88),

                "EVENTLOG-BTHUSB-17" => (
                    FindingSeverity.Medium,
                    $"Bluetooth Radyo/Komut Zaman Aşımı (BTHUSB Event 17, {group.Count} olay)",
                    "BTHUSB",
                    "Resmi Sürücü Güncelleme sekmesinden resmi Intel/OEM Bluetooth sürücüsünü güncelleyin ve kullanılmıyorsa Bluetooth güç yönetimini kontrol edin.",
                    false,
                    0.80),

                "EVENTLOG-NVLDDMKM" => (
                    FindingSeverity.Critical,
                    $"NVIDIA Ekran Sürücüsü Hatası/TDR (nvlddmkm Event {sample.EventId}, {group.Count} olay)",
                    "nvlddmkm",
                    "Resmi Sürücü Güncelleme sekmesinden resmi NVIDIA sürücüsüne temiz geçiş yapın; GPU güç kablosu, sıcaklık ve hız aşırtma kararlılığını doğrulayın.",
                    false,
                    0.92),

                "EVENTLOG-STORNVME" => (
                    FindingSeverity.High,
                    $"NVMe Depolama Sıfırlaması/Zaman Aşımı (stornvme Event {sample.EventId}, {group.Count} olay)",
                    "stornvme",
                    "Resmi Sürücü Güncelleme ve Windows Optimizasyon sekmelerinden NVMe firmware, yonga seti sürücüsü ve PCIe Link State Power Management (ASPM) ayarlarını kontrol edin.",
                    false,
                    0.86),

                "EVENTLOG-POWER-12" => (
                    FindingSeverity.Medium,
                    $"Oturum Sırasında Güç Planı/Frekans Değişikliği ({sample.ProviderName} Event 12, {group.Count} olay)",
                    sample.ProviderName,
                    "Windows Optimizasyon sekmesinden oyun sırasında kararlı güç planı (Yüksek Performans / Dengeli optimize) kullanıldığını ve harici güç yazılımlarının çakışmadığını doğrulayın.",
                    false,
                    0.75),

                _ => (
                    correlatedStutters.Count > 0 ? FindingSeverity.Medium : FindingSeverity.Low,
                    $"Sistem Olay Günlüğü Hatası ({sample.ProviderName} Event {sample.EventId}, {group.Count} olay)",
                    sample.ProviderName,
                    "Resmi Sürücü Güncelleme ve sistem olay günlüğü ayrıntılarını inceleyerek ilgili sürücü veya hizmeti güncelleyin.",
                    false,
                    0.65)
            };

            double confidence = Math.Clamp(baseConfidence + (correlatedStutters.Count > 0 ? 0.06 : 0.0), 0.1, 0.99);
            string snippet = TruncateMessage(sample.Message, 140);
            string evidence =
                $"Kaynak: {sample.ProviderName} (Event ID {sample.EventId}, Seviye: {sample.Level}, Adet: {group.Count})" +
                (correlatedStutters.Count > 0 ? $" | {correlatedStutters.Count} stutter olayı ile zaman çizelgesinde örtüştü" : string.Empty) +
                (!string.IsNullOrWhiteSpace(snippet) ? $" | Örnek mesaj: \"{snippet}\"" : string.Empty) + ".";

            findings.Add(new RootCauseFinding(
                FindingId: signature,
                Category: "EventLog",
                Severity: severity,
                Title: title,
                EvidenceSummary: evidence,
                ConfidenceScore: Math.Round(confidence, 2),
                AffectedDriverOrComponent: component,
                RecommendedAction: action,
                IsAutoFixable: autoFixable,
                RelatedStutterEventIds: correlatedStutters));
        }
    }

    private static void AnalyzeGpuTelemetry(
        GpuTelemetrySample? gpu,
        IReadOnlyList<StutterEvent> stutters,
        List<RootCauseFinding> findings)
    {
        if (gpu is null)
        {
            return;
        }

        bool hasThrottleReason = !string.IsNullOrWhiteSpace(gpu.ThrottleReasons)
            && !gpu.ThrottleReasons.Equals("None", StringComparison.OrdinalIgnoreCase)
            && !gpu.ThrottleReasons.Equals("0", StringComparison.OrdinalIgnoreCase);

        bool isThermalHot = gpu.TemperatureC >= GpuTempHighC;
        bool isVramSaturated = gpu.VramBudgetMb > 0 && (gpu.VramUsedMb / gpu.VramBudgetMb) >= VramPressureRatio;
        bool isPStateDrop = gpu.GpuBusyPercent >= 70.0 && gpu.GpuClockMHz > 0 && gpu.GpuClockMHz < 800.0;

        if (!hasThrottleReason && !isThermalHot && !isVramSaturated && !isPStateDrop)
        {
            return;
        }

        List<string> reasons = [];
        FindingSeverity severity = FindingSeverity.Medium;

        if (isThermalHot)
        {
            reasons.Add($"GPU sıcaklığı yüksek ({gpu.TemperatureC:F1} °C)");
            severity = MaxSeverity(severity, gpu.TemperatureC >= GpuTempCriticalC ? FindingSeverity.Critical : FindingSeverity.High);
        }

        if (hasThrottleReason)
        {
            reasons.Add($"Kısıtlama (Throttle) bayrakları: {gpu.ThrottleReasons}");
            bool isSevereThrottle = gpu.ThrottleReasons!.Contains("Thermal", StringComparison.OrdinalIgnoreCase)
                || gpu.ThrottleReasons.Contains("HwSlowdown", StringComparison.OrdinalIgnoreCase)
                || gpu.ThrottleReasons.Contains("Power", StringComparison.OrdinalIgnoreCase);
            severity = MaxSeverity(severity, isSevereThrottle ? FindingSeverity.High : FindingSeverity.Medium);
        }

        if (isPStateDrop)
        {
            reasons.Add($"Yüksek GPU yükünde (%{gpu.GpuBusyPercent:F0}) düşük çekirdek frekansı ({gpu.GpuClockMHz:F0} MHz — P-State düşüşü)");
            severity = MaxSeverity(severity, FindingSeverity.High);
        }

        if (isVramSaturated)
        {
            double vramPct = (gpu.VramUsedMb / gpu.VramBudgetMb) * 100.0;
            reasons.Add($"VRAM doluluğu kritik seviyede ({gpu.VramUsedMb:F0}/{gpu.VramBudgetMb:F0} MB, %{vramPct:F1})");
            severity = MaxSeverity(severity, FindingSeverity.High);
        }

        List<string> correlatedStutters = stutters
            .Where(s => Math.Abs(s.StartQpc - gpu.TimestampQpc) <= IncidentQpcTolerance
                || Math.Abs(s.EndQpc - gpu.TimestampQpc) <= IncidentQpcTolerance)
            .Select(static s => s.EventId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        double confidence = Math.Clamp(0.74 + (hasThrottleReason ? 0.12 : 0.0) + (correlatedStutters.Count > 0 ? 0.10 : 0.0), 0.1, 0.98);

        findings.Add(new RootCauseFinding(
            FindingId: "GPU-THROTTLE-PSTATE",
            Category: "GpuTelemetry",
            Severity: severity,
            Title: "GPU Frekans Düşüşü (P-State) veya Termal/Güç Kısıtlaması",
            EvidenceSummary: string.Join(" | ", reasons) + $" | Güç: {gpu.PowerWatts:F1} W, Saat: {gpu.GpuClockMHz:F0} MHz.",
            ConfidenceScore: Math.Round(confidence, 2),
            AffectedDriverOrComponent: "GPU",
            RecommendedAction: "Windows Optimizasyon sekmesinden güç yönetimi modunu doğrulayın; soğutma profilini iyileştirin, VRAM taşmasını önlemek için doku ayarlarını kontrol edin ve Resmi Sürücü Güncelleme ile GPU sürücüsünü güncel tutun.",
            IsAutoFixable: false,
            RelatedStutterEventIds: correlatedStutters));
    }

    private static void AnalyzeFramePacingSummary(
        FrameTimeMetrics? frameMetrics,
        IReadOnlyList<StutterEvent> stutters,
        List<RootCauseFinding> findings)
    {
        if (frameMetrics is null || frameMetrics.FrameCount <= 0)
        {
            return;
        }

        double tailRatio = frameMetrics.MeanFrameTimeMs > 0.1
            ? frameMetrics.P999FrameTimeMs / frameMetrics.MeanFrameTimeMs
            : 1.0;

        double dropRatio = frameMetrics.FrameCount > 0
            ? (double)frameMetrics.DroppedFrames / frameMetrics.FrameCount
            : 0.0;

        if (tailRatio < 2.5 && dropRatio < 0.01 && stutters.Count < 3)
        {
            return;
        }

        FindingSeverity severity = (tailRatio >= 4.0 || dropRatio >= 0.03 || stutters.Count >= 10)
            ? FindingSeverity.High
            : FindingSeverity.Medium;

        string evidence =
            $"Süreç: {frameMetrics.ProcessName} | Ort: {frameMetrics.MeanFrameTimeMs:F2} ms ({frameMetrics.AverageFps:F1} FPS), " +
            $"P99: {frameMetrics.P99FrameTimeMs:F2} ms, P99.9: {frameMetrics.P999FrameTimeMs:F2} ms (kuyruk oranı {tailRatio:F1}x), " +
            $"%1 Düşük: {frameMetrics.OnePercentLowFps:F1} FPS, %0.1 Düşük: {frameMetrics.PointOnePercentLowFps:F1} FPS, " +
            $"Düşürülen kare: {frameMetrics.DroppedFrames:N0}, Takılma sayısı: {stutters.Count}.";

        findings.Add(new RootCauseFinding(
            FindingId: "FRAME-PACING-VARIANCE",
            Category: "FramePacing",
            Severity: severity,
            Title: $"Yüksek Kare Süresi Dalgalanması ({frameMetrics.ProcessName})",
            EvidenceSummary: evidence,
            ConfidenceScore: 0.85,
            AffectedDriverOrComponent: frameMetrics.ProcessName,
            RecommendedAction: "Üst sıradaki DPC/ISR, CPU 0 veya GPU kök neden bulgularını giderin; oyun içi kare hızı sınırlayıcısı ve Windows Optimizasyon ayarlarını A/B testi ile doğrulayın.",
            IsAutoFixable: false,
            RelatedStutterEventIds: stutters.Select(static s => s.EventId).Distinct(StringComparer.Ordinal).Take(20).ToArray()));
    }

    private static List<string> FindDriverCorrelatedStutters(DriverLatencyStats driver, IReadOnlyList<StutterEvent> stutters)
    {
        List<string> matched = [];
        string driverKey = NormalizeDriverKey(driver.DriverName);

        foreach (StutterEvent stutter in stutters)
        {
            bool listedInStutter = stutter.CorrelatedDrivers is not null && stutter.CorrelatedDrivers.Any(
                d => NormalizeDriverKey(d).Equals(driverKey, StringComparison.OrdinalIgnoreCase));

            bool overlapsQpc = driver.LastSeenQpc > 0
                && stutter.StartQpc > 0
                && driver.LastSeenQpc >= stutter.StartQpc - StutterQpcTolerance
                && driver.LastSeenQpc <= Math.Max(stutter.EndQpc, stutter.StartQpc) + StutterQpcTolerance;

            if (listedInStutter || overlapsQpc)
            {
                matched.Add(stutter.EventId);
            }
        }

        return matched.Distinct(StringComparer.Ordinal).ToList();
    }

    private static List<string> FindIncidentCorrelatedStutters(
        IReadOnlyList<EventLogIncident> incidents,
        IReadOnlyList<StutterEvent> stutters)
    {
        if (stutters.Count == 0)
        {
            return [];
        }

        HashSet<string> matched = new(StringComparer.Ordinal);

        foreach (EventLogIncident incident in incidents)
        {
            foreach (StutterEvent stutter in stutters)
            {
                bool qpcMatch = incident.TimestampQpc > 0
                    && stutter.StartQpc > 0
                    && incident.TimestampQpc >= stutter.StartQpc - IncidentQpcTolerance
                    && incident.TimestampQpc <= Math.Max(stutter.EndQpc, stutter.StartQpc) + IncidentQpcTolerance;

                bool utcMatch = !qpcMatch
                    && incident.TimestampUtc != default
                    && stutter.TimestampUtc != default
                    && Math.Abs((incident.TimestampUtc - stutter.TimestampUtc).TotalMilliseconds) <= IncidentUtcTolerance.TotalMilliseconds;

                if (qpcMatch || utcMatch)
                {
                    matched.Add(stutter.EventId);
                }
            }
        }

        return matched.ToList();
    }

    private static string? ClassifyIncidentSignature(EventLogIncident incident)
    {
        string provider = incident.ProviderName ?? string.Empty;

        if (provider.Contains("WHEA-Logger", StringComparison.OrdinalIgnoreCase))
        {
            return "EVENTLOG-WHEA";
        }

        if (provider.StartsWith("Netwtw", StringComparison.OrdinalIgnoreCase) && incident.EventId == 6062)
        {
            return "EVENTLOG-NETWTW-6062";
        }

        if (provider.Equals("BTHUSB", StringComparison.OrdinalIgnoreCase) && incident.EventId == 17)
        {
            return "EVENTLOG-BTHUSB-17";
        }

        if (provider.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase))
        {
            return "EVENTLOG-NVLDDMKM";
        }

        if (provider.Contains("stornvme", StringComparison.OrdinalIgnoreCase))
        {
            return "EVENTLOG-STORNVME";
        }

        if ((provider.Contains("UserModePowerService", StringComparison.OrdinalIgnoreCase)
             || provider.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase))
            && incident.EventId == 12)
        {
            return "EVENTLOG-POWER-12";
        }

        if (incident.Level.Equals("Critical", StringComparison.OrdinalIgnoreCase)
            || incident.Level.Equals("Error", StringComparison.OrdinalIgnoreCase))
        {
            string cleanProvider = provider.Replace(" ", "_", StringComparison.Ordinal);
            return $"EVENTLOG-{cleanProvider.ToUpperInvariant()}-{incident.EventId.ToString(CultureInfo.InvariantCulture)}";
        }

        return null;
    }

    private static PciDeviceIrqInfo? MatchPciDevice(string driverName, IReadOnlyList<PciDeviceIrqInfo>? pciDevices)
    {
        if (pciDevices is null || pciDevices.Count == 0)
        {
            return null;
        }

        string target = NormalizeDriverKey(driverName);
        foreach (PciDeviceIrqInfo device in pciDevices)
        {
            if (!string.IsNullOrWhiteSpace(device.DriverImageName)
                && NormalizeDriverKey(device.DriverImageName).Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return device;
            }

            if (!string.IsNullOrWhiteSpace(device.DriverServiceName)
                && NormalizeDriverKey(device.DriverServiceName).Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return device;
            }
        }

        return null;
    }

    private static bool IsDeviceSharingCpu0OrGameCores(PciDeviceIrqInfo device, CpuTopologySnapshot? topology)
    {
        if (device.AssignedCpuIndices is null || device.AssignedCpuIndices.Count == 0)
        {
            return true;
        }

        if (device.AssignedCpuIndices.Contains((ushort)0))
        {
            return true;
        }

        if (topology?.RecommendedGameCpuIndices is { Count: > 0 })
        {
            return device.AssignedCpuIndices.Any(cpu => topology.RecommendedGameCpuIndices.Contains(cpu));
        }

        return false;
    }

    private static string BuildDriverRecommendation(
        string normalizedDriver,
        PciDeviceIrqInfo? matchedPci,
        bool pciMsiMissing,
        bool pciOnCpu0OrGameCore)
    {
        if (matchedPci is not null && (pciMsiMissing || pciOnCpu0OrGameCore))
        {
            string msiPart = pciMsiMissing ? "MSI modunu etkinleştirin ve " : string.Empty;
            return $"CPU Atama Merkezi sekmesinden {matchedPci.FriendlyName} aygıtı için {msiPart}IRQ afinitesini CPU 0 ve oyun çekirdekleri dışına taşıyın; gerekirse Resmi Sürücü Güncelleme ile sürücüyü yenileyin.";
        }

        if (normalizedDriver.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase)
            || normalizedDriver.Contains("amdkmdag", StringComparison.OrdinalIgnoreCase)
            || normalizedDriver.Contains("dxgkrnl", StringComparison.OrdinalIgnoreCase))
        {
            return "Resmi Sürücü Güncelleme sekmesinden ekran kartı sürücüsünü doğrulayın ve CPU Atama Merkezi üzerinden GPU IRQ çekirdek yerleşimini kontrol edin.";
        }

        if (normalizedDriver.Contains("netwtw", StringComparison.OrdinalIgnoreCase)
            || normalizedDriver.Contains("ndis", StringComparison.OrdinalIgnoreCase)
            || normalizedDriver.Contains("rtw", StringComparison.OrdinalIgnoreCase))
        {
            return "Resmi Sürücü Güncelleme sekmesinden resmi ağ sürücüsünü güncelleyin ve CPU Atama Merkezi üzerinden ağ bağdaştırıcısını CPU 0 dışına atayın.";
        }

        if (normalizedDriver.Contains("acpi", StringComparison.OrdinalIgnoreCase))
        {
            return "Resmi Sürücü Güncelleme sekmesinden anakart BIOS/Chipset güncellemelerini kontrol edin ve Windows Optimizasyon sekmesinden güç yönetimi ayarlarını gözden geçirin.";
        }

        return "CPU Atama Merkezi üzerinden ilişkili aygıtın kesme (IRQ) dağılımını kontrol edin ve Resmi Sürücü Güncelleme sekmesinden resmi üretici sürücüsünü doğrulayın.";
    }

    internal static double ComputeCpuDpcLoadPercent(CpuLatencyStats cpu, double durationSeconds)
    {
        if (cpu.DpcLoadPercent > 0.0)
        {
            return cpu.DpcLoadPercent;
        }

        if (durationSeconds <= 0.0)
        {
            return 0.0;
        }

        return (cpu.TotalDpcUs / (durationSeconds * 1_000_000.0)) * 100.0;
    }

    private static string NormalizeDriverKey(string name)
    {
        string trimmed = Path.GetFileName(name.Trim());
        return trimmed.EndsWith(".sys", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    private static FindingSeverity MaxSeverity(FindingSeverity a, FindingSeverity b) => a >= b ? a : b;

    private static string TruncateMessage(string? message, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        string singleLine = message.Replace("\r", " ", StringComparison.Ordinal)
                                   .Replace("\n", " ", StringComparison.Ordinal)
                                   .Trim();

        return singleLine.Length <= maxLength ? singleLine : singleLine[..(maxLength - 3)] + "...";
    }
}

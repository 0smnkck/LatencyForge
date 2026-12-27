using System.Text.Json;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Correlation;
using LatencyForge.Core.Diagnostics;
using LatencyForge.Core.Export;
using LatencyForge.Core.Models;
using Xunit;

namespace LatencyForge.Tests;

public sealed class AnalyticsCoreTests
{
    private static SessionSnapshot CreateSampleSnapshot(
        string sessionId,
        double avgFps,
        double onePctLow,
        double p99Ms,
        double maxDpcUs,
        double cpu0DpcLoadPct,
        long eventsDropped = 0)
    {
        long nowQpc = QpcClock.GetTimestamp();
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        return new SessionSnapshot(
            SessionId: sessionId,
            CapturedAtUtc: nowUtc,
            CapturedAtQpc: nowQpc,
            DurationSeconds: 60.0,
            TargetProcessId: 4242,
            TargetProcessName: "cs2.exe",
            FrameMetrics: new FrameTimeMetrics(
                ProcessId: 4242,
                ProcessName: "cs2.exe",
                SwapChainAddress: 0x1000,
                PresentMode: "Hardware: Independent Flip",
                FrameCount: 12000,
                AverageFps: avgFps,
                OnePercentLowFps: onePctLow,
                PointOnePercentLowFps: onePctLow * 0.75,
                MeanFrameTimeMs: 1000.0 / avgFps,
                P95FrameTimeMs: p99Ms * 0.8,
                P99FrameTimeMs: p99Ms,
                P999FrameTimeMs: p99Ms * 1.4,
                MaxFrameTimeMs: p99Ms * 2.0,
                CpuBusyMs: 4.0,
                GpuBusyMs: 5.5,
                DisplayLatencyMs: 9.2,
                DroppedFrames: 2,
                LastFrameQpc: nowQpc),
            DriverStats:
            [
                new DriverLatencyStats(
                    DriverName: "nvlddmkm.sys",
                    ImageBase: 0xFFFFF800_10000000UL,
                    ImagePath: @"C:\Windows\System32\DriverStore\FileRepository\nv,test ""quoted""\nvlddmkm.sys",
                    DpcCount: 1500,
                    IsrCount: 800,
                    TotalDpcUs: maxDpcUs * 120,
                    TotalIsrUs: 12_000,
                    MaxDpcUs: maxDpcUs,
                    MaxIsrUs: 180.0,
                    P95DpcUs: maxDpcUs * 0.5,
                    P99DpcUs: maxDpcUs * 0.85,
                    P999DpcUs: maxDpcUs,
                    LastSeenQpc: nowQpc)
            ],
            CpuStats:
            [
                new CpuLatencyStats(0, 1500, 800, cpu0DpcLoadPct * 600_000.0, 12_000, maxDpcUs, 180.0, 40, 200_000, cpu0DpcLoadPct),
                new CpuLatencyStats(1, 100, 50, 20_000, 1_000, 120.0, 30.0, 0, 50_000, 0.04)
            ],
            WakeupStats: new WakeupLatencyStats(4242, 5000, 180.0, 120.0, 450.0, 1250.0, 2400.0, 3100.0),
            RecentStutters:
            [
                new StutterEvent(
                    EventId: "stut-001",
                    StartQpc: nowQpc - QpcClock.MicrosecondsToQpc(25_000),
                    EndQpc: nowQpc,
                    TimestampUtc: nowUtc,
                    FrameTimeMs: 28.5,
                    BaselineFrameTimeMs: 5.0,
                    SeverityRatio: 5.7,
                    ProcessId: 4242,
                    ProcessName: "cs2.exe",
                    PrimaryCpuIndex: 0,
                    CorrelatedDrivers: ["nvlddmkm.sys"],
                    HardPageFaultsInWindow: 15,
                    DiskIoMsInWindow: 12.0,
                    WakeupMaxUsInWindow: 1250.0,
                    Summary: "Stutter correlated with nvlddmkm.sys")
            ],
            LatestGpuSample: new GpuTelemetrySample(nowQpc, nowUtc, 95.0, 1850, 7000, 93.0, 110.0, 5800, 6144, "Thermal"),
            RecentIncidents:
            [
                new EventLogIncident(nowUtc, nowQpc, "System", "nvlddmkm", 4101, "Warning", "Display driver nvlddmkm stopped responding and has successfully recovered.")
            ],
            Health: new CollectorSelfHealth(
                IsRunning: true,
                IsElevated: true,
                PresentMonConnected: true,
                EtwSessionActive: true,
                EventsProcessedTotal: 500_000,
                EventsDroppedTotal: eventsDropped,
                RingBufferUtilizationPercent: 12.5,
                CollectorCpuPercent: 0.8,
                CollectorWorkingSetMb: 42.0,
                UptimeSeconds: 60.0,
                LastHeartbeatQpc: nowQpc,
                ActiveWarnings: []));
    }

    [Fact]
    public void RootCauseCorrelator_DetectsDpcCpu0WakeupGpuAndCaptureValidity()
    {
        var correlator = new RootCauseCorrelator();
        SessionSnapshot snap = CreateSampleSnapshot("sess-bad", avgFps: 180, onePctLow: 85, p99Ms: 14.5, maxDpcUs: 2400, cpu0DpcLoadPct: 16.5, eventsDropped: 150);

        Assert.False(RootCauseCorrelator.IsCaptureValid(snap.Health));

        IReadOnlyList<RootCauseFinding> findings = correlator.Analyze(snap);
        Assert.NotEmpty(findings);
        Assert.Contains(findings, f => f.Category == "CaptureHealth");
        Assert.Contains(findings, f => f.Category == "DPC" || f.AffectedDriverOrComponent == "nvlddmkm.sys");
        Assert.Contains(findings, f => f.FindingId.Contains("CPU0", StringComparison.OrdinalIgnoreCase) || f.Title.Contains("CPU 0", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(findings, f => f.Category.Equals("GPU", StringComparison.OrdinalIgnoreCase) || f.Title.Contains("GPU", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SessionDiffEngine_ComputesDeltasAndImprovementVerdict()
    {
        var correlator = new RootCauseCorrelator();
        var diffEngine = new SessionDiffEngine();

        SessionSnapshot baseline = CreateSampleSnapshot("base", avgFps: 160, onePctLow: 90, p99Ms: 14.0, maxDpcUs: 2200, cpu0DpcLoadPct: 14.0);
        SessionSnapshot candidate = CreateSampleSnapshot("cand", avgFps: 195, onePctLow: 135, p99Ms: 8.5, maxDpcUs: 320, cpu0DpcLoadPct: 2.1);

        var baseFindings = correlator.Analyze(baseline);
        var candFindings = correlator.Analyze(candidate);

        SessionDiffReport diff = diffEngine.Compare(baseline, candidate, baseFindings, candFindings);

        Assert.Equal("base", diff.BaselineSessionId);
        Assert.Equal("cand", diff.CandidateSessionId);
        Assert.NotEmpty(diff.MetricDeltas);
        Assert.NotEmpty(diff.ResolvedFindings);

        MetricDelta fpsDelta = Assert.Single(diff.MetricDeltas, d => d.MetricName == "Ortalama FPS");
        Assert.True(fpsDelta.Improved);
        Assert.Equal(35.0, fpsDelta.AbsoluteDelta, precision: 2);

        MetricDelta dpcDelta = Assert.Single(diff.MetricDeltas, d => d.MetricName == "Maksimum DPC Gecikmesi");
        Assert.True(dpcDelta.Improved);
        Assert.True(dpcDelta.AbsoluteDelta < 0);
    }

    [Fact]
    public async Task ReportExporter_GeneratesValidJsonMarkdownAndRfc4180EscapedCsv()
    {
        var exporter = new ReportExporter();
        var correlator = new RootCauseCorrelator();
        SessionSnapshot snap = CreateSampleSnapshot("export-1", avgFps: 200, onePctLow: 140, p99Ms: 8.0, maxDpcUs: 1200, cpu0DpcLoadPct: 6.0);
        var findings = correlator.Analyze(snap);

        var topo = new CpuTopologySnapshot("Generic 6C/12T CPU", "AuthenticAMD", CpuArchitectureClass.SingleCcd, 6, 12, 1, 1, false, false, [0, 1], [8, 10], [8, 9, 10, 11], []);
        var bundle = new FlightRecorderBundle("bb_test_01", "1.0.0", DateTimeOffset.UtcNow, "TEST-PC", "Windows 11", topo, snap, snap.RecentStutters, findings, [], "QA bundle");

        string tempDir = Path.Combine(Path.GetTempPath(), $"LF_Export_{Guid.NewGuid():N}");
        try
        {
            string jsonPath = await exporter.ExportBundleAsync(bundle, tempDir);
            Assert.True(File.Exists(jsonPath));
            using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
            Assert.Equal("bb_test_01", doc.RootElement.GetProperty("bundleId").GetString());

            string md = await File.ReadAllTextAsync(Path.Combine(tempDir, "summary.md"));
            Assert.Contains("## 1. Yönetici Özeti", md);
            Assert.Contains("## 2. Ölçüm Sağlığı ve Geçerlilik", md);
            Assert.Contains("## 3. Kare Süresi (Frame-Time) Metrikleri", md);
            Assert.Contains("## 4. En Yüksek Gecikmeli Sürücüler (DPC / ISR)", md);
            Assert.Contains("## 5. Çekirdek Bazlı (Per-CPU) DPC / ISR Dağılımı", md);
            Assert.Contains("## 6. Kök Neden Bulguları", md);
            Assert.Contains("## 7. Olay Günlüğü ve GPU Telemetri Özeti", md);

            // RFC 4180 escaping check: ImagePath contains comma and double quotes -> must be wrapped in quotes with doubled inner quotes
            string driversCsv = await File.ReadAllTextAsync(Path.Combine(tempDir, "drivers.csv"));
            Assert.Contains("\"C:\\Windows\\System32\\DriverStore\\FileRepository\\nv,test \"\"quoted\"\"\\nvlddmkm.sys\"", driversCsv);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DriverAuditRules_FlagsTwoYearOldCriticalDriver_DetectsHybridGpuGap_AndUsesOfficialUrlsOnly()
    {
        DateTimeOffset refUtc = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var oldIgpu = new DriverAuditInput("Intel(R) UHD Graphics", "Display", "igdkmd64.sys", "27.20.100.9000", new DateTimeOffset(2021, 5, 1, 0, 0, 0, TimeSpan.Zero), "Intel", "GenericOEM");
        var newDgpu = new DriverAuditInput("NVIDIA GeForce RTX 4060", "Display", "nvlddmkm.sys", "32.0.15.7200", new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), "NVIDIA", "GenericOEM");

        DriverAgeReport igpuReport = DriverAuditRules.EvaluateDriver(oldIgpu, refUtc);
        DriverAgeReport dgpuReport = DriverAuditRules.EvaluateDriver(newDgpu, refUtc);

        Assert.True(igpuReport.IsOutdated);
        Assert.False(dgpuReport.IsOutdated);

        HybridGpuGapReport gap = DriverAuditRules.DetectHybridGpuGap([oldIgpu, newDgpu]);
        Assert.True(gap.HasSignificantGap);
        Assert.True(gap.AgeGapDays >= DriverAuditRules.HybridGpuGapThresholdDays);
        Assert.NotNull(gap.OfficialUpdateUrl);
        Assert.StartsWith("https://", gap.OfficialUpdateUrl!);

        string nvUrl = DriverAuditRules.GetOfficialSupportUrl("NVIDIA GeForce RTX 4080", "nvlddmkm.sys", "NVIDIA");
        string amdUrl = DriverAuditRules.GetOfficialSupportUrl("AMD Radeon Graphics", "amdkmdag.sys", "AMD");
        string intelUrl = DriverAuditRules.GetOfficialSupportUrl("Intel Wireless Network Adapter", "netwtw10.sys", "Intel");
        Assert.Equal(DriverAuditRules.NvidiaOfficialDriversUrl, nvUrl);
        Assert.Equal(DriverAuditRules.AmdOfficialDriversUrl, amdUrl);
        Assert.Equal(DriverAuditRules.IntelOfficialDriversUrl, intelUrl);
    }

    [Fact]
    public void DriverAuditRules_TryValidateOfficialSupportUrl_EnforcesHttpsOfficialHostAllowlist()
    {
        string[] allowed =
        [
            DriverAuditRules.AmdOfficialDriversUrl,
            DriverAuditRules.IntelOfficialDriversUrl,
            DriverAuditRules.NvidiaOfficialDriversUrl,
            DriverAuditRules.RealtekOfficialDownloadsUrl,
            DriverAuditRules.AsusOfficialSupportUrl,
            DriverAuditRules.LenovoOfficialSupportUrl,
            DriverAuditRules.MsiOfficialSupportUrl,
            DriverAuditRules.GigabyteOfficialSupportUrl,
            DriverAuditRules.DellOfficialSupportUrl,
            DriverAuditRules.HpOfficialSupportUrl,
            DriverAuditRules.MicrosoftCatalogUrl
        ];

        foreach (string url in allowed)
        {
            Assert.True(DriverAuditRules.TryValidateOfficialSupportUrl(url, out Uri? validated), $"Expected allowed: {url}");
            Assert.NotNull(validated);
            Assert.Equal(Uri.UriSchemeHttps, validated!.Scheme);
        }

        string[] rejected =
        [
            "",
            "   ",
            "http://www.nvidia.com/en-us/drivers/",
            "file:///C:/Windows/System32/cmd.exe",
            "cmd.exe",
            "https://evil.example.com/drivers",
            "https://user@www.nvidia.com/en-us/drivers/",
            "https://www.nvidia.com:8443/en-us/drivers/",
            "https://www.nvidia.com.evil.example/drivers"
        ];

        foreach (string url in rejected)
        {
            Assert.False(DriverAuditRules.TryValidateOfficialSupportUrl(url, out Uri? validated), $"Expected rejected: {url}");
            Assert.Null(validated);
        }
    }

    [Fact]
    public void SnakeOilCatalog_ContainsAllMandatoryBannedTweaks()
    {
        Assert.True(SnakeOilCatalog.Items.Count >= 8);
        string[] expectedIds =
        [
            "SNAKEOIL-STANDBY-PURGE",
            "SNAKEOIL-BCDEDIT-HPET-TICK",
            "SNAKEOIL-GLOBAL-05MS-TIMER",
            "SNAKEOIL-REALTIME-PRIORITY",
            "SNAKEOIL-DISABLE-PAGEFILE",
            "SNAKEOIL-BLANKET-MSI",
            "SNAKEOIL-BLIND-CPUPARK-SMT-CSTATE",
            "SNAKEOIL-DISABLE-DEFENDER-HVCI-DEBLOAT"
        ];

        foreach (string id in expectedIds)
        {
            Assert.Contains(SnakeOilCatalog.Items, item => item.MythId == id);
        }
    }
}

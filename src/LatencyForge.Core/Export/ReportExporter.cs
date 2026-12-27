using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Correlation;
using LatencyForge.Core.Models;

namespace LatencyForge.Core.Export;

/// <summary>
/// Deterministic JSON, Turkish Markdown, and RFC 4180 CSV exporter for Flight Recorder bundles and A/B diff reports.
/// </summary>
public sealed class ReportExporter : IReportExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public async Task<string> ExportBundleAsync(
        FlightRecorderBundle bundle,
        string outputDirectory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        Directory.CreateDirectory(outputDirectory);

        string jsonPath = Path.Combine(outputDirectory, "bundle.json");
        string markdownPath = Path.Combine(outputDirectory, "summary.md");
        string driversCsvPath = Path.Combine(outputDirectory, "drivers.csv");
        string cpusCsvPath = Path.Combine(outputDirectory, "cpus.csv");
        string stuttersCsvPath = Path.Combine(outputDirectory, "stutters.csv");

        string json = SerializeBundleToJson(bundle);
        string markdown = BuildMarkdownSummary(bundle);
        string driversCsv = BuildDriversCsv(bundle.Snapshot.DriverStats ?? []);
        string cpusCsv = BuildCpusCsv(bundle.Snapshot.CpuStats ?? [], bundle.Snapshot.DurationSeconds);
        string stuttersCsv = BuildStuttersCsv(ResolveStutters(bundle));

        await File.WriteAllTextAsync(jsonPath, json, Utf8NoBom, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(markdownPath, markdown, Utf8NoBom, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(driversCsvPath, driversCsv, Utf8NoBom, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(cpusCsvPath, cpusCsv, Utf8NoBom, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(stuttersCsvPath, stuttersCsv, Utf8NoBom, ct).ConfigureAwait(false);

        return jsonPath;
    }

    public async Task<string> ExportMarkdownSummaryAsync(
        FlightRecorderBundle bundle,
        string outputFilePath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);

        EnsureParentDirectory(outputFilePath);
        string markdown = BuildMarkdownSummary(bundle);
        await File.WriteAllTextAsync(outputFilePath, markdown, Utf8NoBom, ct).ConfigureAwait(false);
        return outputFilePath;
    }

    public async Task<string> ExportDiffMarkdownAsync(
        SessionDiffReport diffReport,
        string outputFilePath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(diffReport);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);

        EnsureParentDirectory(outputFilePath);
        string markdown = BuildDiffMarkdown(diffReport);
        await File.WriteAllTextAsync(outputFilePath, markdown, Utf8NoBom, ct).ConfigureAwait(false);
        return outputFilePath;
    }

    public string SerializeBundleToJson(FlightRecorderBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return JsonSerializer.Serialize(bundle, JsonOptions);
    }

    public string BuildMarkdownSummary(FlightRecorderBundle bundle, SessionDiffReport? diffReport = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        StringBuilder sb = new(4096);
        SessionSnapshot snap = bundle.Snapshot;
        CollectorSelfHealth health = snap.Health;
        bool isValid = RootCauseCorrelator.IsCaptureValid(health);
        IReadOnlyList<StutterEvent> stutters = ResolveStutters(bundle);

        sb.AppendLine($"# LatencyForge Tanılama Raporu — `{bundle.BundleId}`");
        sb.AppendLine();

        // 1. Executive Summary
        sb.AppendLine("## 1. Yönetici Özeti");
        sb.AppendLine();
        sb.AppendLine($"- **Oluşturulma (UTC):** {bundle.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- **Oturum Kimliği:** `{snap.SessionId}` (Süre: {snap.DurationSeconds.ToString("F1", CultureInfo.InvariantCulture)} sn)");
        sb.AppendLine($"- **Makine / OS:** {bundle.MachineName} — {bundle.OsVersion}");
        if (bundle.CpuTopology is not null)
        {
            sb.AppendLine($"- **İşlemci:** {bundle.CpuTopology.CpuName} ({bundle.CpuTopology.PhysicalCoreCount}P / {bundle.CpuTopology.LogicalProcessorCount}L, {bundle.CpuTopology.ArchitectureClass})");
        }
        sb.AppendLine($"- **Hedef Süreç:** {snap.TargetProcessName ?? "Belirtilmedi"} {(snap.TargetProcessId.HasValue ? $"(PID: {snap.TargetProcessId.Value})" : string.Empty)}");
        sb.AppendLine($"- **Tespit Edilen Kök Neden Bulgusu:** {bundle.Findings?.Count ?? 0} | **Takılma (Stutter) Olayı:** {stutters.Count}");
        if (!string.IsNullOrWhiteSpace(bundle.Notes))
        {
            sb.AppendLine($"- **Notlar:** {bundle.Notes}");
        }
        sb.AppendLine();

        // 2. Capture Health & Validity
        sb.AppendLine("## 2. Ölçüm Sağlığı ve Geçerlilik");
        sb.AppendLine();
        sb.AppendLine($"- **Ölçüm Geçerliliği:** {(isValid ? "GEÇERLİ" : "UYARI — EKSİK/RİSKLİ")}");
        sb.AppendLine($"- **ETW Oturumu:** {(health.EtwSessionActive ? "Aktif" : "Pasif")} | **Yönetici Yetkisi:** {(health.IsElevated ? "Evet" : "Hayır")} | **PresentMon:** {(health.PresentMonConnected ? "Bağlı" : "Bağlı Değil")}");
        sb.AppendLine($"- **İşlenen Olay:** {health.EventsProcessedTotal:N0} | **Düşürülen Olay:** {health.EventsDroppedTotal:N0} | **Ring Buffer Doluluk:** %{health.RingBufferUtilizationPercent.ToString("F1", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- **Toplayıcı Kaynak Kullanımı:** CPU %{health.CollectorCpuPercent.ToString("F1", CultureInfo.InvariantCulture)}, RAM {health.CollectorWorkingSetMb.ToString("F1", CultureInfo.InvariantCulture)} MB");
        if (health.ActiveWarnings is { Count: > 0 })
        {
            sb.AppendLine($"- **Aktif Uyarılar:** {string.Join("; ", health.ActiveWarnings)}");
        }
        sb.AppendLine();

        // 3. Frame-Time Metrics
        sb.AppendLine("## 3. Kare Süresi (Frame-Time) Metrikleri");
        sb.AppendLine();
        if (snap.FrameMetrics is not null)
        {
            FrameTimeMetrics fm = snap.FrameMetrics;
            sb.AppendLine("| Metrik | Değer |");
            sb.AppendLine("| --- | ---: |");
            sb.AppendLine($"| Süreç / Present Modu | {EscapeMd(fm.ProcessName)} ({EscapeMd(fm.PresentMode)}) |");
            sb.AppendLine($"| Toplam Kare | {fm.FrameCount:N0} |");
            sb.AppendLine($"| Ortalama FPS | {fm.AverageFps.ToString("F1", CultureInfo.InvariantCulture)} FPS |");
            sb.AppendLine($"| %1 Düşük / %0.1 Düşük | {fm.OnePercentLowFps.ToString("F1", CultureInfo.InvariantCulture)} / {fm.PointOnePercentLowFps.ToString("F1", CultureInfo.InvariantCulture)} FPS |");
            sb.AppendLine($"| Ortalama / P95 Kare Süresi | {fm.MeanFrameTimeMs.ToString("F2", CultureInfo.InvariantCulture)} / {fm.P95FrameTimeMs.ToString("F2", CultureInfo.InvariantCulture)} ms |");
            sb.AppendLine($"| P99 / P99.9 / Maks Kare Süresi | {fm.P99FrameTimeMs.ToString("F2", CultureInfo.InvariantCulture)} / {fm.P999FrameTimeMs.ToString("F2", CultureInfo.InvariantCulture)} / {fm.MaxFrameTimeMs.ToString("F2", CultureInfo.InvariantCulture)} ms |");
            sb.AppendLine($"| CPU Busy / GPU Busy / Görüntü Gecikmesi | {fm.CpuBusyMs.ToString("F2", CultureInfo.InvariantCulture)} / {fm.GpuBusyMs.ToString("F2", CultureInfo.InvariantCulture)} / {fm.DisplayLatencyMs.ToString("F2", CultureInfo.InvariantCulture)} ms |");
            sb.AppendLine($"| Düşürülen Kare | {fm.DroppedFrames:N0} |");
        }
        else
        {
            sb.AppendLine("_Bu oturumda PresentMon kare süresi verisi kaydedilmedi._");
        }
        sb.AppendLine();

        // 4. Top Drivers Table
        sb.AppendLine("## 4. En Yüksek Gecikmeli Sürücüler (DPC / ISR)");
        sb.AppendLine();
        IReadOnlyList<DriverLatencyStats> topDrivers = (snap.DriverStats ?? [])
            .OrderByDescending(static d => d.MaxDpcUs)
            .ThenByDescending(static d => d.TotalDpcUs)
            .Take(15)
            .ToArray();

        if (topDrivers.Count > 0)
        {
            sb.AppendLine("| Sürücü | Maks DPC (µs) | P99 DPC (µs) | Maks ISR (µs) | Toplam DPC (ms) | DPC Çağrı |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: |");
            foreach (DriverLatencyStats d in topDrivers)
            {
                sb.AppendLine(
                    $"| `{EscapeMd(d.DriverName)}` | {d.MaxDpcUs.ToString("F1", CultureInfo.InvariantCulture)} | {d.P99DpcUs.ToString("F1", CultureInfo.InvariantCulture)} | {d.MaxIsrUs.ToString("F1", CultureInfo.InvariantCulture)} | {(d.TotalDpcUs / 1000.0).ToString("F2", CultureInfo.InvariantCulture)} | {d.DpcCount:N0} |");
            }
        }
        else
        {
            sb.AppendLine("_Sürücü DPC/ISR verisi bulunamadı._");
        }
        sb.AppendLine();

        // 5. Per-CPU Table
        sb.AppendLine("## 5. Çekirdek Bazlı (Per-CPU) DPC / ISR Dağılımı");
        sb.AppendLine();
        IReadOnlyList<CpuLatencyStats> orderedCpus = (snap.CpuStats ?? [])
            .OrderBy(static c => c.CpuIndex)
            .ToArray();

        if (orderedCpus.Count > 0)
        {
            sb.AppendLine("| CPU | DPC Yükü (%) | Toplam DPC (ms) | Maks DPC (µs) | Maks ISR (µs) | Hard Pagefault | CSwitch |");
            sb.AppendLine("| ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (CpuLatencyStats c in orderedCpus)
            {
                double loadPct = RootCauseCorrelator.ComputeCpuDpcLoadPercent(c, snap.DurationSeconds);
                sb.AppendLine(
                    $"| CPU {c.CpuIndex} | {loadPct.ToString("F2", CultureInfo.InvariantCulture)} | {(c.TotalDpcUs / 1000.0).ToString("F2", CultureInfo.InvariantCulture)} | {c.MaxDpcUs.ToString("F1", CultureInfo.InvariantCulture)} | {c.MaxIsrUs.ToString("F1", CultureInfo.InvariantCulture)} | {c.HardPageFaultCount:N0} | {c.ContextSwitchCount:N0} |");
            }
        }
        else
        {
            sb.AppendLine("_Çekirdek bazlı telemetri verisi bulunamadı._");
        }
        sb.AppendLine();

        // 6. Root Cause Findings
        sb.AppendLine("## 6. Kök Neden Bulguları");
        sb.AppendLine();
        if (bundle.Findings is { Count: > 0 })
        {
            foreach (RootCauseFinding f in bundle.Findings)
            {
                sb.AppendLine($"### [{f.Severity}] {EscapeMd(f.Title)} (`{f.FindingId}`)");
                sb.AppendLine($"- **Kategori:** {f.Category} | **Güven Skoru:** %{(f.ConfidenceScore * 100.0).ToString("F0", CultureInfo.InvariantCulture)} | **Bileşen:** {EscapeMd(f.AffectedDriverOrComponent ?? "-")}");
                sb.AppendLine($"- **Kanıt:** {f.EvidenceSummary}");
                sb.AppendLine($"- **Önerilen Aksiyon:** {f.RecommendedAction}");
                if (f.RelatedStutterEventIds is { Count: > 0 })
                {
                    sb.AppendLine($"- **İlişkili Takılmalar:** {string.Join(", ", f.RelatedStutterEventIds.Take(10))}");
                }
                sb.AppendLine();
            }
        }
        else
        {
            sb.AppendLine("_Kritik veya orta düzey kök neden bulgusu tespit edilmedi._");
            sb.AppendLine();
        }

        // 7. Event Log & GPU Telemetry Highlights
        sb.AppendLine("## 7. Olay Günlüğü ve GPU Telemetri Özeti");
        sb.AppendLine();
        if (snap.LatestGpuSample is not null)
        {
            GpuTelemetrySample gpu = snap.LatestGpuSample;
            sb.AppendLine($"- **GPU Durumu:** Yük %{gpu.GpuBusyPercent.ToString("F0", CultureInfo.InvariantCulture)}, Çekirdek {gpu.GpuClockMHz.ToString("F0", CultureInfo.InvariantCulture)} MHz, Bellek {gpu.MemoryClockMHz.ToString("F0", CultureInfo.InvariantCulture)} MHz, Sıcaklık {gpu.TemperatureC.ToString("F1", CultureInfo.InvariantCulture)} °C, Güç {gpu.PowerWatts.ToString("F1", CultureInfo.InvariantCulture)} W, VRAM {gpu.VramUsedMb.ToString("F0", CultureInfo.InvariantCulture)}/{gpu.VramBudgetMb.ToString("F0", CultureInfo.InvariantCulture)} MB, Kısıtlama: `{gpu.ThrottleReasons ?? "None"}`");
        }
        else
        {
            sb.AppendLine("- **GPU Durumu:** Veri kaydedilmedi.");
        }

        if (snap.RecentIncidents is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("| Zaman (UTC) | Kaynak | Event ID | Seviye | Özet |");
            sb.AppendLine("| --- | --- | ---: | --- | --- |");
            foreach (EventLogIncident inc in snap.RecentIncidents.Take(15))
            {
                string msg = inc.Message.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
                if (msg.Length > 100)
                {
                    msg = msg[..97] + "...";
                }
                sb.AppendLine($"| {inc.TimestampUtc.ToString("O", CultureInfo.InvariantCulture)} | {EscapeMd(inc.ProviderName)} | {inc.EventId} | {EscapeMd(inc.Level)} | {EscapeMd(msg)} |");
            }
        }
        else
        {
            sb.AppendLine("- **Olay Günlüğü:** Kritik/ilgili olay kaydedilmedi.");
        }
        sb.AppendLine();

        // 8. Optional A/B Diff Summary
        if (diffReport is not null)
        {
            sb.AppendLine("## 8. A/B Oturum Karşılaştırma Özeti");
            sb.AppendLine();
            sb.Append(BuildDiffBody(diffReport));
        }

        return sb.ToString();
    }

    public string BuildDiffMarkdown(SessionDiffReport diffReport)
    {
        ArgumentNullException.ThrowIfNull(diffReport);

        StringBuilder sb = new(2048);
        sb.AppendLine($"# LatencyForge A/B Karşılaştırma Raporu");
        sb.AppendLine();
        sb.Append(BuildDiffBody(diffReport));
        return sb.ToString();
    }

    public string BuildDriversCsv(IReadOnlyList<DriverLatencyStats> drivers)
    {
        StringBuilder sb = new(1024);
        sb.AppendLine("DriverName,ImageBase,ImagePath,DpcCount,IsrCount,TotalDpcUs,TotalIsrUs,MaxDpcUs,MaxIsrUs,P95DpcUs,P99DpcUs,P999DpcUs,LastSeenQpc");

        foreach (DriverLatencyStats d in drivers.OrderByDescending(static x => x.MaxDpcUs).ThenBy(static x => x.DriverName, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(EscapeCsv(d.DriverName)).Append(',');
            sb.Append(EscapeCsv($"0x{d.ImageBase:X}")).Append(',');
            sb.Append(EscapeCsv(d.ImagePath ?? string.Empty)).Append(',');
            sb.Append(d.DpcCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(d.IsrCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(d.TotalDpcUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(d.TotalIsrUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(d.MaxDpcUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(d.MaxIsrUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(d.P95DpcUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(d.P99DpcUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(d.P999DpcUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.AppendLine(d.LastSeenQpc.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    public string BuildCpusCsv(IReadOnlyList<CpuLatencyStats> cpus, double durationSeconds = 0.0)
    {
        StringBuilder sb = new(1024);
        sb.AppendLine("CpuIndex,DpcCount,IsrCount,TotalDpcUs,TotalIsrUs,MaxDpcUs,MaxIsrUs,HardPageFaultCount,ContextSwitchCount,DpcLoadPercent");

        foreach (CpuLatencyStats c in cpus.OrderBy(static x => x.CpuIndex))
        {
            double loadPct = RootCauseCorrelator.ComputeCpuDpcLoadPercent(c, durationSeconds);
            sb.Append(c.CpuIndex.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(c.DpcCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(c.IsrCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(c.TotalDpcUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(c.TotalIsrUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(c.MaxDpcUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(c.MaxIsrUs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(c.HardPageFaultCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(c.ContextSwitchCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.AppendLine(loadPct.ToString("F3", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    public string BuildStuttersCsv(IReadOnlyList<StutterEvent> stutters)
    {
        StringBuilder sb = new(1024);
        sb.AppendLine("EventId,StartQpc,EndQpc,TimestampUtc,FrameTimeMs,BaselineFrameTimeMs,SeverityRatio,ProcessId,ProcessName,PrimaryCpuIndex,CorrelatedDrivers,HardPageFaultsInWindow,DiskIoMsInWindow,WakeupMaxUsInWindow,Summary");

        foreach (StutterEvent s in stutters.OrderBy(static x => x.StartQpc).ThenBy(static x => x.EventId, StringComparer.Ordinal))
        {
            string driversJoined = s.CorrelatedDrivers is { Count: > 0 } ? string.Join(";", s.CorrelatedDrivers) : string.Empty;

            sb.Append(EscapeCsv(s.EventId)).Append(',');
            sb.Append(s.StartQpc.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.EndQpc.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(EscapeCsv(s.TimestampUtc.ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(s.FrameTimeMs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.BaselineFrameTimeMs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.SeverityRatio.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.ProcessId.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(EscapeCsv(s.ProcessName)).Append(',');
            sb.Append(s.PrimaryCpuIndex.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(EscapeCsv(driversJoined)).Append(',');
            sb.Append(s.HardPageFaultsInWindow.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.DiskIoMsInWindow.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.WakeupMaxUsInWindow.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.AppendLine(EscapeCsv(s.Summary));
        }

        return sb.ToString();
    }

    internal static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        bool needsQuotes = value.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!needsQuotes)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string BuildDiffBody(SessionDiffReport diff)
    {
        StringBuilder sb = new(1024);
        sb.AppendLine($"- **Baz Oturum (A):** `{diff.BaselineSessionId}`");
        sb.AppendLine($"- **Aday Oturum (B):** `{diff.CandidateSessionId}`");
        sb.AppendLine($"- **Rapor Zamanı (UTC):** {diff.GeneratedAtUtc.ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- **Genel Karar:** **{diff.OverallVerdict}**");
        sb.AppendLine($"- **Özet:** {diff.Summary}");
        sb.AppendLine();

        sb.AppendLine("| Metrik | Baz (A) | Aday (B) | Fark | Değişim (%) | Durum |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | --- |");
        foreach (MetricDelta m in diff.MetricDeltas)
        {
            string sign = m.AbsoluteDelta > 0 ? "+" : string.Empty;
            string pctSign = m.PercentDelta > 0 ? "+" : string.Empty;
            string status = Math.Abs(m.AbsoluteDelta) < 1e-6
                ? "Değişmedi"
                : m.Improved ? "İyileşti" : "Geriledi";

            sb.AppendLine(
                $"| {EscapeMd(m.MetricName)} ({EscapeMd(m.Unit)}) | {m.BaselineValue.ToString("F2", CultureInfo.InvariantCulture)} | {m.CandidateValue.ToString("F2", CultureInfo.InvariantCulture)} | {sign}{m.AbsoluteDelta.ToString("F2", CultureInfo.InvariantCulture)} | {pctSign}{m.PercentDelta.ToString("F1", CultureInfo.InvariantCulture)}% | {status} |");
        }
        sb.AppendLine();

        if (diff.ResolvedFindings is { Count: > 0 })
        {
            sb.AppendLine("### Çözülen Bulgular");
            foreach (RootCauseFinding f in diff.ResolvedFindings)
            {
                sb.AppendLine($"- [{f.Severity}] {EscapeMd(f.Title)} (`{f.FindingId}`)");
            }
            sb.AppendLine();
        }

        if (diff.NewFindings is { Count: > 0 })
        {
            sb.AppendLine("### Yeni Ortaya Çıkan Bulgular");
            foreach (RootCauseFinding f in diff.NewFindings)
            {
                sb.AppendLine($"- [{f.Severity}] {EscapeMd(f.Title)} (`{f.FindingId}`)");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static IReadOnlyList<StutterEvent> ResolveStutters(FlightRecorderBundle bundle)
    {
        if (bundle.StutterEvents is { Count: > 0 })
        {
            return bundle.StutterEvents;
        }

        return bundle.Snapshot.RecentStutters ?? [];
    }

    private static void EnsureParentDirectory(string filePath)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static string EscapeMd(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal)
             .Replace("\r", " ", StringComparison.Ordinal)
             .Replace("\n", " ", StringComparison.Ordinal);
}

using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;

namespace LatencyForge.Core.Correlation;

/// <summary>
/// Computes structured A/B session deltas between a baseline and candidate snapshot,
/// evaluating frame pacing, DPC/ISR latency (overall and per-driver), CPU 0 load,
/// thread wakeup latency, hard pagefaults, stutter counts, and capture validity.
/// </summary>
public sealed class SessionDiffEngine : ISessionDiffEngine
{
    private const int MaxPerDriverDeltas = 5;
    private const double Epsilon = 1e-6;

    public SessionDiffReport Compare(
        SessionSnapshot baseline,
        SessionSnapshot candidate,
        IReadOnlyList<RootCauseFinding>? baselineFindings = null,
        IReadOnlyList<RootCauseFinding>? candidateFindings = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        List<MetricDelta> deltas = [];

        AddFrameTimeDeltas(baseline.FrameMetrics, candidate.FrameMetrics, deltas);
        AddDpcAndCpuDeltas(baseline, candidate, deltas);
        AddPerDriverDeltas(baseline.DriverStats ?? [], candidate.DriverStats ?? [], deltas);
        AddWakeupDeltas(baseline.WakeupStats, candidate.WakeupStats, deltas);
        AddMemoryStutterAndHealthDeltas(baseline, candidate, deltas);

        IReadOnlyList<RootCauseFinding> baseFindings = baselineFindings ?? [];
        IReadOnlyList<RootCauseFinding> candFindings = candidateFindings ?? [];

        HashSet<string> baselineIds = baseFindings
            .Select(static f => f.FindingId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        HashSet<string> candidateIds = candFindings
            .Select(static f => f.FindingId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<RootCauseFinding> newFindings = candFindings
            .Where(f => !baselineIds.Contains(f.FindingId))
            .OrderByDescending(static f => f.Severity)
            .ThenByDescending(static f => f.ConfidenceScore)
            .ToList();

        List<RootCauseFinding> resolvedFindings = baseFindings
            .Where(f => !candidateIds.Contains(f.FindingId))
            .OrderByDescending(static f => f.Severity)
            .ThenByDescending(static f => f.ConfidenceScore)
            .ToList();

        bool baselineValid = RootCauseCorrelator.IsCaptureValid(baseline.Health);
        bool candidateValid = RootCauseCorrelator.IsCaptureValid(candidate.Health);

        (string verdict, string summary) = BuildVerdictAndSummary(
            deltas,
            newFindings,
            resolvedFindings,
            baselineValid,
            candidateValid,
            baseline.Health,
            candidate.Health);

        return new SessionDiffReport(
            BaselineSessionId: baseline.SessionId,
            CandidateSessionId: candidate.SessionId,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            OverallVerdict: verdict,
            Summary: summary,
            MetricDeltas: deltas,
            NewFindings: newFindings,
            ResolvedFindings: resolvedFindings);
    }

    private static void AddFrameTimeDeltas(
        FrameTimeMetrics? baseline,
        FrameTimeMetrics? candidate,
        List<MetricDelta> deltas)
    {
        if (baseline is null && candidate is null)
        {
            return;
        }

        deltas.Add(CreateDelta("Ortalama FPS", "FPS", baseline?.AverageFps ?? 0.0, candidate?.AverageFps ?? 0.0, higherIsBetter: true));
        deltas.Add(CreateDelta("%1 Düşük FPS", "FPS", baseline?.OnePercentLowFps ?? 0.0, candidate?.OnePercentLowFps ?? 0.0, higherIsBetter: true));
        deltas.Add(CreateDelta("%0.1 Düşük FPS", "FPS", baseline?.PointOnePercentLowFps ?? 0.0, candidate?.PointOnePercentLowFps ?? 0.0, higherIsBetter: true));
        deltas.Add(CreateDelta("P99 Kare Süresi", "ms", baseline?.P99FrameTimeMs ?? 0.0, candidate?.P99FrameTimeMs ?? 0.0, higherIsBetter: false));
        deltas.Add(CreateDelta("P99.9 Kare Süresi", "ms", baseline?.P999FrameTimeMs ?? 0.0, candidate?.P999FrameTimeMs ?? 0.0, higherIsBetter: false));
        deltas.Add(CreateDelta("Maksimum Kare Süresi", "ms", baseline?.MaxFrameTimeMs ?? 0.0, candidate?.MaxFrameTimeMs ?? 0.0, higherIsBetter: false));
    }

    private static void AddDpcAndCpuDeltas(
        SessionSnapshot baseline,
        SessionSnapshot candidate,
        List<MetricDelta> deltas)
    {
        IReadOnlyList<DriverLatencyStats> baseDrivers = baseline.DriverStats ?? [];
        IReadOnlyList<DriverLatencyStats> candDrivers = candidate.DriverStats ?? [];

        double baseMaxDpcUs = baseDrivers.Count > 0 ? baseDrivers.Max(static d => d.MaxDpcUs) : 0.0;
        double candMaxDpcUs = candDrivers.Count > 0 ? candDrivers.Max(static d => d.MaxDpcUs) : 0.0;
        deltas.Add(CreateDelta("Maksimum DPC Gecikmesi", "µs", baseMaxDpcUs, candMaxDpcUs, higherIsBetter: false));

        double baseTotalDpcMs = baseDrivers.Sum(static d => d.TotalDpcUs) / 1000.0;
        double candTotalDpcMs = candDrivers.Sum(static d => d.TotalDpcUs) / 1000.0;
        deltas.Add(CreateDelta("Toplam DPC Süresi", "ms", baseTotalDpcMs, candTotalDpcMs, higherIsBetter: false));

        CpuLatencyStats? baseCpu0 = (baseline.CpuStats ?? []).FirstOrDefault(static c => c.CpuIndex == 0);
        CpuLatencyStats? candCpu0 = (candidate.CpuStats ?? []).FirstOrDefault(static c => c.CpuIndex == 0);

        double baseCpu0DpcMs = (baseCpu0?.TotalDpcUs ?? 0.0) / 1000.0;
        double candCpu0DpcMs = (candCpu0?.TotalDpcUs ?? 0.0) / 1000.0;
        deltas.Add(CreateDelta("CPU 0 DPC Süresi", "ms", baseCpu0DpcMs, candCpu0DpcMs, higherIsBetter: false));

        double baseCpu0Load = baseCpu0 is not null
            ? RootCauseCorrelator.ComputeCpuDpcLoadPercent(baseCpu0, baseline.DurationSeconds)
            : 0.0;
        double candCpu0Load = candCpu0 is not null
            ? RootCauseCorrelator.ComputeCpuDpcLoadPercent(candCpu0, candidate.DurationSeconds)
            : 0.0;
        deltas.Add(CreateDelta("CPU 0 DPC Yükü", "%", baseCpu0Load, candCpu0Load, higherIsBetter: false));
    }

    private static void AddPerDriverDeltas(
        IReadOnlyList<DriverLatencyStats> baseDrivers,
        IReadOnlyList<DriverLatencyStats> candDrivers,
        List<MetricDelta> deltas)
    {
        if (baseDrivers.Count == 0 && candDrivers.Count == 0)
        {
            return;
        }

        Dictionary<string, DriverLatencyStats> baseMap = baseDrivers
            .GroupBy(static d => d.DriverName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.OrderByDescending(static x => x.MaxDpcUs).First(), StringComparer.OrdinalIgnoreCase);

        Dictionary<string, DriverLatencyStats> candMap = candDrivers
            .GroupBy(static d => d.DriverName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.OrderByDescending(static x => x.MaxDpcUs).First(), StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> topDrivers = baseMap.Keys
            .Union(candMap.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name =>
            {
                double bMax = baseMap.TryGetValue(name, out DriverLatencyStats? b) ? b.MaxDpcUs : 0.0;
                double cMax = candMap.TryGetValue(name, out DriverLatencyStats? c) ? c.MaxDpcUs : 0.0;
                return Math.Max(bMax, cMax);
            })
            .ThenBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxPerDriverDeltas);

        foreach (string driverName in topDrivers)
        {
            baseMap.TryGetValue(driverName, out DriverLatencyStats? bStat);
            candMap.TryGetValue(driverName, out DriverLatencyStats? cStat);

            deltas.Add(CreateDelta(
                $"Sürücü Maks DPC ({driverName})",
                "µs",
                bStat?.MaxDpcUs ?? 0.0,
                cStat?.MaxDpcUs ?? 0.0,
                higherIsBetter: false));

            deltas.Add(CreateDelta(
                $"Sürücü Toplam DPC ({driverName})",
                "ms",
                (bStat?.TotalDpcUs ?? 0.0) / 1000.0,
                (cStat?.TotalDpcUs ?? 0.0) / 1000.0,
                higherIsBetter: false));
        }
    }

    private static void AddWakeupDeltas(
        WakeupLatencyStats? baseline,
        WakeupLatencyStats? candidate,
        List<MetricDelta> deltas)
    {
        if (baseline is null && candidate is null)
        {
            return;
        }

        deltas.Add(CreateDelta("P99 Uyanma Gecikmesi", "µs", baseline?.P99Us ?? 0.0, candidate?.P99Us ?? 0.0, higherIsBetter: false));
        deltas.Add(CreateDelta("Maksimum Uyanma Gecikmesi", "µs", baseline?.MaxUs ?? 0.0, candidate?.MaxUs ?? 0.0, higherIsBetter: false));
    }

    private static void AddMemoryStutterAndHealthDeltas(
        SessionSnapshot baseline,
        SessionSnapshot candidate,
        List<MetricDelta> deltas)
    {
        long baseFaults = (baseline.CpuStats ?? []).Sum(static c => c.HardPageFaultCount);
        long candFaults = (candidate.CpuStats ?? []).Sum(static c => c.HardPageFaultCount);
        deltas.Add(CreateDelta("Hard Pagefault Sayısı", "adet", baseFaults, candFaults, higherIsBetter: false));

        int baseStutters = baseline.RecentStutters?.Count ?? 0;
        int candStutters = candidate.RecentStutters?.Count ?? 0;
        deltas.Add(CreateDelta("Takılma (Stutter) Sayısı", "adet", baseStutters, candStutters, higherIsBetter: false));

        long baseDrops = baseline.Health?.EventsDroppedTotal ?? 0;
        long candDrops = candidate.Health?.EventsDroppedTotal ?? 0;
        deltas.Add(CreateDelta("Düşürülen ETW Olayı", "adet", baseDrops, candDrops, higherIsBetter: false));
    }

    private static MetricDelta CreateDelta(
        string metricName,
        string unit,
        double baselineValue,
        double candidateValue,
        bool higherIsBetter)
    {
        double absDelta = candidateValue - baselineValue;
        double pctDelta;

        if (Math.Abs(baselineValue) < Epsilon)
        {
            pctDelta = Math.Abs(candidateValue) < Epsilon
                ? 0.0
                : candidateValue > 0 ? 100.0 : -100.0;
        }
        else
        {
            pctDelta = (absDelta / Math.Abs(baselineValue)) * 100.0;
        }

        bool improved = higherIsBetter
            ? absDelta > Epsilon
            : absDelta < -Epsilon;

        return new MetricDelta(
            MetricName: metricName,
            Unit: unit,
            BaselineValue: Math.Round(baselineValue, 3),
            CandidateValue: Math.Round(candidateValue, 3),
            AbsoluteDelta: Math.Round(absDelta, 3),
            PercentDelta: Math.Round(pctDelta, 2),
            Improved: improved);
    }

    private static (string Verdict, string Summary) BuildVerdictAndSummary(
        IReadOnlyList<MetricDelta> deltas,
        IReadOnlyList<RootCauseFinding> newFindings,
        IReadOnlyList<RootCauseFinding> resolvedFindings,
        bool baselineValid,
        bool candidateValid,
        CollectorSelfHealth? baselineHealth,
        CollectorSelfHealth? candidateHealth)
    {
        int improvedCount = 0;
        int regressedCount = 0;

        foreach (MetricDelta delta in deltas)
        {
            if (Math.Abs(delta.AbsoluteDelta) < Epsilon)
            {
                continue;
            }

            if (delta.Improved)
            {
                improvedCount++;
            }
            else
            {
                regressedCount++;
            }
        }

        List<string> notes = [];
        if (!baselineValid || !candidateValid)
        {
            List<string> invalidSides = [];
            if (!baselineValid)
            {
                invalidSides.Add($"Baz oturum (düşürülen olay: {baselineHealth?.EventsDroppedTotal ?? 0})");
            }
            if (!candidateValid)
            {
                invalidSides.Add($"Aday oturum (düşürülen olay: {candidateHealth?.EventsDroppedTotal ?? 0})");
            }

            notes.Add($"UYARI: Ölçüm geçerliliği tam değil ({string.Join(", ", invalidSides)}). Sonuçlar doğrulama amaçlı tekrarlanmalıdır.");
        }

        string verdict;
        if (!baselineValid || !candidateValid)
        {
            verdict = "Ölçüm Geçerliliği Uyarısı";
        }
        else if (improvedCount > 0 && regressedCount == 0)
        {
            verdict = "Belirgin İyileşme";
        }
        else if (improvedCount > regressedCount)
        {
            verdict = "Kısmi İyileşme";
        }
        else if (regressedCount > improvedCount)
        {
            verdict = "Gerileme Tespit Edildi";
        }
        else
        {
            verdict = "Değişim Yok / Nötr";
        }

        notes.Add($"Toplam {deltas.Count} metrikte {improvedCount} iyileşme, {regressedCount} gerileme ölçüldü.");
        if (resolvedFindings.Count > 0 || newFindings.Count > 0)
        {
            notes.Add($"Kök neden bulguları: {resolvedFindings.Count} çözüldü, {newFindings.Count} yeni bulgu oluştu.");
        }

        return (verdict, string.Join(" ", notes));
    }
}

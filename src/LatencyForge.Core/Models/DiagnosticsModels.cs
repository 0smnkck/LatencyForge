namespace LatencyForge.Core.Models;

public enum FindingSeverity
{
    Info = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

public sealed record RootCauseFinding(
    string FindingId,
    string Category,
    FindingSeverity Severity,
    string Title,
    string EvidenceSummary,
    double ConfidenceScore,
    string? AffectedDriverOrComponent,
    string RecommendedAction,
    bool IsAutoFixable,
    IReadOnlyList<string> RelatedStutterEventIds);

public sealed record MetricDelta(
    string MetricName,
    string Unit,
    double BaselineValue,
    double CandidateValue,
    double AbsoluteDelta,
    double PercentDelta,
    bool Improved);

public sealed record SessionDiffReport(
    string BaselineSessionId,
    string CandidateSessionId,
    DateTimeOffset GeneratedAtUtc,
    string OverallVerdict,
    string Summary,
    IReadOnlyList<MetricDelta> MetricDeltas,
    IReadOnlyList<RootCauseFinding> NewFindings,
    IReadOnlyList<RootCauseFinding> ResolvedFindings);

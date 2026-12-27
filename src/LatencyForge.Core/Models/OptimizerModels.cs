namespace LatencyForge.Core.Models;

public sealed record OptimizerTweakState(
    string TweakId,
    string Name,
    string Category,
    string Description,
    string ScienceRationale,
    bool IsApplied,
    string CurrentValue,
    string RecommendedValue,
    bool RequiresReboot,
    string RiskLevel,
    bool IsSupportedOnCurrentOs,
    string? UnsupportedReason);

public sealed record PowerPlanSettingState(
    Guid SchemeGuid,
    string SchemeName,
    Guid SubgroupGuid,
    Guid SettingGuid,
    string SettingName,
    uint AcValue,
    uint DcValue,
    uint RecommendedAcValue,
    bool IsActiveScheme);

public sealed record DriverAgeReport(
    string DeviceName,
    string DeviceClass,
    string DriverName,
    string DriverVersion,
    DateTimeOffset? DriverDateUtc,
    int? AgeDays,
    bool IsOutdated,
    string Recommendation);

public sealed record PreFlightCheckItem(
    string CheckId,
    string Name,
    bool Passed,
    FindingSeverity Severity,
    string CurrentState,
    string ExpectedState,
    string? RemediationHint);

public sealed record SnakeOilItem(
    string MythId,
    string Name,
    string ClaimedBenefit,
    string RealitySummary,
    IReadOnlyList<string> EvidenceReferences,
    string RiskIfApplied);

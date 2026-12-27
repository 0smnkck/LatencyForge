namespace LatencyForge.Core.Models;

public enum ProcessScheduleMode
{
    CpuSets = 0,
    EcoQoS = 1,
    HardAffinity = 2
}

public sealed record AntiCheatAssessment(
    bool IsProtected,
    IReadOnlyList<string> DetectedAntiCheats,
    IReadOnlyList<ProcessScheduleMode> AllowedModes,
    string? BlockedReason,
    string RiskLevel);

public sealed record ProcessInfoDto(
    uint ProcessId,
    string ProcessName,
    string? ExecutablePath,
    int SessionId,
    bool IsElevated,
    bool IsSystemProcess,
    ProcessScheduleMode? CurrentScheduleMode,
    IReadOnlyList<ushort> AssignedCpuIndices,
    bool EcoQoSEnabled,
    double WorkingSetMb,
    double CpuPercent,
    AntiCheatAssessment AntiCheat);

public sealed record ProcessRule(
    string RuleId,
    string ProcessNamePattern,
    string? ExecutablePathPattern,
    ProcessScheduleMode ScheduleMode,
    IReadOnlyList<ushort> TargetCpuIndices,
    bool EnableEcoQoS,
    string? PriorityClass,
    bool Enabled,
    string? Notes);

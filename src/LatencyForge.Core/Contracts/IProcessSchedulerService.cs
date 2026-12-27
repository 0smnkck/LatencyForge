using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface IProcessSchedulerService
{
    Task<IReadOnlyList<ProcessInfoDto>> EnumerateProcessesAsync(CancellationToken ct = default);
    Task ApplyToProcessAsync(uint processId, ProcessScheduleMode mode, IReadOnlyList<ushort> targetCpuIndices, bool enableEcoQoS, CancellationToken ct = default);
    Task ClearProcessAssignmentAsync(uint processId, CancellationToken ct = default);
    Task<IReadOnlyList<ProcessRule>> GetRulesAsync(CancellationToken ct = default);
    Task UpsertRuleAsync(ProcessRule rule, CancellationToken ct = default);
    Task DeleteRuleAsync(string ruleId, CancellationToken ct = default);
}
